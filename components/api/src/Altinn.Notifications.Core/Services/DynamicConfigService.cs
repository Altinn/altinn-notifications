using System.Globalization;

using Altinn.Notifications.Core.Configuration;
using Altinn.Notifications.Core.Persistence;
using Altinn.Notifications.Core.Services.Interfaces;

using Microsoft.Extensions.Logging;

namespace Altinn.Notifications.Core.Services;

/// <inheritdoc />
public sealed class DynamicConfigService(
    IDynamicConfigRepository repository,
    ILogger<DynamicConfigService> logger) : IDynamicConfigService
{
    private static readonly TimeSpan HeartbeatMargin = TimeSpan.FromSeconds(30);
    private readonly Guid _podId = Guid.CreateVersion7();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private IReadOnlyDictionary<string, int> _overrides = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private int _podCount = 2;

    /// <inheritdoc />
    public async Task<(NotificationConfig Config, int PodCount)> GetDynamicConfig(
        NotificationConfig staticConfig,
        TimeSpan refreshInterval,
        CancellationToken cancellationToken)
    {
        NotificationConfig config = staticConfig.Copy();
        var (overrides, podCount) = await RefreshAsync(refreshInterval, cancellationToken);

        config.EmailDaytimeNotificationsProcessLoopConfig = ApplyOverride(staticConfig.EmailDaytimeNotificationsProcessLoopConfig, nameof(NotificationConfig.EmailDaytimeNotificationsProcessLoopConfig));
        config.EmailAnytimeNotificationsProcessLoopConfig = ApplyOverride(staticConfig.EmailAnytimeNotificationsProcessLoopConfig, nameof(NotificationConfig.EmailAnytimeNotificationsProcessLoopConfig));
        config.ComposedEmailNotificationsProcessLoopConfig = ApplyOverride(staticConfig.ComposedEmailNotificationsProcessLoopConfig, nameof(NotificationConfig.ComposedEmailNotificationsProcessLoopConfig));
        config.SmsDaytimeNotificationsProcessLoopConfig = ApplyOverride(staticConfig.SmsDaytimeNotificationsProcessLoopConfig, nameof(NotificationConfig.SmsDaytimeNotificationsProcessLoopConfig));
        config.SmsAnytimeNotificationsProcessLoopConfig = ApplyOverride(staticConfig.SmsAnytimeNotificationsProcessLoopConfig, nameof(NotificationConfig.SmsAnytimeNotificationsProcessLoopConfig));
        config.PastDueOrdersProcessLoopConfig = ApplyOverride(staticConfig.PastDueOrdersProcessLoopConfig, nameof(NotificationConfig.PastDueOrdersProcessLoopConfig));
        config.RetryOrdersProcessLoopConfig = ApplyOverride(staticConfig.RetryOrdersProcessLoopConfig, nameof(NotificationConfig.RetryOrdersProcessLoopConfig));
        config.EmailDaytimeRetryNotificationsProcessLoopConfig = ApplyOverride(staticConfig.EmailDaytimeRetryNotificationsProcessLoopConfig, nameof(NotificationConfig.EmailDaytimeRetryNotificationsProcessLoopConfig));
        config.EmailAnytimeRetryNotificationsProcessLoopConfig = ApplyOverride(staticConfig.EmailAnytimeRetryNotificationsProcessLoopConfig, nameof(NotificationConfig.EmailAnytimeRetryNotificationsProcessLoopConfig));
        config.ComposedEmailRetryNotificationsProcessLoopConfig = ApplyOverride(staticConfig.ComposedEmailRetryNotificationsProcessLoopConfig, nameof(NotificationConfig.ComposedEmailRetryNotificationsProcessLoopConfig));
        config.SmsDaytimeRetryNotificationsProcessLoopConfig = ApplyOverride(staticConfig.SmsDaytimeRetryNotificationsProcessLoopConfig, nameof(NotificationConfig.SmsDaytimeRetryNotificationsProcessLoopConfig));
        config.SmsAnytimeRetryNotificationsProcessLoopConfig = ApplyOverride(staticConfig.SmsAnytimeRetryNotificationsProcessLoopConfig, nameof(NotificationConfig.SmsAnytimeRetryNotificationsProcessLoopConfig));

        return (config, podCount);

        ProcessLoopConfig ApplyOverride(ProcessLoopConfig loopConfig, string section)
        {
            string key = $"{nameof(NotificationConfig)}:{section}:{nameof(ProcessLoopConfig.TaskCount)}";
            int taskCount = overrides.TryGetValue(key, out int value) ? value : loopConfig.TaskCount;

            if (taskCount > 0 && taskCount < podCount)
            {
                taskCount = podCount;
            }

            if (taskCount == loopConfig.TaskCount)
            {
                return loopConfig;
            }

            return new ProcessLoopConfig
            {
                TaskCount = taskCount,
                PrimaryTaskIdleDelaySeconds = loopConfig.PrimaryTaskIdleDelaySeconds,
                AdditionalTasksIdleDelaySeconds = loopConfig.AdditionalTasksIdleDelaySeconds,
                RampUpLimit = loopConfig.RampUpLimit
            };
        }
    }

    /// <inheritdoc />
    public async Task<WolverineListenerCounts> GetListenerCountsAsync(
        WolverineListenerCounts staticCounts,
        TimeSpan refreshInterval,
        CancellationToken cancellationToken)
    {
        var (overrides, podCount) = await RefreshAsync(refreshInterval, cancellationToken);
        return new WolverineListenerCounts(
            PerPodCount(nameof(WolverineListenerCounts.EmailSendResultListenerCount), staticCounts.EmailSendResultListenerCount),
            PerPodCount(nameof(WolverineListenerCounts.SmsSendResultListenerCount), staticCounts.SmsSendResultListenerCount),
            PerPodCount(nameof(WolverineListenerCounts.EmailDeliveryReportListenerCount), staticCounts.EmailDeliveryReportListenerCount),
            PerPodCount(nameof(WolverineListenerCounts.SmsDeliveryReportListenerCount), staticCounts.SmsDeliveryReportListenerCount),
            PerPodCount(nameof(WolverineListenerCounts.EmailServiceRateLimitListenerCount), staticCounts.EmailServiceRateLimitListenerCount));

        int PerPodCount(string name, int fallback)
        {
            string key = $"WolverineSettings:{name}";
            int count = overrides.TryGetValue(key, out int value) ? value : fallback;
            return count <= 0 ? 0 : Math.Max(count, podCount) / podCount;
        }
    }

    private async Task<(IReadOnlyDictionary<string, int> Overrides, int PodCount)> RefreshAsync(
        TimeSpan refreshInterval,
        CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            await RefreshPodCountAsync(refreshInterval, cancellationToken);
            await RefreshOverridesAsync(cancellationToken);
            return (_overrides, _podCount);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task RefreshPodCountAsync(TimeSpan refreshInterval, CancellationToken cancellationToken)
    {
        try
        {
            _podCount = await repository.GetPodCount(_podId, refreshInterval + HeartbeatMargin, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to refresh pod count; retaining the last successful count of {PodCount}.", _podCount);
        }
    }

    private async Task RefreshOverridesAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyDictionary<string, string> config = await repository.GetConfig(cancellationToken);
            var overrides = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var setting in config)
            {
                if (!IsSupportedKey(setting.Key))
                {
                    continue;
                }

                if (int.TryParse(setting.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= 0)
                {
                    overrides.Add(setting.Key, value);
                }
                else
                {
                    logger.LogWarning("Ignoring dynamic configuration for {ConfigKey}: expected a non-negative integer.", setting.Key);
                }
            }

            _overrides = overrides;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to refresh dynamic configuration; retaining the last successful overrides.");
        }
    }

    private static bool IsSupportedKey(string key)
    {
        string[] taskSections =
        [
            nameof(NotificationConfig.EmailDaytimeNotificationsProcessLoopConfig),
            nameof(NotificationConfig.EmailAnytimeNotificationsProcessLoopConfig),
            nameof(NotificationConfig.ComposedEmailNotificationsProcessLoopConfig),
            nameof(NotificationConfig.SmsDaytimeNotificationsProcessLoopConfig),
            nameof(NotificationConfig.SmsAnytimeNotificationsProcessLoopConfig),
            nameof(NotificationConfig.PastDueOrdersProcessLoopConfig),
            nameof(NotificationConfig.RetryOrdersProcessLoopConfig),
            nameof(NotificationConfig.EmailDaytimeRetryNotificationsProcessLoopConfig),
            nameof(NotificationConfig.EmailAnytimeRetryNotificationsProcessLoopConfig),
            nameof(NotificationConfig.ComposedEmailRetryNotificationsProcessLoopConfig),
            nameof(NotificationConfig.SmsDaytimeRetryNotificationsProcessLoopConfig),
            nameof(NotificationConfig.SmsAnytimeRetryNotificationsProcessLoopConfig)
        ];
        string[] listenerNames =
        [
            nameof(WolverineListenerCounts.EmailSendResultListenerCount),
            nameof(WolverineListenerCounts.SmsSendResultListenerCount),
            nameof(WolverineListenerCounts.EmailDeliveryReportListenerCount),
            nameof(WolverineListenerCounts.SmsDeliveryReportListenerCount),
            nameof(WolverineListenerCounts.EmailServiceRateLimitListenerCount)
        ];
        return taskSections.Any(section => string.Equals(key, $"{nameof(NotificationConfig)}:{section}:{nameof(ProcessLoopConfig.TaskCount)}", StringComparison.OrdinalIgnoreCase)) ||
            listenerNames.Any(name => string.Equals(key, $"WolverineSettings:{name}", StringComparison.OrdinalIgnoreCase));
    }
}
