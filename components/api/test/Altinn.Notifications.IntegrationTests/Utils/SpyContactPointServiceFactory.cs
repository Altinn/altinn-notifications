using Altinn.Common.AccessToken.Services;
using Altinn.Notifications.Core.Integrations;
using Altinn.Notifications.Core.Services;
using Altinn.Notifications.Core.Services.Interfaces;
using Altinn.Notifications.Extensions;
using Altinn.Notifications.Integrations.Wolverine;
using Altinn.Notifications.Tests.Notifications.Mocks.Authentication;

using AltinnCore.Authentication.JwtCookie;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Moq;

namespace Altinn.Notifications.IntegrationTests.Utils;

/// <summary>
/// Custom WebApplicationFactory that replaces IContactPointService with a spy implementation
/// to enable verification of OrderLifecycleStage values in integration tests.
/// </summary>
public class SpyContactPointServiceFactory : WebApplicationFactory<Program>
{
    public SpyContactPointService? SpyService { get; private set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json")
            .AddJsonFile("appsettings.integrationtest.json")
            .Build();

        // Settings applied through UseSetting are visible while Program.cs is still building the service collection.
        foreach (var setting in ServiceUtil.GetDatabaseOverrides())
        {
            builder.UseSetting(setting.Key, setting.Value);
        }

        builder.ConfigureAppConfiguration((hostingContext, config) =>
        {
            config.AddConfiguration(configuration);
            config.AddInMemoryCollection(ServiceUtil.GetDatabaseOverrides());
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WolverineSettings:ServiceBusConnectionString"] = "Endpoint=sb://fake.servicebus.windows.net/;SharedAccessKeyName=test;SharedAccessKey=ZmFrZQ==",

                // The database is migrated once by IntegrationTestApiAsbContainersFixture. Yuniql keeps its
                // configuration in a process-wide singleton, so test hosts starting in parallel
                // must not run migrations themselves.
                ["PostgreSQLSettings:EnableDBConnection"] = "false"
            });

            string? uri = configuration["GeneralSettings:BaseUri"];
            if (!string.IsNullOrEmpty(uri))
            {
                ResourceLinkExtensions.Initialize(uri);
            }
        });

        builder.ConfigureTestServices(services =>
        {
            // Database overrides can re-enable workers even when static test task counts are zero.
            var servicesToRemove = services
                .Where(s =>
                    s.ImplementationType == typeof(ProcessItemsBackgroundService) ||
                    s.ImplementationType == typeof(WolverineListenerConfigurationService) ||
                    s.ServiceType.Assembly.GetName().Name?.StartsWith("Wolverine") == true ||
                    s.ImplementationType?.Assembly.GetName().Name?.StartsWith("Wolverine") == true ||
                    s.ImplementationFactory?.Method.DeclaringType?.Assembly.GetName().Name?.StartsWith("Wolverine") == true)
                .ToList();

            foreach (var descriptor in servicesToRemove)
            {
                services.Remove(descriptor);
            }

            services.Replace(ServiceDescriptor.Singleton(Mock.Of<ISmsCommandPublisher>()));
            services.Replace(ServiceDescriptor.Singleton(Mock.Of<IEmailCommandPublisher>()));

            // Remove the existing IContactPointService registration
            var contactPointDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(IContactPointService));

            if (contactPointDescriptor != null)
            {
                services.Remove(contactPointDescriptor);
            }

            // Register the spy service
            services.AddSingleton<IContactPointService>(sp =>
            {
                SpyService = new SpyContactPointService();
                return SpyService;
            });

            // Auth mocks - configured once for all tests
            services.AddSingleton<IPublicSigningKeyProvider, PublicSigningKeyProviderMock>();
            services.AddSingleton<IPostConfigureOptions<JwtCookieOptions>, JwtCookiePostConfigureOptionsStub>();
        });
    }
}
