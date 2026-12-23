using Altinn.Notifications.IntegrationTests.Utils;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using Xunit;

namespace Altinn.Notifications.IntegrationTests.Notifications.Persistence;

/// <summary>
/// Verifies that the API under test and the test helpers use the same database: the container
/// started by <see cref="TestDatabaseFixture"/>, and not a server on the default PostgreSQL port.
/// </summary>
public class TestDatabaseConfigurationTests(IntegrationTestWebApplicationFactory<Program> factory, TestDatabaseFixture database)
    : IClassFixture<IntegrationTestWebApplicationFactory<Program>>
{
    [Fact]
    public void ApiDataSource_UsesTestDatabaseContainer()
    {
        NpgsqlDataSource apiDataSource = factory.Services.GetRequiredService<NpgsqlDataSource>();

        AssertUsesTestDatabase(apiDataSource);
    }

    [Fact]
    public void HelperDataSource_UsesTestDatabaseContainer()
    {
        AssertUsesTestDatabase(ServiceUtil.GetSharedDataSource());
    }

    private void AssertUsesTestDatabase(NpgsqlDataSource dataSource)
    {
        var expected = new NpgsqlConnectionStringBuilder(database.ConnectionString);
        var actual = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString);

        Assert.Equal(expected.Host, actual.Host);
        Assert.Equal(database.Port, actual.Port);
        Assert.Equal(expected.Database, actual.Database);
        Assert.Equal(expected.Username, actual.Username);
    }
}
