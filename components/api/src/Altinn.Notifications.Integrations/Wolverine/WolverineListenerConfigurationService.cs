using Altinn.Notifications.Core.Configuration;
using Altinn.Notifications.Core.Services.Interfaces;
using Altinn.Notifications.Integrations.Configuration;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Wolverine.Runtime;
using Wolverine.Transports;

namespace Altinn.Notifications.Integrations.Wolverine;

/// <summary>
/// Reconciles the API's Wolverine listeners with the shared configuration.
/// </summary>
public sealed class WolverineListenerConfigurationService(
    IWolverineRuntime runtime,
    IDynamicConfigService dynamicConfig,
    WolverineSettings settings,
    ILogger<WolverineListenerConfigurationService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DisabledPause = TimeSpan.FromDays(30);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly Dictionary<Uri, int> _appliedCounts = new();
    private readonly HashSet<Uri> _disabled = new();
    private readonly HashSet<Uri> _pendingRestarts = new();
    private readonly Dictionary<Uri, PendingOperation> _pendingOperations = new();

    private sealed record PendingOperation(Task Task, bool IsPause, int Count);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RefreshInterval);
        try
        {
            do
            {
                try
                {
                    await RefreshAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to refresh Wolverine listener configuration.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogDebug("Wolverine listener configuration service is stopping.");
        }
    }

    /// <summary>Refreshes and applies the listener counts for all API queues.</summary>
    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var staticCounts = new WolverineListenerCounts(
                settings.EmailSendResultListenerCount,
                settings.SmsSendResultListenerCount,
                settings.EmailDeliveryReportListenerCount,
                settings.SmsDeliveryReportListenerCount,
                settings.EmailServiceRateLimitListenerCount);
            var counts = await dynamicConfig.GetListenerCountsAsync(staticCounts, RefreshInterval, cancellationToken);
            await ApplySafelyAsync(settings.EmailSendResultQueueName, counts.EmailSendResultListenerCount, cancellationToken);
            await ApplySafelyAsync(settings.SmsSendResultQueueName, counts.SmsSendResultListenerCount, cancellationToken);
            await ApplySafelyAsync(settings.EmailDeliveryReportQueueName, counts.EmailDeliveryReportListenerCount, cancellationToken);
            await ApplySafelyAsync(settings.SmsDeliveryReportQueueName, counts.SmsDeliveryReportListenerCount, cancellationToken);
            await ApplySafelyAsync(settings.EmailServiceRateLimitQueueName, counts.EmailServiceRateLimitListenerCount, cancellationToken);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task ApplySafelyAsync(string queueName, int desiredCount, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = new Uri($"asb://queue/{Uri.EscapeDataString(queueName)}");
            IListeningAgent agent = runtime.Endpoints.FindListeningAgent(uri)
                ?? throw new InvalidOperationException($"Wolverine listener for {uri} was not found.");

            if (_pendingOperations.TryGetValue(uri, out PendingOperation? pending))
            {
                await CompleteOperationAsync(uri, agent, pending, cancellationToken);
            }

            if (desiredCount == 0)
            {
                // Renew the pause so Wolverine's timer cannot resume a disabled listener.
                await BeginOperationAsync(uri, agent, agent.PauseWithDrainAsync(DisabledPause), true, 0, cancellationToken);
                return;
            }

            bool wasDisabled = _disabled.Contains(uri);
            _appliedCounts.TryAdd(uri, agent.Endpoint.ListenerCount);
            int previousCount = _appliedCounts[uri];
            logger.LogError("Wolverine listener debug: {Queue}, p:{PreviousCount}, d:{DesiredCount}.", queueName, previousCount, desiredCount);
            agent.Endpoint.ListenerCount = desiredCount;
            if (wasDisabled)
            {
                await BeginOperationAsync(uri, agent, agent.StartAsync(), false, desiredCount, cancellationToken);
            }
            else if ((previousCount != desiredCount || _pendingRestarts.Contains(uri)) &&
                (agent.Status == ListeningStatus.Accepting || agent.Status == ListeningStatus.Stopped))
            {
                _pendingRestarts.Add(uri);
                await BeginOperationAsync(uri, agent, agent.RestartAsync(), false, desiredCount, cancellationToken);
            }

            _pendingRestarts.Remove(uri);
            _appliedCounts[uri] = desiredCount;
            if (previousCount != desiredCount || wasDisabled)
            {
                logger.LogInformation("Set Wolverine listener count for {Queue} to {ListenerCount} on this pod.", queueName, desiredCount);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to apply Wolverine listener count {ListenerCount} for {Queue}; will retry.", desiredCount, queueName);
        }
    }

    private Task BeginOperationAsync(Uri uri, IListeningAgent agent, ValueTask operation, bool isPause, int count, CancellationToken cancellationToken)
    {
        var pending = new PendingOperation(operation.AsTask(), isPause, count);
        _pendingOperations[uri] = pending;
        return CompleteOperationAsync(uri, agent, pending, cancellationToken);
    }

    private async Task CompleteOperationAsync(Uri uri, IListeningAgent agent, PendingOperation pending, CancellationToken cancellationToken)
    {
        try
        {
            await pending.Task.WaitAsync(cancellationToken);
            ListeningStatus expected = pending.IsPause ? ListeningStatus.Paused : ListeningStatus.Accepting;
            if (agent.Status != expected)
            {
                throw new InvalidOperationException($"Wolverine listener for {uri} did not reach {expected}.");
            }

            if (pending.IsPause)
            {
                _disabled.Add(uri);
            }
            else
            {
                _disabled.Remove(uri);
            }

            _pendingRestarts.Remove(uri);
            _appliedCounts[uri] = pending.Count;
            _pendingOperations.Remove(uri);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = pending.Task.ContinueWith(
                task => logger.LogError(task.Exception, "Wolverine listener operation for {Uri} failed after cancellation.", uri),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
        catch
        {
            _pendingOperations.Remove(uri);
            throw;
        }
    }
}
