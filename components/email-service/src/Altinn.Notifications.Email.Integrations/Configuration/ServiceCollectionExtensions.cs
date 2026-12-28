using Altinn.Notifications.Email.Core.Dependencies;
using Altinn.Notifications.Email.Integrations.Clients;
using Altinn.Notifications.Email.Integrations.Clients.AzureCommunicationServices;

using Azure.Communication.Email;
using Azure.Core;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Altinn.Notifications.Email.Integrations.Configuration;

/// <summary>
/// This class is responsible for holding extension methods for program startup.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Add necessary integration services and configuration to the service collection.
    /// </summary>
    /// <param name="services">The application service collection.</param>
    /// <param name="config">The application configuration.</param>
    /// <returns>The given service collection.</returns>
    public static IServiceCollection AddIntegrationServices(this IServiceCollection services, IConfiguration config)
    {
        CommunicationServicesSettings communicationServicesSettings = config!.GetSection(nameof(CommunicationServicesSettings)).Get<CommunicationServicesSettings>()!;

        if (communicationServicesSettings == null)
        {
            throw new ArgumentNullException(nameof(config), "Required communication services settings are missing from application configuration");
        }

        EmailServiceAdminSettings emailServiceAdminSettings = config!.GetSection(nameof(EmailServiceAdminSettings)).Get<EmailServiceAdminSettings>()!;

        if (emailServiceAdminSettings == null)
        {
            throw new ArgumentNullException(nameof(config), "Required email service admin settings are missing from application configuration");
        }

        if (emailServiceAdminSettings.BlobDownloadConcurrency <= 0)
        {
            throw new InvalidOperationException($"{nameof(EmailServiceAdminSettings.BlobDownloadConcurrency)} must be greater than 0.");
        }

        if (emailServiceAdminSettings.BlobDownloadTimeoutInSeconds <= 0)
        {
            throw new InvalidOperationException($"{nameof(EmailServiceAdminSettings.BlobDownloadTimeoutInSeconds)} must be greater than 0.");
        }

        services
            .AddHttpClient(nameof(EmailServiceClient), client =>
            {
                client.Timeout = TimeSpan.FromSeconds(emailServiceAdminSettings.BlobDownloadTimeoutInSeconds);
            })
            .Services
            .AddSingleton(emailServiceAdminSettings)
            .AddSingleton(communicationServicesSettings);

        if (config.GetValue<bool>("CommunicationServicesSettings:MockEmailClient"))
        {
            // Should only be used for local development and testing, not in production.
            services.AddSingleton<IEmailServiceClient, MockEmailServiceClient>();
        }
        else
        {
            services.AddSingleton(_ =>
            {
                var options = new EmailClientOptions();
                options.AddPolicy(new TooManyRequestsPolicy(), HttpPipelinePosition.PerRetry);
                return new EmailClient(communicationServicesSettings.ConnectionString, options);
            });
            services.AddSingleton<IEmailServiceClient, EmailServiceClient>();
        }

        return services;
    }
}
