using Altinn.Notifications.Email.Core.Dependencies;
using Altinn.Notifications.Email.Core.Sending;
using Altinn.Notifications.Email.Integrations.Clients;
using Altinn.Notifications.Email.Integrations.Configuration;

using Azure;
using Azure.Communication.Email;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Moq;

using Xunit;

namespace Altinn.Notifications.Tests.Notifications.Integrations.TestingExtensions;

public class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddIntegrationServices_CommunicationServicesSettingsMissing_ThrowsArgumentNullException()
    {
        // Arrange
        var config = new ConfigurationBuilder().Build();

        IServiceCollection services = new ServiceCollection();

        // Act
        var exception = Assert.Throws<ArgumentNullException>(() => services.AddIntegrationServices(config));

        // Assert
        Assert.Equal("config", exception.ParamName);
        Assert.StartsWith("Required communication services settings are missing from application configuration", exception.Message);
    }

    [Fact]
    public void AddIntegrationServices_EmailServiceAdminSettingsMissing_ThrowsArgumentNullException()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CommunicationServicesSettings:ConnectionString"] = "endpoint=https://test.com/;accesskey=key",
            })
            .Build();

        IServiceCollection services = new ServiceCollection();

        // Act
        var exception = Assert.Throws<ArgumentNullException>(() => services.AddIntegrationServices(config));

        // Assert
        Assert.Equal("config", exception.ParamName);
        Assert.StartsWith("Required email service admin settings are missing from application configuration", exception.Message);
    }

    [Fact]
    public void AddIntegrationServices_BlobDownloadTimeoutInSecondsIsZero_ThrowsInvalidOperationException()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CommunicationServicesSettings:ConnectionString"] = "endpoint=https://test.com/;accesskey=key",
                ["EmailServiceAdminSettings:BlobDownloadTimeoutInSeconds"] = "0"
            })
            .Build();

        IServiceCollection services = new ServiceCollection();

        // Act & Assert
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddIntegrationServices(config));
        Assert.Contains(nameof(EmailServiceAdminSettings.BlobDownloadTimeoutInSeconds), exception.Message);
    }

    [Fact]
    public void AddIntegrationServices_BlobDownloadConcurrencyIsZero_ThrowsInvalidOperationException()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CommunicationServicesSettings:ConnectionString"] = "endpoint=https://test.com/;accesskey=key",
                ["EmailServiceAdminSettings:BlobDownloadTimeoutInSeconds"] = "30",
                ["EmailServiceAdminSettings:BlobDownloadConcurrency"] = "0"
            })
            .Build();

        IServiceCollection services = new ServiceCollection();

        // Act & Assert
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddIntegrationServices(config));
        Assert.Contains(nameof(EmailServiceAdminSettings.BlobDownloadConcurrency), exception.Message);
    }

    [Fact]
    public void AddIntegrationServices_RegistersAcsAndEmailClientsAsSingletons()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CommunicationServicesSettings:ConnectionString"] = "endpoint=https://test.communication.azure.com/;accesskey=dGVzdGtleQ==",
                ["EmailServiceAdminSettings:BlobDownloadTimeoutInSeconds"] = "30"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIntegrationServices(config);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var sdk = provider.GetRequiredService<EmailClient>();
        var client = provider.GetRequiredService<IEmailServiceClient>();
        Assert.Same(sdk, scope.ServiceProvider.GetRequiredService<EmailClient>());
        Assert.IsType<EmailServiceClient>(client);
        Assert.Same(client, scope.ServiceProvider.GetRequiredService<IEmailServiceClient>());
    }

    [Fact]
    public void AddIntegrationServices_MockMode_DoesNotRequireAcsClient()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CommunicationServicesSettings:MockEmailClient"] = "true",
                ["EmailServiceAdminSettings:BlobDownloadTimeoutInSeconds"] = "30"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddIntegrationServices(config);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<MockEmailServiceClient>(provider.GetRequiredService<IEmailServiceClient>());
        Assert.Null(provider.GetService<EmailClient>());
    }

    [Fact]
    public async Task AddIntegrationServices_InjectsRegisteredAcsClient()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CommunicationServicesSettings:ConnectionString"] = "not used",
                ["EmailServiceAdminSettings:BlobDownloadTimeoutInSeconds"] = "30"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIntegrationServices(config);
        var sdk = new Mock<EmailClient>();
        Guid notificationId = Guid.NewGuid();
        sdk.Setup(c => c.SendAsync(WaitUntil.Started, It.IsAny<EmailMessage>(), notificationId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<EmailSendOperation>());
        services.AddSingleton(sdk.Object);
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IEmailServiceClient>();
        var email = new Altinn.Notifications.Email.Core.Sending.Email(notificationId, "subject", "body", "from@example.com", "to@example.com", EmailContentType.Plain);

        var result = await client.SendEmail(email, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(notificationId, result.Match(id => id, _ => Guid.Empty));
        sdk.Verify(c => c.SendAsync(WaitUntil.Started, It.IsAny<EmailMessage>(), notificationId, It.IsAny<CancellationToken>()), Times.Once);
    }
}
