using System.Net;

using Altinn.Notifications.Sms.IntegrationTests.Infrastructure;

using Microsoft.AspNetCore.Hosting;

namespace Altinn.Notifications.Sms.IntegrationTests.Endpoints;

[Collection(nameof(IntegrationTestContainersCollection))]
public class OtlpExporterTests(IntegrationTestSmsAsbContainersFixture fixture)
{
    private readonly IntegrationTestWebApplicationFactory _factory = fixture.WebHost;

    [Fact]
    public async Task Startup_WithOtlpEndpointConfigured_ReturnsHealthy()
    {
        // Arrange
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317"));
        using HttpClient client = factory.CreateClient();

        // Act
        using HttpResponseMessage response = await client.GetAsync("/health", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
