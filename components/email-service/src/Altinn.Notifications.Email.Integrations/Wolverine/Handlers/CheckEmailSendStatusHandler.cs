using Altinn.Notifications.Email.Core;
using Altinn.Notifications.Email.Core.Dependencies;
using Altinn.Notifications.Email.Core.Models;
using Altinn.Notifications.Email.Core.Status;

using Wolverine;
using Wolverine.Attributes;

namespace Altinn.Notifications.Email.Integrations.Wolverine.Handlers;

/// <summary>
/// Handles <see cref="CheckEmailSendStatusCommand"/> by polling ACS for email delivery status.
/// </summary>
[WolverineHandler]
public static class CheckEmailSendStatusHandler
{
    private const int _statusPollDelayMs = 8000;

    /// <summary>
    /// Polls ACS for delivery status. If the result is terminal, dispatches the result
    /// via <see cref="IEmailSendResultDispatcher"/> 
    /// so the API can update the notification status. If still sending, re-schedules the command
    /// on ASB with an 8-second delay so the polling loop continues.
    /// </summary>
    public static async Task Handle(
        CheckEmailSendStatusCommand checkEmailSendStatusCommand,
        IDateTimeService dateTime,
        IMessageContext messageContext,
        IEmailServiceClient emailService,
        IEmailSendResultDispatcher sendResultDispatcher)
    {
        if (checkEmailSendStatusCommand.AlternateId == Guid.Empty)
        {
            throw new ArgumentException("AlternateId cannot be empty.", nameof(checkEmailSendStatusCommand));
        }

        EmailSendResult sendResult = await emailService.GetOperationUpdate(checkEmailSendStatusCommand.AlternateId);

        if (sendResult != EmailSendResult.Sending)
        {
            var operationResult = new SendOperationResult
            {
                SendResult = sendResult,
                OperationId = checkEmailSendStatusCommand.AlternateId.ToString(),
                NotificationId = checkEmailSendStatusCommand.AlternateId,
                TotalAttachmentSizeBytes = checkEmailSendStatusCommand.TotalAttachmentSizeBytes
            };

            await sendResultDispatcher.DispatchAsync(operationResult);
        }
        else
        {
            var recheckEmailSendStatusCommand = new CheckEmailSendStatusCommand
            {
                LastCheckedAtUtc = dateTime.UtcNow(),
                AlternateId = checkEmailSendStatusCommand.AlternateId,
                TotalAttachmentSizeBytes = checkEmailSendStatusCommand.TotalAttachmentSizeBytes
            };

            await messageContext.ScheduleAsync(recheckEmailSendStatusCommand, TimeSpan.FromMilliseconds(_statusPollDelayMs));
        }
    }
}
