using Altinn.Notifications.Core.Configuration;
using Altinn.Notifications.Core.Services.Interfaces;
using Altinn.Notifications.Integrations.Configuration;
using Altinn.Notifications.Integrations.Wolverine;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Wolverine.AzureServiceBus;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

using Xunit;

namespace Altinn.Notifications.Tests.Notifications.Integrations.Wolverine;

public class WolverineListenerConfigurationServiceTests
{
    [Fact]
    public async Task RefreshAsync_DistributesAllQueuesAndPausesAndResumes()
    {
        var settings = CreateSettings();
        var counts = new WolverineListenerCounts(0, 2, 1, 3, 1);
        var config = new Mock<IDynamicConfigService>(MockBehavior.Strict);
        config.Setup(x => x.GetListenerCountsAsync(It.IsAny<WolverineListenerCounts>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => counts);
        var listeners = CreateListeners(settings);
        using var service = CreateService(settings, config.Object, listeners);

        await service.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ListeningStatus.Paused, listeners[0].Status);
        Assert.Equal(2, listeners[1].Endpoint.ListenerCount);
        Assert.Equal(1, listeners[2].Endpoint.ListenerCount);
        Assert.Equal(3, listeners[3].Endpoint.ListenerCount);
        Assert.Equal(1, listeners[4].Endpoint.ListenerCount);
        listeners[0].Agent.Verify(x => x.PauseWithDrainAsync(It.IsAny<TimeSpan>()), Times.Once);

        counts = counts with { EmailSendResultListenerCount = 4 };
        await service.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ListeningStatus.Accepting, listeners[0].Status);
        Assert.Equal(4, listeners[0].Endpoint.ListenerCount);
        listeners[0].Agent.Verify(x => x.StartAsync(), Times.Once);
        listeners[1].Agent.Verify(x => x.RestartAsync(true), Times.Once);
    }

    [Fact]
    public async Task RefreshAsync_RetriesFailedRestartAndContinuesOtherQueues()
    {
        var settings = CreateSettings();
        var config = new Mock<IDynamicConfigService>();
        config.Setup(x => x.GetListenerCountsAsync(It.IsAny<WolverineListenerCounts>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WolverineListenerCounts(5, 5, 5, 5, 1));
        var listeners = CreateListeners(settings);
        listeners[0].Agent.SetupSequence(x => x.RestartAsync(true))
            .Returns(() => ValueTask.FromException(new InvalidOperationException("failed")))
            .Returns(() => ValueTask.CompletedTask);
        using var service = CreateService(settings, config.Object, listeners);

        await service.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(5, listeners[1].Endpoint.ListenerCount);
        await service.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(5, listeners[0].Endpoint.ListenerCount);
        listeners[0].Agent.Verify(x => x.RestartAsync(true), Times.Exactly(2));
        listeners[1].Agent.Verify(x => x.RestartAsync(true), Times.Once);
    }

    [Fact]
    public async Task RefreshAsync_WhenWolverinePaused_DoesNotInterruptPause()
    {
        var settings = CreateSettings();
        var config = new Mock<IDynamicConfigService>();
        config.Setup(x => x.GetListenerCountsAsync(It.IsAny<WolverineListenerCounts>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WolverineListenerCounts(5, 5, 5, 5, 1));
        var listeners = CreateListeners(settings);
        listeners[0].Status = ListeningStatus.Paused;
        using var service = CreateService(settings, config.Object, listeners);

        await service.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(5, listeners[0].Endpoint.ListenerCount);
        listeners[0].Agent.Verify(x => x.StartAsync(), Times.Never);
        listeners[0].Agent.Verify(x => x.RestartAsync(true), Times.Never);
    }

    [Fact]
    public async Task RefreshAsync_WhenCancelledDuringPause_WaitsForPendingOperationBeforeResuming()
    {
        var settings = CreateSettings();
        var counts = new WolverineListenerCounts(0, 10, 10, 10, 1);
        var config = new Mock<IDynamicConfigService>();
        config.Setup(x => x.GetListenerCountsAsync(It.IsAny<WolverineListenerCounts>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => counts);
        var listeners = CreateListeners(settings);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listeners[0].Agent.Setup(x => x.PauseWithDrainAsync(It.IsAny<TimeSpan>())).Returns(() => new ValueTask(PauseAsync()));
        using var service = CreateService(settings, config.Object, listeners);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        Task first = service.RefreshAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        counts = counts with { EmailSendResultListenerCount = 2 };
        Task second = service.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        finish.SetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(ListeningStatus.Accepting, listeners[0].Status);
        Assert.Equal(2, listeners[0].Endpoint.ListenerCount);
        listeners[0].Agent.Verify(x => x.StartAsync(), Times.Once);

        async Task PauseAsync()
        {
            entered.TrySetResult();
            await finish.Task;
            listeners[0].Status = ListeningStatus.Paused;
        }
    }

    private static WolverineSettings CreateSettings() => new()
    {
        EmailSendResultQueueName = "email-result",
        SmsSendResultQueueName = "sms-result",
        EmailDeliveryReportQueueName = "email-report",
        SmsDeliveryReportQueueName = "sms-report",
        EmailServiceRateLimitQueueName = "rate-limit"
    };

    private static List<TestListener> CreateListeners(WolverineSettings settings) =>
    [
        new(settings.EmailSendResultQueueName, settings.EmailSendResultListenerCount),
        new(settings.SmsSendResultQueueName, settings.SmsSendResultListenerCount),
        new(settings.EmailDeliveryReportQueueName, settings.EmailDeliveryReportListenerCount),
        new(settings.SmsDeliveryReportQueueName, settings.SmsDeliveryReportListenerCount),
        new(settings.EmailServiceRateLimitQueueName, settings.EmailServiceRateLimitListenerCount)
    ];

    private static WolverineListenerConfigurationService CreateService(WolverineSettings settings, IDynamicConfigService config, List<TestListener> listeners)
    {
        var endpoints = new Mock<IEndpointCollection>();
        foreach (var listener in listeners)
        {
            endpoints.Setup(x => x.FindListeningAgent(listener.Endpoint.Uri)).Returns(listener.Agent.Object);
        }

        var runtime = new Mock<IWolverineRuntime>();
        runtime.SetupGet(x => x.Endpoints).Returns(endpoints.Object);
        return new WolverineListenerConfigurationService(runtime.Object, config, settings, NullLogger<WolverineListenerConfigurationService>.Instance);
    }

    private sealed class TestListener
    {
        public TestListener(string queueName, int count)
        {
            Endpoint = new AzureServiceBusQueue(new AzureServiceBusTransport(), queueName) { ListenerCount = count };
            Agent.SetupGet(x => x.Endpoint).Returns(Endpoint);
            Agent.SetupGet(x => x.Status).Returns(() => Status);
            Agent.Setup(x => x.RestartAsync(true)).Returns(() => ValueTask.CompletedTask);
            Agent.Setup(x => x.PauseWithDrainAsync(It.IsAny<TimeSpan>())).Returns(() =>
            {
                Status = ListeningStatus.Paused;
                return ValueTask.CompletedTask;
            });
            Agent.Setup(x => x.StartAsync()).Returns(() =>
            {
                Status = ListeningStatus.Accepting;
                return ValueTask.CompletedTask;
            });
        }

        public AzureServiceBusQueue Endpoint { get; }

        public Mock<IListeningAgent> Agent { get; } = new();

        public ListeningStatus Status { get; set; } = ListeningStatus.Accepting;
    }
}
