using System.Text.Json.Serialization;

using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Models.Files;
using Altinn.Notifications.Core.Models.NotificationTemplate;

namespace Altinn.Notifications.Core.Models.Orders;

/// <summary>
/// Class representing a notification order
/// </summary>
public class NotificationOrder : IBaseNotificationOrder
{
    /// <inheritdoc/>
    public Guid Id { get; internal set; }

    /// <inheritdoc/>
    [JsonIgnore]
    public long? InternalId { get; internal set; }

    /// <inheritdoc/>>
    public string? SendersReference { get; internal set; }

    /// <inheritdoc/>>
    public DateTime RequestedSendTime { get; internal set; }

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

    /// <inheritdoc/>>
    public Uri? ConditionEndpoint { get; set; }

    /// <inheritdoc/>>
    public Creator Creator { get; internal set; }

    /// <inheritdoc/>>
    public DateTime Created { get; internal set; }

    /// <inheritdoc/>
    /// <remarks>
    /// Legacy JSON name: this property was originally called <c>SendingTimePolicy</c> (SMS was the only channel with a policy),
    /// and was renamed to <c>SmsSendingTimePolicy</c> when email got its own policy. Orders are persisted as JSON, so the
    /// original <c>sendingTimePolicy</c> name is kept to keep reading orders stored under it. It can only be changed together
    /// with a migration of the stored orders.
    /// </remarks>
    [JsonPropertyName("sendingTimePolicy")]
    public SendingTimePolicy? SmsSendingTimePolicy { get; internal set; }

    /// <inheritdoc/>
    public SendingTimePolicy? EmailSendingTimePolicy { get; internal set; }

    /// <inheritdoc/>
    public OrderType Type { get; internal set; }

    /// <summary>
    /// Gets or sets the status of the notification order
    /// </summary>
    public OrderProcessingStatus? OrderProcessingStatus { get; set; } = null;

    /// <summary>
    /// Gets the templates to create notifications based of
    /// </summary>
    public List<INotificationTemplate> Templates { get; internal set; } = [];

    /// <summary>
    /// Gets a list of recipients
    /// </summary>
    public List<Recipient> Recipients { get; internal set; } = [];

    /// <summary>
    /// The file attachments to include in the email, populated for orders of type <see cref="OrderType.Composed"/>.
    /// </summary>
    public List<SasFileReference>? EmailAttachments { get; internal set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationOrder"/> class.
    /// </summary>
    internal NotificationOrder()
    {
        Creator = new Creator(string.Empty);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationOrder"/> class.
    /// </summary>
    public NotificationOrder(
        Guid id,
        OrderType type,
        Creator creator,
        DateTime created,
        string? resourceId,
        Uri? conditionEndpoint,
        bool? ignoreReservation,
        bool useStaleContactInformation,
        string? sendersReference,
        DateTime requestedSendTime,
        List<Recipient> recipients,
        SendingTimePolicy? smsSendingTimePolicy,
        List<INotificationTemplate> templates,
        NotificationChannel notificationChannel,
        string? resourceAction,
        List<SasFileReference>? emailAttachments,
        SendingTimePolicy? emailSendingTimePolicy = null)
    {
        Id = id;
        Type = type;
        Creator = creator;
        Created = created;
        Templates = templates;
        Recipients = recipients;
        ResourceId = resourceId;
        ResourceAction = resourceAction;
        EmailAttachments = emailAttachments;
        SendersReference = sendersReference;
        RequestedSendTime = requestedSendTime;
        IgnoreReservation = ignoreReservation;
        ConditionEndpoint = conditionEndpoint;
        SmsSendingTimePolicy = smsSendingTimePolicy;
        EmailSendingTimePolicy = emailSendingTimePolicy;
        NotificationChannel = notificationChannel;
        UseStaleContactInformation = useStaleContactInformation;
    }
}
