using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Altinn.Notifications.Shared.Extensions;

/// <summary>
/// Extension methods for the shutdown behavior shared by the notification services.
/// </summary>
public static class GracefulShutdownExtensions
{
    /// <summary>
    /// The time the host waits for hosted services to stop. It must stay below the pod's <c>terminationGracePeriodSeconds</c>.
    /// </summary>
    public static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(25);

    /// <summary>
    /// Sets the host shutdown timeout so in-flight work finishes before the default Kubernetes grace period (30 s) sends SIGKILL.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection AddGracefulShutdown(this IServiceCollection services)
    {
        return services.Configure<HostOptions>(options => options.ShutdownTimeout = ShutdownTimeout);
    }
}
