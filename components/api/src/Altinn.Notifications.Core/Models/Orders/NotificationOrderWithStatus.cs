using System.Text.Json.Serialization;

using Altinn.Notifications.Core.Enums;

namespace Altinn.Notifications.Core.Models.Orders;

/// <summary>
/// A class representing a registered notification order with status information. 
/// </summary>
public class NotificationOrderWithStatus : IBaseNotificationOrder
{
    /// <inheritdoc/>
    public Guid Id { get; internal set; }

    /// <summary>
    /// Gets or sets the generated database identifier (<c>_id</c>) of this order.
    /// This value is persistence-only and differs from the public alternate <see cref="Id"/>.
    /// It is not part of the notification order JSON.
    /// </summary>
    [JsonIgnore]
    public long? InternalId { get; set; }

    /// <inheritdoc/>>
    public string? SendersReference { get; internal set; }

    /// <inheritdoc/>>
    public DateTime RequestedSendTime { get; internal set; }

    /// <inheritdoc/>>
    public Creator Creator { get; internal set; } = new(string.Empty);

    /// <inheritdoc/>>
    public DateTime Created { get; internal set; }

    /// <inheritdoc/>>
    public NotificationChannel NotificationChannel { get; internal set; }

    /// <inheritdoc/>>
    public bool? IgnoreReservation { get; internal set; }

    /// <inheritdoc/>>
    public bool UseStaleContactInformation { get; internal set; }
    
    /// <inheritdoc/>>
    public string? ResourceId { get; internal set; }

    /// <inheritdoc/>
    public string? ResourceAction { get; internal set; }

    /// <inheritdoc/>
    public OrderType Type { get; internal set; }

    /// <inheritdoc/>>
    public Uri? ConditionEndpoint { get; set; }

    /// <summary>
    /// Gets the processing status of the notification order
    /// </summary>
    public ProcessingStatus ProcessingStatus { get; internal set; } = new();

    /// <summary>
    /// Gets the summary of the notification statuses
    /// </summary>
    public Dictionary<NotificationTemplateType, NotificationStatus> NotificationStatuses { get; set; } = new();

    /// <summary>
    /// Gets the SMS sending time policy for the notification order. Can be null
    /// </summary>
    public SendingTimePolicy? SmsSendingTimePolicy { get; internal set; }

    /// <summary>
    /// Gets the email sending time policy for the notification order. Can be null
    /// </summary>
    public SendingTimePolicy? EmailSendingTimePolicy { get; internal set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationOrderWithStatus"/> class.
    /// </summary>
    public NotificationOrderWithStatus(
        Guid id,
        string? sendersReference,
        DateTime requestedSendTime,
        Creator creator,
        DateTime created,
        NotificationChannel notificationChannel,
        bool? ignoreReservation,
        bool useStaleContactInformation,
        string? resourceId,
        Uri? conditionEndpoint,
        ProcessingStatus processingStatus, 
        OrderType type,
        string? resourceAction)
    {
        Id = id;
        SendersReference = sendersReference;
        RequestedSendTime = requestedSendTime;
        Creator = creator;
        Created = created;
        NotificationChannel = notificationChannel;
        IgnoreReservation = ignoreReservation;
        UseStaleContactInformation = useStaleContactInformation;
        ResourceId = resourceId;
        ResourceAction = resourceAction;
        ConditionEndpoint = conditionEndpoint;
        ProcessingStatus = processingStatus;
        Type = type;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationOrderWithStatus"/> class.
    /// </summary>
    internal NotificationOrderWithStatus()
    {
    }

    /// <summary>
    /// Adds an entry to the notification statuses for the provided type
    /// </summary>
    public void SetNotificationStatuses(NotificationTemplateType type, int generated, int succeeded)
    {
        NotificationStatuses.Add(type, new NotificationStatus() { Generated = generated, Succeeded = succeeded });
    }
}

/// <summary>
/// A class representing a summary of status overviews of all notification channels
/// </summary>
/// <remarks>
/// External representaion to be used in the API.
/// </remarks>
public class ProcessingStatus
{
    /// <summary>
    /// Gets the status
    /// </summary>
    [JsonPropertyName("status")]
    public OrderProcessingStatus Status { get; internal set; }

    /// <summary>
    /// Gets the description
    /// </summary>
    [JsonPropertyName("description")]
    public string? StatusDescription { get; internal set; }

    /// <summary>
    /// Gets the date time of when the status was last updated
    /// </summary>
    [JsonPropertyName("lastUpdate")]
    public DateTime LastUpdate { get; internal set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ProcessingStatus"/> class.
    /// </summary>
    public ProcessingStatus(OrderProcessingStatus status, DateTime lastUpdate, string? statusDescription = null)
    {
        Status = status;
        StatusDescription = statusDescription;
        LastUpdate = lastUpdate;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ProcessingStatus"/> class.
    /// </summary>
    internal ProcessingStatus()
    {
    }
}

/// <summary>
/// A class representing a summary of status overviews of all notification channels
/// </summary>
/// <remarks>
/// External representaion to be used in the API.
/// </remarks>
public class NotificationStatus
{
    /// <summary>
    /// Gets the number of generated notifications
    /// </summary>    
    [JsonPropertyName("generated")]
    public int Generated { get; internal set; }

    /// <summary>
    /// Gets the number of succeeeded notifications
    /// </summary>
    [JsonPropertyName("succeeded")]
    public int Succeeded { get; internal set; }
}
