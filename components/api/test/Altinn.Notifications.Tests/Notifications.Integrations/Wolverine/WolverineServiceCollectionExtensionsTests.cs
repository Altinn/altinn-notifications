using Altinn.Notifications.Integrations.Extensions;
using Altinn.Notifications.Integrations.Wolverine;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Moq;

using Xunit;

namespace Altinn.Notifications.Tests.Notifications.Integrations.Wolverine;

public class WolverineServiceCollectionExtensionsTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void AddWolverineServices_RegistersDynamicServiceOnlyWhenEnabled(bool dynamicEnabled, bool databaseEnabled, bool expected)
    {
        var values = CreateConfiguration();
        values["WolverineSettings:EnableDynamicListenerCount"] = dynamicEnabled.ToString();
        values["PostgreSQLSettings:EnableDBConnection"] = databaseEnabled.ToString();
        IServiceCollection services = new ServiceCollection();

        services.AddWolverineServices(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), CreateEnvironment());

        Assert.Equal(expected, services.Any(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(WolverineListenerConfigurationService)));
    }

    [Theory]
    [InlineData("EmailSendResultListenerCount")]
    [InlineData("SmsSendResultListenerCount")]
    [InlineData("EmailDeliveryReportListenerCount")]
    [InlineData("SmsDeliveryReportListenerCount")]
    [InlineData("EmailServiceRateLimitListenerCount")]
    public void AddWolverineServices_ZeroCountRequiresDynamicManagement(string setting)
    {
        var values = CreateConfiguration();
        values[$"WolverineSettings:{setting}"] = "0";
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        new ServiceCollection().AddWolverineServices(config, CreateEnvironment());

        values["WolverineSettings:EnableDynamicListenerCount"] = "false";
        config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddWolverineServices(config, CreateEnvironment()));
        Assert.Contains(setting, error.Message);
    }

    [Theory]
    [InlineData("EmailSendResultListenerCount")]
    [InlineData("SmsSendResultListenerCount")]
    [InlineData("EmailDeliveryReportListenerCount")]
    [InlineData("SmsDeliveryReportListenerCount")]
    [InlineData("EmailServiceRateLimitListenerCount")]
    public void AddWolverineServices_NegativeCountIsRejected(string setting)
    {
        var values = CreateConfiguration();
        values[$"WolverineSettings:{setting}"] = "-1";
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddWolverineServices(config, CreateEnvironment()));
        Assert.Contains(setting, error.Message);
    }

    private static IHostEnvironment CreateEnvironment()
    {
        var environment = new Mock<IHostEnvironment>();
        environment.Setup(x => x.EnvironmentName).Returns("Production");
        return environment.Object;
    }

    private static Dictionary<string, string?> CreateConfiguration() => new()
    {
        ["WolverineSettings:ServiceBusConnectionString"] = "Endpoint=sb://fake.servicebus.windows.net/;SharedAccessKeyName=test;SharedAccessKey=ZmFrZQ==",
        ["WolverineSettings:EmailSendResultQueueName"] = "email-result",
        ["WolverineSettings:SmsSendResultQueueName"] = "sms-result",
        ["WolverineSettings:EmailDeliveryReportQueueName"] = "email-report",
        ["WolverineSettings:SmsDeliveryReportQueueName"] = "sms-report",
        ["WolverineSettings:EmailServiceRateLimitQueueName"] = "rate-limit",
        ["WolverineSettings:EmailSendQueueName"] = "email-send",
        ["WolverineSettings:ComposedEmailSendQueueName"] = "composed-email-send",
        ["WolverineSettings:SendSmsQueueName"] = "sms-send"
    };
}
