using Altinn.Notifications.Core.Services;
using Altinn.Notifications.Integrations.Wolverine;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Xunit;

namespace Altinn.Notifications.IntegrationTests.Utils;

public class TestHostConfigurationTests
{
    [Fact]
    public void SpyHost_DoesNotRegisterNotificationWorkers()
    {
        using WebApplicationFactory<Program> factory = new SpyContactPointServiceFactory();

        var hostedServices = factory.Services.GetServices<IHostedService>().ToList();

        Assert.DoesNotContain(hostedServices, service => service is ProcessItemsBackgroundService);
        Assert.DoesNotContain(hostedServices, service => service is WolverineListenerConfigurationService);
    }
}
