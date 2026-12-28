using Altinn.Notifications.Core.Enums;

namespace Altinn.Notifications.Core.Models.Notification;

/// <summary>
/// Represents the result of an SMS send operation.
/// </summary>
public class SmsSendOperationResult
{
    /// <summary>
    /// Gets or sets the unique identifier of the SMS notification.
    /// </summary>
    public Guid? NotificationId { get; set; }

    /// <summary>
    /// Gets or sets the reference to the delivery in the SMS gateway.
    /// </summary>
    public string GatewayReference { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the result of the SMS send operation.
    /// </summary>
    public SmsNotificationResultType SendResult { get; set; }

    /// <summary>
    /// Gets or sets the raw delivery report payload received from the SMS gateway.
    /// </summary>
    public string? DeliveryReport { get; set; }
}
