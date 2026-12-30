using Altinn.Notifications.Models.Delivery;

namespace Altinn.Notifications.Models.Status;

/// <summary>
/// Agnostic representation of the delivery manifest interface
/// 
/// </summary>
public class StatusFeedRecipientExt : IDeliveryManifestExt
{
    /// <summary>
    /// The recipient destination, supporting both email and SMS formats.
    /// </summary>
    public string Destination { get; init; } = string.Empty;

    /// <summary>
    /// Gets the current delivery status of the recipient.
    /// For SMS recipients the status is prefixed with SMS_, for email recipients it is prefixed with Email_.
    /// Statuses prefixed with Order_ never occur for a recipient.
    /// </summary>
    public ProcessingLifecycleExt Status { get; init; }

    /// <summary>
    /// Gets the date and time of the last update.
    /// </summary>
    public DateTime LastUpdate { get; init; }
}
