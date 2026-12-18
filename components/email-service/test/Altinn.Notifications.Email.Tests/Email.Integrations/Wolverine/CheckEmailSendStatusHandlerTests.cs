using System.Text.Json;

using Altinn.Notifications.Email.Core;
using Altinn.Notifications.Email.Core.Dependencies;
using Altinn.Notifications.Email.Core.Models;
using Altinn.Notifications.Email.Core.Status;
using Altinn.Notifications.Email.Integrations.Wolverine.Handlers;

using Moq;

using Wolverine;

using Xunit;

namespace Altinn.Notifications.Email.Tests.Email.Integrations.Wolverine;

public class CheckEmailSendStatusHandlerTests
{
    private static CheckEmailSendStatusCommand ValidCommand(Guid? alternateId = null, long? totalAttachmentSizeBytes = null) =>
        new()
        {
            AlternateId = alternateId ?? Guid.NewGuid(),
            LastCheckedAtUtc = DateTime.UtcNow,
            TotalAttachmentSizeBytes = totalAttachmentSizeBytes
        };

    [Fact]
    public async Task Handle_EmptyAlternateId_ThrowsArgumentException()
    {
        var command = ValidCommand(alternateId: Guid.Empty);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            CheckEmailSendStatusHandler.Handle(
                command,
                Mock.Of<IDateTimeService>(),
                Mock.Of<IMessageContext>(),
                Mock.Of<IEmailServiceClient>(),
                Mock.Of<IEmailSendResultDispatcher>()));

        Assert.Equal("checkEmailSendStatusCommand", ex.ParamName);
    }

    [Theory]
    [InlineData(EmailSendResult.Failed)]
    [InlineData(EmailSendResult.Delivered)]
    [InlineData(EmailSendResult.Failed_Bounced)]
    [InlineData(EmailSendResult.Failed_Quarantined)]
    [InlineData(EmailSendResult.Failed_FilteredSpam)]
    [InlineData(EmailSendResult.Failed_InvalidSasUrl)]
    [InlineData(EmailSendResult.Failed_TransientError)]
    [InlineData(EmailSendResult.Failed_PayloadTooLarge)]
    [InlineData(EmailSendResult.Failed_InvalidEmailFormat)]
    [InlineData(EmailSendResult.Failed_SupressedRecipient)]
    public async Task Handle_TerminalSendResult_DispatchesViaStatusDispatcher(EmailSendResult terminalResult)
    {
        // Arrange
        var command = ValidCommand(totalAttachmentSizeBytes: 12345);

        var clientMock = new Mock<IEmailServiceClient>();
        clientMock.Setup(c => c.GetOperationUpdate(command.AlternateId.ToString()))
            .ReturnsAsync(terminalResult);

        SendOperationResult? capturedResult = null;
        var dispatcherMock = new Mock<IEmailSendResultDispatcher>();
        dispatcherMock
            .Setup(d => d.DispatchAsync(It.IsAny<SendOperationResult>()))
            .Callback<SendOperationResult>((r) => capturedResult = r)
            .Returns(Task.CompletedTask);

        // Act
        await CheckEmailSendStatusHandler.Handle(
            command,
            Mock.Of<IDateTimeService>(),
            Mock.Of<IMessageContext>(),
            clientMock.Object,
            dispatcherMock.Object);

        // Assert: terminal result dispatched with correct data
        dispatcherMock.Verify(d => d.DispatchAsync(It.IsAny<SendOperationResult>()), Times.Once);
        Assert.NotNull(capturedResult);
        Assert.Equal(terminalResult, capturedResult.SendResult);
        Assert.Equal(command.AlternateId.ToString(), capturedResult.OperationId);
        Assert.Equal(command.AlternateId, capturedResult.NotificationId);
        Assert.Equal(command.TotalAttachmentSizeBytes, capturedResult.TotalAttachmentSizeBytes);
    }

    [Theory]
    [InlineData("legacy-operation-id")]
    [InlineData("a9a54c39-13f1-46c8-ae1c-cd01f695aacc")]
    public async Task Handle_LegacyJson_PollsOperationIdAndPreservesNotificationId(string operationId)
    {
        Guid notificationId = Guid.NewGuid();
        string json = JsonSerializer.Serialize(new
        {
            NotificationId = notificationId,
            SendOperationId = operationId,
            LastCheckedAtUtc = DateTime.UtcNow,
            TotalAttachmentSizeBytes = 12345L
        });
        var command = JsonSerializer.Deserialize<CheckEmailSendStatusCommand>(json)!;
        var client = new Mock<IEmailServiceClient>(MockBehavior.Strict);
        client.Setup(c => c.GetOperationUpdate(operationId)).ReturnsAsync(EmailSendResult.Succeeded);
        var dispatcher = new Mock<IEmailSendResultDispatcher>();

        await CheckEmailSendStatusHandler.Handle(command, Mock.Of<IDateTimeService>(), Mock.Of<IMessageContext>(), client.Object, dispatcher.Object);

        client.Verify(c => c.GetOperationUpdate(operationId), Times.Once);
        dispatcher.Verify(
            d => d.DispatchAsync(It.Is<SendOperationResult>(r =>
                r.OperationId == operationId && r.NotificationId == notificationId &&
                r.SendResult == EmailSendResult.Succeeded && r.TotalAttachmentSizeBytes == 12345L)),
            Times.Once);
    }

    [Fact]
    public async Task Handle_LegacySending_SchedulesRecheckWithBothIdentifiers()
    {
        Guid notificationId = Guid.NewGuid();
        const string operationId = "legacy-operation-id";
        var command = JsonSerializer.Deserialize<CheckEmailSendStatusCommand>(JsonSerializer.Serialize(new
        {
            NotificationId = notificationId,
            SendOperationId = operationId,
            LastCheckedAtUtc = DateTime.UtcNow,
            TotalAttachmentSizeBytes = 42L
        }))!;
        var client = new Mock<IEmailServiceClient>(MockBehavior.Strict);
        client.Setup(c => c.GetOperationUpdate(operationId)).ReturnsAsync(EmailSendResult.Sending);
        var context = new Mock<IMessageContext>();
        var dispatcher = new Mock<IEmailSendResultDispatcher>();
        var now = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var clock = new Mock<IDateTimeService>();
        clock.Setup(d => d.UtcNow()).Returns(now);

        await CheckEmailSendStatusHandler.Handle(command, clock.Object, context.Object, client.Object, dispatcher.Object);

        context.Verify(
            m => m.PublishAsync(
                It.Is<CheckEmailSendStatusCommand>(c => c.NotificationId == notificationId &&
                    c.SendOperationId == operationId && c.TotalAttachmentSizeBytes == 42L && c.LastCheckedAtUtc == now),
                It.Is<DeliveryOptions?>(o => o != null && o.ScheduleDelay == TimeSpan.FromMilliseconds(8000))),
            Times.Once);
        dispatcher.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, "legacy-operation-id")]
    [InlineData(true, null)]
    [InlineData(true, " ")]
    public async Task Handle_IncompleteLegacyCommand_DoesNotPoll(bool hasNotificationId, string? operationId)
    {
        var command = new CheckEmailSendStatusCommand
        {
            AlternateId = Guid.NewGuid(),
            NotificationId = hasNotificationId ? Guid.NewGuid() : null,
            SendOperationId = operationId,
            LastCheckedAtUtc = DateTime.UtcNow
        };
        var client = new Mock<IEmailServiceClient>();

        await Assert.ThrowsAsync<ArgumentException>(() => CheckEmailSendStatusHandler.Handle(
            command, Mock.Of<IDateTimeService>(), Mock.Of<IMessageContext>(), client.Object, Mock.Of<IEmailSendResultDispatcher>()));

        client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Handle_TerminalSendResult_DoesNotScheduleRecheck()
    {
        // Arrange
        var command = ValidCommand();

        var clientMock = new Mock<IEmailServiceClient>();
        clientMock.Setup(c => c.GetOperationUpdate(command.AlternateId.ToString()))
            .ReturnsAsync(EmailSendResult.Delivered);

        var messageContextMock = new Mock<IMessageContext>();
        var dispatcherMock = new Mock<IEmailSendResultDispatcher>();
        dispatcherMock.Setup(d => d.DispatchAsync(It.IsAny<SendOperationResult>())).Returns(Task.CompletedTask);

        // Act
        await CheckEmailSendStatusHandler.Handle(
            command,
            Mock.Of<IDateTimeService>(),
            messageContextMock.Object,
            clientMock.Object,
            dispatcherMock.Object);

        // Assert
        messageContextMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Handle_SendResultIsSending_SchedulesRecheckAndDoesNotDispatch()
    {
        // Arrange
        var command = ValidCommand(totalAttachmentSizeBytes: 99999);
        var fixedTime = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        var clientMock = new Mock<IEmailServiceClient>();
        clientMock.Setup(c => c.GetOperationUpdate(command.AlternateId.ToString()))
            .ReturnsAsync(EmailSendResult.Sending);

        var dateTimeMock = new Mock<IDateTimeService>();
        dateTimeMock.Setup(d => d.UtcNow()).Returns(fixedTime);

        var dispatcherMock = new Mock<IEmailSendResultDispatcher>();
        var messageContextMock = new Mock<IMessageContext>();

        // Act
        await CheckEmailSendStatusHandler.Handle(
            command,
            dateTimeMock.Object,
            messageContextMock.Object,
            clientMock.Object,
            dispatcherMock.Object);

        // Assert
        // ScheduleAsync is a Wolverine extension method that resolves to PublishAsync with DeliveryOptions.ScheduleDelay,
        // so we verify PublishAsync since that is the interface method Moq can intercept.
        messageContextMock.Verify(
            m => m.PublishAsync(
                It.Is<CheckEmailSendStatusCommand>(c =>
                    c.AlternateId == command.AlternateId &&
                    c.LastCheckedAtUtc == fixedTime &&
                    c.TotalAttachmentSizeBytes == command.TotalAttachmentSizeBytes),
                It.Is<DeliveryOptions?>(o => o != null && o.ScheduleDelay == TimeSpan.FromMilliseconds(8000))),
            Times.Once);

        dispatcherMock.VerifyNoOtherCalls();
    }
}
