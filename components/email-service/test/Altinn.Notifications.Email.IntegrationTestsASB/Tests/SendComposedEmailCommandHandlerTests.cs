using Altinn.Notifications.Email.Core.Exceptions;
using Altinn.Notifications.Email.Core.Sending;
using Altinn.Notifications.Email.IntegrationTestsASB.Infrastructure;
using Altinn.Notifications.Shared.Commands;
using Altinn.Notifications.Shared.TestInfrastructure.Utils;

using Azure;

using Moq;

using Xunit;

namespace Altinn.Notifications.Email.IntegrationTestsASB.Tests;

[Collection(nameof(IntegrationTestContainersCollection))]
public class SendComposedEmailCommandHandlerTests(IntegrationTestEmailContainersFixture fixture)
{
    private readonly IntegrationTestEmailContainersFixture _fixture = fixture;
    private static readonly TimeSpan _sendTimeout = TimeSpan.FromSeconds(30);

    private AlwaysSucceedSendingService UseSendingService()
    {
        _fixture.ResetInstalledMocks();
        var sendingService = new AlwaysSucceedSendingService();
        _fixture.InstallService<ISendingService>(sendingService);
        return sendingService;
    }

    private static SendComposedEmailCommand ValidCommand(string contentType = "Plain") => new()
    {
        NotificationId = Guid.NewGuid(),
        Subject = "Test subject",
        Body = "Test body",
        ContentType = contentType,
        FromAddress = "sender@example.com",
        ToAddress = "recipient@example.com",
        Attachments =
        [
            new SasFileAttachment { Filename = "doc.pdf", MimeType = "application/pdf", SasUrl = "https://storage.example.com/doc.pdf?sas=token" }
        ]
    };

    [Fact]
    public async Task HandleAsync_ValidHtmlCommand_SendingServiceReceivesMappedComposedEmail()
    {
        // Arrange
        var sendingService = UseSendingService();
        var command = ValidCommand(contentType: "Html");

        var webHost = _fixture.WebHost;

        string queueName = webHost.WolverineSettings!.ComposedEmailSendQueueName;
        await _fixture.DrainQueueAsync(queueName);

        // Act
        await webHost.SendToEndpointAsync(queueName, command);
        var capturedEmail = await sendingService.WaitForComposedEmailAsync(_sendTimeout);

        // Assert
        Assert.NotNull(capturedEmail);
        Assert.Equal(command.Body, capturedEmail.Body);
        Assert.Equal(command.Subject, capturedEmail.Subject);
        Assert.Equal(command.ToAddress, capturedEmail.ToAddress);
        Assert.Equal(command.FromAddress, capturedEmail.FromAddress);
        Assert.Equal(EmailContentType.Html, capturedEmail.ContentType);
        Assert.Equal(command.NotificationId, capturedEmail.NotificationId);
    }

    [Fact]
    public async Task HandleAsync_PlainContentType_MapsCorrectly()
    {
        // Arrange
        var sendingService = UseSendingService();
        var command = ValidCommand(contentType: "Plain");

        var webHost = _fixture.WebHost;

        string queueName = webHost.WolverineSettings!.ComposedEmailSendQueueName;
        await _fixture.DrainQueueAsync(queueName);

        // Act
        await webHost.SendToEndpointAsync(queueName, command);
        var capturedEmail = await sendingService.WaitForComposedEmailAsync(_sendTimeout);

        // Assert
        Assert.NotNull(capturedEmail);
        Assert.Equal(EmailContentType.Plain, capturedEmail.ContentType);
    }

    [Fact]
    public async Task HandleAsync_UnknownContentType_DefaultsToPlainAndSendsSuccessfully()
    {
        // Arrange
        var sendingService = UseSendingService();
        var command = ValidCommand(contentType: "UnknownContentTypeXYZ");

        var webHost = _fixture.WebHost;

        string queueName = webHost.WolverineSettings!.ComposedEmailSendQueueName;
        await _fixture.DrainQueueAsync(queueName);

        // Act
        await webHost.SendToEndpointAsync(queueName, command);
        var capturedEmail = await sendingService.WaitForComposedEmailAsync(_sendTimeout);

        // Assert - email is sent successfully with Plain as the fallback content type
        Assert.NotNull(capturedEmail);
        Assert.Equal(EmailContentType.Plain, capturedEmail.ContentType);
        Assert.Equal(command.NotificationId, capturedEmail.NotificationId);
    }

    [Fact]
    public async Task HandleAsync_WithAttachments_AttachmentsPassedToSendingService()
    {
        // Arrange
        var sendingService = UseSendingService();
        var attachment = new SasFileAttachment
        {
            Filename = "report.xlsx",
            MimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            SasUrl = "https://storage.example.com/report.xlsx?sas=token"
        };
        var command = ValidCommand() with { Attachments = [attachment] };

        var webHost = _fixture.WebHost;

        string queueName = webHost.WolverineSettings!.ComposedEmailSendQueueName;
        await _fixture.DrainQueueAsync(queueName);

        // Act
        await webHost.SendToEndpointAsync(queueName, command);
        var capturedEmail = await sendingService.WaitForComposedEmailAsync(_sendTimeout);

        // Assert
        Assert.NotNull(capturedEmail);
        Assert.Single(capturedEmail.Attachments);
        Assert.Equal(attachment.SasUrl, capturedEmail.Attachments[0].SasUrl);
        Assert.Equal(attachment.Filename, capturedEmail.Attachments[0].Filename);
        Assert.Equal(attachment.MimeType, capturedEmail.Attachments[0].MimeType);
    }

    [Fact]
    public async Task HandleAsync_SendNetworkFailure_RetriesAndSucceeds()
    {
        var command = ValidCommand();
        int attempts = 0;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Mock<ISendingService>();
        service.Setup(s => s.SendComposedAsync(It.IsAny<ComposedEmail>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new EmailSendNetworkException(command.NotificationId, new HttpRequestException("network error"));
                }

                completed.TrySetResult();
                return Task.CompletedTask;
            });
        _fixture.ResetInstalledMocks();
        _fixture.InstallService(service.Object);
        string queueName = _fixture.WebHost.WolverineSettings!.ComposedEmailSendQueueName;
        await _fixture.DrainQueueAsync(queueName);

        await _fixture.WebHost.SendToEndpointAsync(queueName, command);
        await completed.Task.WaitAsync(_sendTimeout, TestContext.Current.CancellationToken);

        Assert.Equal(2, Volatile.Read(ref attempts));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task HandleAsync_PermanentLookupFailure_MovesToDeadLetterWithoutRetry(int status)
    {
        int attempts = 0;
        var service = new Mock<ISendingService>();
        service.Setup(s => s.SendComposedAsync(It.IsAny<ComposedEmail>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref attempts))
            .ThrowsAsync(new RequestFailedException(status, "lookup failed"));
        _fixture.ResetInstalledMocks();
        _fixture.InstallService(service.Object);
        string queueName = _fixture.WebHost.WolverineSettings!.ComposedEmailSendQueueName;
        await _fixture.DrainQueueAsync(queueName);

        await _fixture.WebHost.SendToEndpointAsync(queueName, ValidCommand());
        var deadLetter = await ServiceBusTestUtils.WaitForDeadLetterMessageAsync(
            _fixture.ServiceBusConnectionString, queueName, TimeSpan.FromSeconds(10));

        Assert.NotNull(deadLetter);
        Assert.Equal(1, Volatile.Read(ref attempts));
    }
}
