using Altinn.Notifications.Aspire.Hosting;

using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

using Moq;

using Xunit;

namespace Altinn.Notifications.Tools.Tests.AspireHosting;

/// <summary>
/// The dashboard's Set queue status command, against a mocked administration client.
/// </summary>
public class QueueStatusSetterTests
{
    private const string Queue = "altinn.notifications.sms.send";

    private readonly Mock<ServiceBusAdministrationClient> _admin = new();

    [Fact]
    public async Task Set_UpdatesTheQueue_AndReportsTheStatusBefore()
    {
        var properties = QueueWithStatus(EntityStatus.Active);
        _admin.Setup(a => a.GetQueueAsync(Queue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(properties, Mock.Of<Response>()));

        var result = await new QueueStatusSetter(_admin.Object).SetAsync(Queue, "ReceiveDisabled", TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        Assert.Equal($"{Queue}: Active → ReceiveDisabled", result.Message);
        _admin.Verify(a => a.UpdateQueueAsync(It.Is<QueueProperties>(p => p.Status == EntityStatus.ReceiveDisabled), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Paused")]
    [InlineData(null)]
    public async Task Set_UnknownStatus_FailsWithoutCallingTheEmulator(string? status)
    {
        var result = await new QueueStatusSetter(_admin.Object).SetAsync(Queue, status, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Active, ReceiveDisabled, SendDisabled, Disabled", result.Message);
        _admin.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Set_QueueTheEmulatorDoesNotHave_Fails()
    {
        _admin.Setup(a => a.GetQueueAsync("unknown", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ServiceBusException("The messaging entity could not be found.", ServiceBusFailureReason.MessagingEntityNotFound));

        var result = await new QueueStatusSetter(_admin.Object).SetAsync("unknown", "Disabled", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.StartsWith("Could not set the status of unknown: The messaging entity could not be found.", result.Message);
    }

    [Fact]
    public async Task Set_EmulatorAnswersWithAnError_Fails()
    {
        _admin.Setup(a => a.GetQueueAsync(Queue, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(503, "Service unavailable"));

        var result = await new QueueStatusSetter(_admin.Object).SetAsync(Queue, "Active", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal($"Could not set the status of {Queue}: Service unavailable", result.Message);
    }

    [Fact]
    public async Task GetState_ReadsTheStatusAndTheMessageCounts()
    {
        _admin.Setup(a => a.GetQueueAsync(Queue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(QueueWithStatus(EntityStatus.ReceiveDisabled), Mock.Of<Response>()));
        var runtime = ServiceBusModelFactory.QueueRuntimeProperties(
            name: Queue,
            activeMessageCount: 12,
            scheduledMessageCount: 3,
            deadLetterMessageCount: 1,
            transferDeadLetterMessageCount: 0,
            transferMessageCount: 0,
            totalMessageCount: 16,
            sizeInBytes: 0,
            createdAt: default,
            updatedAt: default,
            accessedAt: default);
        _admin.Setup(a => a.GetQueueRuntimePropertiesAsync(Queue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(runtime, Mock.Of<Response>()));

        var state = await new QueueStatusSetter(_admin.Object).GetStateAsync(Queue, TestContext.Current.CancellationToken);

        Assert.Equal(new QueueState("ReceiveDisabled", 12, 1, 3), state);
    }

    [Fact]
    public async Task GetState_EmulatorDoesNotAnswer_IsUnknown()
    {
        _admin.Setup(a => a.GetQueueAsync(Queue, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        var state = await new QueueStatusSetter(_admin.Object).GetStateAsync(Queue, TestContext.Current.CancellationToken);

        Assert.Same(QueueState.Unknown, state);
    }

    [Theory]
    [InlineData("Active", 0, 0, "Active", "success")]
    [InlineData("ReceiveDisabled", 12, 0, "ReceiveDisabled · 12 waiting", "warning")]
    [InlineData("SendDisabled", 0, 2, "SendDisabled · 2 dead-lettered", "warning")]
    [InlineData("Disabled", 5, 1, "Disabled · 5 waiting · 1 dead-lettered", "error")]
    [InlineData("Unknown", 0, 0, "Unknown", null)]
    public void QueueState_ShowsTheStatusAndTheWaitingMessages(string status, long active, long deadLetter, string text, string? style)
    {
        var state = new QueueState(status, active, deadLetter, 0);

        Assert.Equal(text, state.Text);
        Assert.Equal(style, state.Style);
    }

    [Fact]
    public void QueueState_PropertiesHoldTheCounts()
    {
        var properties = new QueueState("Active", 4, 2, 1).ToProperties(Queue).ToDictionary(p => p.Name, p => p.Value);

        Assert.Equal(Queue, properties["queue.name"]);
        Assert.Equal("Active", properties["queue.status"]);
        Assert.Equal(4L, properties["queue.active"]);
        Assert.Equal(2L, properties["queue.deadletter"]);
        Assert.Equal(1L, properties["queue.scheduled"]);
    }

    [Theory]
    [InlineData("altinn.notifications.sms.send", "sms-send")]
    [InlineData("altinn.notifications.email.check.send.status", "email-check-send-status")]
    [InlineData("wolverine-dead-letter-queue", "wolverine-dead-letter-queue")]
    public void ResourceNameFor_LeavesOutTheCommonPrefix_AndUsesHyphens(string queue, string expected)
    {
        Assert.Equal(expected, ServiceBusQueueResource.ResourceNameFor(queue));
    }

    [Fact]
    public void ReadQueues_ListsTheQueuesInTheEmulatorsConfig()
    {
        string config = """
            { "UserConfig": { "Namespaces": [ { "Name": "sbemulatorns", "Queues": [ { "Name": "first" }, { "Name": "second" } ] } ] } }
            """;

        Assert.Equal(["first", "second"], QueueStatusSetter.ReadQueues(config));
    }

    [Fact]
    public void ForEmulator_TalksToTheEmulatorOnItsHttpPort()
    {
        Assert.NotNull(QueueStatusSetter.ForEmulator(5300));
    }

    private static QueueProperties QueueWithStatus(EntityStatus status) =>
        ServiceBusModelFactory.QueueProperties(
            name: Queue,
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
