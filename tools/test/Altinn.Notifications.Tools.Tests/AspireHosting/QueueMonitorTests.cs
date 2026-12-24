using Altinn.Notifications.Aspire.Hosting;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

using Microsoft.Extensions.DependencyInjection;

using Moq;

using Xunit;

namespace Altinn.Notifications.Tools.Tests.AspireHosting;

/// <summary>
/// The queues' State column and properties in the dashboard, against a mocked administration client.
/// </summary>
public sealed class QueueMonitorTests : IDisposable
{
    private const string QueueName = "altinn.notifications.sms.send";

    private readonly Mock<ServiceBusAdministrationClient> _admin = new();
    private readonly DistributedApplication _app;
    private readonly ResourceNotificationService _notifications;
    private readonly IResource _emulator;
    private readonly ServiceBusQueueResource _queue;
    private readonly QueueMonitor _monitor;

    public QueueMonitorTests()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = [], DisableDashboard = true });
        _emulator = builder.AddExecutable("servicebus", "docker", ".", "logs", "-f", "openservicebus").Resource;
        _queue = new ServiceBusQueueResource(QueueName, _emulator);
        builder.AddResource(_queue);
        _app = builder.Build();
        _notifications = _app.Services.GetRequiredService<ResourceNotificationService>();
        _monitor = new QueueMonitor(_emulator, new QueueStatusSetter(_admin.Object));
    }

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task Refresh_EmulatorIsHealthy_PublishesTheStatusAndTheCounts()
    {
        await SetEmulatorState(KnownResourceStates.Running);
        SetupQueue(EntityStatus.ReceiveDisabled, active: 12, deadLetter: 1);

        await _monitor.RefreshAsync(_notifications, _queue, TestContext.Current.CancellationToken);

        Assert.True(_monitor.IsEmulatorHealthy);
        Assert.Equal("ReceiveDisabled", _monitor.StatusOf(_queue));
        var snapshot = QueueSnapshot();
        Assert.Equal("ReceiveDisabled · 12 waiting · 1 dead-lettered", snapshot.State?.Text);
        Assert.Equal(12L, snapshot.Properties.Single(p => p.Name == "queue.active").Value);
    }

    [Fact]
    public async Task Refresh_EmulatorIsNotHealthy_IsUnknown_WithoutCallingTheEmulator()
    {
        await SetEmulatorState(KnownResourceStates.Starting);

        await _monitor.RefreshAsync(_notifications, _queue, TestContext.Current.CancellationToken);

        Assert.False(_monitor.IsEmulatorHealthy);
        Assert.Equal("Unknown", QueueSnapshot().State?.Text);
        _admin.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Refresh_PublishesOnlyWhenSomethingHasChanged()
    {
        await SetEmulatorState(KnownResourceStates.Running);
        SetupQueue(EntityStatus.Active);
        await _monitor.RefreshAsync(_notifications, _queue, TestContext.Current.CancellationToken);
        var first = QueueSnapshot();

        await _monitor.RefreshAsync(_notifications, _queue, TestContext.Current.CancellationToken);
        Assert.Same(first, QueueSnapshot());

        SetupQueue(EntityStatus.Active, active: 1);
        await _monitor.RefreshAsync(_notifications, _queue, TestContext.Current.CancellationToken);

        var changed = QueueSnapshot();
        Assert.Equal("Active · 1 waiting", changed.State?.Text);
        Assert.Single(changed.Properties, p => p.Name == "queue.active");
    }

    [Fact]
    public void StatusOf_BeforeTheFirstRead_IsNull()
    {
        Assert.Null(_monitor.StatusOf(_queue));
    }

    [Fact]
    public async Task Poll_ReadsTheQueuesAgain_UntilItIsCanceled()
    {
        await SetEmulatorState(KnownResourceStates.Running);
        SetupQueue(EntityStatus.Active);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int reads = 0;
        _admin.Setup(a => a.GetQueueAsync(QueueName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++reads == 2)
                {
                    stop.Cancel();
                }

                return Response.FromValue(Properties(EntityStatus.Active), Mock.Of<Response>());
            });

        await _monitor.PollAsync(_notifications, [_queue], TimeSpan.FromMilliseconds(1), stop.Token)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(2, reads);
        Assert.Equal("Active", _monitor.StatusOf(_queue));
    }

    // Without a health check of its own, a resource is healthy while it is running.
    private Task SetEmulatorState(string state) =>
        _notifications.PublishUpdateAsync(_emulator, snapshot => snapshot with { State = state });

    private CustomResourceSnapshot QueueSnapshot()
    {
        Assert.True(_notifications.TryGetCurrentState(QueueName, out var current));
        return current.Snapshot;
    }

    private void SetupQueue(EntityStatus status, long active = 0, long deadLetter = 0)
    {
        var runtime = ServiceBusModelFactory.QueueRuntimeProperties(
            name: QueueName,
            activeMessageCount: active,
            scheduledMessageCount: 0,
            deadLetterMessageCount: deadLetter,
            transferDeadLetterMessageCount: 0,
            transferMessageCount: 0,
            totalMessageCount: active + deadLetter,
            sizeInBytes: 0,
            createdAt: default,
            updatedAt: default,
            accessedAt: default);
        _admin.Setup(a => a.GetQueueAsync(QueueName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(Properties(status), Mock.Of<Response>()));
        _admin.Setup(a => a.GetQueueRuntimePropertiesAsync(QueueName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(runtime, Mock.Of<Response>()));
    }

    private static QueueProperties Properties(EntityStatus status) =>
        ServiceBusModelFactory.QueueProperties(
            name: QueueName,
            lockDuration: TimeSpan.FromMinutes(1),
            maxSizeInMegabytes: 1024,
            requiresDuplicateDetection: false,
            requiresSession: false,
            defaultMessageTimeToLive: TimeSpan.FromHours(1),
            autoDeleteOnIdle: TimeSpan.MaxValue,
            deadLetteringOnMessageExpiration: false,
            duplicateDetectionHistoryTimeWindow: TimeSpan.FromMinutes(5),
            maxDeliveryCount: 10,
            enableBatchedOperations: true,
            status: status,
            forwardTo: string.Empty,
            forwardDeadLetteredMessagesTo: string.Empty,
            userMetadata: string.Empty);
}
