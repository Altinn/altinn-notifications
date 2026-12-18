using System.Diagnostics.Metrics;
using System.Reflection;
using System.Security.Claims;

using Altinn.Common.AccessToken.Configuration;
using Altinn.Notifications.Telemetry;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Moq;

using Xunit;

namespace Altinn.Notifications.Tests.Notifications.TestingTelemetry;

public class DeprecatedEndpointAttributeTests
{
    private static readonly AccessTokenSettings _accessTokenSettings = new();

    private static DeprecatedEndpointFilter CreateFilter(ILogger<DeprecatedEndpointFilter> logger) =>
        new(logger, Options.Create(_accessTokenSettings));

    [Fact]
    public void ObsoleteControllerActions_AreAllMarkedWithDeprecatedEndpoint()
    {
        // Arrange
        var actions = typeof(Program).Assembly
            .GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any())
            .ToList();

        // Act
        var obsoleteActions = actions.Where(m => m.GetCustomAttribute<ObsoleteAttribute>() != null).ToList();
        var missingAttribute = obsoleteActions
            .Where(m => m.GetCustomAttribute<DeprecatedEndpointAttribute>() == null)
            .Select(m => $"{m.DeclaringType?.Name}.{m.Name}")
            .ToList();

        var markedButNotObsolete = actions
            .Where(m => m.GetCustomAttribute<DeprecatedEndpointAttribute>() != null && m.GetCustomAttribute<ObsoleteAttribute>() == null)
            .Select(m => $"{m.DeclaringType?.Name}.{m.Name}")
            .ToList();

        // Assert
        Assert.Empty(missingAttribute);
        Assert.NotEmpty(obsoleteActions);
        Assert.Empty(markedButNotObsolete);
    }

    [Theory]
    [InlineData("POST", "notifications/api/v1/orders", "OrdersController.Post")]
    [InlineData("GET", "notifications/api/v1/orders/{id}", "OrdersController.GetById")]
    [InlineData("GET", "notifications/api/v1/orders", "OrdersController.GetBySendersRef")]
    [InlineData("GET", "notifications/api/v1/future/log", "NotificationLogController.Get")]
    [InlineData("PUT", "notifications/api/v1/orders/{id}/cancel", "OrdersController.CancelOrder")]
    [InlineData("POST", "notifications/api/v1/orders/sms", "SmsNotificationOrdersController.Post")]
    [InlineData("GET", "notifications/api/v1/orders/{id}/status", "OrdersController.GetStatusById")]
    [InlineData("POST", "notifications/api/v1/future/orders/instant", "InstantOrdersController.Post")]
    [InlineData("POST", "notifications/api/v1/orders/email", "EmailNotificationOrdersController.Post")]
    [InlineData("GET", "notifications/api/v1/orders/{id}/notifications/sms", "SmsNotificationsController.GetByOrderId")]
    [InlineData("GET", "notifications/api/v1/orders/{id}/notifications/email", "EmailNotificationsController.GetByOrderId")]
    public void OnActionExecuting_LogsWarningAndIncrementsCounterWithCreator(string httpMethod, string route, string endpoint)
    {
        // Arrange
        var loggerMock = new Mock<ILogger<DeprecatedEndpointFilter>>();
        loggerMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["Org"] = "ttd";
        httpContext.Request.Method = httpMethod;

        var actionContext = new ActionContext(
            httpContext,
            new RouteData(),
            new ActionDescriptor
            {
                DisplayName = endpoint,
                AttributeRouteInfo = new Microsoft.AspNetCore.Mvc.Routing.AttributeRouteInfo { Template = route }
            });
        var context = new ActionExecutingContext(actionContext, [], new Dictionary<string, object?>(), new object());

        var measurements = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == DeprecatedEndpointAttribute.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            measurements.Add((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
        });
        listener.Start();

        // Act
        CreateFilter(loggerMock.Object).OnActionExecuting(context);

        // Assert
        var (value, tags) = Assert.Single(measurements);
        Assert.Equal(1, value);
        Assert.Equal("ttd", tags["creator"]);
        Assert.Equal(httpMethod, tags["method"]);
        Assert.Equal(route, tags["route"]);
        Assert.Equal(endpoint, tags["endpoint"]);

        loggerMock.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("DeprecatedEndpointCalled") && $"{state}".Contains("ttd")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void OnActionExecuting_UsesRequestPathAndUnknownForMissingValues()
    {
        // Arrange
        var loggerMock = new Mock<ILogger<DeprecatedEndpointFilter>>();
        loggerMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = "/notifications/api/v1/legacy";

        var actionContext = new ActionContext(
            httpContext,
            new RouteData(),
            new ActionDescriptor());
        var context = new ActionExecutingContext(actionContext, [], new Dictionary<string, object?>(), new object());

        var measurements = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == DeprecatedEndpointAttribute.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            measurements.Add((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
        });
        listener.Start();

        // Act
        CreateFilter(loggerMock.Object).OnActionExecuting(context);

        // Assert
        var (value, tags) = Assert.Single(measurements);
        Assert.Equal(1, value);
        Assert.Equal("unknown", tags["creator"]);
        Assert.Equal("unknown", tags["auth"]);
        Assert.Equal("unknown", tags["app"]);
        Assert.Equal("GET", tags["method"]);
        Assert.Equal("/notifications/api/v1/legacy", tags["route"]);
        Assert.Equal("/notifications/api/v1/legacy", tags["endpoint"]);
    }

    [Fact]
    public void OnActionExecuting_RemovesControlCharactersFromTags()
    {
        // Arrange
        var loggerMock = new Mock<ILogger<DeprecatedEndpointFilter>>();
        loggerMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["Org"] = "ttd\r\n";
        httpContext.Request.Method = "GE\tT";

        var actionContext = new ActionContext(
            httpContext,
            new RouteData(),
            new ActionDescriptor
            {
                DisplayName = "Orders\nController.GetById",
                AttributeRouteInfo = new AttributeRouteInfo { Template = "notifications/api/v1/orders/\rid" }
            });
        var context = new ActionExecutingContext(actionContext, [], new Dictionary<string, object?>(), new object());

        var measurements = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == DeprecatedEndpointAttribute.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            measurements.Add((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
        });
        listener.Start();

        // Act
        CreateFilter(loggerMock.Object).OnActionExecuting(context);

        // Assert
        var (_, tags) = Assert.Single(measurements);

        Assert.Equal("ttd", tags["creator"]);
        Assert.Equal("GET", tags["method"]);
        Assert.Equal("OrdersController.GetById", tags["endpoint"]);
        Assert.Equal("notifications/api/v1/orders/id", tags["route"]);
    }

    [Fact]
    public void OnActionExecuting_WithValidatedAccessToken_RecordsAccessTokenAndApp()
    {
        // Arrange
        var loggerMock = new Mock<ILogger<DeprecatedEndpointFilter>>();
        loggerMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["Org"] = "ttd";
        httpContext.Items[_accessTokenSettings.AccessTokenHttpContextId] = "ttd/notification-app";
        httpContext.Request.Method = "POST";

        var context = CreateContext(httpContext, "EmailNotificationOrdersController.Post", "notifications/api/v1/orders/email");
        var measurements = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = StartListener(measurements);

        // Act
        CreateFilter(loggerMock.Object).OnActionExecuting(context);

        // Assert
        var (_, tags) = Assert.Single(measurements);
        Assert.Equal("ttd", tags["creator"]);
        Assert.Equal(DeprecatedEndpointFilter.AuthAccessToken, tags["auth"]);
        Assert.Equal("ttd/notification-app", tags["app"]);

        loggerMock.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("accesstoken") && $"{state}".Contains("ttd/notification-app")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void OnActionExecuting_WithBearerTokenOnly_RecordsBearerAndUnknownApp()
    {
        // Arrange
        var loggerMock = new Mock<ILogger<DeprecatedEndpointFilter>>();

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("urn:altinn:org", "ttd")], "Bearer"))
        };
        httpContext.Items["Org"] = "ttd";
        httpContext.Request.Method = "POST";

        var context = CreateContext(httpContext, "OrdersController.Post", "notifications/api/v1/orders");
        var measurements = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = StartListener(measurements);

        // Act
        CreateFilter(loggerMock.Object).OnActionExecuting(context);

        // Assert
        var (_, tags) = Assert.Single(measurements);
        Assert.Equal("ttd", tags["creator"]);
        Assert.Equal(DeprecatedEndpointFilter.AuthBearer, tags["auth"]);
        Assert.Equal("unknown", tags["app"]);
    }

    private static ActionExecutingContext CreateContext(HttpContext httpContext, string endpoint, string route)
    {
        var actionContext = new ActionContext(
            httpContext,
            new RouteData(),
            new ActionDescriptor
            {
                DisplayName = endpoint,
                AttributeRouteInfo = new AttributeRouteInfo { Template = route }
            });

        return new ActionExecutingContext(actionContext, [], new Dictionary<string, object?>(), new object());
    }

    private static MeterListener StartListener(List<(long Value, Dictionary<string, object?> Tags)> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == DeprecatedEndpointAttribute.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            measurements.Add((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
        });
        listener.Start();
        return listener;
    }
}
