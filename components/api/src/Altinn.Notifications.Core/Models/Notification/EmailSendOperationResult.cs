using Altinn.Notifications.Core.Enums;

namespace Altinn.Notifications.Core.Models.Notification;

/// <summary>
/// A class representing an email send operation result object
/// </summary>                              
public class EmailSendOperationResult
{
    /// <summary>
    /// The notification id
    /// </summary>
    public Guid? NotificationId { get; set; }

    /// <summary>
    /// The send operation id
    /// </summary>
    public string OperationId { get; set; } = string.Empty;

    /// <summary>
    /// The email send result
    /// </summary>
    public EmailNotificationResultType? SendResult { get; set; }

    /// <summary>
    /// The raw delivery report payload received from the mail service provider.
    /// </summary>
    public string? DeliveryReport { get; set; }

    /// <summary>
    /// The total number of raw attachment bytes, populated for composed email results.
    /// </summary>
    public long? TotalAttachmentSizeBytes { get; set; }
}
