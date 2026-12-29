namespace Altinn.Notifications.Email.Core.Exceptions;

/// <summary>
/// Represents a transient HTTP failure while submitting an email to ACS.
/// The submission may have succeeded even though no response was received.
/// </summary>
public class EmailSendNetworkException : Exception
{
    /// <summary>
    /// Initializes a new instance of <see cref="EmailSendNetworkException"/>.
    /// </summary>
    /// <param name="notificationId">The notification identifier used as the ACS operation ID.</param>
    /// <param name="innerException">The underlying HTTP failure.</param>
    public EmailSendNetworkException(Guid notificationId, HttpRequestException innerException)
        : base($"HTTP error submitting email for notification {notificationId}.", innerException)
    {
    }
}
