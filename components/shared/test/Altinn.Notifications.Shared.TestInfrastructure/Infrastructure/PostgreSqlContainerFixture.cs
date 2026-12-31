using System.Net.Sockets;

using Altinn.Notifications.Shared.TestInfrastructure.Utils;

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

using Npgsql;

using Xunit;

namespace Altinn.Notifications.Shared.TestInfrastructure.Infrastructure;

/// <summary>
/// xUnit fixture that starts a PostgreSQL container on a random host port, from the image in container-images.json.
/// Creates the admin user, the database and the application role that the migrations grant privileges to,
/// the same way tools/dev-setup/dbsetup.sh does for a local development database.
/// </summary>
/// <remarks>
/// Use this fixture in projects that only need a database. <see cref="IntegrationTestContainersFixture"/>
/// uses it as well, and starts SQL Server and the Service Bus emulator in addition.
/// </remarks>
public class PostgreSqlContainerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainerSettings _settings;
    private IContainer? _container;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlContainerFixture"/> class with the
    /// database, users and passwords that the Notifications API uses in local development.
    /// </summary>
    public PostgreSqlContainerFixture()
        : this(PostgreSqlContainerSettings.Default)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlContainerFixture"/> class.
    /// </summary>
    /// <param name="settings">The database, users and passwords to create in the container.</param>
    public PostgreSqlContainerFixture(PostgreSqlContainerSettings settings)
    {
        _settings = settings;
    }

    /// <summary>
    /// Gets the mapped host port of the PostgreSQL container.
    /// </summary>
    public int Port { get; private set; }

    /// <summary>
    /// Gets the connection string for the admin user, with the password filled in.
    /// </summary>
    public string AdminConnectionString { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the connection string for the application role, with the password filled in.
    /// </summary>
    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>
    /// Starts the container and waits until PostgreSQL accepts connections.
    /// </summary>
    public virtual async ValueTask InitializeAsync()
    {
        _container = new ContainerBuilder(ContainerImageUtils.GetImage("postgres"))
            .WithEnvironment("POSTGRES_USER", _settings.AdminUsername)
            .WithEnvironment("POSTGRES_PASSWORD", _settings.AdminPassword)
            .WithEnvironment("POSTGRES_DB", _settings.Database)
            .WithPortBinding(5432, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready"))
            .WithAutoRemove(true)
            .Build();

        await _container.StartAsync();

        Port = _container.GetMappedPublicPort(5432);
        AdminConnectionString = BuildConnectionString(_settings.AdminUsername, _settings.AdminPassword);
        ConnectionString = BuildConnectionString(_settings.AppRoleName, _settings.AppRolePassword);

        await WaitForPostgresAsync();
        Console.WriteLine($"PostgreSQL started on port {Port}");

        await CreateAppRoleAsync();
    }

    /// <summary>
    /// Stops and removes the container.
    /// </summary>
    public virtual async ValueTask DisposeAsync()
    {
        if (_container != null)
        {
            try
            {
                await _container.StopAsync();
                await _container.DisposeAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error disposing PostgreSQL container: {ex.Message}");
            }

            _container = null;
        }

        GC.SuppressFinalize(this);
    }

    private string BuildConnectionString(string username, string password)
    {
        return new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = Port,
            Database = _settings.Database,
            Username = username,
            Password = password,
            SslMode = SslMode.Disable
        }.ConnectionString;
    }

    private async Task WaitForPostgresAsync()
    {
        await WaitForTcpPortAsync("PostgreSQL", "127.0.0.1", Port);

        // TCP port open is not enough — probe with a real connection to ensure PostgreSQL
        // is ready to authenticate. On Windows/Docker Desktop the port can accept TCP
        // while the server is still initializing, causing auth-level failures.
        bool ready = await WaitForUtils.WaitForAsync(
            async () =>
            {
                try
                {
                    await using var dataSource = NpgsqlDataSource.Create(AdminConnectionString);
                    await using var cmd = dataSource.CreateCommand("SELECT 1");
                    await cmd.ExecuteScalarAsync();
                    return true;
                }
                catch
                {
                    return false;
                }
            },
            maxAttempts: 30,
            delayMs: 1000);

        if (!ready)
        {
            throw new TimeoutException("PostgreSQL did not become ready for connections after TCP port opened");
        }
    }

    /// <summary>
    /// Creates the application role that the migrations grant privileges to.
    /// </summary>
    private async Task CreateAppRoleAsync()
    {
        string roleName = _settings.AppRoleName;
        string password = _settings.AppRolePassword.Replace("'", "''");

        await using var dataSource = NpgsqlDataSource.Create(AdminConnectionString);
        await using var command = dataSource.CreateCommand($@"
            DO $$
            BEGIN
                CREATE ROLE {roleName} WITH LOGIN PASSWORD '{password}';
            EXCEPTION
                WHEN duplicate_object THEN
                    RAISE NOTICE 'Role {roleName} already exists, skipping';
            END
            $$;");
        await command.ExecuteNonQueryAsync();

        Console.WriteLine($"Created {roleName} database role");
    }

    /// <summary>
    /// Waits until a TCP port on the host accepts connections.
    /// </summary>
    internal static async Task WaitForTcpPortAsync(string serviceName, string host, int port)
    {
        const int maxRetries = 30;
        const int delayMs = 1000;
        const int connectTimeoutMs = 1000;

        int attemptNumber = 0;
        bool ready = await WaitForUtils.WaitForAsync(
            async () =>
            {
                attemptNumber++;
                try
                {
                    using var client = new TcpClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(connectTimeoutMs));
                    await client.ConnectAsync(host, port, cts.Token);

                    Console.WriteLine($"{serviceName} ready after {attemptNumber} attempt(s)");
                    return true;
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    Console.WriteLine($"Waiting for {serviceName}... attempt {attemptNumber}/{maxRetries}");
                    return false;
                }
            },
            maxRetries,
            delayMs);

        if (!ready)
        {
            throw new TimeoutException($"{serviceName} did not become ready after {maxRetries} attempts");
        }
    }
}

/// <summary>
/// The database, users and passwords that <see cref="PostgreSqlContainerFixture"/> creates.
/// </summary>
/// <param name="Database">The database name.</param>
/// <param name="AdminUsername">The admin user name.</param>
/// <param name="AdminPassword">The admin password.</param>
/// <param name="AppRoleName">The application role name.</param>
/// <param name="AppRolePassword">The application role password.</param>
public record PostgreSqlContainerSettings(string Database, string AdminUsername, string AdminPassword, string AppRoleName, string AppRolePassword)
{
    /// <summary>
    /// Gets the settings the Notifications API uses in local development (see tools/dev-setup/dbsetup.sh).
    /// </summary>
    public static PostgreSqlContainerSettings Default { get; } =
        new("notificationsdb", "platform_notifications_admin", "Password", "platform_notifications", "Password");
}
