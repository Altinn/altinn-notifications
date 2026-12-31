using Aspire.Hosting.ApplicationModel;

using Azure.Messaging.ServiceBus.Administration;

namespace Altinn.Notifications.Aspire.Hosting;

/// <summary>
/// What the emulator reports for a queue: its status and how many messages it holds.
/// </summary>
/// <param name="Status">The queue's status, e.g. <c>Active</c> or <c>ReceiveDisabled</c>, or <see cref="Unknown"/>.</param>
/// <param name="Active">Messages waiting to be received.</param>
/// <param name="DeadLetter">Messages in the queue's dead-letter queue.</param>
/// <param name="Scheduled">Messages scheduled for later.</param>
internal sealed record QueueState(string Status, long Active, long DeadLetter, long Scheduled)
{
    /// <summary>
    /// The status shown when the emulator does not answer.
    /// </summary>
    internal const string UnknownStatus = "Unknown";

    /// <summary>
    /// The state of a queue the emulator does not answer for.
    /// </summary>
    public static readonly QueueState Unknown = new(UnknownStatus, 0, 0, 0);

    /// <summary>
    /// The text in the dashboard's State column: the status, followed by the messages that wait or are dead-lettered when there are
    /// any, e.g. <c>ReceiveDisabled · 12 waiting · 1 dead-lettered</c>.
    /// </summary>
    public string Text
    {
        get
        {
            if (Status == UnknownStatus)
            {
                return Status;
            }

            List<string> parts = [Status];
            if (Active > 0)
            {
                parts.Add($"{Active} waiting");
            }

            if (DeadLetter > 0)
            {
                parts.Add($"{DeadLetter} dead-lettered");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// The style of the State column: green while the queue is <c>Active</c>, yellow while send or receive is disabled, red while both are.
    /// </summary>
    public string? Style => Status switch
    {
        nameof(EntityStatus.Active) => KnownResourceStateStyles.Success,
        nameof(EntityStatus.ReceiveDisabled) or nameof(EntityStatus.SendDisabled) => KnownResourceStateStyles.Warn,
        nameof(EntityStatus.Disabled) => KnownResourceStateStyles.Error,
        _ => null,
    };

    /// <summary>
    /// The resource's properties in the dashboard for this state of <paramref name="queueName"/>.
    /// </summary>
    /// <param name="queueName">The queue's name in the emulator.</param>
    public IEnumerable<ResourcePropertySnapshot> ToProperties(string queueName) =>
    [
        new("queue.name", queueName) { DisplayName = "Queue", IsHighlighted = true, SortOrder = 0 },
        new("queue.status", Status) { DisplayName = "Status", IsHighlighted = true, SortOrder = 1 },
        new("queue.active", Active) { DisplayName = "Active messages", IsHighlighted = true, SortOrder = 2 },
        new("queue.deadletter", DeadLetter) { DisplayName = "Dead-lettered messages", IsHighlighted = true, SortOrder = 3 },
        new("queue.scheduled", Scheduled) { DisplayName = "Scheduled messages", IsHighlighted = true, SortOrder = 4 },
    ];
}
