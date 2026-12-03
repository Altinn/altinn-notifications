using Aspire.Hosting.ApplicationModel;

namespace Altinn.Notifications.Aspire.Hosting;

/// <summary>
/// One of the emulator's queues, shown in the dashboard under the emulator with its status and message counts.
/// </summary>
/// <remarks>
/// <para>
/// It is a child of the emulator through a parent relationship rather than <see cref="IResourceWithParent"/>, which would make it
/// inherit the emulator's health check. A resource that never runs never gets that check evaluated, so it would stay <c>Waiting</c>.
/// </para>
/// <para>
/// The resource is named after the queue, e.g. <c>altinn.notifications.sms.send</c>. Resource names may only hold letters, digits and
/// hyphens, so the check for those characters is turned off for this resource alone. Telemetry with the queue's name as its
/// <c>service.name</c> then shows on the queue's own pages in the dashboard. Nothing uses the name in environment variables or host
/// names, where a dot would matter.
/// </para>
/// </remarks>
public sealed class ServiceBusQueueResource : Resource
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ServiceBusQueueResource"/> class.
    /// </summary>
    /// <param name="queueName">The queue's name in the emulator, which is also the resource's name.</param>
    /// <param name="emulator">The resource that stands for the emulator.</param>
    public ServiceBusQueueResource(string queueName, IResource emulator)
        : base(queueName)
    {
        QueueName = queueName;
        Emulator = emulator;
        Annotations.Add(new NameValidationPolicyAnnotation { ValidateAllowedCharacters = false });
    }

    /// <summary>
    /// The queue's name in the emulator.
    /// </summary>
    public string QueueName { get; }

    /// <summary>
    /// The resource that stands for the emulator.
    /// </summary>
    public IResource Emulator { get; }
}
