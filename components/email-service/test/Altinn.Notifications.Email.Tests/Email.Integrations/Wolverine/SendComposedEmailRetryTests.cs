using Altinn.Notifications.Email.Core.Exceptions;
using Altinn.Notifications.Email.Core.Sending;
using Altinn.Notifications.Email.Integrations.Configuration;
using Altinn.Notifications.Email.Integrations.Wolverine.Handlers;
using Altinn.Notifications.Email.Integrations.Wolverine.Policies;
using Altinn.Notifications.Shared.Commands;

using Azure;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Moq;

using Wolverine;
using Wolverine.Tracking;

using Xunit;

namespace Altinn.Notifications.Email.Tests.Email.Integrations.Wolverine;

public class SendComposedEmailRetryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryableFailure_RetriesThroughWolverineHandler(bool networkFailure)
    {
        var command = new SendComposedEmailCommand
        {
            NotificationId = Guid.NewGuid(),
            Subject = "subject",
            Body = "body",
            ContentType = "Plain",
            FromAddress = "from@example.com",
            ToAddress = "to@example.com",
            Attachments = []
        };
        int attempts = 0;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Mock<ISendingService>();
        service.Setup(s => s.SendComposedAsync(It.IsAny<ComposedEmail>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    if (networkFailure)
                    {
                        throw new EmailSendNetworkException(command.NotificationId, new HttpRequestException("network error"));
                    }

                    throw new InvalidOperationException("temporary failure");
                }

                completed.TrySetResult();
                return Task.CompletedTask;
            });
        var settings = new WolverineSettings
        {
            ComposedEmailSendQueuePolicy = new() { CooldownDelaysMs = [10], ScheduleDelaysMs = [100] }
        };
        using var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddSingleton(service.Object))
            .UseWolverine(options =>
            {
                options.Discovery.IncludeType(typeof(SendComposedEmailCommandHandler));
                options.Policies.Add(new SendComposedEmailCommandHandlerPolicy(settings));
            })
            .StartAsync(TestContext.Current.CancellationToken);

        await host.Services.GetRequiredService<IMessageBus>().PublishAsync(command);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal(2, Volatile.Read(ref attempts));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task PermanentLookupFailure_MovesToErrorQueueWithoutRetry(int status)
    {
        var command = new SendComposedEmailCommand
        {
            NotificationId = Guid.NewGuid(),
            Subject = "subject",
            Body = "body",
            ContentType = "Plain",
            FromAddress = "from@example.com",
            ToAddress = "to@example.com",
            Attachments = []
        };
        int attempts = 0;
        var service = new Mock<ISendingService>();
        service.Setup(s => s.SendComposedAsync(It.IsAny<ComposedEmail>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref attempts))
            .ThrowsAsync(new RequestFailedException(status, "lookup failed"));
        var settings = new WolverineSettings
        {
            ComposedEmailSendQueuePolicy = new() { CooldownDelaysMs = [10], ScheduleDelaysMs = [100] }
        };
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(options =>
            {
                options.Discovery.IncludeType(typeof(SendComposedEmailCommandHandler));
                options.Policies.Add(new SendComposedEmailCommandHandlerPolicy(settings));
            })
            .ConfigureServices(services => services.AddSingleton(service.Object))
            .StartAsync(TestContext.Current.CancellationToken);

        var session = await host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .PublishMessageAndWaitAsync(command);

        var envelope = session.MovedToErrorQueue.SingleEnvelope<SendComposedEmailCommand>();
        Assert.Equal(command.NotificationId, Assert.IsType<SendComposedEmailCommand>(envelope.Message).NotificationId);
        Assert.Equal(1, Volatile.Read(ref attempts));
    }
}
