namespace Altinn.Notifications.Email.Core.Dependencies;

/// <summary>
/// Provides functionality for initiating a status check after an email send request has been successfully accepted by Azure Communication Services (ACS).
/// </summary>
public interface IEmailStatusCheckDispatcher
{
    /// <summary>
    /// Triggers a status-check operation for a specific ACS email send request.
    /// </summary>
    /// <param name="alternateId">The notification alternate ID used as the ACS operation ID.</param>
    /// <param name="totalAttachmentSizeBytes">Total raw attachment size in bytes, or null for standard emails or when unknown.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous dispatch process.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="alternateId"/> is <see cref="Guid.Empty"/>.</exception>
    Task DispatchAsync(Guid alternateId, long? totalAttachmentSizeBytes = null);
}
