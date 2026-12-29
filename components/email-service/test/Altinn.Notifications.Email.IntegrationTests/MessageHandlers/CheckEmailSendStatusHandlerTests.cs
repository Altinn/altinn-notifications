using System.Text.Json;
using Altinn.Notifications.Email.Core.Dependencies;
using Altinn.Notifications.Email.Core.Models;
using Altinn.Notifications.Email.Core.Status;
using Altinn.Notifications.Email.IntegrationTests.Infrastructure;
using Altinn.Notifications.Shared.Commands;
using Altinn.Notifications.Shared.TestInfrastructure.Utils;

using Azure.Messaging.ServiceBus;

using Moq;

using Xunit;

namespace Altinn.Notifications.Email.IntegrationTests.MessageHandlers;

[Collection(nameof(IntegrationTestContainersCollection))]
public class CheckEmailSendStatusHandlerTests(IntegrationTestEmailContainersFixture fixture)
{
    private IntegrationTestEmailContainersFixture _fixture = fixture;

    private string EmailStatusCheckQueueName => _fixture.WebHost.WolverineSettings!.EmailStatusCheckQueueName;

    private string EmailSendResultQueueName => _fixture.WebHost.WolverineSettings!.EmailSendResultQueueName;

    private async Task<Mock<IEmailServiceClient>> UseEmailClientMockAsync()
    {
        _fixture.ResetInstalledMocks();
        var emailClientMock = new Mock<IEmailServiceClient>();
        _fixture.InstallService<IEmailServiceClient>(emailClientMock.Object);
        return emailClientMock;
    }

    private static CheckEmailSendStatusCommand ValidCommand() => new()
    {
        AlternateId = Guid.NewGuid(),
        LastCheckedAtUtc = DateTime.UtcNow
    };

    [Theory]
    [InlineData(EmailSendResult.Failed)]
    [InlineData(EmailSendResult.Delivered)]
    [InlineData(EmailSendResult.Failed_Bounced)]
    [InlineData(EmailSendResult.Failed_FilteredSpam)]
    public async Task CheckEmailSendStatus_WhenTerminalResult_PublishesToAsbQueue(EmailSendResult terminalResult)
    {
        // Arrange
        var command = ValidCommand();
        var emailClientMock = await UseEmailClientMockAsync();

        var webHost = _fixture.WebHost;
        emailClientMock
            .Setup(c => c.GetOperationUpdate(command.AlternateId.ToString()))
            .ReturnsAsync(terminalResult);
        await _fixture.DrainQueueAsync(EmailStatusCheckQueueName);
        await _fixture.DrainQueueAsync(EmailSendResultQueueName);

        // Act
        await webHost.SendToQueueAsync(EmailStatusCheckQueueName, command);

        // Assert - message should arrive on the sending status queue
        var receivedMessage = await ServiceBusTestUtils.WaitForMessageAsync(
            _fixture.ServiceBusConnectionString,
            EmailSendResultQueueName,
            TimeSpan.FromSeconds(15));

        Assert.NotNull(receivedMessage);

        var statusCommand = JsonSerializer.Deserialize<EmailSendResultCommand>(receivedMessage.Body.ToString());
        Assert.NotNull(statusCommand);
        Assert.Equal(command.AlternateId, statusCommand.NotificationId);
        Assert.Equal(command.AlternateId.ToString(), statusCommand.OperationId);
        Assert.Equal(terminalResult.ToString(), statusCommand.SendResult);
    }

    [Theory]
    [InlineData("legacy-operation-id")]
    [InlineData("a9a54c39-13f1-46c8-ae1c-cd01f695aacc")]
    public async Task CheckEmailSendStatus_LegacyQueuedMessage_PollsAndReschedulesWithOriginalIdentifiers(string operationId)
    {
        Guid notificationId = Guid.NewGuid();
        var emailClient = await UseEmailClientMockAsync();
        emailClient.SetupSequence(c => c.GetOperationUpdate(operationId))
            .ReturnsAsync(EmailSendResult.Sending)
            .ReturnsAsync(EmailSendResult.Succeeded);
        await _fixture.DrainQueueAsync(EmailStatusCheckQueueName);
        await _fixture.DrainQueueAsync(EmailSendResultQueueName);

        // Copy transport metadata from a Wolverine message, but use the pre-deployment JSON body.
        await _fixture.WebHost.SendToQueueAsync(EmailSendResultQueueName, ValidCommand());
        var template = await ServiceBusTestUtils.WaitForMessageAsync(
            _fixture.ServiceBusConnectionString, EmailSendResultQueueName, TimeSpan.FromSeconds(15));
        Assert.NotNull(template);
        var legacyMessage = new ServiceBusMessage(template)
        {
            Body = BinaryData.FromString(JsonSerializer.Serialize(new
            {
                NotificationId = notificationId,
                SendOperationId = operationId,
                LastCheckedAtUtc = DateTime.UtcNow,
                TotalAttachmentSizeBytes = 12345L
            }))
        };
        await using var serviceBus = new ServiceBusClient(_fixture.ServiceBusConnectionString);
        await using var sender = serviceBus.CreateSender(EmailStatusCheckQueueName);
        await sender.SendMessageAsync(legacyMessage, TestContext.Current.CancellationToken);

        var resultMessage = await ServiceBusTestUtils.WaitForMessageAsync(
            _fixture.ServiceBusConnectionString, EmailSendResultQueueName, TimeSpan.FromSeconds(30));
        Assert.NotNull(resultMessage);
        var result = JsonSerializer.Deserialize<EmailSendResultCommand>(resultMessage.Body.ToString());
        Assert.NotNull(result);
        Assert.Equal(notificationId, result.NotificationId);
        Assert.Equal(operationId, result.OperationId);
        Assert.Equal(EmailSendResult.Succeeded.ToString(), result.SendResult);
        Assert.Equal(12345L, result.TotalAttachmentSizeBytes);
        emailClient.Verify(c => c.GetOperationUpdate(operationId), Times.Exactly(2));
    }

    [Fact]
    public async Task CheckEmailSendStatus_WhenAcsClientThrows_RetriesAndMovesToDeadLetterQueue()
    {
        // Arrange
        int attemptCount = 0;
        var emailClientMock = await UseEmailClientMockAsync();
        var command = ValidCommand();

        emailClientMock
            .Setup(c => c.GetOperationUpdate(command.AlternateId.ToString()))
            .Callback(() =>
            {
                Interlocked.Increment(ref attemptCount);
            })
            .ThrowsAsync(new InvalidOperationException("Simulated ACS error"));

        await _fixture.DrainQueueAsync(EmailStatusCheckQueueName);
        await _fixture.DrainQueueAsync(EmailSendResultQueueName);

        var policy = _fixture.WebHost.WolverineSettings!.EmailStatusCheckQueuePolicy;
        int expectedAttempts = 1 + policy.CooldownDelaysMs.Length + policy.ScheduleDelaysMs.Length;

        // Act
        await _fixture.WebHost.SendToQueueAsync(EmailStatusCheckQueueName, command);

        // Assert - Wait for message to appear in dead letter queue after retries exhaust
        var deadLetterMessage = await ServiceBusTestUtils.WaitForDeadLetterMessageAsync(
            _fixture.ServiceBusConnectionString,
            EmailStatusCheckQueueName,
            TimeSpan.FromSeconds(30));
        Assert.NotNull(deadLetterMessage);

        var attemptsObserved = await WaitForUtils.WaitForAsync(
            () => Task.FromResult(Volatile.Read(ref attemptCount) >= expectedAttempts),
            maxAttempts: 20,
            delayMs: 250,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(attemptsObserved, "IEmailServiceClient.GetOperationUpdate was not called expected number of times within timeout.");

        // Assert - Verify the handler was called exactly as many times as the policy dictates
        Console.WriteLine($"[Test] Handler was called {attemptCount} times (expected {expectedAttempts})");
        Assert.Equal(expectedAttempts, attemptCount);
    }

    [Fact]
    public async Task CheckEmailSendStatus_WhenNotificationIdIsEmpty_GoesToDeadLetterQueueWithoutRetry()
    {
        var webHost = _fixture.WebHost;
        await _fixture.DrainQueueAsync(EmailStatusCheckQueueName);

        // A legacy command with an empty notification ID must not be polled.
        await webHost.SendToQueueAsync(EmailStatusCheckQueueName, new CheckEmailSendStatusCommand
        {
            NotificationId = Guid.Empty,
            SendOperationId = Guid.NewGuid().ToString(),
            LastCheckedAtUtc = DateTime.UtcNow
        });

        // Assert - Message should appear in DLQ quickly (ArgumentException is not retried)
        var deadLetterMessage = await ServiceBusTestUtils.WaitForDeadLetterMessageAsync(
            _fixture.ServiceBusConnectionString,
            EmailStatusCheckQueueName,
            TimeSpan.FromSeconds(10));
        Assert.NotNull(deadLetterMessage);
    }

    [Fact]
    public async Task CheckEmailSendStatus_WhenAlternateIdIsEmpty_GoesToDeadLetterQueueWithoutRetry()
    {
        var webHost = _fixture.WebHost;
        await _fixture.DrainQueueAsync(EmailStatusCheckQueueName);

        // Act - AlternateId = Guid.Empty triggers ArgumentException in the handler guard clause.
        // ArgumentException is not in the CheckEmailSendStatusHandlerPolicy chain → DLQ immediately.
        await webHost.SendToQueueAsync(EmailStatusCheckQueueName, new CheckEmailSendStatusCommand
        {
            AlternateId = Guid.Empty,
            LastCheckedAtUtc = DateTime.UtcNow
        });

        // Assert - Message should appear in DLQ quickly (ArgumentException is not retried)
        var deadLetterMessage = await ServiceBusTestUtils.WaitForDeadLetterMessageAsync(
            _fixture.ServiceBusConnectionString,
            EmailStatusCheckQueueName,
            TimeSpan.FromSeconds(10));
        Assert.NotNull(deadLetterMessage);
    }
}
