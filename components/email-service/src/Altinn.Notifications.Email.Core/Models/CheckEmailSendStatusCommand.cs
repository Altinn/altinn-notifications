using System.Text.Json.Serialization;

namespace Altinn.Notifications.Email.Core.Models;

/// <summary>
/// Command requesting a status check for an email that has been submitted to
/// Azure Communication Services (ACS). The handler will poll ACS for the
/// current delivery status and either complete the flow or re-issue the
/// command for another poll cycle.
/// </summary>
public class CheckEmailSendStatusCommand
{
    /// <summary>
    /// Gets the email notification alternate ID, which is also used as the ACS operation identifier for new sends.
    /// </summary>
    public Guid AlternateId { get; init; }

    /// <summary>
    /// Gets the notification ID carried by status checks queued before alternate IDs became ACS operation IDs.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? NotificationId { get; init; }

    /// <summary>
    /// Gets the ACS operation ID carried by legacy status checks.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SendOperationId { get; init; }

    /// <summary>
    /// Gets the UTC timestamp of the most recent status poll against ACS.
    /// Used to enforce a minimum delay between consecutive polls.
    /// </summary>
    public required DateTime LastCheckedAtUtc { get; init; }

    /// <summary>
    /// Total raw attachment size in bytes. Carried through the polling loop
    /// so it can be reported back once a terminal status is reached. Null for standard emails or when unknown.
    /// </summary>
    public long? TotalAttachmentSizeBytes { get; init; }
}
