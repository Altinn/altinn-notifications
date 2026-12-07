using Altinn.Notifications.Core.Services;
using Altinn.Notifications.Integrations.Wolverine;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Xunit;

namespace Altinn.Notifications.IntegrationTests.Utils;

public class TestHostConfigurationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TestHost_DoesNotRegisterNotificationWorkers(bool useSpyFactory)
    {
        using WebApplicationFactory<Program> factory = useSpyFactory
            ? new SpyContactPointServiceFactory()
            : new IntegrationTestWebApplicationFactory<Program>();

        var hostedServices = factory.Services.GetServices<IHostedService>().ToList();

        Assert.DoesNotContain(hostedServices, service => service is ProcessItemsBackgroundService);
        Assert.DoesNotContain(hostedServices, service => service is WolverineListenerConfigurationService);
    }
}
