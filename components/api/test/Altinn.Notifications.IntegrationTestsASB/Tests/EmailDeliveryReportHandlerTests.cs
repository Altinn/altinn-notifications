using System.Text.Json;

using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Models.Notification;
using Altinn.Notifications.Core.Services.Interfaces;
using Altinn.Notifications.IntegrationTestsASB.Infrastructure;
using Altinn.Notifications.IntegrationTestsASB.Utils;
using Altinn.Notifications.Shared.TestInfrastructure.Utils;

using Azure.Messaging.ServiceBus;

using Moq;

using Npgsql;

using Xunit;

namespace Altinn.Notifications.IntegrationTestsASB.Tests;

[Collection(nameof(IntegrationTestContainersCollection))]
public class EmailDeliveryReportHandlerTests(IntegrationTestApiAsbContainersFixture fixture)
{
    private readonly IntegrationTestApiAsbContainersFixture _fixture = fixture;

    [Fact]
    public async Task EmailDeliveryReport_WhenNotificationExists_UpdatesStatusToDelivered()
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;

        // Arrange - A new report can arrive before an operation ID has been stored.
        var (_, notification) = await PostgreUtil.PopulateDBWithOrderAndEmailNotification(factory);
        string operationId = notification.Id.ToString();

        // Act - Send a raw EventGrid delivery report to the queue (simulates ACS + Event Grid)
        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;
        await _fixture.DrainQueueAsync(queueName);
        await SendDeliveryReportAsync(queueName, operationId, "Delivered");

        // Assert - Poll the database until the handler updates the status to "Delivered"
        var statusUpdated = await WaitForUtils.WaitForAsync(
            async () =>
            {
                var result = await PostgreUtil.RunSqlReturnOutput<string>(
                    _fixture.PostgresConnectionString,
                    "SELECT result FROM notifications.emailnotifications WHERE alternateid = $1",
                    new NpgsqlParameter { Value = notification.Id });
                return result == EmailNotificationResultType.Delivered.ToString();
            },
            maxAttempts: 20,
            delayMs: 500,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(statusUpdated, "Notification status should be updated to 'Delivered'");

        // Assert - Verify operationId is preserved
        var actualOperationId = await PostgreUtil.RunSqlReturnOutput<string>(
            _fixture.PostgresConnectionString,
            "SELECT operationid FROM notifications.emailnotifications WHERE alternateid = $1",
            new NpgsqlParameter { Value = notification.Id });
        Assert.Equal(operationId, actualOperationId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmailDeliveryReport_LegacyOperationId_UpdatesNotificationAndPersistsReport(bool guidOperationId)
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;
        var (order, notification) = await PostgreUtil.PopulateDBWithOrderAndEmailNotification(factory);
        string operationId = guidOperationId ? Guid.NewGuid().ToString() : $"legacy-{Guid.NewGuid()}";
        await PostgreUtil.UpdateEmailSendStatus(factory, notification.Id, EmailNotificationResultType.Succeeded, operationId);

        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;
        await _fixture.DrainQueueAsync(queueName);
        await SendDeliveryReportAsync(queueName, operationId, "Delivered");

        bool updated = await WaitForUtils.WaitForAsync(
            async () => await PostgreUtil.RunSqlReturnOutput<string>(
                _fixture.PostgresConnectionString,
                "SELECT result::text FROM notifications.emailnotifications WHERE alternateid = $1",
                new NpgsqlParameter { Value = notification.Id }) == "Delivered",
            maxAttempts: 20,
            delayMs: 500,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(updated, "The legacy report should update the notification by operation ID.");

        const string query = """
            SELECT result::text, operationid, deliveryreport ->> 'messageId', deliveryreport ->> 'status',
                   (SELECT count(*) FROM notifications.notificationlog WHERE notificationid = $1),
                   (SELECT count(*) FROM notifications.statusfeed s
                    JOIN notifications.orders o ON o._id = s.orderid WHERE o.alternateid = $2)
            FROM notifications.emailnotifications WHERE alternateid = $1
            """;
        await using var dataSource = NpgsqlDataSource.Create(_fixture.PostgresConnectionString);
        await using var command = dataSource.CreateCommand(query);
        command.Parameters.AddWithValue(notification.Id);
        command.Parameters.AddWithValue(order.Id);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Delivered", reader.GetString(0));
        Assert.Equal(operationId, reader.GetString(1));
        Assert.Equal(operationId, reader.GetString(2));
        Assert.Equal("Delivered", reader.GetString(3));
        Assert.Equal(1L, reader.GetInt64(4));
        Assert.Equal(1L, reader.GetInt64(5));
    }

    [Fact]
    public async Task EmailDeliveryReport_WhenNotificationNotFound_RetriesAndSavesDeadDeliveryReport()
    {
        string unmatchedOperationId = Guid.NewGuid().ToString();

        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;
        var policy = factory.WolverineSettings!.EmailDeliveryReportQueuePolicy;
        int expectedAttempts = 1 + policy.CooldownDelaysMs.Length + policy.ScheduleDelaysMs.Length;

        // The report contains an alternateId that does not match any notification.
        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;

        // Act - Send delivery report with an unknown alternateId
        await _fixture.DrainQueueAsync(queueName);
        await SendDeliveryReportAsync(queueName, unmatchedOperationId, "Delivered");

        // Assert - Poll the dead delivery reports table until the report appears after retries exhaust
        DeadDeliveryReportRow? deadReport = null;
        var deadReportFound = await WaitForUtils.WaitForAsync(
            async () =>
            {
                deadReport = await PostgreUtil.GetDeadDeliveryReportByMessageId(
                     _fixture.PostgresConnectionString,
                     unmatchedOperationId);
                return deadReport is not null;
            },
            maxAttempts: 40,
            delayMs: 500,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(deadReportFound, "Dead delivery report should be saved after retries are exhausted");
        Assert.Equal("RETRY_THRESHOLD_EXCEEDED", deadReport!.Reason);
        Assert.Equal(DeliveryReportChannel.AzureCommunicationServices, deadReport.Channel);
        Assert.Equal(expectedAttempts, deadReport.AttemptCount);
        Assert.False(deadReport.Resolved);

        // Assert - Queue should be empty (message was handled, not moved to DLQ)
        var queueEmpty = await ServiceBusTestUtils.WaitForEmptyAsync(
            _fixture.ServiceBusConnectionString,
            queueName,
            TimeSpan.FromSeconds(5));
        Assert.True(queueEmpty, "Queue should be empty — report is saved to dead delivery reports, not DLQ");

        // Assert - DLQ is empty
        var dlqEmpty = await ServiceBusTestUtils.WaitForDeadLetterEmptyAsync(
            _fixture.ServiceBusConnectionString,
            queueName,
            TimeSpan.FromSeconds(5));
        Assert.True(dlqEmpty, "Dead letter queue should be empty — NotificationNotFoundException should not trigger DLQ");

        Assert.Equal(expectedAttempts, deadReport.AttemptCount);
    }

    [Fact]
    public async Task EmailDeliveryReport_WhenNotificationExpired_SavesDeadDeliveryReportWithoutRetry()
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;

        // Arrange - Create notification and set its alternateId as the ACS operation ID
        // before expiring it. The SQL function blocks updates on expired notifications.
        var (_, notification) = await PostgreUtil.PopulateDBWithOrderAndEmailNotification(factory);
        string operationId = notification.Id.ToString();
        await PostgreUtil.UpdateEmailSendStatus(factory, notification.Id, EmailNotificationResultType.Succeeded, operationId);

        // Now expire the notification by backdating its expiry time
        await PostgreUtil.RunSql(
            _fixture.PostgresConnectionString,
            "UPDATE notifications.emailnotifications SET expirytime = now() - interval '1 minute' WHERE alternateid = $1",
            new NpgsqlParameter { Value = notification.Id });

        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;

        // Act - Send delivery report for the expired notification
        await SendDeliveryReportAsync(queueName, operationId, "Delivered");

        // Assert - Poll the dead delivery reports table until the report appears
        DeadDeliveryReportRow? deadReport = null;
        var deadReportFound = await WaitForUtils.WaitForAsync(
            async () =>
            {
                deadReport = await PostgreUtil.GetDeadDeliveryReportByMessageId(
                    _fixture.PostgresConnectionString,
                    operationId);
                return deadReport is not null;
            },
            maxAttempts: 20,
            delayMs: 500,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(deadReportFound, "Dead delivery report should be saved for expired notifications");
        Assert.Equal("NOTIFICATION_EXPIRED", deadReport!.Reason);
        Assert.Equal(DeliveryReportChannel.AzureCommunicationServices, deadReport.Channel);
        Assert.Equal(1, deadReport.AttemptCount);
        Assert.False(deadReport.Resolved);

        // Assert - Queue should be empty (message was handled, no retry)
        var queueEmpty = await ServiceBusTestUtils.WaitForEmptyAsync(
            _fixture.ServiceBusConnectionString,
            queueName,
            TimeSpan.FromSeconds(5));
        Assert.True(queueEmpty, "Queue should be empty — expired reports are not retried");

        Assert.Equal(1, deadReport.AttemptCount);
    }

    [Fact]
    public async Task EmailDeliveryReport_WhenDatabaseThrowsNpgsqlException_RetriesAndMovesToDeadLetterQueue()
    {
        // Arrange - Create mock service that simulates database errors
        int attemptCount = 0;
        var mockService = new Mock<IEmailNotificationService>();
        mockService.Setup(s => s.UpdateSendStatus(It.IsAny<EmailSendOperationResult>()))
            .Callback<EmailSendOperationResult>(_ => Interlocked.Increment(ref attemptCount))
            .ThrowsAsync(new NpgsqlException("Simulated database error"));

        _fixture.ResetInstalledMocks();
        _fixture.InstallService<IEmailNotificationService>(mockService.Object);
        var factory = _fixture.WebHost;
        var policy = factory.WolverineSettings!.EmailDeliveryReportQueuePolicy;
        int expectedAttempts = 1 + policy.CooldownDelaysMs.Length + policy.ScheduleDelaysMs.Length;
        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;
        string operationId = Guid.NewGuid().ToString();

        // Act - Send delivery report that will trigger NpgsqlException on every attempt
        await _fixture.DrainQueueAsync(queueName);
        await SendDeliveryReportAsync(queueName, operationId, "Delivered");

        // Assert - Wait for message to appear in dead letter queue after retries exhaust
        var deadLetterMessage = await ServiceBusTestUtils.WaitForDeadLetterMessageAsync(
            _fixture.ServiceBusConnectionString,
            queueName,
            TimeSpan.FromSeconds(30));
        Assert.NotNull(deadLetterMessage);

        // Assert - No dead delivery report should be written for this operation id
        var deadReport = await PostgreUtil.GetDeadDeliveryReportByMessageId(
            _fixture.PostgresConnectionString,
            operationId);
        Assert.Null(deadReport);

        // Assert - Verify the handler was called exactly as many times as the policy dictates
        Console.WriteLine($"[Test] Handler was called {attemptCount} times (expected {expectedAttempts})");
        Assert.Equal(expectedAttempts, attemptCount);
    }

    [Fact]
    public async Task EmailDeliveryReport_WhenNotificationExists_PersistsDeliveryReportJsonToDatabase()
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;

        // Arrange — use the notification alternateId as the ACS operation ID so the handler
        // resolves the report by alternateId, as it does in production.
        var (_, notification) = await PostgreUtil.PopulateDBWithOrderAndEmailNotification(factory);
        string operationId = notification.Id.ToString();
        await PostgreUtil.UpdateEmailSendStatus(factory, notification.Id, EmailNotificationResultType.Succeeded, operationId);

        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;

        // Act — send a delivery report through the queue (simulates ACS + Event Grid)
        await SendDeliveryReportAsync(queueName, operationId, "Delivered");

        // Assert — poll until the handler has written the delivery_report JSONB column
        string? persistedReport = null;
        var reportPersisted = await WaitForUtils.WaitForAsync(
            async () =>
            {
                persistedReport = await PostgreUtil.RunSqlReturnOutput<string?>(
                    _fixture.PostgresConnectionString,
                    "SELECT deliveryreport::text FROM notifications.emailnotifications WHERE alternateid = $1",
                    new NpgsqlParameter { Value = notification.Id });

                return persistedReport is not null;
            },
            maxAttempts: 20,
            delayMs: 500,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(reportPersisted, "The delivery_report column should be populated after the handler runs");
        Assert.NotNull(persistedReport);

        // Assert — the persisted JSON contains the expected messageId from the delivery report
        using var doc = JsonDocument.Parse(persistedReport!);
        Assert.Equal(operationId, doc.RootElement.GetProperty("messageId").GetString());
    }

    [Fact]
    public async Task EmailDeliveryReport_WhenMessageIdIsMissing_GoesToDeadLetterQueueWithoutRetry()
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;
        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;

        // Act - Send a delivery report where messageId is empty.
        // InvalidDeliveryReportException is not in the policy error chain, so the
        // message goes to the dead letter queue immediately without any retries.
        await _fixture.DrainQueueAsync(queueName);
        await SendDeliveryReportAsync(queueName, operationId: string.Empty, status: "Delivered");

        // Assert - Message should appear in DLQ immediately (no retries)
        var deadLetterMessage = await ServiceBusTestUtils.WaitForDeadLetterMessageAsync(
            _fixture.ServiceBusConnectionString,
            queueName,
            TimeSpan.FromSeconds(10));
        Assert.NotNull(deadLetterMessage);

        // Assert - No dead delivery report should be created for empty operation id
        var deadReport = await PostgreUtil.GetDeadDeliveryReportByMessageId(
            _fixture.PostgresConnectionString,
            string.Empty);
        Assert.Null(deadReport);
    }

    [Fact]
    public async Task EmailDeliveryReport_WhenStatusIsUnrecognized_GoesToDeadLetterQueueWithoutRetry()
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;
        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;

        // Act - Send a delivery report with a status value that cannot be parsed.
        // Utils.ParseDeliveryStatus throws ArgumentException, which the handler
        // re-throws as InvalidDeliveryReportException — not in the policy chain → DLQ.
        await _fixture.DrainQueueAsync(queueName);
        await SendDeliveryReportAsync(queueName, Guid.NewGuid().ToString(), status: "NotAValidAcsStatus");

        // Assert - Message should appear in DLQ immediately (no retries)
        var deadLetterMessage = await ServiceBusTestUtils.WaitForDeadLetterMessageAsync(
            _fixture.ServiceBusConnectionString,
            queueName,
            TimeSpan.FromSeconds(10));
        Assert.NotNull(deadLetterMessage);

        // Assert - No dead delivery report should be created for unrecognized status
        var deadReport = await PostgreUtil.GetDeadDeliveryReportByMessageId(
            _fixture.PostgresConnectionString,
            string.Empty);
        Assert.Null(deadReport);
    }

    [Fact]
    public async Task EmailDeliveryReport_WhenSystemEventTypeIsUnhandled_GoesToDeadLetterQueueWithoutRetry()
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;
        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;
        string marker = Guid.NewGuid().ToString("N");

        // Act - Send a recognised Azure system event type (BlobCreated) that is NOT
        // AcsEmailDeliveryReportReceivedEventData. The handler's switch hits the default
        // branch and throws InvalidDeliveryReportException → DLQ immediately.
        await _fixture.DrainQueueAsync(queueName);
        await SendRawEventGridEventAsync(
            queueName,
            eventType: "Microsoft.Storage.BlobCreated",
            data: new
            {
                api = "PutBlob",
                clientRequestId = Guid.NewGuid().ToString(),
                requestId = Guid.NewGuid().ToString(),
                eTag = "0x8D4BCC2E4835CD0",
                contentType = "text/plain",
                contentLength = 524288,
                blobType = "BlockBlob",
                url = $"https://example.blob.core.windows.net/testcontainer/{marker}",
                sequencer = "00000000000004420000000000028963"
            });

        // Assert - Message should appear in DLQ immediately (no retries)
        var deadLetterMessage = await ServiceBusTestUtils.WaitForDeadLetterMessageAsync(
            _fixture.ServiceBusConnectionString,
            queueName,
            TimeSpan.FromSeconds(10));
        Assert.NotNull(deadLetterMessage);

        // Assert - No dead delivery report should be saved for this event payload
        var matchingDeadReportCount = await PostgreUtil.RunSqlReturnOutput<long>(
            _fixture.PostgresConnectionString,
            "SELECT count(1) FROM notifications.deaddeliveryreports WHERE deliveryreport::text LIKE '%' || $1 || '%'",
            new NpgsqlParameter { Value = marker });
        Assert.Equal(0, matchingDeadReportCount);
    }

    [Fact]
    public async Task EmailDeliveryReport_WhenEventDataIsNotASystemEvent_GoesToDeadLetterQueueWithoutRetry()
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;
        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;

        // Act - Send an event with a custom (non-Azure-system) event type so that
        // TryGetSystemEventData returns false. The handler's else branch throws
        // InvalidDeliveryReportException → DLQ immediately.
        await _fixture.DrainQueueAsync(queueName);
        await SendRawEventGridEventAsync(
            queueName,
            eventType: "Custom.Notification.Event",
            data: new { someField = "someValue" });

        // Assert - Message should appear in DLQ immediately (no retries)
        var deadLetterMessage = await ServiceBusTestUtils.WaitForDeadLetterMessageAsync(
            _fixture.ServiceBusConnectionString,
            queueName,
            TimeSpan.FromSeconds(10));
        Assert.NotNull(deadLetterMessage);

        // Assert - no dead report should be written for this custom payload path
        var deadReport = await PostgreUtil.GetDeadDeliveryReportByMessageId(
            _fixture.PostgresConnectionString,
            string.Empty);
        Assert.Null(deadReport);
    }

    private async Task SendDeliveryReportAsync(string queueName, string operationId, string status)
    {
        var eventGridEvent = new
        {
            id = Guid.NewGuid().ToString(),
            topic = "/subscriptions/test/resourceGroups/test/providers/Microsoft.Communication/communicationServices/test",
            subject = $"sender/DoNotReply@altinn.no/message/{operationId}",
            data = new
            {
                sender = "DoNotReply@altinn.no",
                recipient = "recipient@example.com",
                messageId = operationId,
                status,
                deliveryStatusDetails = new { statusMessage = "OK" },
                deliveryAttemptTimeStamp = DateTime.UtcNow.ToString("o")
            },
            eventType = "Microsoft.Communication.EmailDeliveryReportReceived",
            dataVersion = "1.0",
            metadataVersion = "1",
            eventTime = DateTime.UtcNow.ToString("o")
        };

        string body = JsonSerializer.Serialize(eventGridEvent);

        await using var client = new ServiceBusClient(_fixture.ServiceBusConnectionString);
        await using var sender = client.CreateSender(queueName);
        await sender.SendMessageAsync(new ServiceBusMessage(body));
    }

    private async Task SendRawEventGridEventAsync(string queueName, string eventType, object data)
    {
        var eventGridEvent = new
        {
            id = Guid.NewGuid().ToString(),
            topic = "/subscriptions/test/resourceGroups/test/providers/Microsoft.EventGrid/topics/test",
            subject = "test/subject",
            data,
            eventType,
            dataVersion = "1.0",
            metadataVersion = "1",
            eventTime = DateTime.UtcNow.ToString("o")
        };

        string body = JsonSerializer.Serialize(eventGridEvent);

        await using var client = new ServiceBusClient(_fixture.ServiceBusConnectionString);
        await using var sender = client.CreateSender(queueName);
        await sender.SendMessageAsync(new ServiceBusMessage(body));
    }

    [Fact]
    public async Task EmailDeliveryReport_WhenRetriesExhausted_FirstSeenReflectsOriginalEnqueueTime_NotRetryTime()
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;
        string queueName = factory.WolverineSettings!.EmailDeliveryReportQueueName;
        string unmatchedOperationId = Guid.NewGuid().ToString();

        // Record the window around the original send — the ASB broker stamps EnqueuedTime here.
        // FirstSeen must stay anchored to this, not drift forward with each retry re-enqueue.
        var beforeSend = DateTime.UtcNow;
        await _fixture.DrainQueueAsync(queueName);
        await SendDeliveryReportAsync(queueName, unmatchedOperationId, "Delivered");
        var afterSend = DateTime.UtcNow;

        // Wait for all retries to exhaust and the dead delivery report to be written
        DeadDeliveryReportRow? deadReport = null;
        var deadReportFound = await WaitForUtils.WaitForAsync(
            async () =>
            {
                deadReport = await PostgreUtil.GetDeadDeliveryReportByMessageId(
                    _fixture.PostgresConnectionString,
                    unmatchedOperationId);
                return deadReport is not null;
            },
            maxAttempts: 40,
            delayMs: 500,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(deadReportFound, "Dead delivery report should be saved after retries are exhausted.");

        var timestamps = await PostgreUtil.GetDeadDeliveryReportTimestampsAsync(
            _fixture.PostgresConnectionString,
            deadReport!.Id);

        Assert.NotNull(timestamps);

        // FirstSeen must fall within the original send window — not shifted forward by retries
        var tolerance = TimeSpan.FromSeconds(5);
        Assert.True(
            timestamps.Value.FirstSeen >= beforeSend - tolerance &&
            timestamps.Value.FirstSeen <= afterSend + tolerance,
            $"FirstSeen ({timestamps.Value.FirstSeen:O}) should reflect the original enqueue time [{beforeSend:O} – {afterSend:O}], not a retry re-enqueue time.");

        // LastAttempt must be later than FirstSeen — proving retries occurred after original enqueue
        Assert.True(
            timestamps.Value.LastAttempt > timestamps.Value.FirstSeen,
            $"LastAttempt ({timestamps.Value.LastAttempt:O}) should be later than FirstSeen ({timestamps.Value.FirstSeen:O}). If equal, FirstSeen was incorrectly reset to the retry enqueue time.");
    }
}
