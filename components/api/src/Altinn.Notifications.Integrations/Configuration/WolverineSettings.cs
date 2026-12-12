using Altinn.Notifications.Shared.Configuration;

namespace Altinn.Notifications.Integrations.Configuration;

/// <summary>
/// Wolverine/Azure Service Bus settings scoped to the Notifications API.
/// Extends the shared base with queue names produced and consumed by the API.
/// </summary>
public class WolverineSettings : WolverineSettingsBase
{
    /// <summary>
    /// Enables dynamic distribution of API listener counts across active pods.
    /// </summary>
    public bool EnableDynamicListenerCount { get; set; } = true;

    /// <summary>
    /// ASB queue name for publishing email send commands.
    /// Produced by this API and consumed by the email service.
    /// </summary>
    public string EmailSendQueueName { get; set; } = string.Empty;

    /// <summary>
    /// ASB queue name for publishing composed email send commands.
    /// Produced by this API and consumed by the email service on a dedicated listener.
    /// </summary>
    public string ComposedEmailSendQueueName { get; set; } = string.Empty;

    /// <summary>
    /// ASB queue name used for publishing SMS messages.
    /// Produced by the API and consumed by the SMS Service and service provider.
    /// </summary>
    public string SendSmsQueueName { get; set; } = string.Empty;

    /// <summary>
    /// ASB queue name for receiving email delivery reports.
    /// Produced by the email service and Event Grid and consumed by this API.
    /// </summary>
    public string EmailDeliveryReportQueueName { get; set; } = string.Empty;

    /// <summary>
    /// Retry policy for the email delivery report queue.
    /// </summary>
    public QueueRetryPolicy EmailDeliveryReportQueuePolicy { get; set; } = new();

    /// <summary>
    /// Target listener count for the email delivery report queue across API pods when dynamic configuration is enabled; otherwise per pod.
    /// </summary>
    public int EmailDeliveryReportListenerCount { get; set; } = 30;

    /// <summary>
    /// ASB queue name for receiving SMS delivery reports.
    /// Produced by the SMS service and consumed by this API.
    /// </summary>
    public string SmsDeliveryReportQueueName { get; set; } = string.Empty;

    /// <summary>
    /// Retry policy for the SMS delivery report queue.
    /// </summary>
    public QueueRetryPolicy SmsDeliveryReportQueuePolicy { get; set; } = new();

    /// <summary>
    /// Target listener count for the SMS delivery report queue across API pods when dynamic configuration is enabled; otherwise per pod.
    /// </summary>
    public int SmsDeliveryReportListenerCount { get; set; } = 30;

    /// <summary>
    /// ASB queue name for receiving email send results.
    /// Produced by the email service and consumed by this API.
    /// </summary>
    public string EmailSendResultQueueName { get; set; } = string.Empty;

    /// <summary>
    /// Retry policy for the email send result queue.
    /// </summary>
    public QueueRetryPolicy EmailSendResultQueuePolicy { get; set; } = new();

    /// <summary>
    /// Target listener count for the email send result queue across API pods when dynamic configuration is enabled; otherwise per pod.
    /// </summary>
    public int EmailSendResultListenerCount { get; set; } = 30;

    /// <summary>
    /// ASB queue name for receiving SMS send results.
    /// Produced by the SMS service and consumed by this API.
    /// </summary>
    public string SmsSendResultQueueName { get; set; } = string.Empty;

    /// <summary>
    /// Retry policy for the SMS send result queue.
    /// </summary>
    public QueueRetryPolicy SmsSendResultQueuePolicy { get; set; } = new();

    /// <summary>
    /// Target listener count for the SMS send result queue across API pods when dynamic configuration is enabled; otherwise per pod.
    /// </summary>
    public int SmsSendResultListenerCount { get; set; } = 30;

    /// <summary>
    /// ASB queue name for receiving email service rate limit notifications.
    /// Published by the email service and consumed by the API to update service availability.
    /// </summary>
    public string EmailServiceRateLimitQueueName { get; set; } = string.Empty;

    /// <summary>
    /// Retry policy for the email service rate limit queue.
    /// </summary>
    public QueueRetryPolicy EmailServiceRateLimitQueuePolicy { get; set; } = new();

    /// <summary>
    /// Target listener count for the email service rate limit queue across API pods when dynamic configuration is enabled; otherwise per pod.
    /// </summary>
    public int EmailServiceRateLimitListenerCount { get; set; } = 1;

    /// <summary>
    /// Gets or sets the maximum number of calls that can run concurrently.
    /// </summary>
    public int MaximumConcurrentCalls { get; set; } = 20;
}
