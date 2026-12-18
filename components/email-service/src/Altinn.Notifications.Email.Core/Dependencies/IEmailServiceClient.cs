using Altinn.Notifications.Email.Core.Models;
using Altinn.Notifications.Email.Core.Status;

namespace Altinn.Notifications.Email.Core.Dependencies;

/// <summary>
/// Describes the public interface of a client able to send email requests to some mailing service.
/// </summary>
public interface IEmailServiceClient
{
    /// <summary>
    /// Sends a standard email to Azure Communication Services.
    /// </summary>
    /// <param name="email">The email to send.</param>
    /// <param name="cancellationToken">A token to observe for cancellation requests.</param>
    /// <returns>The email notification alternate ID on success, or an <see cref="EmailClientErrorResponse"/> on failure.</returns>
    Task<Result<Guid, EmailClientErrorResponse>> SendEmail(Sending.Email email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resumes an existing ACS operation if found; otherwise downloads the attachments in <paramref name="email"/>
    /// via SAS URL and submits the composed email to Azure Communication Services.
    /// </summary>
    /// <param name="email">The composed email with SAS-referenced attachments.</param>
    /// <param name="cancellationToken">A token to observe for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ComposedEmailSendResult"/> with the email notification alternate ID and, when available, total raw attachment size in bytes on success,
    /// or an <see cref="EmailClientErrorResponse"/> on failure.
    /// </returns>
    /// <exception cref="Exceptions.InvalidSasUrlException">Thrown when a SAS URL returns a permanent 4xx error. The caller should not retry.</exception>
    /// <exception cref="Exceptions.AttachmentDownloadException">Thrown when a transient network or HTTP error occurs while downloading an attachment. The caller should retry.</exception>
    Task<Result<ComposedEmailSendResult, EmailClientErrorResponse>> SendComposedEmail(Sending.ComposedEmail email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves the current delivery status of a previously submitted email send operation.
    /// </summary>
    /// <param name="operationId">The ACS operation ID, either the notification alternate ID or a legacy ACS-assigned ID.</param>
    /// <returns>The current send result for the operation.</returns>
    Task<EmailSendResult> GetOperationUpdate(string operationId);
}
