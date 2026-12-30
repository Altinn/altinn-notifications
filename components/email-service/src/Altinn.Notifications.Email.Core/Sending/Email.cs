namespace Altinn.Notifications.Email.Core.Sending;

/// <summary>
/// Class representing an email
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="Email"/> class.
/// </remarks>
public class Email(Guid notificationId, string subject, string body, string fromAddress, string toAddress, EmailContentType contentType)
{
    /// <summary>
    /// Gets or sets the id of the email.
    /// </summary>
    public Guid NotificationId { get; set; } = notificationId;

    /// <summary>
    /// Gets or sets the subject of the email.
    /// </summary>
    public string Subject { get; set; } = subject;

    /// <summary>
    /// Gets or sets the body of the email.
    /// </summary>
    public string Body { get; set; } = body;

    /// <summary>
    /// Gets or sets the to fromAdress of the email.
    /// </summary>
    public string FromAddress { get; set; } = fromAddress;

    /// <summary>
    /// Gets or sets the to adress of the email.
    /// </summary>
    public string ToAddress { get; set; } = toAddress;

    /// <summary>
    /// Gets or sets the content type of the email.
    /// </summary>
    public EmailContentType ContentType { get; set; } = contentType;
}
