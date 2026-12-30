using Altinn.Notifications.Email.Core.Dependencies;
using Altinn.Notifications.Email.Core.Sending;
using Altinn.Notifications.Email.Integrations.Clients;
using Altinn.Notifications.Email.Integrations.Configuration;
using Altinn.Notifications.Email.Integrations.Wolverine.Handlers;
using Altinn.Notifications.Email.Integrations.Wolverine.Policies;
using Altinn.Notifications.Shared.Commands;

using Azure;
using Azure.Communication.Email;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Moq;

using Wolverine;

using Xunit;

namespace Altinn.Notifications.Email.Tests.Email.Integrations.Wolverine;

public class SendEmailRetryTests
{
    [Fact]
    public async Task SendNetworkFailure_RetriesAndSchedulesStatusCheck()
    {
        var command = new SendEmailCommand
        {
            NotificationId = Guid.NewGuid(),
            Subject = "subject",
            Body = "body",
            ContentType = "Plain",
            FromAddress = "from@example.com",
            ToAddress = "to@example.com"
        };
        int attempts = 0;
        var sdk = new Mock<EmailClient>();
        sdk.Setup(c => c.SendAsync(WaitUntil.Started, It.IsAny<EmailMessage>(), command.NotificationId, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new HttpRequestException("network error");
                }

                return Task.FromResult(Mock.Of<EmailSendOperation>());
            });
        var client = new EmailServiceClient(sdk.Object, new EmailServiceAdminSettings(), Mock.Of<IHttpClientFactory>(), Mock.Of<ILogger<EmailServiceClient>>());
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = new Mock<IEmailStatusCheckDispatcher>();
        checks.Setup(d => d.DispatchAsync(command.NotificationId, null))
            .Returns(() =>
            {
                completed.TrySetResult();
                return Task.CompletedTask;
            });
        var results = new Mock<IEmailSendResultDispatcher>();
        var limits = new Mock<IEmailServiceRateLimitDispatcher>();
        var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, limits.Object);
        var settings = new WolverineSettings
        {
            EmailSendQueuePolicy = new() { CooldownDelaysMs = [10], ScheduleDelaysMs = [100] }
        };
        using var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddSingleton<ISendingService>(service))
            .UseWolverine(options =>
            {
                options.Discovery.IncludeType(typeof(SendEmailCommandHandler));
                options.Policies.Add(new SendEmailCommandHandlerPolicy(settings));
            })
            .StartAsync(TestContext.Current.CancellationToken);

        await host.Services.GetRequiredService<IMessageBus>().PublishAsync(command);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal(2, Volatile.Read(ref attempts));
        checks.Verify(d => d.DispatchAsync(command.NotificationId, null), Times.Once);
        results.VerifyNoOtherCalls();
        limits.VerifyNoOtherCalls();
    }
}
