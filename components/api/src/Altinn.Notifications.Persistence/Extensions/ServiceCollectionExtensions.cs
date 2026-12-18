using Altinn.Notifications.Core.Persistence;
using Altinn.Notifications.Persistence.Configuration;
using Altinn.Notifications.Persistence.Health;
using Altinn.Notifications.Persistence.Repository;
using Altinn.Notifications.Shared.Health;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Altinn.Notifications.Persistence.Extensions;

/// <summary>
/// Extension class for <see cref="IServiceCollection"/>
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds persistence services to DI container.
    /// </summary>
    /// <param name="services">service collection.</param>
    /// <param name="config">the configuration collection</param>
    /// <remarks>
    /// The data source reads <see cref="PostgreSqlSettings"/> from <see cref="IOptions{TOptions}"/> when it is first
    /// resolved, not from <paramref name="config"/> when this method runs. Configuration sources that are added after
    /// this call, such as those a <c>WebApplicationFactory</c> adds in integration tests, therefore apply as well.
    /// </remarks>
    public static IServiceCollection AddPostgresRepositories(this IServiceCollection services, IConfiguration config)
    {
        IConfigurationSection section = config.GetSection("PostgreSQLSettings");
        if (!section.Exists())
        {
            throw new ArgumentNullException(nameof(config), "Required PostgreSQLSettings is missing from application configuration");
        }

        services.Configure<PostgreSqlSettings>(section);

        return services
            .AddSingleton<IOrderRepository, OrderRepository>()
            .AddSingleton<IMetricsRepository, MetricsRepository>()
            .AddSingleton<IStatusFeedRepository, StatusFeedRepository>()
            .AddSingleton<IServiceOwnerRepository, ServiceOwnerRepository>()
            .AddSingleton<IDynamicConfigRepository, DynamicConfigRepository>()
            .AddSingleton<IResourceLimitRepository, ResourceLimitRepository>()
            .AddSingleton<ISmsNotificationRepository, SmsNotificationRepository>()
            .AddSingleton<INotificationLogRepository, NotificationLogRepository>()
            .AddSingleton<IEmailNotificationRepository, EmailNotificationRepository>()
            .AddSingleton<INotificationSummaryRepository, NotificationSummaryRepository>()
            .AddSingleton<INotificationDeliveryManifestRepository, NotificationDeliveryManifestRepository>()
            .AddSingleton<IDeadDeliveryReportRepository, DeadDeliveryReportRepository>()
            .AddSingleton<IDashboardRepository, DashboardRepository>()
            .AddSingleton<IUnitOfWorkRepository, UnitOfWorkRepository>()
            .AddSingleton<DbEnricher>()
            .AddNpgsqlDataSource(
                string.Empty,
                (serviceProvider, builder) =>
                {
                    PostgreSqlSettings settings = serviceProvider.GetRequiredService<IOptions<PostgreSqlSettings>>().Value;
                    builder.ConnectionStringBuilder.ConnectionString = string.Format(settings.ConnectionString, settings.NotificationsDbPwd);

                    DbEnricher dbEnricher = serviceProvider.GetRequiredService<DbEnricher>();
                    builder.EnableParameterLogging(settings.LogParameters)
                        .EnableDynamicJson()
                        .ConfigureTracing(o => o
                            .ConfigureCommandFilter(cmd => true)
                            .ConfigureCommandEnrichmentCallback(dbEnricher.Enrich)
                            .EnableFirstResponseEvent(false));
                });
    }

    /// <summary>
    /// Adds postgresql health checks
    /// </summary>
    /// <param name="services">service collection.</param>
    public static void AddPostgresHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<PostgresHealthCheck>("notifications_postgres_health_check", timeout: TimeSpan.FromSeconds(2), tags: [HealthCheckTags.Ready]);
    }
}
