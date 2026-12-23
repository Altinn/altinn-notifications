using System.Diagnostics.CodeAnalysis;
using Altinn.Notifications.Models.Delivery;
using Altinn.Notifications.Models.Status;
using Swashbuckle.AspNetCore.Filters;

namespace Altinn.Notifications.Swagger.Examples;

/// <summary>
/// Provides the Swagger example for the shipment delivery manifest response, with one SMS and one email recipient.
/// </summary>
/// <remarks>
/// An explicit example is needed because the generated one cannot tie the recipient status to the delivery channel.
/// </remarks>
[ExcludeFromCodeCoverage]
public class NotificationDeliveryManifestExtExample : IExamplesProvider<NotificationDeliveryManifestExt>
{
    /// <inheritdoc/>
    public NotificationDeliveryManifestExt GetExamples()
    {
        return new NotificationDeliveryManifestExt
        {
            Type = "Notification",
            SendersReference = "ref-2025-0001",
            Status = ProcessingLifecycleExt.Order_Completed,
            LastUpdate = new DateTime(2025, 6, 12, 10, 30, 0, DateTimeKind.Utc),
            ShipmentId = Guid.Parse("b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e"),
            Recipients =
            [
                new SmsDeliveryManifestExt
                {
                    Destination = "+4799999999",
                    Status = ProcessingLifecycleExt.SMS_Delivered,
                    LastUpdate = new DateTime(2025, 6, 12, 10, 29, 0, DateTimeKind.Utc)
                },
                new EmailDeliveryManifestExt
                {
                    Destination = "recipient@example.com",
                    Status = ProcessingLifecycleExt.Email_Delivered,
                    LastUpdate = new DateTime(2025, 6, 12, 10, 30, 0, DateTimeKind.Utc)
                }
            ]
        };
    }
}
