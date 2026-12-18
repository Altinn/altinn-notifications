namespace Altinn.Notifications.Email.Core.Models;

/// <summary>
/// Represents the successful outcome of submitting a composed email to Azure Communication Services.
/// Carries the email notification alternate ID used to track the send operation and the total raw attachment size in bytes.
/// </summary>
public class ComposedEmailSendResult
{
    /// <summary>
    /// The email notification alternate ID used as the ACS operation identifier.
    /// </summary>
    public required Guid AlternateId { get; init; }

    /// <summary>
    /// Total raw attachment size in bytes, or null when resuming an existing operation whose size is unknown.
    /// </summary>
    public long? TotalAttachmentSizeBytes { get; init; }
}
