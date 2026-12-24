using Altinn.Notifications.Shared.Health;
using Altinn.Notifications.Shared.Telemetry;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

using OpenTelemetry.Metrics;

using Wolverine.HealthChecks;

namespace Altinn.Notifications.Shared.Extensions;

/// <summary>
/// Extension methods for the startup, readiness and liveness health checks shared by the notification services,
/// and for publishing the result of the checks as metrics.
/// </summary>
public static class HealthCheckExtensions
{
    /// <summary>
    /// The name of the check that reports the Wolverine listener state.
    /// </summary>
    public const string ListenerHealthCheckName = "notifications_wolverine_health_check";

    /// <summary>
    /// The prefix of the name of the checks that probe the Azure Service Bus queues.
    /// </summary>
    public const string QueueHealthCheckNamePrefix = "notifications_service_bus_";

    /// <summary>
    /// Registers the startup and shutdown lifecycle checks, which gate <c>/health/startup</c> and <c>/health/ready</c>.
    /// </summary>
    /// <param name="healthChecks">The health checks builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IHealthChecksBuilder AddLifecycleHealthChecks(this IHealthChecksBuilder healthChecks)
    {
        return healthChecks
            .AddCheck<ShutdownHealthCheck>("notifications_shutdown_health_check", tags: [HealthCheckTags.Ready, HealthCheckTags.Lifecycle])
            .AddCheck<StartupHealthCheck>("notifications_startup_health_check", tags: [HealthCheckTags.Startup, HealthCheckTags.Ready, HealthCheckTags.Lifecycle]);
    }

    /// <summary>
    /// Registers dependency checks for the Wolverine listeners and for each Azure Service Bus queue that the service listens to.
    /// The checks are not part of any health endpoint, so a dependency outage neither restarts pods nor makes them unready.
    /// Their results are only published as a metric by <see cref="AddHealthCheckMetricsPublisher"/>.
    /// </summary>
    /// <param name="healthChecks">The health checks builder.</param>
    /// <param name="serviceBusConnectionString">The Azure Service Bus connection string.</param>
    /// <param name="listenQueueNames">The names of the queues the service listens to.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IHealthChecksBuilder AddWolverineDependencyHealthChecks(this IHealthChecksBuilder healthChecks, string serviceBusConnectionString, params string[] listenQueueNames)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        string[] tags = [HealthCheckTags.Dependency];

        // Checks Wolverine's in-process listener state, which does not reflect a broker outage.
        healthChecks.AddWolverineListeners(name: ListenerHealthCheckName, tags: tags, timeout: timeout);

        // Checks each queue directly against the broker.
        foreach (string queueName in listenQueueNames)
        {
            healthChecks.AddAzureServiceBusQueue(
                serviceBusConnectionString,
                queueName,
                name: $"{QueueHealthCheckNamePrefix}{queueName}_health_check",
                tags: tags,
                timeout: timeout);
        }

        return healthChecks;
    }

    /// <summary>
    /// Publishes the result of every health check except the lifecycle checks as a metric, using <see cref="HealthCheckMetricsPublisher"/>.
    /// The first publish happens 5 seconds after startup and then every 30 seconds.
    /// </summary>
    /// <remarks>
    /// Also subscribes the OpenTelemetry meter of the publisher, so the service does not add <see cref="HealthCheckMetricsPublisher.MeterName"/> to its own meters.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection AddHealthCheckMetricsPublisher(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHealthCheckPublisher, HealthCheckMetricsPublisher>());

        services.ConfigureOpenTelemetryMeterProvider(meterProvider => meterProvider.AddMeter(HealthCheckMetricsPublisher.MeterName));

        services.Configure<HealthCheckPublisherOptions>(options =>
        {
            options.Delay = TimeSpan.FromSeconds(5);
            options.Period = TimeSpan.FromSeconds(30);

            // Lifecycle checks flip during every rollout and would otherwise look like dependency failures in monitoring.
            options.Predicate = check => !check.Tags.Contains(HealthCheckTags.Lifecycle);
        });

        return services;
    }

    /// <summary>
    /// Maps <c>/health</c>, <c>/health/live</c>, <c>/health/startup</c> and <c>/health/ready</c>.
    /// </summary>
    /// <remarks>
    /// The legacy <c>/health</c> endpoint evaluates the same checks as <c>/health/live</c>, so probes that still target it
    /// are not affected by dependency, readiness or lifecycle state. It can be removed once every probe uses a dedicated endpoint.
    /// </remarks>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IEndpointRouteBuilder MapNotificationsHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks("/health", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(HealthCheckTags.Live)
        });

        endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(HealthCheckTags.Ready)
        });

        endpoints.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(HealthCheckTags.Live)
        });

        endpoints.MapHealthChecks("/health/startup", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(HealthCheckTags.Startup)
        });

        return endpoints;
    }
}
