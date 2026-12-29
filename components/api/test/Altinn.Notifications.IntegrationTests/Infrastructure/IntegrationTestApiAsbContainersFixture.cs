using Altinn.Notifications.IntegrationTests.Utils;
using Altinn.Notifications.Shared.TestInfrastructure.Infrastructure;
using Altinn.Notifications.Shared.TestInfrastructure.Utils;

using Xunit;

[assembly: AssemblyFixture(typeof(Altinn.Notifications.IntegrationTests.Infrastructure.IntegrationTestApiAsbContainersFixture))]

namespace Altinn.Notifications.IntegrationTests.Infrastructure;

/// <summary>
/// Assembly fixture that starts the PostgreSQL and Service Bus emulator containers once, migrates the
/// database and exposes the shared API test host. Persistence tests and endpoint tests use the same database.
/// </summary>
public sealed class IntegrationTestApiAsbContainersFixture : IntegrationTestContainersFixture
{
    private readonly Lazy<IntegrationTestWebApplicationFactory> _webHost;

    /// <summary>
    /// Initializes a new instance of the <see cref="IntegrationTestApiAsbContainersFixture"/> class.
    /// </summary>
    public IntegrationTestApiAsbContainersFixture()
    {
        _webHost = new Lazy<IntegrationTestWebApplicationFactory>(() => new IntegrationTestWebApplicationFactory(this).Initialize());
    }

    /// <summary>
    /// Gets the shared API test host instance. The host is created on first access.
    /// </summary>
    public IntegrationTestWebApplicationFactory WebHost => _webHost.Value;

    /// <inheritdoc/>
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        ServiceUtil.UseDatabase(PostgresConnectionString);
        ServiceUtil.EnsureDatabaseMigrated();
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        if (_webHost.IsValueCreated)
        {
            await _webHost.Value.DisposeAsync();
        }

        await base.DisposeAsync();
    }

    /// <summary>
    /// Resets runtime-installed service overrides for the shared host.
    /// </summary>
    internal void ResetInstalledMocks()
    {
        WebHost.ResetInstalledMocks();
    }

    /// <summary>
    /// Installs a service override used by the shared host for subsequent test operations.
    /// </summary>
    /// <typeparam name="TService">Service contract type.</typeparam>
    /// <param name="service">Service instance to install.</param>
    internal void InstallService<TService>(TService service)
        where TService : class
    {
        WebHost.InstallService(service);
    }

    /// <summary>
    /// Drains both the main queue and its dead-letter queue.
    /// </summary>
    /// <param name="queueName">Queue name to drain.</param>
    internal async Task DrainQueueAsync(string queueName)
    {
        await ServiceBusTestUtils.DrainQueueAsync(ServiceBusConnectionString, queueName);
        await ServiceBusTestUtils.DrainQueueAsync(ServiceBusConnectionString, $"{queueName}/$deadletterqueue");
    }
}
