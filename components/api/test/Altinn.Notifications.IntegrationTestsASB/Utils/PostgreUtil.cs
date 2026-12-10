using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Models.Notification;
using Altinn.Notifications.Core.Models.Orders;
using Altinn.Notifications.Core.Persistence;
using Altinn.Notifications.IntegrationTestsASB.Infrastructure;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;
using NpgsqlTypes;

namespace Altinn.Notifications.IntegrationTestsASB.Utils;

/// <summary>
/// Database utility methods for ASB integration tests.
/// Uses the factory's DI-resolved repositories and data source.
/// </summary>
public static class PostgreUtil
{
    /// <summary>
    /// Creates an order and email notification in the database, simulating the full cron job + consumer flow.
    /// </summary>
    public static async Task<(NotificationOrder Order, EmailNotification Notification)> PopulateDBWithOrderAndEmailNotification(
        IntegrationTestWebApplicationFactory factory,
        string? toAddress = null,
        DateTime? expiry = null)
    {
        (NotificationOrder order, EmailNotification notification) = TestdataUtil.GetOrderAndEmailNotification();

        if (toAddress != null)
        {
            notification.Recipient.ToAddress = toAddress;
        }

        using var scope = factory.Host.Services.CreateScope();
        var orderRepo = scope.ServiceProvider.GetRequiredService<IOrderRepository>();
        var dataSource = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();

        await orderRepo.Create(order);
        await using (NpgsqlCommand pgcom = dataSource.CreateCommand("UPDATE notifications.orders SET processedstatus = 'Processing'::orderprocessingstate, processed = CURRENT_TIMESTAMP WHERE alternateid = @orderId"))
        {
            pgcom.Parameters.AddWithValue("@orderId", order.Id);
            await pgcom.ExecuteNonQueryAsync();
        }

        try
        {
            await InsertEmailNotificationAsync(dataSource, order, notification, expiry ?? DateTime.UtcNow.AddDays(1));
        }
        catch
        {
            await using NpgsqlCommand cleanupCommand = dataSource.CreateCommand(
                "DELETE FROM notifications.orders WHERE alternateid = @orderId");
            cleanupCommand.Parameters.AddWithValue("@orderId", order.Id);
            await cleanupCommand.ExecuteNonQueryAsync();
            throw;
        }

        return (order, notification);
    }

    private static async Task InsertEmailNotificationAsync(NpgsqlDataSource dataSource, NotificationOrder order, EmailNotification notification, DateTime expiry)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        try
        {
            if (!order.InternalId.HasValue)
            {
                throw new InvalidOperationException($"Order {order.Id} has no internal database identifier.");
            }

            short sendingTimePolicy = (short)((order.EmailSendingTimePolicy ?? SendingTimePolicy.Anytime) == SendingTimePolicy.Daytime ? 2 : 1);

            await using NpgsqlCommand pgcom = new(
                "CALL notifications.insertemailnotification_v3($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",
                connection,
                transaction);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Bigint, order.InternalId.Value);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Uuid, notification.Id);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)notification.Recipient.OrganizationNumber ?? DBNull.Value);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)notification.Recipient.NationalIdentityNumber ?? DBNull.Value);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, notification.Recipient.ToAddress);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)notification.Recipient.CustomizedBody ?? DBNull.Value);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)notification.Recipient.CustomizedSubject ?? DBNull.Value);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, notification.SendResult.Result.ToString());
            pgcom.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, notification.SendResult.ResultTime);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, expiry);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Boolean, order.Type == OrderType.Composed);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Smallint, sendingTimePolicy);
            await pgcom.ExecuteNonQueryAsync();

            await using NpgsqlCommand statusCommand = new(
                "UPDATE notifications.orders SET processedstatus = 'Processed'::orderprocessingstate, processed = CURRENT_TIMESTAMP WHERE alternateid = @orderId",
                connection,
                transaction);
            statusCommand.Parameters.AddWithValue("@orderId", order.Id);
            await statusCommand.ExecuteNonQueryAsync();

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    private static async Task InsertSmsNotificationAsync(NpgsqlDataSource dataSource, NotificationOrder order, SmsNotification notification, DateTime expiry)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        try
        {
            if (!order.InternalId.HasValue)
            {
                throw new InvalidOperationException($"Order {order.Id} has no internal database identifier.");
            }

            short sendingTimePolicy = (short)((order.SmsSendingTimePolicy ?? SendingTimePolicy.Daytime) == SendingTimePolicy.Anytime ? 1 : 2);

            await using NpgsqlCommand pgcom = new(
                "CALL notifications.insertsmsnotification_v3($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",
                connection,
                transaction);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Bigint, order.InternalId.Value);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Uuid, notification.Id);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)notification.Recipient.OrganizationNumber ?? DBNull.Value);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)notification.Recipient.NationalIdentityNumber ?? DBNull.Value);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, notification.Recipient.MobileNumber);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)notification.Recipient.CustomizedBody ?? DBNull.Value);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, notification.SendResult.Result.ToString());
            pgcom.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, notification.SendResult.ResultTime);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, expiry);
            pgcom.Parameters.AddWithValue(NpgsqlDbType.Smallint, sendingTimePolicy);
            await pgcom.ExecuteNonQueryAsync();

            await using NpgsqlCommand statusCommand = new(
                "UPDATE notifications.orders SET processedstatus = 'Processed'::orderprocessingstate, processed = CURRENT_TIMESTAMP WHERE alternateid = @orderId",
                connection,
                transaction);
            statusCommand.Parameters.AddWithValue("@orderId", order.Id);
            await statusCommand.ExecuteNonQueryAsync();

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    /// <summary>
    /// Updates the send status of an email notification.
    /// </summary>
    public static async Task UpdateEmailSendStatus(
        IntegrationTestWebApplicationFactory factory,
        Guid notificationId,
        EmailNotificationResultType resultType,
        string? operationId = null)
    {
        using var scope = factory.Host.Services.CreateScope();
        var emailRepo = scope.ServiceProvider.GetRequiredService<IEmailNotificationRepository>();
        var unitOfWorkRepo = scope.ServiceProvider.GetRequiredService<IUnitOfWorkRepository>();
        var unitOfWork = await unitOfWorkRepo.StartUnitOfWork();
        try
        {
            await emailRepo.UpdateSendStatusAsync(unitOfWork, notificationId, resultType, operationId);
            await unitOfWorkRepo.CommitUnitOfWork(unitOfWork);
        }
        catch
        {
            await unitOfWorkRepo.RollbackUnitOfWork(unitOfWork);
            throw;
        }
    }

    /// <summary>
    /// Executes a raw SQL query against the test database.
    /// </summary>
    public static async Task RunSql(string connectionString, string sql, params NpgsqlParameter[] parameters)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);

        if (parameters.Length > 0)
        {
            cmd.Parameters.AddRange(parameters);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Executes a raw SQL query and returns a scalar value.
    /// </summary>
    public static async Task<T> RunSqlReturnOutput<T>(string connectionString, string sql, params NpgsqlParameter[] parameters)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);

        if (parameters.Length > 0)
        {
            cmd.Parameters.AddRange(parameters);
        }

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("Query returned no rows.");
        }

        if (await reader.IsDBNullAsync(0))
        {
            var type = typeof(T);
            bool isNullable = !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;

            if (!isNullable)
            {
                throw new InvalidOperationException(
                    $"Column 0 is NULL but T is non-nullable value type '{type.Name}'. " +
                    $"Use '{type.Name}?' if a NULL result is expected.");
            }

            return default!;
        }

        return await reader.GetFieldValueAsync<T>(0);
    }

    /// <summary>
    /// Creates an order and SMS notification in the database.
    /// </summary>
    public static async Task<(NotificationOrder Order, SmsNotification Notification)> PopulateDBWithOrderAndSmsNotification(
        IntegrationTestWebApplicationFactory factory,
        DateTime? expiry = null)
    {
        (NotificationOrder order, SmsNotification notification) = TestdataUtil.GetOrderAndSmsNotification();

        using var scope = factory.Host.Services.CreateScope();
        var orderRepo = scope.ServiceProvider.GetRequiredService<IOrderRepository>();
        var dataSource = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();

        await orderRepo.Create(order);
        await using (NpgsqlCommand pgcom = dataSource.CreateCommand("UPDATE notifications.orders SET processedstatus = 'Processing'::orderprocessingstate, processed = CURRENT_TIMESTAMP WHERE alternateid = @orderId"))
        {
            pgcom.Parameters.AddWithValue("@orderId", order.Id);
            await pgcom.ExecuteNonQueryAsync();
        }

        try
        {
            await InsertSmsNotificationAsync(dataSource, order, notification, expiry ?? DateTime.UtcNow.AddDays(1));
        }
        catch
        {
            await using NpgsqlCommand cleanupCommand = dataSource.CreateCommand(
                "DELETE FROM notifications.orders WHERE alternateid = @orderId");
            cleanupCommand.Parameters.AddWithValue("@orderId", order.Id);
            await cleanupCommand.ExecuteNonQueryAsync();
            throw;
        }

        return (order, notification);
    }

    /// <summary>
    /// Updates the send status of an SMS notification, simulating the SMS service having accepted the message.
    /// Sets the gateway reference so that the delivery report handler can find the notification.
    /// </summary>
    public static async Task UpdateSmsSendStatus(
        IntegrationTestWebApplicationFactory factory,
        Guid notificationId,
        SmsNotificationResultType resultType,
        string? gatewayReference = null)
    {
        using var scope = factory.Host.Services.CreateScope();
        var smsRepo = scope.ServiceProvider.GetRequiredService<ISmsNotificationRepository>();
        var unitOfWorkRepo = scope.ServiceProvider.GetRequiredService<IUnitOfWorkRepository>();
        var unitOfWork = await unitOfWorkRepo.StartUnitOfWork();
        try
        {
            await smsRepo.UpdateSendStatusAsync(unitOfWork, notificationId, resultType, gatewayReference);
            await unitOfWorkRepo.CommitUnitOfWork(unitOfWork);
        }
        catch
        {
            await unitOfWorkRepo.RollbackUnitOfWork(unitOfWork);
            throw;
        }
    }

    /// <summary>
    /// Looks up a dead delivery report by the operationId stored in the JSONB deliveryreport column.
    /// Used to verify <see cref="Altinn.Notifications.Shared.Commands.EmailSendResultCommand"/> payloads
    /// that were saved when an unrecognized SendResult was encountered.
    /// </summary>
    public static async Task<DeadDeliveryReportRow?> GetDeadDeliveryReportByOperationId(string connectionString, string operationId)
    {
        const string sql = """
            SELECT id, channel, reason, attemptcount, resolved, firstseen, lastattempt
            FROM notifications.deaddeliveryreports
            WHERE deliveryreport ->> 'operationId' = @operationId
            ORDER BY id DESC
            LIMIT 1
            """;

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("operationId", operationId);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? await ReadDeadDeliveryReportRow(reader) : null;
    }

    /// <summary>
    /// Looks up a dead delivery report by the gatewayReference stored in the JSONB deliveryreport column.
    /// </summary>
    public static async Task<DeadDeliveryReportRow?> GetDeadDeliveryReportByGatewayReference(string connectionString, string gatewayReference)
    {
        const string sql = """
            SELECT id, channel, reason, attemptcount, resolved, firstseen, lastattempt
            FROM notifications.deaddeliveryreports
            WHERE deliveryreport ->> 'gatewayReference' = @ref
            ORDER BY id DESC
            LIMIT 1
            """;

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("ref", gatewayReference);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? await ReadDeadDeliveryReportRow(reader) : null;
    }

    /// <summary>
    /// Looks up a dead delivery report by the messageId stored in the JSONB deliveryreport column.
    /// </summary>
    public static async Task<DeadDeliveryReportRow?> GetDeadDeliveryReportByMessageId(string connectionString, string messageId)
    {
        const string sql = """
            SELECT id, channel, reason, attemptcount, resolved, firstseen, lastattempt
            FROM notifications.deaddeliveryreports
            WHERE deliveryreport ->> 'messageId' = @messageId
            ORDER BY id DESC
            LIMIT 1
            """;

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("messageId", messageId);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? await ReadDeadDeliveryReportRow(reader) : null;
    }

    /// <summary>
    /// Looks up the most recent dead delivery report with the given reason.
    /// Useful when no natural key (gatewayReference, operationId) is available in the payload.
    /// </summary>
    public static async Task<DeadDeliveryReportRow?> GetLatestDeadDeliveryReportByReason(
        string connectionString,
        string reason,
        DeliveryReportChannel? channel = null)
    {
        const string sql = """
            SELECT id, channel, reason, attemptcount, resolved, firstseen, lastattempt
            FROM notifications.deaddeliveryreports
            WHERE reason = @reason
              AND (@channel IS NULL OR channel = @channel)
            ORDER BY id DESC
            LIMIT 1
            """;

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("reason", reason);
        cmd.Parameters.AddWithValue(
            "channel",
            channel.HasValue ? (object)(short)channel.Value : DBNull.Value);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? await ReadDeadDeliveryReportRow(reader) : null;
    }

    public static async Task<long> GetMaxDeadDeliveryReportId(string connectionString)
    {
        const string sql = "SELECT COALESCE(MAX(id), 0) FROM notifications.deaddeliveryreports";

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);
        return await cmd.ExecuteScalarAsync() is long id ? id : 0;
    }

    public static async Task<DeadDeliveryReportRow?> GetLatestDeadDeliveryReportByReasonAfterId(
        string connectionString,
        string reason,
        DeliveryReportChannel channel,
        long minimumId)
    {
        const string sql = """
            SELECT id, channel, reason, attemptcount, resolved, firstseen, lastattempt
            FROM notifications.deaddeliveryreports
            WHERE reason = @reason
              AND channel = @channel
              AND id > @minimumId
            ORDER BY id DESC
            LIMIT 1
            """;

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("reason", reason);
        cmd.Parameters.AddWithValue("channel", (short)channel);
        cmd.Parameters.AddWithValue("minimumId", minimumId);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? await ReadDeadDeliveryReportRow(reader) : null;
    }

    /// <summary>
    /// Deletes a dead delivery report by its primary key ID.
    /// </summary>
    public static async Task<bool> DeleteDeadDeliveryReportById(string connectionString, long id)
    {
        const string sql = """
            DELETE FROM notifications.deaddeliveryreports WHERE id = @id
            """;

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("id", id);

        var rowsAffected = await cmd.ExecuteNonQueryAsync();
        return rowsAffected > 0;
    }

    /// <summary>
    /// Returns the firstseen and lastattempt timestamps for a dead delivery report
    /// identified by its messageId.
    /// </summary>
    public static async Task<(DateTime FirstSeen, DateTime LastAttempt)?> GetDeadDeliveryReportTimestampsAsync(
        string connectionString,
        string messageId)
    {
        const string sql = """
            SELECT firstseen, lastattempt
            FROM notifications.deaddeliveryreports
            WHERE deliveryreport ->> 'messageId' = @messageId
            ORDER BY id DESC
            LIMIT 1
            """;

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("messageId", messageId);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return (
            FirstSeen: await reader.GetFieldValueAsync<DateTime>(0),
            LastAttempt: await reader.GetFieldValueAsync<DateTime>(1));
    }

    public static async Task<(DateTime FirstSeen, DateTime LastAttempt)?> GetDeadDeliveryReportTimestampsAsync(
        string connectionString,
        long id)
    {
        const string sql = """
            SELECT firstseen, lastattempt
            FROM notifications.deaddeliveryreports
            WHERE id = @id
            """;

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return (
            FirstSeen: await reader.GetFieldValueAsync<DateTime>(0),
            LastAttempt: await reader.GetFieldValueAsync<DateTime>(1));
    }

    private static async Task<DeadDeliveryReportRow> ReadDeadDeliveryReportRow(NpgsqlDataReader reader)
    {
        return new DeadDeliveryReportRow(
            Id: await reader.GetFieldValueAsync<long>(0),
            Channel: (DeliveryReportChannel)await reader.GetFieldValueAsync<short>(1),
            Reason: await reader.IsDBNullAsync(2) ? null : await reader.GetFieldValueAsync<string>(2),
            AttemptCount: await reader.GetFieldValueAsync<int>(3),
            Resolved: await reader.GetFieldValueAsync<bool>(4),
            FirstSeen: await reader.IsDBNullAsync(5) ? null : await reader.GetFieldValueAsync<DateTime>(5),
            LastAttempt: await reader.IsDBNullAsync(6) ? null : await reader.GetFieldValueAsync<DateTime>(6));
    }
}
