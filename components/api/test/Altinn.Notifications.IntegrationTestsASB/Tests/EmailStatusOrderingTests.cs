using System.Text.Json;

using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Services.Interfaces;
using Altinn.Notifications.Integrations.Telemetry;
using Altinn.Notifications.Integrations.Wolverine;
using Altinn.Notifications.Integrations.Wolverine.Handlers;
using Altinn.Notifications.IntegrationTestsASB.Infrastructure;
using Altinn.Notifications.IntegrationTestsASB.Utils;
using Altinn.Notifications.Shared.Commands;
using Altinn.Notifications.Shared.TestInfrastructure.Utils;

using Azure.Messaging.ServiceBus;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Npgsql;
using NpgsqlTypes;

using Xunit;

namespace Altinn.Notifications.IntegrationTestsASB.Tests;

[Collection(nameof(IntegrationTestContainersCollection))]
public class EmailStatusOrderingTests(IntegrationTestApiAsbContainersFixture fixture)
{
    private readonly IntegrationTestApiAsbContainersFixture _fixture = fixture;

    [Theory]
    [InlineData(true, "Delivered", "Succeeded", EmailNotificationResultType.Delivered)]
    [InlineData(false, "Delivered", "Succeeded", EmailNotificationResultType.Delivered)]
    [InlineData(true, "Bounced", "Succeeded", EmailNotificationResultType.Failed_Bounced)]
    [InlineData(false, "Bounced", "Succeeded", EmailNotificationResultType.Failed_Bounced)]
    [InlineData(true, "Delivered", "Failed", EmailNotificationResultType.Delivered)]
    [InlineData(true, "Delivered", "Failed_TransientError", EmailNotificationResultType.Delivered)]
    public async Task Handlers_RegardlessOfOrder_PreserveDeliveryStatusReportAndAttachmentSize(
        bool deliveryFirst,
        string deliveryStatus,
        string sendStatus,
        EmailNotificationResultType expectedStatus)
    {
        _fixture.ResetInstalledMocks();
        var factory = _fixture.WebHost;
        var (order, notification) = await PostgreUtil.PopulateDBWithOrderAndEmailNotification(factory);
        string operationId = notification.Id.ToString();
        const long attachmentSize = 123456;
        var sendCommand = new EmailSendResultCommand
        {
            NotificationId = notification.Id,
            OperationId = operationId,
            SendResult = sendStatus,
            TotalAttachmentSizeBytes = attachmentSize
        };
        var deliveryCommand = CreateDeliveryReport(operationId, deliveryStatus);
        using var scope = factory.Host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IEmailNotificationService>();
        using var metrics = new DeliveryReportMetrics();

        async Task HandleDeliveryAsync() => await EmailDeliveryReportHandler.Handle(deliveryCommand, service, metrics, NullLogger.Instance);
        async Task HandleSendAsync() => await EmailSendResultHandler.Handle(sendCommand, service, NullLogger.Instance);

        DateTime? deliveryResultTime = null;
        if (deliveryFirst)
        {
            await HandleDeliveryAsync();
            deliveryResultTime = await PostgreUtil.RunSqlReturnOutput<DateTime>(
                _fixture.PostgresConnectionString,
                "SELECT resulttime FROM notifications.emailnotifications WHERE alternateid = $1",
                new NpgsqlParameter { Value = notification.Id });
            await HandleSendAsync();
        }
        else
        {
            await HandleSendAsync();
            await HandleDeliveryAsync();
        }

        const string query = """
            SELECT result::text, deliveryreport ->> 'messageId', deliveryreport ->> 'status',
                   total_attachment_size_bytes, operationid, resulttime,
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
        Assert.Equal(expectedStatus.ToString(), reader.GetString(0));
        Assert.Equal(operationId, reader.GetString(1));
        Assert.Equal(deliveryStatus, reader.GetString(2));
        Assert.Equal(attachmentSize, reader.GetInt64(3));
        Assert.Equal(operationId, reader.GetString(4));
        if (deliveryResultTime.HasValue)
        {
            Assert.Equal(deliveryResultTime.Value, reader.GetDateTime(5));
        }

        Assert.Equal(1L, reader.GetInt64(6));
        Assert.Equal(1L, reader.GetInt64(7));
    }

    [Theory]
    [InlineData(EmailNotificationResultType.Succeeded)]
    [InlineData(EmailNotificationResultType.New)]
    public async Task UpdateEmailNotification_IntermediateAfterFinalWithoutReport_PreservesFinalStatus(EmailNotificationResultType laterStatus)
    {
        _fixture.ResetInstalledMocks();
        var (_, notification) = await PostgreUtil.PopulateDBWithOrderAndEmailNotification(_fixture.WebHost);
        await PostgreUtil.UpdateEmailSendStatus(_fixture.WebHost, notification.Id, EmailNotificationResultType.Failed);
        DateTime resultTime = await PostgreUtil.RunSqlReturnOutput<DateTime>(
            _fixture.PostgresConnectionString,
            "SELECT resulttime FROM notifications.emailnotifications WHERE alternateid = $1",
            new NpgsqlParameter { Value = notification.Id });

        await PostgreUtil.UpdateEmailSendStatus(_fixture.WebHost, notification.Id, laterStatus);

        const string query = """
            SELECT result::text, resulttime, deliveryreport IS NULL
            FROM notifications.emailnotifications WHERE alternateid = $1
            """;
        await using var dataSource = NpgsqlDataSource.Create(_fixture.PostgresConnectionString);
        await using var command = dataSource.CreateCommand(query);
        command.Parameters.AddWithValue(notification.Id);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Failed", reader.GetString(0));
        Assert.Equal(resultTime, reader.GetDateTime(1));
        Assert.True(reader.GetBoolean(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateEmailNotification_ConcurrentUpdates_RespectCommittedDeliveryReport(bool deliveryFirst)
    {
        _fixture.ResetInstalledMocks();
        var (_, notification) = await PostgreUtil.PopulateDBWithOrderAndEmailNotification(_fixture.WebHost);
        string operationId = notification.Id.ToString();
        await using var dataSource = NpgsqlDataSource.Create(_fixture.PostgresConnectionString);
        await using var first = await dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var second = await dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var firstTransaction = await first.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var secondTransaction = await second.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var firstCommand = CreateUpdateCommand(first, firstTransaction, notification.Id, operationId, deliveryFirst);
        await using var secondCommand = CreateUpdateCommand(second, secondTransaction, notification.Id, operationId, !deliveryFirst);

        Assert.True((bool)(await firstCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
        Task<object?> secondUpdate = secondCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        bool blocked = await WaitForUtils.WaitForAsync(
            async () => await PostgreUtil.RunSqlReturnOutput<bool>(
                _fixture.PostgresConnectionString,
                "SELECT cardinality(pg_blocking_pids($1)) > 0",
                new NpgsqlParameter { Value = second.ProcessID }),
            maxAttempts: 40,
            delayMs: 50,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(blocked, "The second update should wait for the first transaction's row lock.");

        await firstTransaction.CommitAsync(TestContext.Current.CancellationToken);
        bool secondStatusUpdated = (bool)(await secondUpdate)!;
        await secondTransaction.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(!deliveryFirst, secondStatusUpdated);

        const string query = """
            SELECT result::text, deliveryreport ->> 'status', total_attachment_size_bytes
            FROM notifications.emailnotifications WHERE alternateid = $1
            """;
        await using var command = dataSource.CreateCommand(query);
        command.Parameters.AddWithValue(notification.Id);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Delivered", reader.GetString(0));
        Assert.Equal("Delivered", reader.GetString(1));
        Assert.Equal(123456L, reader.GetInt64(2));
    }

    private static NpgsqlCommand CreateUpdateCommand(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid alternateId, string operationId, bool delivery)
    {
        var command = new NpgsqlCommand("SELECT was_updated FROM notifications.updateemailnotification_v4($1, $2, $3, $4, $5)", connection, transaction);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, delivery ? "Delivered" : "Succeeded");
        command.Parameters.AddWithValue(NpgsqlDbType.Text, operationId);
        command.Parameters.AddWithValue(NpgsqlDbType.Uuid, alternateId);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, delivery ? "{\"status\":\"Delivered\"}" : DBNull.Value);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, delivery ? DBNull.Value : 123456L);
        return command;
    }

    private static EmailDeliveryReportCommand CreateDeliveryReport(string messageId, string status)
    {
        var eventGridEvent = new
        {
            id = Guid.NewGuid().ToString(),
            subject = $"sender/sender@example.com/message/{messageId}",
            data = new
            {
                sender = "sender@example.com",
                recipient = "recipient@example.com",
                messageId,
                status,
                deliveryStatusDetails = new { statusMessage = "OK", recipientMailServerHostName = string.Empty },
                deliveryAttemptTimeStamp = DateTime.UtcNow.ToString("o")
            },
            eventType = "Microsoft.Communication.EmailDeliveryReportReceived",
            dataVersion = "1.0",
            metadataVersion = "1",
            eventTime = DateTime.UtcNow.ToString("o")
        };
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString(JsonSerializer.Serialize(eventGridEvent)));
        return new EmailDeliveryReportCommand(message);
    }
}
