using Aspire.Hosting.ApplicationModel;

namespace Altinn.Notifications.Aspire.Hosting;

/// <summary>
/// One of the emulator's queues, shown in the dashboard under the emulator with its status and message counts.
/// </summary>
/// <param name="name">The resource's name, see <see cref="ResourceNameFor"/>.</param>
/// <param name="queueName">The queue's name in the emulator.</param>
/// <param name="emulator">The resource that stands for the emulator.</param>
/// <remarks>
/// It is a child of the emulator through a parent relationship rather than <see cref="IResourceWithParent"/>, which would make it
/// inherit the emulator's health check. A resource that never runs never gets that check evaluated, so it would stay <c>Waiting</c>.
/// </remarks>
public sealed class ServiceBusQueueResource(string name, string queueName, IResource emulator) : Resource(name)
{
    /// <summary>
    /// The part of the queue names that every Notifications queue starts with, left out of the resource names.
    /// </summary>
    private const string CommonPrefix = "altinn.notifications.";

    /// <summary>
    /// The queue's name in the emulator.
    /// </summary>
    public string QueueName { get; } = queueName;

    /// <summary>
    /// The resource that stands for the emulator.
    /// </summary>
    public IResource Emulator { get; } = emulator;

    /// <summary>
    /// A resource name for <paramref name="queueName"/>: the name without <c>altinn.notifications.</c>, with hyphens for the dots,
    /// e.g. <c>sms-send</c> for <c>altinn.notifications.sms.send</c>. Resource names may only hold letters, digits and hyphens.
    /// </summary>
    /// <param name="queueName">The queue's name in the emulator.</param>
    internal static string ResourceNameFor(string queueName)
    {
        string name = queueName.StartsWith(CommonPrefix, StringComparison.Ordinal) ? queueName[CommonPrefix.Length..] : queueName;
        return new string([.. name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
    }
}
