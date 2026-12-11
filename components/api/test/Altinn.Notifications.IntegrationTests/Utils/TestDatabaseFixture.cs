using Altinn.Notifications.IntegrationTests.Utils;
using Altinn.Notifications.Shared.TestInfrastructure.Infrastructure;

using Npgsql;

using Xunit;

[assembly: AssemblyFixture(typeof(TestDatabaseFixture))]

namespace Altinn.Notifications.IntegrationTests.Utils;

/// <summary>
/// Assembly-level fixture that starts a PostgreSQL container for this test run and runs the
/// Yuniql database migrations exactly once before any test executes.
/// </summary>
/// <remarks>
/// <para>
/// The container listens on a random host port, so the tests never use a database that already
/// runs on the machine. <see cref="ConfigOverrides"/> holds the connection strings. The test
/// helpers (<see cref="ServiceUtil"/>, <see cref="PostgreUtil"/>) and the test web application
/// factories add them to their configuration, so the API and the helpers use the same database.
/// </para>
/// <para>
/// Test hosts started via WebApplicationFactory do not migrate on startup
/// (<c>PostgreSQLSettings:EnableDBConnection</c> is <c>false</c>): Yuniql keeps its
/// configuration in a process-wide singleton, so hosts starting in parallel would race on it
/// and could run the migration without a connection string.
/// </para>
/// </remarks>
public sealed class TestDatabaseFixture : PostgreSqlContainerFixture
{
    private static IReadOnlyDictionary<string, string?>? _configOverrides;

    /// <summary>
    /// Gets the configuration that points <c>PostgreSQLSettings</c> at the test database container.
    /// Add it after any other configuration source, so that it takes precedence.
    /// </summary>
    /// <exception cref="InvalidOperationException">The fixture has not started the container yet.</exception>
    public static IReadOnlyDictionary<string, string?> ConfigOverrides => _configOverrides
        ?? throw new InvalidOperationException(
            $"The test database has not been started. {nameof(TestDatabaseFixture)} is an assembly fixture and must be initialized before any test uses the database.");

    /// <inheritdoc/>
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        // The connection strings are complete, so the passwords that would fill a {0} placeholder are empty.
        _configOverrides = new Dictionary<string, string?>
        {
            ["PostgreSQLSettings:ConnectionString"] = new NpgsqlConnectionStringBuilder(ConnectionString) { ConnectionIdleLifetime = 10 }.ConnectionString,
            ["PostgreSQLSettings:AdminConnectionString"] = new NpgsqlConnectionStringBuilder(AdminConnectionString) { Pooling = false }.ConnectionString,
            ["PostgreSQLSettings:NotificationsDbPwd"] = string.Empty,
            ["PostgreSQLSettings:NotificationsDbAdminPwd"] = string.Empty
        };

        ServiceUtil.EnsureDatabaseMigrated();
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        ServiceUtil.DisposeSharedDataSource();
        _configOverrides = null;

        await base.DisposeAsync();
    }
}
