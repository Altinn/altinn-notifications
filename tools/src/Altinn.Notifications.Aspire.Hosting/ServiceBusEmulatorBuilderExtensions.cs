using Altinn.Notifications.Aspire.Hosting;

using Aspire.Hosting.ApplicationModel;

using Azure.Messaging.ServiceBus.Administration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Aspire.Hosting;

/// <summary>
/// Adds commands for the local Service Bus emulator.
/// </summary>
public static class ServiceBusEmulatorBuilderExtensions
{
    /// <summary>
    /// The name of the queue argument of the Set queue status command.
    /// </summary>
    private const string QueueArgument = "queue";

    /// <summary>
    /// The name of the status argument of the Set queue status command.
    /// </summary>
    private const string StatusArgument = "status";

    /// <summary>
    /// How often the queues are read from the emulator, so the queue resources also show changes made elsewhere: messages sent and
    /// received, and the reset to <c>Active</c> when the emulator restarts.
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Adds <b>Set queue status</b>, which suspends a queue in the emulator to show how the services handle a queue that is
    /// <c>ReceiveDisabled</c>, <c>SendDisabled</c> or <c>Disabled</c>. It is enabled while the resource is healthy.
    /// </summary>
    /// <param name="serviceBus">The resource that stands for the emulator.</param>
    /// <param name="emulatorConfigPath">The emulator's <c>config.json</c>, which lists the queues to choose from.</param>
    /// <param name="adminPort">The port the emulator takes administration client calls on, see <see cref="QueueStatusSetter.ForEmulator"/>.</param>
    public static IResourceBuilder<T> WithQueueStatusCommand<T>(this IResourceBuilder<T> serviceBus, string emulatorConfigPath, int adminPort)
        where T : IResource
    {
        var queues = QueueStatusSetter.ReadQueues(File.ReadAllText(emulatorConfigPath))
            .Select(queue => KeyValuePair.Create(queue, queue))
            .ToList();
        var statuses = QueueStatusSetter.Statuses
            .Select(status => KeyValuePair.Create(status, status))
            .ToList();
        var setter = QueueStatusSetter.ForEmulator(adminPort);

        return serviceBus.WithCommand(
            "set-queue-status",
            "Set queue status",
            context => setter.SetAsync(context.Arguments.GetString(QueueArgument)!, context.Arguments.GetString(StatusArgument), context.CancellationToken),
            new CommandOptions
            {
                Description = "Disables send, receive or both on a queue, to see how the services handle a suspended queue. The emulator sets every queue back to Active when it restarts.",
                IconName = "Pause",
                Arguments =
                [
                    new InteractionInput { Name = QueueArgument, Label = "Queue", InputType = InputType.Choice, Required = true, Options = queues },
                    new InteractionInput { Name = StatusArgument, Label = "Status", InputType = InputType.Choice, Required = true, Options = statuses, Value = EntityStatus.ReceiveDisabled.ToString() },
                ],
                UpdateState = context => IsEnabled(context.ResourceSnapshot.HealthStatus),
            });
    }

    /// <summary>
    /// Adds a child resource for each queue in the emulator's <c>config.json</c>. Its State column shows the queue's status and the
    /// messages that wait in it, its properties show the active, dead-lettered and scheduled message counts, and its commands set the
    /// status. The queues are read every five seconds once the emulator is ready, and the commands are enabled while it is healthy.
    /// </summary>
    /// <param name="serviceBus">The resource that stands for the emulator.</param>
    /// <param name="emulatorConfigPath">The emulator's <c>config.json</c>, which lists the queues.</param>
    /// <param name="adminPort">The port the emulator takes administration client calls on, see <see cref="QueueStatusSetter.ForEmulator"/>.</param>
    public static IResourceBuilder<T> WithQueueResources<T>(this IResourceBuilder<T> serviceBus, string emulatorConfigPath, int adminPort)
        where T : IResource
    {
        var setter = QueueStatusSetter.ForEmulator(adminPort);
        var monitor = new QueueMonitor(serviceBus.Resource, setter);
        List<ServiceBusQueueResource> queues = [];

        foreach (string queueName in QueueStatusSetter.ReadQueues(File.ReadAllText(emulatorConfigPath)))
        {
            var queue = serviceBus.ApplicationBuilder
                .AddResource(new ServiceBusQueueResource(ServiceBusQueueResource.ResourceNameFor(queueName), queueName, serviceBus.Resource))
                .WithInitialState(new CustomResourceSnapshot
                {
                    ResourceType = "Queue",
                    State = new ResourceStateSnapshot(KnownResourceStates.Waiting, KnownResourceStateStyles.Info),
                    Properties = [new ResourcePropertySnapshot("queue.name", queueName) { DisplayName = "Queue", IsHighlighted = true }],
                })
                .WithIconName("Mail")
                .WithParentRelationship(serviceBus.Resource);
            queues.Add(queue.Resource);

            foreach (var (command, displayName, status, icon, highlighted) in QueueCommands)
            {
                queue.WithCommand(
                    command,
                    displayName,
                    async context =>
                    {
                        var result = await setter.SetAsync(queueName, status.ToString(), context.CancellationToken);
                        await monitor.RefreshAsync(context.Services.GetRequiredService<ResourceNotificationService>(), queue.Resource, context.CancellationToken);
                        return result;
                    },
                    new CommandOptions
                    {
                        IconName = icon,
                        IsHighlighted = highlighted,
                        UpdateState = _ => QueueCommandState(monitor.IsEmulatorHealthy, monitor.StatusOf(queue.Resource), status),
                    });
            }
        }

        CancellationTokenSource? polling = null;
        serviceBus.OnResourceReady((_, e, _) =>
        {
            // A restart of the emulator raises the event again, so the loop from the last start is stopped first.
            var next = CancellationTokenSource.CreateLinkedTokenSource(e.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
            Interlocked.Exchange(ref polling, next)?.Cancel();
            _ = monitor.PollAsync(e.Services.GetRequiredService<ResourceNotificationService>(), queues, PollInterval, next.Token);
            return Task.CompletedTask;
        });

        return serviceBus;
    }

    /// <summary>
    /// The commands on each queue resource: the command's name, its display name, the status it sets, its icon and whether it shows
    /// as a button in the resource's row.
    /// </summary>
    internal static readonly (string Name, string DisplayName, EntityStatus Status, string Icon, bool IsHighlighted)[] QueueCommands =
    [
        ("set-active", "Set Active", EntityStatus.Active, "Play", true),
        ("disable-receive", "Disable receive", EntityStatus.ReceiveDisabled, "Pause", true),
        ("disable-send", "Disable send", EntityStatus.SendDisabled, "ArrowUpload", false),
        ("disable", "Disable", EntityStatus.Disabled, "Stop", false),
    ];

    /// <summary>
    /// A queue command is enabled while the emulator is healthy, unless the queue already has the status the command sets.
    /// </summary>
    /// <param name="emulatorHealthy">Whether the emulator's health check passes.</param>
    /// <param name="current">The queue's status now, or <see langword="null"/> before it has been read.</param>
    /// <param name="target">The status the command sets.</param>
    internal static ResourceCommandState QueueCommandState(bool emulatorHealthy, string? current, EntityStatus target) =>
        emulatorHealthy && current != target.ToString() ? ResourceCommandState.Enabled : ResourceCommandState.Disabled;

    /// <summary>
    /// The command needs the emulator, so it is enabled only while the health check passes.
    /// </summary>
    /// <param name="health">The resource's health.</param>
    internal static ResourceCommandState IsEnabled(HealthStatus? health) =>
        health == HealthStatus.Healthy ? ResourceCommandState.Enabled : ResourceCommandState.Disabled;
}
