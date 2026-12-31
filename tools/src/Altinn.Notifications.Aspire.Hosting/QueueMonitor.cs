using System.Collections.Concurrent;

using Aspire.Hosting.ApplicationModel;

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Altinn.Notifications.Aspire.Hosting;

/// <summary>
/// Reads the status and message counts of the emulator's queues and publishes them on the queue resources.
/// </summary>
/// <param name="emulator">The resource that stands for the emulator. Its health decides whether the queues' commands are enabled.</param>
/// <param name="setter">Reads the queues from the emulator.</param>
internal sealed class QueueMonitor(IResource emulator, QueueStatusSetter setter)
{
    private readonly ConcurrentDictionary<string, QueueState> _published = new();
    private volatile bool _emulatorHealthy;

    /// <summary>
    /// Whether the emulator's health check passed when the queues were last read.
    /// </summary>
    public bool IsEmulatorHealthy => _emulatorHealthy;

    /// <summary>
    /// The status <paramref name="queue"/> had when it was last read, or <see langword="null"/> before the first read.
    /// </summary>
    /// <param name="queue">The queue resource.</param>
    public string? StatusOf(ServiceBusQueueResource queue) => _published.TryGetValue(queue.Name, out var state) ? state.Status : null;

    /// <summary>
    /// Reads every queue every <paramref name="interval"/> until <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    /// <param name="notifications">Publishes the queues' snapshots.</param>
    /// <param name="queues">The queue resources.</param>
    /// <param name="interval">The time between two reads.</param>
    /// <param name="cancellationToken">Stops the reads.</param>
    public async Task PollAsync(ResourceNotificationService notifications, IReadOnlyList<ServiceBusQueueResource> queues, TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            do
            {
                foreach (var queue in queues)
                {
                    await RefreshAsync(notifications, queue, cancellationToken);
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The app host is stopping, or the emulator has started again with a loop of its own.
        }
    }

    /// <summary>
    /// Reads <paramref name="queue"/> now and publishes its snapshot when it, or the emulator's health, has changed.
    /// </summary>
    /// <param name="notifications">Publishes the queue's snapshot.</param>
    /// <param name="queue">The queue resource.</param>
    /// <param name="cancellationToken">Cancels the calls to the emulator.</param>
    public async Task RefreshAsync(ResourceNotificationService notifications, ServiceBusQueueResource queue, CancellationToken cancellationToken)
    {
        bool healthy = notifications.TryGetCurrentState(emulator.Name, out var current) && current.Snapshot.HealthStatus == HealthStatus.Healthy;
        bool healthChanged = healthy != _emulatorHealthy;
        _emulatorHealthy = healthy;

        var state = healthy ? await setter.GetStateAsync(queue.QueueName, cancellationToken) : QueueState.Unknown;
        bool stateChanged = !_published.TryGetValue(queue.Name, out var previous) || previous != state;
        _published[queue.Name] = state;

        // The commands' state is worked out again on every update, so a change of health alone is published too.
        if (stateChanged || healthChanged)
        {
            await notifications.PublishUpdateAsync(queue, snapshot => ToSnapshot(snapshot, queue.QueueName, state));
        }
    }

    /// <summary>
    /// <paramref name="snapshot"/> with the State column and the properties for <paramref name="state"/>.
    /// </summary>
    /// <param name="snapshot">The queue resource's snapshot now.</param>
    /// <param name="queueName">The queue's name in the emulator.</param>
    /// <param name="state">What the emulator reports for the queue.</param>
    internal static CustomResourceSnapshot ToSnapshot(CustomResourceSnapshot snapshot, string queueName, QueueState state) => snapshot with
    {
        State = new ResourceStateSnapshot(state.Text, state.Style),
        Properties = [.. snapshot.Properties.Where(p => !p.Name.StartsWith("queue.", StringComparison.Ordinal)), .. state.ToProperties(queueName)],
    };
}
