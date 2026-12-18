using Altinn.Notifications.Core.Extensions;
using Altinn.Notifications.Core.Integrations;
using Altinn.Notifications.Core.Persistence;
using Altinn.Notifications.Integrations.Extensions;
using Altinn.Notifications.Integrations.Telemetry;
using Altinn.Notifications.Persistence.Configuration;
using Altinn.Notifications.Persistence.Extensions;
using Altinn.Notifications.Persistence.Repository;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Altinn.Notifications.IntegrationTests.Utils;

public static class ServiceUtil
{
    private static readonly object _lock = new();
    private static volatile bool _postgreSqlInitialized;
    private static NpgsqlDataSource? _sharedDataSource;
    private static NpgsqlDataSource? _sharedAdminDataSource;
    private static ServiceProvider? _sharedServiceProvider;
    private static Dictionary<string, string?> _databaseOverrides = [];

    /// <summary>
    /// Points the database settings used by these utilities at the given (containerized) PostgreSQL instance.
    /// </summary>
    /// <param name="connectionString">Connection string with sufficient privileges to migrate and use the database.</param>
    public static void UseDatabase(string connectionString)
    {
        lock (_lock)
        {
            _databaseOverrides = new Dictionary<string, string?>
            {
                ["PostgreSQLSettings:ConnectionString"] = connectionString,
                ["PostgreSQLSettings:AdminConnectionString"] = connectionString,
                ["PostgreSQLSettings:NotificationsDbAdminPwd"] = string.Empty,
                ["PostgreSQLSettings:NotificationsDbPwd"] = string.Empty
            };
        }
    }

    /// <summary>
    /// Gets the configuration overrides that point a test host at the shared test database.
    /// </summary>
    /// <returns>The configuration overrides, or an empty collection if no database has been configured.</returns>
    public static IReadOnlyDictionary<string, string?> GetDatabaseOverrides()
    {
        lock (_lock)
        {
            return new Dictionary<string, string?>(_databaseOverrides);
        }
    }

    // Tracks every custom config ServiceProvider created for env-variable overrides.
    // Disposed together during teardown to avoid leaking IDisposable singletons.
    private static readonly List<ServiceProvider> _customConfigProviders = [];

    public static NpgsqlDataSource GetSharedDataSource()
    {
        lock (_lock)
        {
            if (_sharedDataSource != null)
            {
                return _sharedDataSource;
            }

            var config = BuildConfiguration();
            _sharedDataSource = CreateDataSource(config);
            return _sharedDataSource;
        }
    }

    public static NpgsqlDataSource GetSharedAdminDataSource()
    {
        lock (_lock)
        {
            if (_sharedAdminDataSource != null)
            {
                return _sharedAdminDataSource;
            }

            var config = BuildConfiguration();
            _sharedAdminDataSource = CreateDataSource(config, useAdminConnectionString: true);
            return _sharedAdminDataSource;
        }
    }

    private static NpgsqlDataSource CreateDataSource(IConfiguration config, bool useAdminConnectionString = false)
    {
        PostgreSqlSettings? settings = config.GetSection("PostgreSQLSettings")
            .Get<PostgreSqlSettings>()
            ?? throw new ArgumentNullException(nameof(config), "Required PostgreSQLSettings is missing from application configuration");

        string connectionString = useAdminConnectionString
            ? string.Format(settings.AdminConnectionString, settings.NotificationsDbPwd)
            : string.Format(settings.ConnectionString, settings.NotificationsDbPwd);

        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
        dataSourceBuilder.EnableParameterLogging(settings.LogParameters);
        dataSourceBuilder.EnableDynamicJson();

        return dataSourceBuilder.Build();
    }

    private static IConfiguration BuildConfiguration(Dictionary<string, string>? envVariables = null)
    {
        var builder = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json")
            .AddJsonFile("appsettings.integrationtest.json")
            .AddInMemoryCollection(GetDatabaseOverrides())
            .AddEnvironmentVariables();

        if (envVariables != null)
        {
            // AddInMemoryCollection does not convert __ to : like AddEnvironmentVariables does,
            // so we normalize the keys manually to support the same __ separator convention.
            var normalizedVariables = envVariables.ToDictionary(
                kvp => kvp.Key.Replace("__", ":"),
                kvp => kvp.Value);

            builder.AddInMemoryCollection(normalizedVariables!);
        }

        return builder.Build();
    }

    public static void DisposeSharedDataSource()
    {
        lock (_lock)
        {
            // Dispose custom config providers first — they may hold scoped resources.
            foreach (var sp in _customConfigProviders)
            {
                sp.Dispose();
            }

            _customConfigProviders.Clear();

            _sharedServiceProvider?.Dispose();
            _sharedServiceProvider = null;
            _sharedDataSource?.Dispose();
            _sharedDataSource = null;
            _sharedAdminDataSource?.Dispose();
            _sharedAdminDataSource = null;
            _postgreSqlInitialized = false;
        }
    }

    public static List<object> GetServices(List<Type> interfaceTypes, Dictionary<string, string>? configOverrides = null)
    {
        if (configOverrides is { Count: > 0 })
        {
            return BuildServiceProvider(configOverrides, interfaceTypes);
        }

        // Otherwise, reuse the shared provider
        IServiceProvider sharedProvider;
        lock (_lock)
        {
            _sharedServiceProvider ??= BuildSharedServiceProvider();
            sharedProvider = _sharedServiceProvider; // capture inside lock
        }

        List<object> outputServices = [];
        foreach (Type interfaceType in interfaceTypes)
        {
            outputServices.AddRange(sharedProvider.GetServices(interfaceType)!);
        }

        return outputServices;
    }

    /// <summary>
    /// Runs Yuniql database migrations at most once per test run, before any test executes.
    /// Called from the assembly fixture so that parallel test hosts never race on creating
    /// the schema against an empty database (e.g. on a fresh CI database).
    /// </summary>
    public static void EnsureDatabaseMigrated()
    {
        EnsurePostgreSqlSetup(BuildConfiguration());
    }

    /// <summary>
    /// Runs Yuniql database migrations at most once per test run.
    /// so a single invocation is sufficient.
    /// </summary>
    private static void EnsurePostgreSqlSetup(IConfiguration config)
    {
        if (_postgreSqlInitialized)
        {
            return;
        }

        lock (_lock)
        {
            if (_postgreSqlInitialized)
            {
                return;
            }

            WebApplication.CreateBuilder()
                           .Build()
                           .SetUpPostgreSql(true, config);

            _postgreSqlInitialized = true;
        }
    }

    private static ServiceProvider BuildSharedServiceProvider()
    {
        var config = BuildConfiguration();
        EnsurePostgreSqlSetup(config);

        IServiceCollection services = new ServiceCollection();
        ConfigureServices(services, config);
        return services.BuildServiceProvider();
    }

    private static List<object> BuildServiceProvider(Dictionary<string, string> configOverrides, List<Type> interfaceTypes)
    {
        var config = BuildConfiguration(configOverrides);
        EnsurePostgreSqlSetup(config);

        IServiceCollection services = new ServiceCollection();
        ConfigureServices(services, config);

        var sp = services.BuildServiceProvider();

        lock (_lock)
        {
            _customConfigProviders.Add(sp);
        }

        List<object> outputServices = [];
        foreach (Type interfaceType in interfaceTypes)
        {
            outputServices.AddRange(sp.GetServices(interfaceType)!);
        }

        return outputServices;
    }

    private static void ConfigureServices(IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment
        {
            EnvironmentName = config["ASPNETCORE_ENVIRONMENT"] ?? "IntegrationTest",
            ApplicationName = "Altinn.Notifications.IntegrationTests",
            ContentRootPath = Directory.GetCurrentDirectory()
        });
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddLogging();

        var sharedDataSource = GetSharedDataSource();
        services.AddSingleton(sharedDataSource);
        RegisterRepositories(services);
        services.AddCoreServices(config);
        services.AddSingleton<IBacklogMetrics, BacklogMetrics>();
        services.AddAltinnClients(config);
        services.AddAuthorizationService(config);
    }

    private static void RegisterRepositories(IServiceCollection services)
    {
        services.AddSingleton<IOrderRepository, OrderRepository>();
        services.AddSingleton<IUnitOfWorkRepository, UnitOfWorkRepository>();
        services.AddSingleton<IMetricsRepository, MetricsRepository>();
        services.AddSingleton<IDashboardRepository, DashboardRepository>();
        services.AddSingleton<IStatusFeedRepository, StatusFeedRepository>();
        services.AddSingleton<IServiceOwnerRepository, ServiceOwnerRepository>();
        services.AddSingleton<IResourceLimitRepository, ResourceLimitRepository>();
        services.AddSingleton<INotificationLogRepository, NotificationLogRepository>();
        services.AddSingleton<ISmsNotificationRepository, SmsNotificationRepository>();
        services.AddSingleton<IEmailNotificationRepository, EmailNotificationRepository>();
        services.AddSingleton<IDeadDeliveryReportRepository, DeadDeliveryReportRepository>();
        services.AddSingleton<INotificationSummaryRepository, NotificationSummaryRepository>();
        services.AddSingleton<INotificationDeliveryManifestRepository, NotificationDeliveryManifestRepository>();
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = string.Empty;

        public string ApplicationName { get; set; } = string.Empty;

        public string ContentRootPath { get; set; } = string.Empty;

        public IFileProvider ContentRootFileProvider { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
    }
}
