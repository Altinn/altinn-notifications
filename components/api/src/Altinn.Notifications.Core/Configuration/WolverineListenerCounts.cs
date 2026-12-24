namespace Altinn.Notifications.Core.Configuration;

/// <summary>
/// Listener counts for the queues consumed by the Notifications API.
/// </summary>
/// <param name="EmailSendResultListenerCount">Email send result listeners.</param>
/// <param name="SmsSendResultListenerCount">SMS send result listeners.</param>
/// <param name="EmailDeliveryReportListenerCount">Email delivery report listeners.</param>
/// <param name="SmsDeliveryReportListenerCount">SMS delivery report listeners.</param>
/// <param name="EmailServiceRateLimitListenerCount">Email service rate limit listeners.</param>
public sealed record WolverineListenerCounts(
    int EmailSendResultListenerCount,
    int SmsSendResultListenerCount,
    int EmailDeliveryReportListenerCount,
    int SmsDeliveryReportListenerCount,
    int EmailServiceRateLimitListenerCount);
