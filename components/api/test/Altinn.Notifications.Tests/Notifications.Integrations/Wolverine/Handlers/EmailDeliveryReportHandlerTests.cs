using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;

using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Exceptions;
using Altinn.Notifications.Core.Models.Notification;
using Altinn.Notifications.Core.Services.Interfaces;
using Altinn.Notifications.Integrations.Telemetry;
using Altinn.Notifications.Integrations.Wolverine;
using Altinn.Notifications.Integrations.Wolverine.Handlers;

using Azure.Messaging.ServiceBus;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Xunit;

namespace Altinn.Notifications.Tests.Notifications.Integrations.Wolverine.Handlers;

public sealed class EmailDeliveryReportHandlerTests : IDisposable
{
    private readonly DeliveryReportMetrics _metrics;
    private readonly Mock<IEmailNotificationService> _serviceMock;

    public EmailDeliveryReportHandlerTests()
    {
        _metrics = new DeliveryReportMetrics();
        _serviceMock = new Mock<IEmailNotificationService>();
    }

    public void Dispose() => _metrics.Dispose();

    [Fact]
    public void EventGridEnvelopeMapper_MapEnvelopeToOutgoing_CopiesTraceHeadersAndParentIdToApplicationProperties()
    {
        // Arrange
        const string traceParent = "00-c03d7491b87f32b5a4b3985f9504a463-f2122e353c32834f-01";
        const string traceState = "vendor=state";
        const string baggage = "k=v";

        var mapper = new EventGridEnvelopeMapper();
        var envelope = new global::Wolverine.Envelope
        {
            ParentId = traceParent,
            Message = new EmailDeliveryReportCommand(ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"))),
        };
        envelope.Headers["tracestate"] = traceState;
        envelope.Headers["baggage"] = baggage;
        var outgoing = new ServiceBusMessage();

        // Act
        mapper.MapEnvelopeToOutgoing(envelope, outgoing);

        // Assert
        Assert.Equal(traceParent, outgoing.ApplicationProperties["Diagnostic-Id"]);
        Assert.Equal(traceParent, outgoing.ApplicationProperties["traceparent"]);
        Assert.Equal(traceState, outgoing.ApplicationProperties["tracestate"]);
        Assert.Equal(baggage, outgoing.ApplicationProperties["baggage"]);
    }

    [Fact]
    public void EventGridEnvelopeMapper_MapIncomingToEnvelope_MapsAttemptsEnqueuedAtAndTraceHeaders()
    {
        // Arrange
        const string traceParent = "00-c03d7491b87f32b5a4b3985f9504a463-f2122e353c32834f-01";
        const string traceState = "vendor=state";
        const string baggage = "k=v";
        DateTimeOffset enqueuedTime = DateTimeOffset.UtcNow;

        Dictionary<string, object> applicationProperties = new()
        {
            ["wolverine-attempts"] = 3,
            ["wolverine-enqueued-at"] = "2025-01-01T12:00:00.0000000Z",
            ["Diagnostic-Id"] = traceParent,
            ["traceparent"] = traceParent,
            ["tracestate"] = traceState,
            ["baggage"] = baggage
        };

        ServiceBusReceivedMessage incoming = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString("{}"),
            enqueuedTime: enqueuedTime,
            properties: applicationProperties);

        var mapper = new EventGridEnvelopeMapper();
        var envelope = new global::Wolverine.Envelope();

        // Act
        mapper.MapIncomingToEnvelope(envelope, incoming);

        ServiceBusMessage roundTrippedOutgoing = new();
        mapper.MapEnvelopeToOutgoing(envelope, roundTrippedOutgoing);

        // Assert
        Assert.IsType<EmailDeliveryReportCommand>(envelope.Message);
        Assert.Equal(typeof(EmailDeliveryReportCommand).FullName, envelope.MessageType);
        Assert.Equal(3, envelope.Attempts);
        Assert.Equal("2025-01-01T12:00:00.0000000Z", roundTrippedOutgoing.ApplicationProperties["wolverine-enqueued-at"]);
        Assert.Equal(traceParent, envelope.ParentId);
        Assert.Equal(traceParent, envelope.Headers["Diagnostic-Id"]);
        Assert.Equal(traceParent, envelope.Headers["traceparent"]);
        Assert.Equal(traceState, envelope.Headers["tracestate"]);
        Assert.Equal(baggage, envelope.Headers["baggage"]);
    }

    [Fact]
    public void EventGridEnvelopeMapper_MapIncomingToEnvelope_PrefersTraceParentOverDiagnosticIdForParentId()
    {
        // Arrange
        const string traceParent = "00-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-bbbbbbbbbbbbbbbb-01";
        const string diagnosticId = "00-cccccccccccccccccccccccccccccccc-dddddddddddddddd-01";

        ServiceBusReceivedMessage incoming = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString("{}"),
            properties: new Dictionary<string, object>
            {
                ["traceparent"] = traceParent,
                ["Diagnostic-Id"] = diagnosticId
            });

        var mapper = new EventGridEnvelopeMapper();
        var envelope = new global::Wolverine.Envelope();

        // Act
        mapper.MapIncomingToEnvelope(envelope, incoming);

        // Assert
        Assert.Equal(traceParent, envelope.ParentId);
    }

    [Fact]
    public void EventGridEnvelopeMapper_MapIncomingToEnvelope_WithInvalidTraceParentAndValidDiagnosticId_UsesDiagnosticId()
    {
        // Arrange
        const string invalidTraceParent = "invalid-trace-parent";
        const string diagnosticId = "00-c03d7491b87f32b5a4b3985f9504a463-f2122e353c32834f-01";

        ServiceBusReceivedMessage incoming = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString("{}"),
            properties: new Dictionary<string, object>
            {
                ["traceparent"] = invalidTraceParent,
                ["Diagnostic-Id"] = diagnosticId
            });

        var mapper = new EventGridEnvelopeMapper();
        var envelope = new global::Wolverine.Envelope();

        // Act
        mapper.MapIncomingToEnvelope(envelope, incoming);

        // Assert
        Assert.Equal(diagnosticId, envelope.ParentId);
    }

    [Fact]
    public void EventGridEnvelopeMapper_MapIncomingToEnvelope_WithInvalidTraceParentAndInvalidDiagnosticId_DoesNotSetParentId()
    {
        // Arrange
        ServiceBusReceivedMessage incoming = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString("{}"),
            properties: new Dictionary<string, object>
            {
                ["traceparent"] = "invalid-trace-parent",
                ["Diagnostic-Id"] = "also-invalid"
            });

        var mapper = new EventGridEnvelopeMapper();
        var envelope = new global::Wolverine.Envelope();

        // Act
        mapper.MapIncomingToEnvelope(envelope, incoming);

        // Assert
        Assert.Null(envelope.ParentId);
    }

    [Fact]
    public async Task Handle_WithTraceParentAndNoCurrentActivity_StartsFallbackReceiveActivity()
    {
        // Arrange
        const string traceParent = "00-c03d7491b87f32b5a4b3985f9504a463-f2122e353c32834f-01";
        string messageId = Guid.NewGuid().ToString();
        int startedActivities = 0;
        string? startedDisplayName = null;
        string? messagingSystemTag = null;
        string? messagingOperationTag = null;
        string? messagingTypeTag = null;

        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Wolverine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                startedActivities++;
                startedDisplayName = activity.DisplayName;
            },
            ActivityStopped = activity =>
            {
                messagingSystemTag = activity.Tags.FirstOrDefault(t => t.Key == "messaging.system").Value;
                messagingOperationTag = activity.Tags.FirstOrDefault(t => t.Key == "messaging.operation").Value;
                messagingTypeTag = activity.Tags.FirstOrDefault(t => t.Key == "messaging.message_type").Value;
            }
        };

        ActivitySource.AddActivityListener(listener);

        var command = BuildCommand(
            messageId,
            status: "Delivered",
            applicationProperties: new Dictionary<string, object>
            {
                ["traceparent"] = traceParent
            });

        // Act
        await EmailDeliveryReportHandler.Handle(
            command,
            _serviceMock.Object,
            _metrics,
            NullLogger.Instance);

        // Assert
        Assert.Equal(1, startedActivities);
        Assert.Equal("ASB receive Altinn.Notifications.Integrations.Wolverine.EmailDeliveryReportCommand", startedDisplayName);
        Assert.Equal("azure_service_bus", messagingSystemTag);
        Assert.Equal("receive", messagingOperationTag);
        Assert.Equal(nameof(EmailDeliveryReportCommand), messagingTypeTag);
    }

    [Fact]
    public async Task Handle_WithInvalidTraceParentAndValidDiagnosticId_StartsFallbackReceiveActivity()
    {
        // Arrange
        const string invalidTraceParent = "invalid-traceparent";
        const string diagnosticId = "00-c03d7491b87f32b5a4b3985f9504a463-f2122e353c32834f-01";
        string messageId = Guid.NewGuid().ToString();
        int startedActivities = 0;
        string? startedDisplayName = null;

        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Wolverine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                startedActivities++;
                startedDisplayName = activity.DisplayName;
            }
        };

        ActivitySource.AddActivityListener(listener);

        var command = BuildCommand(
            messageId,
            status: "Delivered",
            applicationProperties: new Dictionary<string, object>
            {
                ["traceparent"] = invalidTraceParent,
                ["Diagnostic-Id"] = diagnosticId
            });

        // Act
        await EmailDeliveryReportHandler.Handle(
            command,
            _serviceMock.Object,
            _metrics,
            NullLogger.Instance);

        // Assert
        Assert.Equal(1, startedActivities);
        Assert.Equal("ASB receive Altinn.Notifications.Integrations.Wolverine.EmailDeliveryReportCommand", startedDisplayName);
    }

    [Fact]
    public async Task Handle_ValidDeliveryReport_EmitsOneMetricWithCorrectTags()
    {
        // Arrange
        string messageId = Guid.NewGuid().ToString();
        var capturedTags = new Dictionary<string, object?>();
        int measurementCount = 0;

        using var listener = CreateListener((_, _, tags) =>
        {
            measurementCount++;
            foreach (var tag in tags)
            {
                capturedTags[tag.Key] = tag.Value;
            }
        });

        var command = BuildCommand(messageId, status: "Delivered");

        // Act
        await EmailDeliveryReportHandler.Handle(
            command,
            _serviceMock.Object,
            _metrics,
            NullLogger.Instance);

        // Assert — exactly one metric measurement
        Assert.Equal(1, measurementCount);

        // Assert — channel tag
        Assert.Equal("email", capturedTags["channel"]);

        // Assert — status forwarded
        Assert.Equal("Delivered", capturedTags["email.status"]);

        // Assert — sender and recipient are masked
        Assert.Equal("se***@example.com", capturedTags["email.sender"]);
        Assert.Equal("re***@example.com", capturedTags["email.recipient"]);
    }

    [Fact]
    public async Task Handle_ValidDeliveryReport_ForwardsStatusDetailsToMetric()
    {
        // Arrange
        string messageId = Guid.NewGuid().ToString();
        var capturedTags = new Dictionary<string, object?>();

        using var listener = CreateListener((_, _, tags) =>
        {
            foreach (var tag in tags)
            {
                capturedTags[tag.Key] = tag.Value;
            }
        });

        var command = BuildCommand(messageId, status: "Failed", statusMessage: "550 Mailbox not found", recipientMailServerHostName: "mail.example.com");

        // Act
        await EmailDeliveryReportHandler.Handle(
            command,
            _serviceMock.Object,
            _metrics,
            NullLogger.Instance);

        // Assert
        Assert.Equal("Failed", capturedTags["email.status"]);
        Assert.Equal("550 Mailbox not found", capturedTags["email.status_message"]);
        Assert.Equal("mail.example.com", capturedTags["email.recipient_mail_server"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Handle_MissingMessageId_ThrowsAndDoesNotEmitMetric(string messageId)
    {
        // Arrange
        int measurementCount = 0;

        using var listener = CreateListener((_, _, _) => measurementCount++);

        var command = BuildCommand(messageId: messageId);

        // Act & Assert
        await Assert.ThrowsAsync<InvalidDeliveryReportException>(() =>
            EmailDeliveryReportHandler.Handle(
                command,
                _serviceMock.Object,
                _metrics,
                NullLogger.Instance));

        Assert.Equal(0, measurementCount);
    }

    [Theory]
    [InlineData("legacy-operation-id")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Handle_NonAlternateId_UsesOperationIdLookup(string messageId)
    {
        var command = BuildCommand(messageId, status: "Delivered");

        await EmailDeliveryReportHandler.Handle(command, _serviceMock.Object, _metrics, NullLogger.Instance);

        _serviceMock.Verify(
            s => s.UpdateSendStatus(It.Is<EmailSendOperationResult>(r =>
                r.NotificationId == null && r.OperationId == messageId &&
                r.SendResult == EmailNotificationResultType.Delivered && r.DeliveryReport != null)),
            Times.Once);
    }

    [Fact]
    public async Task Handle_AlternateIdNotFound_UsesOperationIdAndPreservesReport()
    {
        Guid alternateId = Guid.NewGuid();
        string messageId = alternateId.ToString();
        var command = BuildCommand(messageId, status: "Bounced");
        var attempts = new List<EmailSendOperationResult>();
        int measurementCount = 0;
        using var listener = CreateListener((_, _, _) => measurementCount++);
        _serviceMock.Setup(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>()))
            .Callback<EmailSendOperationResult>(attempts.Add)
            .Returns<EmailSendOperationResult>(r => r.NotificationId.HasValue
                ? Task.FromException(new NotificationNotFoundException(NotificationChannel.Email, messageId, SendStatusIdentifierType.NotificationId))
                : Task.CompletedTask);

        await EmailDeliveryReportHandler.Handle(command, _serviceMock.Object, _metrics, NullLogger.Instance);

        Assert.Equal(2, attempts.Count);
        Assert.Equal(alternateId, attempts[0].NotificationId);
        Assert.Null(attempts[1].NotificationId);
        Assert.All(attempts, attempt =>
        {
            Assert.Equal(messageId, attempt.OperationId);
            Assert.Equal(EmailNotificationResultType.Failed_Bounced, attempt.SendResult);
            using var report = JsonDocument.Parse(Assert.IsType<string>(attempt.DeliveryReport));
            Assert.Equal(messageId, report.RootElement.GetProperty("messageId").GetString());
            Assert.Equal("Bounced", report.RootElement.GetProperty("status").GetString());
        });
        Assert.Equal(1, measurementCount);
    }

    [Fact]
    public async Task Handle_BothIdentifiersNotFound_PropagatesOperationIdNotFound()
    {
        string messageId = Guid.NewGuid().ToString();
        var alternateNotFound = new NotificationNotFoundException(NotificationChannel.Email, messageId, SendStatusIdentifierType.NotificationId);
        var operationNotFound = new NotificationNotFoundException(NotificationChannel.Email, messageId, SendStatusIdentifierType.OperationId);
        _serviceMock.SetupSequence(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>()))
            .ThrowsAsync(alternateNotFound)
            .ThrowsAsync(operationNotFound);
        int measurementCount = 0;
        using var listener = CreateListener((_, _, _) => measurementCount++);

        var exception = await Assert.ThrowsAsync<NotificationNotFoundException>(() =>
            EmailDeliveryReportHandler.Handle(BuildCommand(messageId), _serviceMock.Object, _metrics, NullLogger.Instance));

        Assert.Same(operationNotFound, exception);
        Assert.Equal(0, measurementCount);
    }

    [Theory]
    [InlineData(NotificationChannel.Sms, SendStatusIdentifierType.NotificationId, true)]
    [InlineData(NotificationChannel.Email, SendStatusIdentifierType.OperationId, true)]
    [InlineData(NotificationChannel.Email, SendStatusIdentifierType.NotificationId, false)]
    public async Task Handle_UnrelatedNotFound_DoesNotTryOperationId(
        NotificationChannel channel,
        SendStatusIdentifierType identifierType,
        bool matchingIdentifier)
    {
        string messageId = Guid.NewGuid().ToString();
        string identifier = matchingIdentifier ? messageId : Guid.NewGuid().ToString();
        var notFound = new NotificationNotFoundException(channel, identifier, identifierType);
        _serviceMock.Setup(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>())).ThrowsAsync(notFound);

        var exception = await Assert.ThrowsAsync<NotificationNotFoundException>(() =>
            EmailDeliveryReportHandler.Handle(BuildCommand(messageId), _serviceMock.Object, _metrics, NullLogger.Instance));

        Assert.Same(notFound, exception);
        _serviceMock.Verify(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>()), Times.Once);
    }

    [Fact]
    public async Task Handle_AlternateIdExpired_DoesNotTryOperationId()
    {
        string messageId = Guid.NewGuid().ToString();
        var expired = new NotificationExpiredException(NotificationChannel.Email, messageId, SendStatusIdentifierType.NotificationId);
        _serviceMock.Setup(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>())).ThrowsAsync(expired);

        var exception = await Assert.ThrowsAsync<NotificationExpiredException>(() =>
            EmailDeliveryReportHandler.Handle(BuildCommand(messageId), _serviceMock.Object, _metrics, NullLogger.Instance));

        Assert.Same(expired, exception);
        _serviceMock.Verify(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>()), Times.Once);
    }

    [Fact]
    public async Task Handle_AlternateIdUpdateFails_DoesNotTryOperationId()
    {
        string messageId = Guid.NewGuid().ToString();
        var error = new InvalidOperationException("Database failure");
        _serviceMock.Setup(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>())).ThrowsAsync(error);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EmailDeliveryReportHandler.Handle(BuildCommand(messageId), _serviceMock.Object, _metrics, NullLogger.Instance));

        Assert.Same(error, exception);
        _serviceMock.Verify(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>()), Times.Once);
    }

    [Fact]
    public async Task Handle_UnhandledSystemEventType_ThrowsAndDoesNotEmitMetric()
    {
        // Arrange
        int measurementCount = 0;

        using var listener = CreateListener((_, _, _) => measurementCount++);

        // Build a valid EventGrid envelope but with a different event type that has no system event mapping
        var command = BuildCommandWithEventType("Microsoft.Communication.SMSDeliveryReportReceived");

        // Act & Assert
        await Assert.ThrowsAsync<InvalidDeliveryReportException>(() =>
            EmailDeliveryReportHandler.Handle(
                command,
                _serviceMock.Object,
                _metrics,
                NullLogger.Instance));

        Assert.Equal(0, measurementCount);
    }

    [Fact]
    public async Task Handle_ValidDeliveryReport_DelegatesUpdateToService()
    {
        // Arrange
        string messageId = Guid.NewGuid().ToString();
        var command = BuildCommand(messageId, status: "Delivered");

        EmailSendOperationResult? captured = null;
        _serviceMock
            .Setup(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>()))
            .Callback<EmailSendOperationResult>(r => captured = r)
            .Returns(Task.CompletedTask);

        // Act
        await EmailDeliveryReportHandler.Handle(
            command,
            _serviceMock.Object,
            _metrics,
            NullLogger.Instance);

        // Assert
        _serviceMock.Verify(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>()), Times.Once);
        Assert.NotNull(captured);
        Assert.Equal(Guid.Parse(messageId), captured!.NotificationId);
        Assert.Equal(messageId, captured.OperationId);
        Assert.Equal(EmailNotificationResultType.Delivered, captured.SendResult);
    }

    [Fact]
    public async Task Handle_NonSystemEventType_ThrowsAndDoesNotEmitMetric()
    {
        // Arrange — use a completely unknown event type that TryGetSystemEventData returns false for
        int measurementCount = 0;

        using var listener = CreateListener((_, _, _) => measurementCount++);

        var command = BuildCommandWithEventType("MyApp.CustomEvent");

        // Act & Assert
        await Assert.ThrowsAsync<InvalidDeliveryReportException>(() =>
            EmailDeliveryReportHandler.Handle(
                command,
                _serviceMock.Object,
                _metrics,
                NullLogger.Instance));

        Assert.Equal(0, measurementCount);
    }

    [Fact]
    public async Task Handle_NullStatus_ThrowsAndDoesNotEmitMetric()
    {
        // Arrange
        int measurementCount = 0;

        using var listener = CreateListener((_, _, _) => measurementCount++);

        var command = BuildCommandWithNoStatus(Guid.NewGuid().ToString());

        // Act & Assert
        await Assert.ThrowsAsync<InvalidDeliveryReportException>(() =>
            EmailDeliveryReportHandler.Handle(
                command,
                _serviceMock.Object,
                _metrics,
                NullLogger.Instance));

        Assert.Equal(0, measurementCount);
    }

    [Fact]
    public async Task Handle_NullStatus_ThrowsAndDoesNotUpdateService()
    {
        // Arrange
        var command = BuildCommandWithNoStatus(Guid.NewGuid().ToString());

        // Act & Assert
        await Assert.ThrowsAsync<InvalidDeliveryReportException>(() =>
            EmailDeliveryReportHandler.Handle(
                command,
                _serviceMock.Object,
                _metrics,
                NullLogger.Instance));

        _serviceMock.Verify(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>()), Times.Never);
    }

    private static EmailDeliveryReportCommand BuildCommand(
        string messageId,
        string status = "Delivered",
        string statusMessage = "OK",
        string? recipientMailServerHostName = null,
        string sender = "sender@example.com",
        string recipient = "recipient@example.com",
        Dictionary<string, object>? applicationProperties = null)
    {
        var eventGridEvent = new
        {
            id = Guid.NewGuid().ToString(),
            subject = $"sender/{sender}/message/{messageId}",
            data = new
            {
                sender,
                recipient,
                messageId,
                status,
                deliveryStatusDetails = new
                {
                    statusMessage,
                    recipientMailServerHostName = recipientMailServerHostName ?? string.Empty
                },
                deliveryAttemptTimeStamp = DateTime.UtcNow.ToString("o")
            },
            eventType = "Microsoft.Communication.EmailDeliveryReportReceived",
            dataVersion = "1.0",
            metadataVersion = "1",
            eventTime = DateTime.UtcNow.ToString("o")
        };

        string body = JsonSerializer.Serialize(eventGridEvent);
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString(body));

        if (applicationProperties is not null)
        {
            message = ServiceBusModelFactory.ServiceBusReceivedMessage(
                body: BinaryData.FromString(body),
                properties: applicationProperties);
        }

        return new EmailDeliveryReportCommand(message);
    }

    private static EmailDeliveryReportCommand BuildCommandWithEventType(string eventType)
    {
        var eventGridEvent = new
        {
            id = Guid.NewGuid().ToString(),
            subject = "sender/test@example.com/message/msg-001",
            data = new { },
            eventType,
            dataVersion = "1.0",
            metadataVersion = "1",
            eventTime = DateTime.UtcNow.ToString("o")
        };

        string body = JsonSerializer.Serialize(eventGridEvent);
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString(body));
        return new EmailDeliveryReportCommand(message);
    }

    private static EmailDeliveryReportCommand BuildCommandWithNoStatus(string messageId)
    {
        var eventGridEvent = new
        {
            id = Guid.NewGuid().ToString(),
            subject = $"sender/test@example.com/message/{messageId}",
            data = new
            {
                sender = "sender@example.com",
                recipient = "recipient@example.com",
                messageId,
                status = (string?)null, // Explicitly null status
                deliveryStatusDetails = new
                {
                    statusMessage = (string?)null,
                    recipientMailServerHostName = (string?)null
                },
                deliveryAttemptTimeStamp = DateTime.UtcNow.ToString("o")
            },
            eventType = "Microsoft.Communication.EmailDeliveryReportReceived",
            dataVersion = "1.0",
            metadataVersion = "1",
            eventTime = DateTime.UtcNow.ToString("o")
        };

        string body = JsonSerializer.Serialize(eventGridEvent);
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString(body));
        return new EmailDeliveryReportCommand(message);
    }

    private MeterListener CreateListener(
        Action<Instrument, long, ReadOnlySpan<KeyValuePair<string, object?>>> onMeasurement)
    {
        var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            // Match on this test's own Meter instance, not the meter name; other test classes
            // running in parallel create meters with the same name and would otherwise be counted.
            if (ReferenceEquals(instrument.Meter, _metrics.Meter))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            onMeasurement(instrument, value, tags));

        listener.Start();
        return listener;
    }
}
