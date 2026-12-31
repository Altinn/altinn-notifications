using Altinn.Notifications.IntegrationTests.Utils;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using Xunit;

namespace Altinn.Notifications.IntegrationTests.Notifications.Persistence;

/// <summary>
/// Verifies that the API under test and the test helpers use the same database: the container
/// started by <see cref="IntegrationTestApiAsbContainersFixture"/>, and not a server on the default PostgreSQL port.
/// </summary>
public class TestDatabaseConfigurationTests(IntegrationTestApiAsbContainersFixture fixture)
{
    [Fact]
    public void ApiDataSource_UsesTestDatabaseContainer()
    {
        NpgsqlDataSource apiDataSource = fixture.WebHost.Services.GetRequiredService<NpgsqlDataSource>();

        AssertUsesTestDatabase(apiDataSource);
    }

    [Fact]
    public void SpyHostDataSource_UsesTestDatabaseContainer()
    {
        using WebApplicationFactory<Program> spyHost = new SpyContactPointServiceFactory();

        AssertUsesTestDatabase(spyHost.Services.GetRequiredService<NpgsqlDataSource>());
    }

    [Fact]
    public void HelperDataSource_UsesTestDatabaseContainer()
    {
        AssertUsesTestDatabase(ServiceUtil.GetSharedDataSource());
    }

    private void AssertUsesTestDatabase(NpgsqlDataSource dataSource)
    {
        var expected = new NpgsqlConnectionStringBuilder(fixture.PostgresConnectionString);
        var actual = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString);

        Assert.Equal(expected.Host, actual.Host);
        Assert.Equal(fixture.PostgresPort, actual.Port);
        Assert.Equal(expected.Database, actual.Database);
        Assert.Equal(expected.Username, actual.Username);
    }
}
