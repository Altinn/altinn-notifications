using System.Diagnostics.Metrics;

using Altinn.Common.AccessToken.Configuration;
using Altinn.Notifications.Extensions;

using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace Altinn.Notifications.Telemetry;

/// <summary>
/// Action filter that records calls to endpoints marked with <see cref="DeprecatedEndpointAttribute"/>.
/// </summary>
/// <remarks>
/// Besides the calling organization (<c>creator</c>), each call records how the caller authenticated (<c>auth</c>)
/// and, for a platform access token, which app sent it (<c>app</c>). Altinn apps using the notification clients in
/// app-lib send only a platform access token, while direct API integrations send a Maskinporten bearer token, so
/// <c>auth</c> tells the two apart.
/// </remarks>
/// <param name="logger">The logger used to emit the deprecation warning.</param>
/// <param name="accessTokenSettings">Settings holding the key under which a validated platform access token is stored in the HTTP context.</param>
public sealed class DeprecatedEndpointFilter(ILogger<DeprecatedEndpointFilter> logger, IOptions<AccessTokenSettings> accessTokenSettings) : IActionFilter
{
    /// <summary>
    /// The <c>auth</c> value for a request authorized by a validated platform access token, i.e. sent by an Altinn app or platform component.
    /// </summary>
    public const string AuthAccessToken = "accesstoken";

    /// <summary>
    /// The <c>auth</c> value for a request authorized by a bearer token only, i.e. a direct API integration.
    /// </summary>
    public const string AuthBearer = "bearer";

    /// <summary>
    /// The value used when a dimension has no value.
    /// </summary>
    public const string Unknown = "unknown";

    private readonly string _accessTokenHttpContextId = accessTokenSettings.Value.AccessTokenHttpContextId;

    /// <summary>
    /// The name of the meter.
    /// </summary>
    public static string MeterName { get; } = "Altinn.Notifications.DeprecatedEndpoints";

    /// <summary>
    /// The name of the counter metric.
    /// </summary>
    public static string CounterName { get; } = "altinn.notifications.deprecated.endpoint.calls";

    private static readonly Meter _meter = new(MeterName);

    private static readonly Counter<long> _counter = _meter.CreateCounter<long>(CounterName, description: "Number of calls to deprecated endpoints.");

    /// <inheritdoc/>
    public void OnActionExecuting(ActionExecutingContext context)
    {
        HttpContext httpContext = context.HttpContext;

        string creator = SanitizeForLog(httpContext.GetOrg());
        string method = SanitizeForLog(httpContext.Request.Method);
        string endpoint = SanitizeForLog(context.ActionDescriptor.DisplayName ?? httpContext.Request.Path.Value);
        string route = SanitizeForLog(context.ActionDescriptor.AttributeRouteInfo?.Template ?? httpContext.Request.Path.Value);

        // The AccessTokenHandler stores "{issuer}/{app}" here only after it has validated the platform access token.
        string? accessTokenCredential = httpContext.Items[_accessTokenHttpContextId] as string;
        string app = SanitizeForLog(accessTokenCredential);
        string auth = accessTokenCredential != null
            ? AuthAccessToken
            : httpContext.User.Identity?.IsAuthenticated == true ? AuthBearer : Unknown;

        logger.LogWarning(
            "DeprecatedEndpointCalled: {Endpoint} {Method} {Route} by {Creator} using {Auth} from {App}",
            endpoint,
            method,
            route,
            creator,
            auth,
            app);

        _counter.Add(
            1,
            new KeyValuePair<string, object?>("endpoint", endpoint),
            new KeyValuePair<string, object?>("route", route),
            new KeyValuePair<string, object?>("method", method),
            new KeyValuePair<string, object?>("creator", creator),
            new KeyValuePair<string, object?>("auth", auth),
            new KeyValuePair<string, object?>("app", app));
    }

    /// <inheritdoc/>
    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    /// <summary>
    /// Removes control characters to prevent log-forging via line breaks or terminal control sequences.
    /// </summary>
    private static string SanitizeForLog(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return Unknown;
        }

        return string.Concat(value.Where(c => !char.IsControl(c)));
    }
}
