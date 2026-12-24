using System.Diagnostics.Metrics;

using Altinn.Notifications.Shared.Extensions;
using Altinn.Notifications.Shared.Health;
using Altinn.Notifications.Shared.Telemetry;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

using OpenTelemetry.Metrics;

using Xunit;

namespace Altinn.Notifications.Shared.Tests.Health;

public class HealthCheckExtensionsTests
{
    private const string ConnectionString = "Endpoint=sb://127.0.0.1;SharedAccessKeyName=key;SharedAccessKey=value;UseDevelopmentEmulator=true;";

    [Fact]
    public void AddWolverineDependencyHealthChecks_RegistersListenerCheckAndOneCheckPerQueue()
    {
        var registrations = GetRegistrations(healthChecks => healthChecks.AddWolverineDependencyHealthChecks(ConnectionString, "queue.one", "queue.two"));

        string[] expectedNames =
        [
            HealthCheckExtensions.ListenerHealthCheckName,
            $"{HealthCheckExtensions.QueueHealthCheckNamePrefix}queue.one_health_check",
            $"{HealthCheckExtensions.QueueHealthCheckNamePrefix}queue.two_health_check"
        ];

        Assert.Equal(expectedNames.Order(), registrations.Select(r => r.Name).Order());
        Assert.All(registrations, r => Assert.Equal([HealthCheckTags.Dependency], r.Tags));
        Assert.All(registrations, r => Assert.Equal(TimeSpan.FromSeconds(5), r.Timeout));
    }

    [Fact]
    public void AddLifecycleHealthChecks_RegistersStartupAndShutdownChecksWithProbeTags()
    {
        var registrations = GetRegistrations(healthChecks => healthChecks.AddLifecycleHealthChecks());

        var shutdown = Assert.Single(registrations, r => r.Name == "notifications_shutdown_health_check");
        var startup = Assert.Single(registrations, r => r.Name == "notifications_startup_health_check");

        Assert.Equivalent(new[] { HealthCheckTags.Ready, HealthCheckTags.Lifecycle }, shutdown.Tags);
        Assert.Equivalent(new[] { HealthCheckTags.Startup, HealthCheckTags.Ready, HealthCheckTags.Lifecycle }, startup.Tags);
    }

    [Fact]
    public void AddHealthCheckMetricsPublisher_WhenCalledTwice_RegistersOneMetricsPublisher()
    {
        var services = new ServiceCollection();

        services.AddHealthCheckMetricsPublisher();
        services.AddHealthCheckMetricsPublisher();

        using ServiceProvider provider = services.BuildServiceProvider();
        var publisher = Assert.Single(provider.GetServices<IHealthCheckPublisher>());

        Assert.IsType<HealthCheckMetricsPublisher>(publisher);
    }

    [Fact]
    public void AddHealthCheckMetricsPublisher_PublishesEveryCheckExceptTheLifecycleChecks()
    {
        var services = new ServiceCollection();
        services.AddHealthChecks()
            .AddCheck("live_check", () => HealthCheckResult.Healthy(), tags: [HealthCheckTags.Live])
            .AddCheck("dependency_check", () => HealthCheckResult.Healthy(), tags: [HealthCheckTags.Dependency])
            .AddCheck("untagged_check", () => HealthCheckResult.Healthy())
            .AddLifecycleHealthChecks();

        services.AddHealthCheckMetricsPublisher();

        using ServiceProvider provider = services.BuildServiceProvider();
        var registrations = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;
        var publisherOptions = provider.GetRequiredService<IOptions<HealthCheckPublisherOptions>>().Value;

        var published = registrations.Where(publisherOptions.Predicate!).Select(r => r.Name);

        Assert.Equal(["dependency_check", "live_check", "untagged_check"], published.Order());
    }

    [Fact]
    public void AddHealthCheckMetricsPublisher_SubscribesTheMeterOfThePublisher()
    {
        var services = new ServiceCollection();

        // The OpenTelemetry SDK only enables instruments when a reader exists, and this test has no exporter.
        services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddReader(new NoopMetricReader()));
        services.AddHealthCheckMetricsPublisher();

        using ServiceProvider provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<MeterProvider>();

        using var meter = new Meter(HealthCheckMetricsPublisher.MeterName);
        var gauge = meter.CreateGauge<int>(HealthCheckMetricsPublisher.StatusGaugeName);

        Assert.True(gauge.Enabled);
    }

    private static List<HealthCheckRegistration> GetRegistrations(Action<IHealthChecksBuilder> register)
    {
        var services = new ServiceCollection();
        register(services.AddHealthChecks());

        using ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.ToList();
    }

    private sealed class NoopMetricReader : MetricReader
    {
    }
}
