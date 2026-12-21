using Altinn.Authorization.ProblemDetails;
using Altinn.Notifications.Configuration;
using Altinn.Notifications.Core.Errors;
using Altinn.Notifications.Core.Models.Delivery;
using Altinn.Notifications.Core.Services.Interfaces;
using Altinn.Notifications.Extensions;
using Altinn.Notifications.Mappers;
using Altinn.Notifications.Models.Delivery;
using Altinn.Notifications.Swagger.Examples;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Swashbuckle.AspNetCore.Annotations;
using Swashbuckle.AspNetCore.Filters;

namespace Altinn.Notifications.Controllers;

/// <summary>
/// Controller for managing notification shipments and their delivery status.
/// </summary>
[ApiController]
[Route("notifications/api/v1/future/shipment")]
[SwaggerResponse(401, "Caller is unauthorized")]
[SwaggerResponse(403, "Caller is not authorized to access the requested resource")]
[Authorize(Policy = AuthorizationConstants.POLICY_CREATE_SCOPE_OR_PLATFORM_ACCESS)]
public class ShipmentController : ControllerBase
{
    private readonly INotificationDeliveryManifestService _notificationDeliveryManifestService;

    /// <summary>
    /// Initializes a new instance of the <see cref="ShipmentController"/> class.
    /// </summary>
    public ShipmentController(INotificationDeliveryManifestService notificationDeliveryManifestService)
    {
        _notificationDeliveryManifestService = notificationDeliveryManifestService;
    }

    /// <summary>
    /// Retrieve the delivery manifest for a specific notification order.
    /// </summary>
    /// <param name="id">The unique identifier (GUID) of the notification order.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests</param>
    /// <returns>
    /// Returns an <see cref="ActionResult{T}"/> containing the <see cref="NotificationDeliveryManifestExt"/> if found,
    /// or a 404 Not Found response if no notification order with the specified identifier exists.
    /// </returns>
    [HttpGet]
    [Route("{id:guid}")]
    [Produces("application/json")]
    [SwaggerResponseExample(200, typeof(NotificationDeliveryManifestExtExample))]
    [SwaggerResponse(404, "No shipment with the provided identifier was found", typeof(AltinnProblemDetails))]
    [SwaggerResponse(200, "The shipment matching the provided identifier was retrieved successfully", typeof(NotificationDeliveryManifestExt))]
    [SwaggerResponse(499, "Request terminated - The client disconnected or cancelled the request", typeof(AltinnProblemDetails))]
    public async Task<ActionResult<NotificationDeliveryManifestExt>> GetById([FromRoute] Guid id, CancellationToken cancellationToken = default)
    {
        try
        {
            string? creatorName = HttpContext.GetOrg();
            if (creatorName == null)
            {
                return Forbid();
            }

            Result<INotificationDeliveryManifest> result = await _notificationDeliveryManifestService.GetDeliveryManifestAsync(id, creatorName, cancellationToken);

            if (result.IsProblem)
            {
                var problemDetails = result.Problem!.ToProblemDetails();
                return StatusCode(problemDetails.Status!.Value, problemDetails);
            }

            return Ok(result.Value!.MapToNotificationDeliveryManifestExt());
        }
        catch (OperationCanceledException)
        {
            var problemDetails = Problems.RequestTerminated.ToProblemDetails();
            return StatusCode(problemDetails.Status!.Value, problemDetails);
        }
    }
}
