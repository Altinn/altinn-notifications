using System.Text.Json;

using Altinn.Notifications.Shared.TestInfrastructure.Utils;

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;

using Npgsql;

using Xunit;

namespace Altinn.Notifications.Shared.TestInfrastructure.Infrastructure;

/// <summary>
/// xUnit fixture that starts all required containers for integration tests (PostgreSQL, MSSQL, Azure Service Bus Emulator).
/// The fixture is shared across all tests in the collection to avoid starting/stopping containers repeatedly.
/// </summary>
public class IntegrationTestContainersFixture : IAsyncLifetime
{
    private const string _mssqlSaPassword = "YourStrong!Passw0rd";
    private INetwork? _network;
    private PostgreSqlContainerFixture? _postgres;
    private IContainer? _mssqlContainer;
    private IContainer? _serviceBusEmulatorContainer;

    #region Properties

    /// <summary>
    /// Gets the Azure Service Bus connection string for the emulator.
    /// </summary>
    public string ServiceBusConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Gets the PostgreSQL connection string (admin user).
    /// </summary>
    public string PostgresConnectionString => _postgres?.AdminConnectionString ?? string.Empty;

    /// <summary>
    /// Gets the mapped PostgreSQL port.
    /// </summary>
    public int PostgresPort => _postgres?.Port ?? 0;

    /// <summary>
    /// Gets a value indicating whether the containers are running.
    /// </summary>
    public bool IsRunning { get; private set; }

    #endregion

    private static bool UseExternalASB()
    {
        return false;
    }

    #region Lifecycle Methods

    /// <summary>
    /// Initializes the fixture by starting MSSQL, Azure Service Bus Emulator, and optionally PostgreSQL containers.
    /// PostgreSQL is only started if the consuming project's appsettings.integrationtest.json contains a PostgreSQLSettings section.
    /// </summary>
    public virtual async ValueTask InitializeAsync()
    {
        if (UseExternalASB())
        {
            return;
        }

        try
        {
            _network = new NetworkBuilder()
                .WithName($"integration-test-network-{Guid.NewGuid():N}")
                .Build();

            await _network.CreateAsync();

            var postgresSettings = LoadPostgreSqlSettings();

            if (postgresSettings != null)
            {
                _postgres = new PostgreSqlContainerFixture(postgresSettings);
                await _postgres.InitializeAsync();
            }
            else
            {
                Console.WriteLine("PostgreSQLSettings not found in appsettings — skipping PostgreSQL container");
            }

            // Start MSSQL (required by Service Bus Emulator).
            // Wait for the "ready for client connections" log message — TCP open alone is not enough,
            // especially on Windows/WSL2 where MSSQL initialization can take several minutes.
            _mssqlContainer = new ContainerBuilder(ContainerImageUtils.GetImage("mssql"))
                .WithNetwork(_network)
                .WithNetworkAliases("mssql")
                .WithEnvironment("ACCEPT_EULA", "Y")
                .WithEnvironment("MSSQL_SA_PASSWORD", _mssqlSaPassword)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("SQL Server is now ready for client connections", s => s.WithTimeout(TimeSpan.FromMinutes(5))))
                .WithAutoRemove(true)
                .Build();

            await _mssqlContainer.StartAsync();
            Console.WriteLine("MSSQL started and ready");

            string configPath = Path.Combine(AppContext.BaseDirectory, "Infrastructure", "config.json");

            if (!File.Exists(configPath))
            {
                throw new FileNotFoundException($"Emulator config file not found at: {configPath}");
            }

            // Wait for the emulator's own "successfully up" log message instead of probing
            // AMQP externally — the emulator only logs this after connecting to MSSQL and
            // setting up its schema, which is exactly the readiness signal we need.
            _serviceBusEmulatorContainer = new ContainerBuilder(ContainerImageUtils.GetImage("serviceBusEmulator"))
                .WithNetwork(_network)
                .WithEnvironment("SQL_SERVER", "mssql")
                .WithEnvironment("MSSQL_SA_PASSWORD", _mssqlSaPassword)
                .WithEnvironment("ACCEPT_EULA", "Y")
                .WithEnvironment("SQL_WAIT_INTERVAL", "5")
                .WithBindMount(configPath, "/ServiceBus_Emulator/ConfigFiles/Config.json", AccessMode.ReadOnly)
                .WithPortBinding(5672, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Emulator Service is Successfully Up!", s => s.WithTimeout(TimeSpan.FromMinutes(5))))
                .WithAutoRemove(true)
                .Build();

            await _serviceBusEmulatorContainer.StartAsync();

            int hostPort = _serviceBusEmulatorContainer.GetMappedPublicPort(5672);

            ServiceBusConnectionString = $"Endpoint=sb://127.0.0.1:{hostPort};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

            await WaitForServiceBusAsync();

            IsRunning = true;
            Console.WriteLine("All integration test containers started successfully");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to start integration test containers: {ex.Message}");
            IsRunning = false;
            await DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Disposes the fixture by stopping and removing all containers.
    /// </summary>
    public virtual async ValueTask DisposeAsync()
    {
        static async Task SafeDisposeContainerAsync(IContainer? container)
        {
            if (container == null)
            {
                return;
            }

            try
            {
                await container.StopAsync();
                await container.DisposeAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error disposing container: {ex.Message}");
            }
        }

        try
        {
            if (UseExternalASB())
            {
                return;
            }

            await SafeDisposeContainerAsync(_serviceBusEmulatorContainer);
            await SafeDisposeContainerAsync(_mssqlContainer);

            if (_postgres != null)
            {
                await _postgres.DisposeAsync();
            }

            if (_network != null)
            {
                await _network.DeleteAsync();
            }

            Console.WriteLine("All integration test containers cleaned up");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error during cleanup: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            GC.SuppressFinalize(this);
        }
    }

    #endregion

    #region Private Helpers

    private Task WaitForServiceBusAsync()
    {
        // The container's UntilMessageIsLogged wait strategy already confirmed the emulator
        // is fully up. This TCP check is a final sanity-guard for the host-mapped port.
        int hostPort = _serviceBusEmulatorContainer!.GetMappedPublicPort(5672);
        return PostgreSqlContainerFixture.WaitForTcpPortAsync("Service Bus Emulator", "127.0.0.1", hostPort);
    }

    private static PostgreSqlContainerSettings? LoadPostgreSqlSettings()
    {
        string appSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.integrationtest.json");

        if (!File.Exists(appSettingsPath))
        {
            throw new FileNotFoundException($"appsettings.integrationtest.json not found at: {appSettingsPath}");
        }

        string json = File.ReadAllText(appSettingsPath);
        using JsonDocument doc = JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("PostgreSQLSettings", out var postgresSection))
        {
            return null;
        }

        string adminConnString = postgresSection.GetProperty("AdminConnectionString").GetString()
            ?? throw new InvalidOperationException("AdminConnectionString not found");

        string adminPassword = postgresSection.GetProperty("NotificationsDbAdminPwd").GetString()
            ?? throw new InvalidOperationException("NotificationsDbAdminPwd not found");

        string appRolePassword = postgresSection.GetProperty("NotificationsDbPwd").GetString()
            ?? throw new InvalidOperationException("NotificationsDbPwd not found");

        var builder = new NpgsqlConnectionStringBuilder(adminConnString);
        string database = builder.Database
            ?? throw new InvalidOperationException("Database not found in AdminConnectionString");
        string username = builder.Username
            ?? throw new InvalidOperationException("Username not found in AdminConnectionString");

        return new PostgreSqlContainerSettings(database, username, adminPassword, "platform_notifications", appRolePassword);
    }

    #endregion
}
