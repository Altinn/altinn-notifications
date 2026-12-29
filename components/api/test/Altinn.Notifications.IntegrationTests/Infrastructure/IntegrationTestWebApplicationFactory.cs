using Altinn.Common.AccessToken.Services;
using Altinn.Notifications.Core.Integrations;
using Altinn.Notifications.Core.Services;
using Altinn.Notifications.Core.Services.Interfaces;
using Altinn.Notifications.Extensions;
using Altinn.Notifications.Integrations.Configuration;
using Altinn.Notifications.Models.Email;
using Altinn.Notifications.Models.Orders;
using Altinn.Notifications.Models.Sms;
using Altinn.Notifications.Shared.TestInfrastructure.Infrastructure;
using Altinn.Notifications.Tests.Notifications.Mocks.Authentication;

using AltinnCore.Authentication.JwtCookie;

using FluentValidation;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Npgsql;

namespace Altinn.Notifications.IntegrationTests.Infrastructure;

/// <summary>
/// WebApplicationFactory for API integration tests.
/// Boots the real Program.cs against the containerized PostgreSQL and Azure Service Bus emulator.
/// Services used by endpoint and message handler tests are registered as delegated services
/// that can be replaced per test with InstallService.
/// </summary>
public class IntegrationTestWebApplicationFactory(IntegrationTestContainersFixture fixture)
    : IntegrationTestWebApplicationFactoryBase<Program, IntegrationTestWebApplicationFactory>(fixture)
{
    private HttpClient? _sharedClient;

    /// <summary>
    /// Gets the Wolverine settings loaded from configuration.
    /// </summary>
    public WolverineSettings? WolverineSettings { get; private set; }

    /// <summary>
    /// Gets a shared client for the host. Default request headers are cleared on every access.
    /// </summary>
    public HttpClient SharedClient
    {
        get
        {
            _sharedClient ??= CreateClient();
            _sharedClient.DefaultRequestHeaders.Clear();
            return _sharedClient;
        }
    }

    /// <inheritdoc/>
    protected override Dictionary<string, string?> GetFixtureConfigOverrides() => new()
    {
        ["WolverineSettings:ServiceBusConnectionString"] = Fixture.ServiceBusConnectionString,
        ["PostgreSQLSettings:ConnectionString"] = Fixture.PostgresConnectionString,
        ["PostgreSQLSettings:AdminConnectionString"] = Fixture.PostgresConnectionString,
        ["PostgreSQLSettings:NotificationsDbAdminPwd"] = string.Empty,
        ["PostgreSQLSettings:NotificationsDbPwd"] = string.Empty,
        ["PostgreSQLSettings:MigrationScriptPath"] = FindMigrationPath(),

        // Must stay enabled: dynamic listener control is only registered when DB access is enabled.
        // The host's migration run is a no-op because the assembly fixture has already migrated the database.
        ["PostgreSQLSettings:EnableDBConnection"] = "true"
    };

    /// <inheritdoc/>
    protected override void ConfigureComponentServices(IConfiguration configuration, IServiceCollection services)
    {
        WolverineSettings = configuration.GetSection(nameof(WolverineSettings)).Get<WolverineSettings>()
            ?? throw new InvalidOperationException("WolverineSettings not found in configuration");

        Console.WriteLine($"[Factory] Loaded WolverineSettings - ServiceBus connection: {Truncate(WolverineSettings.ServiceBusConnectionString, 50)}...");
        Console.WriteLine($"[Factory] Postgres connection: {Truncate(Fixture.PostgresConnectionString, 50)}...");

        string? uri = configuration["GeneralSettings:BaseUri"];
        if (!string.IsNullOrEmpty(uri))
        {
            ResourceLinkExtensions.Initialize(uri);
        }

        // Database overrides can re-enable workers even when static test task counts are zero.
        var workers = services.Where(s => s.ImplementationType == typeof(ProcessItemsBackgroundService)).ToList();
        foreach (var worker in workers)
        {
            services.Remove(worker);
        }

        services.Replace(ServiceDescriptor.Singleton(sp =>
        {
            var dataSourceBuilder = new NpgsqlDataSourceBuilder(Fixture.PostgresConnectionString);
            dataSourceBuilder.EnableParameterLogging(true);
            dataSourceBuilder.EnableDynamicJson();
            return dataSourceBuilder.Build();
        }));

        RegisterDelegatedService<IStatusFeedService>(services);
        RegisterDelegatedService<ISmsNotificationService>(services);
        RegisterDelegatedService<IOrderProcessingService>(services);
        RegisterDelegatedService<IEmailNotificationService>(services);
        RegisterDelegatedService<IAltinnServiceUpdateService>(services);
        RegisterDelegatedService<INotificationScheduleService>(services);
        RegisterDelegatedService<IOrderRequestService>(services);
        RegisterDelegatedService<ISmsNotificationSummaryService>(services);
        RegisterDelegatedService<IEmailNotificationSummaryService>(services);
        RegisterDelegatedService<INotificationDeliveryManifestService>(services);
        RegisterDelegatedService<IGetOrderService>(services);
        RegisterDelegatedService<ICancelOrderService>(services);
        RegisterDelegatedService<INotificationLogService>(services);
        RegisterDelegatedService<IMetricsService>(services);
        RegisterDelegatedService<IDashboardService>(services);
        RegisterDelegatedService<IDateTimeService>(services);
        RegisterDelegatedService<IInstantOrderRequestService>(services);
        RegisterDelegatedService<IComposedEmailOrderRequestService>(services);
        RegisterDelegatedService<IValidator<SmsNotificationOrderRequestExt>>(services);
        RegisterDelegatedService<IValidator<EmailNotificationOrderRequestExt>>(services);
        RegisterDelegatedService<IValidator<InstantNotificationOrderRequestExt>>(services);
        RegisterDelegatedService<IValidator<InstantSmsNotificationOrderRequestExt>>(services);
        RegisterDelegatedService<IValidator<InstantEmailNotificationOrderRequestExt>>(services);
        RegisterDelegatedService<IServiceOwnerService>(services);
        RegisterDelegatedService<IDialogportenClient>(services);

        services.Replace(ServiceDescriptor.Singleton<IPostConfigureOptions<JwtCookieOptions>, JwtCookiePostConfigureOptionsStub>());
        services.Replace(ServiceDescriptor.Singleton<IPublicSigningKeyProvider, PublicSigningKeyProviderMock>());
    }

    /// <inheritdoc/>
    protected override async Task DrainQueuesAsync()
    {
        if (WolverineSettings == null)
        {
            return;
        }

        string[] allQueues =
        [
            WolverineSettings.SendSmsQueueName,
            WolverineSettings.EmailSendQueueName,
            WolverineSettings.SmsSendResultQueueName,
            WolverineSettings.EmailSendResultQueueName,
            WolverineSettings.ComposedEmailSendQueueName,
            WolverineSettings.SmsDeliveryReportQueueName,
            WolverineSettings.EmailDeliveryReportQueueName,
            WolverineSettings.EmailServiceRateLimitQueueName
        ];

        await DrainMainQueuesAsync(Fixture.ServiceBusConnectionString, allQueues);
        await DrainDeadLetterQueuesAsync(Fixture.ServiceBusConnectionString, allQueues);
    }

    /// <inheritdoc/>
    protected override async Task CleanupAsync()
    {
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(Fixture.PostgresConnectionString);
            await using var cmd = dataSource.CreateCommand(
                "TRUNCATE notifications.orderschain, notifications.orders, " +
                "notifications.statusfeed, notifications.resourcelimitlog, " +
                "notifications.deaddeliveryreports, notifications.notificationlog CASCADE;");
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Factory] Database cleanup failed (non-fatal): {ex.Message}");
        }
    }

    private static string FindMigrationPath()
    {
        string? currentDir = AppContext.BaseDirectory;

        for (int i = 0; i < 10; i++)
        {
            currentDir = Directory.GetParent(currentDir)?.FullName;
            if (currentDir == null)
            {
                break;
            }

            string migrationPath = Path.Combine(currentDir, "src", "Altinn.Notifications.Persistence", "Migration");
            if (Directory.Exists(migrationPath))
            {
                return migrationPath;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not find Migration directory. Expected structure: <repo>/components/api/src/Altinn.Notifications.Persistence/Migration. " +
            $"Searched up to 10 parent directories from: {AppContext.BaseDirectory}");
    }
}
