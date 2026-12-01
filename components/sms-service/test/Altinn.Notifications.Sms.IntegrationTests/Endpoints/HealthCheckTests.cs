using Altinn.Notifications.Shared.Telemetry;
using Altinn.Notifications.Sms.Health;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

using Moq;

namespace Altinn.Notifications.Sms.IntegrationTests.Endpoints;

public class HealthCheckTests : IClassFixture<IntegrationTestWebApplicationFactory<HealthCheck>>
{
    private readonly IntegrationTestWebApplicationFactory<HealthCheck> _factory;

    public HealthCheckTests(IntegrationTestWebApplicationFactory<HealthCheck> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Health_Test()
    {
        // Arrange
        _factory.ResetInstalledMocks();
        HttpClient httpClient = _factory.CreateClient();

        // Act
        HttpResponseMessage actual = await httpClient.GetAsync("/health", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(200, (int)actual.StatusCode);
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/health/startup")]
    public async Task HealthEndpoints_WhenServiceIsRunning_ReturnOk(string path)
    {
        // Arrange
        _factory.ResetInstalledMocks();
        using HttpClient httpClient = _factory.CreateClient();

        // Act
        using HttpResponseMessage actual = await httpClient.GetAsync(path, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(200, (int)actual.StatusCode);
    }

    [Fact]
    public async Task Ready_WhenShutdownHasStarted_ReturnsServiceUnavailableWhileLiveStaysOk()
    {
        // Arrange
        _factory.ResetInstalledMocks();
        using var cancellationTokenSource = new CancellationTokenSource();

        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(l => l.ApplicationStopping).Returns(cancellationTokenSource.Token);

        // Stopping the real host disposes the test server, so the check is given a controllable lifetime instead.
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton(new Altinn.Notifications.Shared.Health.ShutdownHealthCheck(lifetime.Object));
        }));
        using HttpClient httpClient = factory.CreateClient();

        using HttpResponseMessage readyBefore = await httpClient.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        // Act
        await cancellationTokenSource.CancelAsync();

        using HttpResponseMessage ready = await httpClient.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        using HttpResponseMessage live = await httpClient.GetAsync("/health/live", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(200, (int)readyBefore.StatusCode);
        Assert.Equal(503, (int)ready.StatusCode);
        Assert.Equal(200, (int)live.StatusCode);
    }

    [Fact]
    public void MetricsPublisher_IsRegistered()
    {
        // Arrange
        _factory.ResetInstalledMocks();

        // Act
        var publishers = _factory.Services.GetServices<IHealthCheckPublisher>().ToList();

        // Assert
        Assert.IsType<HealthCheckMetricsPublisher>(Assert.Single(publishers));
    }
}
