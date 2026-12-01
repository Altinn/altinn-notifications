using Altinn.Notifications.Shared.Extensions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using Xunit;

namespace Altinn.Notifications.Shared.Tests.Extensions;

public class GracefulShutdownExtensionsTests
{
    [Fact]
    public void AddGracefulShutdown_SetsShutdownTimeoutBelowDefaultGracePeriod()
    {
        var services = new ServiceCollection();

        services.AddGracefulShutdown();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HostOptions>>().Value;

        Assert.Equal(TimeSpan.FromSeconds(25), options.ShutdownTimeout);
    }
}
