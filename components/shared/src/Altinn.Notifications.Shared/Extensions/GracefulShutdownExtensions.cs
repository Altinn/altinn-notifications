using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Altinn.Notifications.Shared.Extensions;

/// <summary>
/// Extension methods for the shutdown behavior shared by the notification services.
/// </summary>
public static class GracefulShutdownExtensions
{
    /// <summary>
    /// The time the host allows hosted services to stop before the token passed to their <c>StopAsync</c> is cancelled.
    /// </summary>
    /// <remarks>
    /// Kubernetes counts the <c>preStop</c> delay and this timeout against the same <c>terminationGracePeriodSeconds</c>,
    /// so the grace period must exceed their sum. The Helm charts currently use a 5 s <c>preStop</c> delay and a 45 s grace period.
    /// </remarks>
    public static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(25);

    /// <summary>
    /// Sets the host shutdown timeout so in-flight work gets a bounded window to finish after SIGTERM.
    /// </summary>
    /// <remarks>
    /// Once the timeout elapses, the token passed to each hosted service's <c>StopAsync</c> is cancelled.
    /// A service that ignores the token is not interrupted, and Kubernetes sends SIGKILL when the grace period ends.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection AddGracefulShutdown(this IServiceCollection services)
    {
        return services.Configure<HostOptions>(options => options.ShutdownTimeout = ShutdownTimeout);
    }
}
