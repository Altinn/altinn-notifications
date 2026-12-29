using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Models;
using Altinn.Notifications.Core.Models.Notification;
using Altinn.Notifications.Core.Models.NotificationLog;
using Altinn.Notifications.Core.Models.Orders;
using Altinn.Notifications.Core.Persistence;
using Altinn.Notifications.IntegrationTests.Infrastructure;
using Altinn.Notifications.Persistence.Extensions;
using Altinn.Notifications.Persistence.Repository;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;
using NpgsqlTypes;

namespace Altinn.Notifications.IntegrationTests.Utils;

public static class PostgreUtil
{
    // Cached dependencies — resolved once, reused for the entire test run.
    private static readonly Lazy<NpgsqlDataSource> _dataSource = new(() => ServiceUtil.GetSharedDataSource());

    private static readonly Lazy<NpgsqlDataSource> _adminDataSource = new(() => ServiceUtil.GetSharedAdminDataSource());

    private static readonly Lazy<OrderRepository> _orderRepo = new(() =>
        (OrderRepository)ServiceUtil.GetServices([typeof(IOrderRepository)]).First(s => s is OrderRepository));

    private static NpgsqlDataSource DataSource => _dataSource.Value;

    private static NpgsqlDataSource AdminDataSource => _adminDataSource.Value;

    private static OrderRepository OrderRepo => _orderRepo.Value;

    public static async Task SetProcessingStatus(Guid orderId, OrderProcessingStatus status)
    {
        await RunSql(
            "UPDATE notifications.orders SET processedstatus = @status::orderprocessingstate, processed = CURRENT_TIMESTAMP WHERE alternateid = @orderId",
            new NpgsqlParameter("@status", status.ToString()),
            new NpgsqlParameter("@orderId", orderId));
    }

    public static async Task InsertEmailNotification(EmailNotification notification, DateTime expiry)
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        await using NpgsqlCommand pgcom = new(
            """
            CALL notifications.insertemailnotification_v3(
                @orderid, @alternateid, @recipientorgno, @recipientnin, @toaddress,
                @customizedbody, @customizedsubject, @result, @resulttime, @expirytime,
                @iscomposed, @sendingtimepolicy)
            """,
            connection);

        await using NpgsqlCommand valueCommand = new(
            """
            SELECT _id,
                   CASE WHEN type = 'Composed'::notificationordertype THEN true ELSE false END,
                   CASE WHEN (notificationorder ->> 'EmailSendingTimePolicy')::int = 2 THEN 2 ELSE 1 END
            FROM notifications.orders
            WHERE alternateid = @orderAlternateId
            """,
            connection);
        valueCommand.Parameters.AddWithValue("@orderAlternateId", notification.OrderId);
        await using NpgsqlDataReader reader = await valueCommand.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException($"Order {notification.OrderId} not found");
        }

        pgcom.Parameters.AddWithValue("@orderid", reader.GetInt64(0));
        pgcom.Parameters.AddWithValue("@alternateid", notification.Id);
        pgcom.Parameters.AddWithValue("@recipientorgno", (object?)notification.Recipient.OrganizationNumber ?? DBNull.Value);
        pgcom.Parameters.AddWithValue("@recipientnin", (object?)notification.Recipient.NationalIdentityNumber ?? DBNull.Value);
        pgcom.Parameters.AddWithValue("@toaddress", notification.Recipient.ToAddress);
        pgcom.Parameters.AddWithValue("@customizedbody", (object?)notification.Recipient.CustomizedBody ?? DBNull.Value);
        pgcom.Parameters.AddWithValue("@customizedsubject", (object?)notification.Recipient.CustomizedSubject ?? DBNull.Value);
        pgcom.Parameters.AddWithValue("@result", notification.SendResult.Result.ToString());
        pgcom.Parameters.AddWithValue("@resulttime", notification.SendResult.ResultTime);
        pgcom.Parameters.AddWithValue("@expirytime", expiry);
        pgcom.Parameters.AddWithValue("@iscomposed", reader.GetBoolean(1));
        pgcom.Parameters.AddWithValue("@sendingtimepolicy", (short)reader.GetInt32(2));

        await reader.DisposeAsync();
        await pgcom.ExecuteNonQueryAsync();
    }

    public static async Task InsertSmsNotification(SmsNotification notification, DateTime expiry)
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        await using NpgsqlCommand pgcom = new(
            """
            CALL notifications.insertsmsnotification_v3(
                @orderid, @alternateid, @recipientorgno, @recipientnin, @mobilenumber,
                @customizedbody, @result, @resulttime, @expirytime, @sendingtimepolicy)
            """,
            connection);

        await using NpgsqlCommand valueCommand = new(
            """
            SELECT _id,
                   CASE WHEN COALESCE(notificationorder ->> 'sendingTimePolicy', notificationorder ->> 'SendingTimePolicy')::int = 1 THEN 1 ELSE 2 END
            FROM notifications.orders
            WHERE alternateid = @orderAlternateId
            """,
            connection);
        valueCommand.Parameters.AddWithValue("@orderAlternateId", notification.OrderId);
        await using NpgsqlDataReader reader = await valueCommand.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException($"Order {notification.OrderId} not found");
        }

        pgcom.Parameters.AddWithValue("@orderid", reader.GetInt64(0));
        pgcom.Parameters.AddWithValue("@alternateid", notification.Id);
        pgcom.Parameters.AddWithValue("@recipientorgno", (object?)notification.Recipient.OrganizationNumber ?? DBNull.Value);
        pgcom.Parameters.AddWithValue("@recipientnin", (object?)notification.Recipient.NationalIdentityNumber ?? DBNull.Value);
        pgcom.Parameters.AddWithValue("@mobilenumber", notification.Recipient.MobileNumber);
        pgcom.Parameters.AddWithValue("@customizedbody", (object?)notification.Recipient.CustomizedBody ?? DBNull.Value);
        pgcom.Parameters.AddWithValue("@result", notification.SendResult.Result.ToString());
        pgcom.Parameters.AddWithValue("@resulttime", notification.SendResult.ResultTime);
        pgcom.Parameters.AddWithValue("@expirytime", expiry);
        pgcom.Parameters.AddWithValue("@sendingtimepolicy", (short)reader.GetInt32(1));

        await reader.DisposeAsync();
        await pgcom.ExecuteNonQueryAsync();
    }

    public static async Task<Guid> PopulateDBWithEmailOrderAndReturnId(string? sendersReference = null)
    {
        var order = await PopulateDBWithEmailOrder(sendersReference);
        return order.Id;
    }

    public static async Task<Guid> PopulateDBWithSmsOrderAndReturnId(string? sendersReference = null)
    {
        var order = await PopulateDBWithSmsOrder(sendersReference);
        return order.Id;
    }

    public static async Task<NotificationOrder> PopulateDBWithEmailOrder(string? sendersReference = null)
    {
        var order = TestdataUtil.NotificationOrder_EmailTemplate_OneRecipient();
        order.Id = Guid.NewGuid();

        if (sendersReference != null)
        {
            order.SendersReference = sendersReference;
        }

        var persistedOrder = await OrderRepo.Create(order);
        return persistedOrder;
    }

    public static async Task DeleteOrdersByRefPrefix(string sendersRefPrefix)
    {
        if (string.IsNullOrWhiteSpace(sendersRefPrefix))
        {
            throw new ArgumentException("sendersRefPrefix must be non-empty.", nameof(sendersRefPrefix));
        }

        string sql = "DELETE FROM notifications.orders WHERE sendersreference LIKE @prefix;";

        await RunSql(sql, new NpgsqlParameter("@prefix", $"{sendersRefPrefix}%"));
    }

    public static async Task<NotificationOrder> PopulateDBWithSmsOrder(string? sendersReference = null)
    {
        var order = TestdataUtil.NotificationOrder_SmsTemplate_OneRecipient();
        order.Id = Guid.NewGuid();

        if (sendersReference != null)
        {
            order.SendersReference = sendersReference;
        }

        var persistedOrder = await OrderRepo.Create(order);
        return persistedOrder;
    }

    public static async Task<(NotificationOrder Order, EmailNotification EmailNotification)> PopulateDBWithOrderAndEmailNotification(string toAddress)
    {
        (NotificationOrder o, EmailNotification e) = TestdataUtil.GetOrderAndEmailNotification();
        e.Recipient.ToAddress = toAddress;

        await OrderRepo.Create(o);
        await SetProcessingStatus(o.Id, OrderProcessingStatus.Processing);
        await InsertEmailNotification(e, DateTime.UtcNow.AddDays(1));
        await SetProcessingStatus(o.Id, OrderProcessingStatus.Processed);
        return (o, e);
    }

    public static async Task<(NotificationOrder Order, EmailNotification EmailNotification)> PopulateDBWithOrderAndEmailNotification(
        string? sendersReference = null,
        bool simulateCronJob = false,
        bool simulateConsumers = false,
        SendingTimePolicy? emailSendingTimePolicy = null,
        SendingTimePolicy? smsSendingTimePolicy = null,
        EmailNotificationResultType? resultType = null)
    {
        (NotificationOrder o, EmailNotification e) = TestdataUtil.GetOrderAndEmailNotification(emailSendingTimePolicy, smsSendingTimePolicy);

        if (sendersReference != null)
        {
            o.SendersReference = sendersReference;
        }

        if (resultType.HasValue)
        {
            e.SendResult = new NotificationResult<EmailNotificationResultType>(resultType.Value, DateTime.UtcNow);
        }

        /*
         * Notes:
         * 1. When a new notification order is created in the database, its processing status is 'Registered'.
         * 2. When handling of a registered order begins, its processing status should be updated to 'Processing'.
         * 3. Once handling of a notification order in the 'Processing' state is done, its processing status should be updated to 'Processed'.
         */
        if (simulateCronJob && simulateConsumers)
        {
            await OrderRepo.Create(o);
            await SetProcessingStatus(o.Id, OrderProcessingStatus.Processing);
            await InsertEmailNotification(e, DateTime.UtcNow.AddDays(1));
            await SetProcessingStatus(o.Id, OrderProcessingStatus.Processed);
        }
        else if (simulateCronJob && !simulateConsumers)
        {
            await OrderRepo.Create(o);
            await SetProcessingStatus(o.Id, OrderProcessingStatus.Processing);
            await InsertEmailNotification(e, DateTime.UtcNow.AddDays(1));
        }
        else
        {
            await OrderRepo.Create(o);
            await InsertEmailNotification(e, DateTime.UtcNow.AddDays(1));
        }

        return (o, e);
    }

    public static async Task<NotificationOrder> PopulateDBWithOrderAndEmailNotificationReturnOrder(string? sendersReference = null)
    {
        (NotificationOrder o, EmailNotification e) = TestdataUtil.GetOrderAndEmailNotification();

        if (sendersReference != null)
        {
            o.SendersReference = sendersReference;
        }

        await OrderRepo.Create(o);
        await InsertEmailNotification(e, DateTime.UtcNow.AddDays(1));

        return o;
    }

    public static async Task<(NotificationOrder Order, SmsNotification SmsNotification)> PopulateDBWithOrderAndSmsNotification(string? sendersReference = null, SendingTimePolicy? sendingTimePolicy = null, bool simulateCronJob = false, bool simulateConsumers = false, bool forceSendersReferenceToBeNull = false, SmsNotificationResultType? resultType = null)
    {
        (NotificationOrder order, SmsNotification smsNotification) = TestdataUtil.GetOrderAndSmsNotification(sendingTimePolicy);

        if (sendersReference != null)
        {
            order.SendersReference = sendersReference;
        }

        if (forceSendersReferenceToBeNull)
        {
            // Force the senders reference to be null, even if a value is provided
            order.SendersReference = null;
        }

        if (resultType.HasValue)
        {
            smsNotification.SendResult = new NotificationResult<SmsNotificationResultType>(resultType.Value, DateTime.UtcNow.AddDays(-1));
        }

        /*
        * Notes:
        * 1. When a new notification order is created in the database, its processing status is 'Registered'.
        * 2. When handling of a registered order begins, its processing status should be updated to 'Processing'.
        * 3. Once handling of a notification order in the 'Processing' state is done, its processing status should be updated to 'Processed'.
        */
        if (simulateCronJob && simulateConsumers)
        {
            await OrderRepo.Create(order);
            await SetProcessingStatus(order.Id, OrderProcessingStatus.Processing);
            await InsertSmsNotification(smsNotification, DateTime.UtcNow.AddDays(1));
            await SetProcessingStatus(order.Id, OrderProcessingStatus.Processed);
        }
        else if (simulateCronJob && !simulateConsumers)
        {
            await OrderRepo.Create(order);
            await SetProcessingStatus(order.Id, OrderProcessingStatus.Processing);
            await InsertSmsNotification(smsNotification, DateTime.UtcNow.AddDays(1));
        }
        else
        {
            await OrderRepo.Create(order);
            await InsertSmsNotification(smsNotification, DateTime.UtcNow.AddDays(1));
        }

        return (order, smsNotification);
    }

    public static async Task<NotificationOrder> PopulateDBWithOrderAnd4Notifications(string orgName, DateTime? timestamp = null)
    {
        // Get test data for base order with one notification
        (NotificationOrder order, SmsNotification smsNotificationFirst) = TestdataUtil.GetOrderAndSmsNotification();
        order.Creator = new Core.Models.Creator(orgName);
        var timeStamp = timestamp ?? DateTime.UtcNow;
        order.RequestedSendTime = timeStamp;
        smsNotificationFirst.RequestedSendTime = timeStamp;
        smsNotificationFirst.SendResult = new(SmsNotificationResultType.Delivered, timeStamp);
        smsNotificationFirst.OrderId = order.Id;

        var smsNotificationSecond = new SmsNotification()
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            RequestedSendTime = timeStamp,
            Recipient = new()
            {
                MobileNumber = smsNotificationFirst.Recipient.MobileNumber,
            },
            SendResult = new(SmsNotificationResultType.Delivered, timeStamp)
        };

        var emailNotificationFirst = new EmailNotification()
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            RequestedSendTime = timeStamp,
            Recipient = new()
            {
                ToAddress = "noreply@altinn.no"
            },
            SendResult = new(EmailNotificationResultType.Delivered, timeStamp)
        };

        var emailNotificationSecond = new EmailNotification()
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            RequestedSendTime = timeStamp,
            Recipient = new()
            {
                ToAddress = "noreply@altinn.no"
            },
            SendResult = new(EmailNotificationResultType.Delivered, timeStamp),
        };

        await OrderRepo.Create(order);
        await SetProcessingStatus(order.Id, OrderProcessingStatus.Processing);
        await InsertSmsNotification(smsNotificationFirst, DateTime.UtcNow.AddDays(1));
        await InsertSmsNotification(smsNotificationSecond, DateTime.UtcNow.AddDays(1));
        await InsertEmailNotification(emailNotificationFirst, DateTime.UtcNow.AddDays(1));
        await InsertEmailNotification(emailNotificationSecond, DateTime.UtcNow.AddDays(1));

        await SetProcessingStatus(order.Id, OrderProcessingStatus.Processed);
        return order;
    }

    public static async Task RefreshMaterializedViews()
    {
        string sql = @"
            REFRESH MATERIALIZED VIEW notifications.email_metrics_recent_v2;
            REFRESH MATERIALIZED VIEW notifications.sms_metrics_recent_v2;";
        await using NpgsqlCommand pgcom = AdminDataSource.CreateCommand(sql);
        await pgcom.ExecuteNonQueryAsync();
    }

    public static async Task DeleteOrderFromDb(string sendersRef)
    {
        string sql = "DELETE FROM notifications.orders WHERE sendersreference = @sendersRef";

        await ExecuteWithDeadlockRetryAsync(async () =>
        {
            await using NpgsqlCommand pgcom = DataSource.CreateCommand(sql);
            pgcom.Parameters.AddWithValue("@sendersRef", sendersRef);
            await pgcom.ExecuteNonQueryAsync();
        });
    }

    public static async Task DeleteOrderFromDb(Guid id)
    {
        string sql = "DELETE FROM notifications.orders WHERE alternateid = @id";

        await ExecuteWithDeadlockRetryAsync(async () =>
        {
            await using NpgsqlCommand pgcom = DataSource.CreateCommand(sql);
            pgcom.Parameters.AddWithValue("id", id);
            await pgcom.ExecuteNonQueryAsync();
        });
    }

    /// <summary>
    /// Retries <paramref name="action"/> up to 3 times when a PostgreSQL deadlock (40P01) is detected,
    /// with a short back-off between attempts. PostgreSQL expects callers to retry on deadlock.
    /// </summary>
    private static async Task ExecuteWithDeadlockRetryAsync(Func<Task> action, int maxAttempts = 3)
    {
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (Npgsql.PostgresException ex) when (ex.SqlState == "40P01" && attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
            }
            catch (Npgsql.PostgresException ex) when (ex.SqlState == "40P01")
            {
                throw;
            }
        }
    }

    public static async Task<int> SelectStatusFeedEntryCount(Guid id)
    {
        var sql = @$"SELECT COUNT(*) FROM notifications.statusfeed s
                     INNER JOIN notifications.orders o ON o._id = s.orderid
                     WHERE o.alternateid = '{id}'";
        var result = await PostgreUtil.RunSqlReturnOutput<int>(sql);

        return result;
    }

    public static async Task DeleteStatusFeedFromDb(string sendersRef)
    {
        string sql = @"DELETE FROM notifications.statusfeed s
                       USING notifications.orders o
                       WHERE s.orderid = o._id AND o.sendersreference = @sendersRef;";
        await using NpgsqlCommand pgcom = DataSource.CreateCommand(sql);
        pgcom.Parameters.AddWithValue("sendersRef", sendersRef);
        await pgcom.ExecuteNonQueryAsync();
    }

    public static async Task DeleteStatusFeedFromDb(Guid id)
    {
        string sql = @"DELETE FROM notifications.statusfeed s
                       USING notifications.orders o
                       WHERE s.orderid = o._id AND o.alternateid = @id";
        await using NpgsqlCommand pgcom = DataSource.CreateCommand(sql);
        pgcom.Parameters.AddWithValue("id", id);
        await pgcom.ExecuteNonQueryAsync();
    }

    public static async Task UpdateResultAndExpiryTimeNotification<T>(T notification, string timeInterval)
        where T : class
    {
        string sql = string.Empty;
        Guid notificationId;

        if (typeof(T) == typeof(EmailNotification))
        {
            var emailNotification = notification as EmailNotification;
            notificationId = emailNotification!.Id;
            sql = $@"
                UPDATE notifications.emailnotifications 
                SET result = 'Succeeded', 
                    expirytime = NOW() - INTERVAL '{timeInterval}' 
                WHERE alternateid = @id;";
        }
        else if (typeof(T) == typeof(SmsNotification))
        {
            var smsNotification = notification as SmsNotification;
            notificationId = smsNotification!.Id;
            sql = $@"
                UPDATE notifications.smsnotifications 
                SET result = 'Accepted', 
                    expirytime = NOW() - INTERVAL '{timeInterval}' 
                WHERE alternateid = @id;";
        }
        else
        {
            throw new ArgumentException("Type T must be either EmailNotification or SmsNotification");
        }

        await RunSql(
            sql,
            new NpgsqlParameter("@id", notificationId));
    }

    /// <summary>
    /// Reads the current time from the database clock.
    /// Use it as the reference when asserting on timestamps the database sets itself (now(), CURRENT_TIMESTAMP),
    /// since the clock of the test process can be slightly ahead of the database clock.
    /// </summary>
    public static async Task<DateTime> GetDatabaseUtcNow()
    {
        return await RunSqlReturnOutput<DateTime>("SELECT clock_timestamp()");
    }

    public static async Task<T> RunSqlReturnOutput<T>(string query)
    {
        await using NpgsqlCommand pgcom = DataSource.CreateCommand(query);

        await using NpgsqlDataReader reader = await pgcom.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("SQL scalar query returned no row.");
        }

        T result = reader.GetValue<T>(0);
        return result;
    }

    public static async Task<T> RunSqlReturnOutput<T>(string query, params NpgsqlParameter[] parameters)
    {
        await using NpgsqlCommand pgcom = DataSource.CreateCommand(query);

        if (parameters.Length > 0)
        {
            pgcom.Parameters.AddRange(parameters);
        }

        await using NpgsqlDataReader reader = await pgcom.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("SQL scalar query returned no row.");
        }

        T result = reader.GetValue<T>(0);
        return result;
    }

    public static async Task<T> RunSqlReturnOutput<T>(
        string query,
        CancellationToken cancellationToken,
        params NpgsqlParameter[] parameters)
    {
        await using NpgsqlCommand pgcom = DataSource.CreateCommand(query);

        if (parameters.Length > 0)
        {
            pgcom.Parameters.AddRange(parameters);
        }

        await using NpgsqlDataReader reader = await pgcom.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("SQL scalar query returned no row.");
        }

        T result = reader.GetValue<T>(0);
        return result;
    }

    public static async Task<string?> GetStatusFeedOrderStatusJson(Guid orderId)
    {
        var sql = @"SELECT s.orderstatus::text 
                    FROM notifications.statusfeed s
                    INNER JOIN notifications.orders o ON o._id = s.orderid
                    WHERE o.alternateid = @orderId
                    LIMIT 1";

        await using NpgsqlCommand pgcom = DataSource.CreateCommand(sql);
        pgcom.Parameters.AddWithValue("orderId", orderId);

        var result = await pgcom.ExecuteScalarAsync();
        return result?.ToString();
    }

    public static async Task<int> RunSql(string query)
    {
        await using NpgsqlCommand pgcom = DataSource.CreateCommand(query);
        return await pgcom.ExecuteNonQueryAsync();
    }

    public static async Task<int> RunSql(string query, params NpgsqlParameter[] parameters)
    {
        await using NpgsqlCommand pgcom = DataSource.CreateCommand(query);

        if (parameters.Length > 0)
        {
            pgcom.Parameters.AddRange(parameters);
        }

        return await pgcom.ExecuteNonQueryAsync();
    }

    public static async Task InsertServiceOwnerSender(string serviceOwner, string addressTypeName, string senderAddress)
    {
        await RunSql(
            "INSERT INTO notifications.serviceowner (serviceowner, addresstypeid, senderaddress) SELECT @owner, id, @address FROM notifications.senderaddresstype WHERE name = @type",
            new NpgsqlParameter("@owner", serviceOwner),
            new NpgsqlParameter("@address", senderAddress),
            new NpgsqlParameter("@type", addressTypeName));
    }

    public static Task<long?> GetDeadDeliveryReportIdFromOperationId(string operationId)
        => GetDeadDeliveryReportIdByJsonField("operationId", operationId);

    public static Task<long?> GetDeadDeliveryReportIdFromGatewayReference(string gatewayReference)
        => GetDeadDeliveryReportIdByJsonField("gatewayReference", gatewayReference);

    public static async Task UpdateNotificationCustomizedContent<T>(Guid notificationId, string? customizedSubject, string customizedBody)
        where T : class
    {
        string updateSql;

        if (typeof(T) == typeof(EmailNotification))
        {
            updateSql = @"
                    UPDATE notifications.emailnotifications 
                    SET customizedsubject = @customizedSubject, 
                        customizedbody = @customizedBody
                    WHERE alternateid = @notificationId";

            await RunSql(
                updateSql,
                new NpgsqlParameter("@notificationId", notificationId),
                new NpgsqlParameter("@customizedSubject", customizedSubject ?? (object)DBNull.Value),
                new NpgsqlParameter("@customizedBody", customizedBody));
        }
        else if (typeof(T) == typeof(SmsNotification))
        {
            updateSql = @"
                    UPDATE notifications.smsnotifications 
                    SET customizedbody = @customizedBody
                    WHERE alternateid = @notificationId";

            await RunSql(
                updateSql,
                new NpgsqlParameter("@notificationId", notificationId),
                new NpgsqlParameter("@customizedBody", customizedBody));
        }
        else
        {
            throw new ArgumentException("Type T must be either EmailNotification or SmsNotification");
        }
    }

    public static async Task UpdateNotificationResult<T>(Guid orderId, string result)
        where T : class
    {
        if (typeof(T) == typeof(SmsNotification))
        {
            string sql = @"
                UPDATE notifications.smsnotifications 
                SET result = @result::smsnotificationresulttype 
                WHERE _orderid = (SELECT _id FROM notifications.orders WHERE alternateid = @orderId)";
            await RunSql(
                sql,
                new NpgsqlParameter("@result", result),
                new NpgsqlParameter("@orderId", orderId));
        }
        else if (typeof(T) == typeof(EmailNotification))
        {
            string sql = @"
                UPDATE notifications.emailnotifications 
                SET result = @result::emailnotificationresulttype 
                WHERE _orderid = (SELECT _id FROM notifications.orders WHERE alternateid = @orderId)";
            await RunSql(
                sql,
                new NpgsqlParameter("@result", result),
                new NpgsqlParameter("@orderId", orderId));
        }
        else
        {
            throw new ArgumentException("Type T must be either EmailNotification or SmsNotification");
        }
    }

    private static async Task<long?> GetDeadDeliveryReportIdByJsonField(string fieldName, string fieldValue)
    {
        // Validate fieldName to prevent SQL injection
        var allowedFields = new HashSet<string> { "operationId", "gatewayReference" };
        if (!allowedFields.Contains(fieldName))
        {
            throw new ArgumentException($"Invalid field name: {fieldName}. Allowed fields: {string.Join(", ", allowedFields)}", nameof(fieldName));
        }

        var query = $@"SELECT id FROM notifications.deaddeliveryreports WHERE deliveryreport ->> '{fieldName}' = @fieldValue";

        await using NpgsqlCommand pgcom = DataSource.CreateCommand(query);
        pgcom.Parameters.AddWithValue("@fieldValue", fieldValue);

        await using NpgsqlDataReader reader = await pgcom.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return await reader.GetFieldValueAsync<long>(0);
    }

    /// <summary>
    /// Deletes orders from the database by their alternate IDs.
    /// </summary>
    /// <param name="orderIds">Collection of order alternate IDs to delete.</param>
    public static async Task DeleteOrdersByAlternateIds(IEnumerable<Guid> orderIds)
    {
        if (orderIds is null || !orderIds.Any())
        {
            return;
        }

        string deleteSql = @"DELETE from notifications.orders o where o.alternateid = ANY(@orderIds)";
        await RunSql(deleteSql, new NpgsqlParameter("orderIds", orderIds.ToArray()));
    }

    /// <summary>
    /// Deletes order chain entries from the database by their order chain IDs.
    /// </summary>
    /// <param name="orderChainIds">Collection of order chain IDs to delete.</param>
    public static async Task DeleteOrdersChainByOrderIds(IEnumerable<Guid> orderChainIds)
    {
        if (orderChainIds is null || !orderChainIds.Any())
        {
            return;
        }

        string deleteSql = @"DELETE FROM notifications.orderschain WHERE orderid = ANY(@orderChainIds)";
        await RunSql(deleteSql, new NpgsqlParameter("orderChainIds", orderChainIds.ToArray()));
    }

    /// <summary>
    /// Deletes notification log entries from the database for the given shipment ID.
    /// </summary>
    public static async Task DeleteNotificationLogFromDb(Guid shipmentId)
    {
        string sql = @"DELETE FROM notifications.notificationlog WHERE shipmentid = @shipmentId";
        await RunSql(sql, new NpgsqlParameter("shipmentId", shipmentId));
    }

    /// <summary>
    /// Returns the number of notification log rows for the given shipment ID.
    /// </summary>
    public static async Task<int> SelectNotificationLogEntryCount(Guid shipmentId)
    {
        var sql = @$"SELECT COUNT(*) FROM notifications.notificationlog WHERE shipmentid = '{shipmentId}'";
        return await RunSqlReturnOutput<int>(sql);
    }

    /// <summary>
    /// Inserts an orderschain row with Dialogporten identifiers and an email order linked to it,
    /// then inserts a delivered email notification. Intended for NotificationLogRepository tests.
    /// </summary>
    /// <returns>The order alternate ID (shipment ID) and the order chain ID.</returns>
    public static async Task<(Guid OrderId, Guid OrderChainId)> PopulateDBWithChainedOrderAndEmailNotification(
        Guid dialogId,
        string transmissionId,
        string toAddress = "log-test@example.com",
        string? operationId = null,
        string creatorName = "ttd",
        string resourceId = "ttd-resource")
    {
        var orderId = Guid.NewGuid();
        var orderChainId = Guid.NewGuid();
        var notificationId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        var orderChainJson = $$"""
            {
                "orderId": "{{orderId}}",
                "idempotencyId": "test-{{orderChainId}}",
                "DialogportenAssociation": {
                    "DialogId": "{{dialogId}}",
                    "TransmissionId": "{{transmissionId}}"
                }
            }
            """;

        const string insertChainSql = """
        SELECT notifications.insertorderchain_v2(
            @orderChainId,
            @idempotencyId,
            @creatorName,
            @created,
            @orderChain::jsonb
        )
        """;

        const string insertOrderSql = """
        SELECT notifications.insertorder_v4(
            @alternateid,
            @creatorname,
            @sendersreference,
            @created,
            @requestedsendtime,
            @notificationorder::jsonb,
            @type,
            @processingstatus,
            @orderchainid
        )
        """;

        const string insertEmailSql = """
        CALL notifications.insertemailnotification_v3(
            @orderid,
            @alternateid,
            @recipientorgno,
            @recipientnin,
            @toaddress,
            @customizedbody,
            @customizedsubject,
            @result,
            @resulttime,
            @expirytime,
            @iscomposed,
            @sendingtimepolicy
        )
        """;

        const string updateEmailSql = """
        SELECT notifications.updateemailnotification_v4(
            @result,
            @operationid,
            @alternateid,
            NULL::jsonb,
            @totalattachmentsizebytes
        )
        """;

        var notificationOrderJson = $$"""
            {
                "Id": "{{orderId}}",
                "ResourceId": "{{resourceId}}",
                "Creator": {"ShortName": "{{creatorName}}"},
                "Created": "{{now:O}}",
                "RequestedSendTime": "{{now:O}}",
                "NotificationChannel": "email",
                "Type": 0,
                "Templates": [],
                "Recipients": []
            }
            """;

        long chainDbId;
        long orderDbId;
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        try
        {
            await using (NpgsqlCommand cmd = new(insertChainSql, connection, transaction))
            {
                cmd.Parameters.AddWithValue("@orderChainId", orderChainId);
                cmd.Parameters.AddWithValue("@idempotencyId", $"test-{orderChainId}");
                cmd.Parameters.AddWithValue("@creatorName", creatorName);
                cmd.Parameters.AddWithValue("@created", NpgsqlTypes.NpgsqlDbType.TimestampTz, now);
                cmd.Parameters.AddWithValue("@orderChain", orderChainJson);
                chainDbId = (long)(await cmd.ExecuteScalarAsync())!;
            }

            await using (NpgsqlCommand cmd = new(insertOrderSql, connection, transaction))
            {
                cmd.Parameters.AddWithValue("@alternateid", NpgsqlTypes.NpgsqlDbType.Uuid, orderId);
                cmd.Parameters.AddWithValue("@creatorname", NpgsqlTypes.NpgsqlDbType.Text, creatorName);
                cmd.Parameters.AddWithValue("@sendersreference", DBNull.Value);
                cmd.Parameters.AddWithValue("@created", NpgsqlTypes.NpgsqlDbType.TimestampTz, now);
                cmd.Parameters.AddWithValue("@requestedsendtime", NpgsqlTypes.NpgsqlDbType.TimestampTz, now);
                cmd.Parameters.AddWithValue("@notificationorder", notificationOrderJson);
                cmd.Parameters.AddWithValue("@type", NpgsqlTypes.NpgsqlDbType.Text, "Notification");
                cmd.Parameters.AddWithValue("@processingstatus", NpgsqlTypes.NpgsqlDbType.Text, "Processing");
                cmd.Parameters.AddWithValue("@orderchainid", NpgsqlTypes.NpgsqlDbType.Bigint, chainDbId);
                orderDbId = (long)(await cmd.ExecuteScalarAsync())!;
            }

            await using (NpgsqlCommand cmd = new(insertEmailSql, connection, transaction))
            {
                cmd.Parameters.AddWithValue("@orderid", NpgsqlTypes.NpgsqlDbType.Bigint, orderDbId);
                cmd.Parameters.AddWithValue("@alternateid", NpgsqlTypes.NpgsqlDbType.Uuid, notificationId);
                cmd.Parameters.AddWithValue("@recipientorgno", DBNull.Value);
                cmd.Parameters.AddWithValue("@recipientnin", DBNull.Value);
                cmd.Parameters.AddWithValue("@toaddress", NpgsqlTypes.NpgsqlDbType.Text, toAddress);
                cmd.Parameters.AddWithValue("@customizedbody", DBNull.Value);
                cmd.Parameters.AddWithValue("@customizedsubject", DBNull.Value);
                cmd.Parameters.AddWithValue("@result", NpgsqlTypes.NpgsqlDbType.Text, "New");
                cmd.Parameters.AddWithValue("@resulttime", NpgsqlTypes.NpgsqlDbType.TimestampTz, now);
                cmd.Parameters.AddWithValue("@expirytime", NpgsqlTypes.NpgsqlDbType.TimestampTz, now.AddDays(1));
                cmd.Parameters.AddWithValue("@iscomposed", NpgsqlTypes.NpgsqlDbType.Boolean, false);
                cmd.Parameters.AddWithValue("@sendingtimepolicy", NpgsqlTypes.NpgsqlDbType.Smallint, (short)1);
                await cmd.ExecuteNonQueryAsync();
            }

            await using (NpgsqlCommand cmd = new(updateEmailSql, connection, transaction))
            {
                cmd.Parameters.AddWithValue("@result", NpgsqlTypes.NpgsqlDbType.Text, "Delivered");
                cmd.Parameters.AddWithValue("@operationid", NpgsqlTypes.NpgsqlDbType.Text, operationId ?? $"op-id-test-{Guid.NewGuid()}");
                cmd.Parameters.AddWithValue("@alternateid", NpgsqlTypes.NpgsqlDbType.Uuid, notificationId);
                cmd.Parameters.AddWithValue("@totalattachmentsizebytes", NpgsqlTypes.NpgsqlDbType.Bigint, 0L);
                await cmd.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }

        return (orderId, orderChainId);
    }

    /// <summary>
    /// Inserts an orderschain row with Dialogporten identifiers and an SMS order linked to it,
    /// then inserts a delivered SMS notification. Intended for NotificationLogRepository tests.
    /// </summary>
    /// <returns>
    /// A tuple containing:
    /// <list type="bullet">
    /// <item><description><c>OrderId</c>: The alternate ID of the SMS order (shipment ID).</description></item>
    /// <item><description><c>OrderChainId</c>: The alternate ID (UUID) of the inserted order chain.</description></item>
    /// </list>
    /// </returns>
    public static async Task<(Guid OrderId, Guid OrderChainId)> PopulateDBWithChainedOrderAndSmsNotification(
        Guid dialogId,
        string transmissionId,
        string mobileNumber = "+4799999999",
        string? gatewayReference = null,
        string creatorName = "ttd",
        string resourceId = "ttd-resource")
    {
        var orderId = Guid.NewGuid();
        var orderChainId = Guid.NewGuid();
        var notificationId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        var orderChainJson = $$"""
            {
                "orderId": "{{orderId}}",
                "idempotencyId": "test-{{orderChainId}}",
                "DialogportenAssociation": {
                    "DialogId": "{{dialogId}}",
                    "TransmissionId": "{{transmissionId}}"
                }
            }
            """;

        const string insertChainSql = """
        SELECT notifications.insertorderchain_v2(
            @orderChainId,
            @idempotencyId,
            @creatorName,
            @created,
            @orderChain::jsonb
        )
        """;

        const string insertOrderSql = """
        SELECT notifications.insertorder_v4(
            @alternateid,
            @creatorname,
            @sendersreference,
            @created,
            @requestedsendtime,
            @notificationorder::jsonb,
            @type,
            @processingstatus,
            @orderchainid
        )
        """;

        const string insertSmsSql = """
        CALL notifications.insertsmsnotification_v3(
            @orderid,
            @alternateid,
            @recipientorgno,
            @recipientnin,
            @mobilenumber,
            @customizedbody,
            @result,
            @resulttime,
            @expirytime,
            @sendingtimepolicy
        )
        """;

        const string updateSmsSql = """
        SELECT notifications.updatesmsnotification_v3(
            @result,
            @gatewayreference,
            @alternateid,
            NULL::jsonb
        )
        """;

        var notificationOrderJson = $$"""
            {
                "Id": "{{orderId}}",
                "ResourceId": "{{resourceId}}",
                "Creator": {"ShortName": "{{creatorName}}"},
                "Created": "{{now:O}}",
                "RequestedSendTime": "{{now:O}}",
                "NotificationChannel": "sms",
                "Type": 0,
                "Templates": [],
                "Recipients": []
            }
            """;

        long chainDbId;
        long orderDbId;
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        try
        {
            await using (NpgsqlCommand cmd = new(insertChainSql, connection, transaction))
            {
                cmd.Parameters.AddWithValue("@orderChainId", orderChainId);
                cmd.Parameters.AddWithValue("@idempotencyId", $"test-{orderChainId}");
                cmd.Parameters.AddWithValue("@creatorName", creatorName);
                cmd.Parameters.AddWithValue("@created", NpgsqlTypes.NpgsqlDbType.TimestampTz, now);
                cmd.Parameters.AddWithValue("@orderChain", orderChainJson);
                chainDbId = (long)(await cmd.ExecuteScalarAsync())!;
            }

            await using (NpgsqlCommand cmd = new(insertOrderSql, connection, transaction))
            {
                cmd.Parameters.AddWithValue("@alternateid", NpgsqlTypes.NpgsqlDbType.Uuid, orderId);
                cmd.Parameters.AddWithValue("@creatorname", NpgsqlTypes.NpgsqlDbType.Text, creatorName);
                cmd.Parameters.AddWithValue("@sendersreference", DBNull.Value);
                cmd.Parameters.AddWithValue("@created", NpgsqlTypes.NpgsqlDbType.TimestampTz, now);
                cmd.Parameters.AddWithValue("@requestedsendtime", NpgsqlTypes.NpgsqlDbType.TimestampTz, now);
                cmd.Parameters.AddWithValue("@notificationorder", notificationOrderJson);
                cmd.Parameters.AddWithValue("@type", NpgsqlTypes.NpgsqlDbType.Text, "Notification");
                cmd.Parameters.AddWithValue("@processingstatus", NpgsqlTypes.NpgsqlDbType.Text, "Processing");
                cmd.Parameters.AddWithValue("@orderchainid", NpgsqlTypes.NpgsqlDbType.Bigint, chainDbId);
                orderDbId = (long)(await cmd.ExecuteScalarAsync())!;
            }

            await using (NpgsqlCommand cmd = new(insertSmsSql, connection, transaction))
            {
                cmd.Parameters.AddWithValue("@orderid", NpgsqlTypes.NpgsqlDbType.Bigint, orderDbId);
                cmd.Parameters.AddWithValue("@alternateid", NpgsqlTypes.NpgsqlDbType.Uuid, notificationId);
                cmd.Parameters.AddWithValue("@recipientorgno", DBNull.Value);
                cmd.Parameters.AddWithValue("@recipientnin", DBNull.Value);
                cmd.Parameters.AddWithValue("@mobilenumber", NpgsqlTypes.NpgsqlDbType.Text, mobileNumber);
                cmd.Parameters.AddWithValue("@customizedbody", DBNull.Value);
                cmd.Parameters.AddWithValue("@result", NpgsqlTypes.NpgsqlDbType.Text, "New");
                cmd.Parameters.AddWithValue("@resulttime", NpgsqlTypes.NpgsqlDbType.TimestampTz, now);
                cmd.Parameters.AddWithValue("@expirytime", NpgsqlTypes.NpgsqlDbType.TimestampTz, now.AddDays(1));
                cmd.Parameters.AddWithValue("@sendingtimepolicy", NpgsqlTypes.NpgsqlDbType.Smallint, (short)2);
                await cmd.ExecuteNonQueryAsync();
            }

            await using (NpgsqlCommand cmd = new(updateSmsSql, connection, transaction))
            {
                cmd.Parameters.AddWithValue("@result", NpgsqlTypes.NpgsqlDbType.Text, "Delivered");
                cmd.Parameters.AddWithValue("@gatewayreference", NpgsqlTypes.NpgsqlDbType.Text, gatewayReference ?? $"gw-ref-test-{Guid.NewGuid()}");
                cmd.Parameters.AddWithValue("@alternateid", NpgsqlTypes.NpgsqlDbType.Uuid, notificationId);
                await cmd.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }

        return (orderId, orderChainId);
    }

    /// <summary>
    /// Reads the labels of a PostgreSQL enum type.
    /// </summary>
    public static async Task<HashSet<string>> GetEnumLabels(string typeName)
    {
        const string sql = """
            SELECT e.enumlabel
            FROM pg_enum e
            JOIN pg_type t ON e.enumtypid = t.oid
            WHERE t.oid = to_regtype(@typeName)
            """;

        await using NpgsqlCommand cmd = DataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("@typeName", typeName);

        var labels = new HashSet<string>();
        await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            labels.Add(reader.GetString(0));
        }

        return labels;
    }

    /// <summary>
    /// Reads a single notificationlog entry for the given shipment ID.
    /// Returns null if no row exists.
    /// </summary>
    public static async Task<NotificationLogEntry?> GetNotificationLogEntry(Guid shipmentId)
    {
        return (await GetNotificationLogEntries(shipmentId)).FirstOrDefault();
    }

    /// <summary>
    /// Reads all notificationlog entries for the given shipment ID.
    /// </summary>
    public static async Task<List<NotificationLogEntry>> GetNotificationLogEntries(Guid shipmentId)
    {
        const string sql = """
            SELECT
                orderchainid,
                shipmentid,
                notificationid,
                creatorname,
                sendersreference,
                dialogid,
                transmissionid,
                deliveryreference,
                recipient,
                type,
                channel,
                destination,
                resource,
                status,
                requestedsendtime,
                lastupdatetime
            FROM notifications.notificationlog
            WHERE shipmentid = @shipmentId
            """;

        await using NpgsqlCommand cmd = DataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("@shipmentId", shipmentId);

        await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync();

        int orderChainIdOrdinal = reader.GetOrdinal("orderchainid");
        int creatorNameOrdinal = reader.GetOrdinal("creatorname");
        int sendersReferenceOrdinal = reader.GetOrdinal("sendersreference");
        int dialogIdOrdinal = reader.GetOrdinal("dialogid");
        int transmissionIdOrdinal = reader.GetOrdinal("transmissionid");
        int deliveryReferenceOrdinal = reader.GetOrdinal("deliveryreference");
        int recipientOrdinal = reader.GetOrdinal("recipient");
        int destinationOrdinal = reader.GetOrdinal("destination");
        int resourceOrdinal = reader.GetOrdinal("resource");
        int statusOrdinal = reader.GetOrdinal("status");
        int requestedSendTimeOrdinal = reader.GetOrdinal("requestedsendtime");
        int lastUpdateTimeOrdinal = reader.GetOrdinal("lastupdatetime");

        var entries = new List<NotificationLogEntry>();
        while (await reader.ReadAsync())
        {
            entries.Add(new NotificationLogEntry(
                OrderChainId: await reader.IsDBNullAsync(orderChainIdOrdinal) ? null : await reader.GetFieldValueAsync<Guid?>(orderChainIdOrdinal),
                ShipmentId: await reader.GetFieldValueAsync<Guid>(reader.GetOrdinal("shipmentid")),
                NotificationId: await reader.GetFieldValueAsync<Guid>(reader.GetOrdinal("notificationid")),
                CreatorName: await reader.GetFieldValueAsync<string>(creatorNameOrdinal),
                SendersReference: await reader.IsDBNullAsync(sendersReferenceOrdinal) ? null : await reader.GetFieldValueAsync<string>(sendersReferenceOrdinal),
                DialogId: await reader.IsDBNullAsync(dialogIdOrdinal) ? null : await reader.GetFieldValueAsync<string>(dialogIdOrdinal),
                TransmissionId: await reader.IsDBNullAsync(transmissionIdOrdinal) ? null : await reader.GetFieldValueAsync<string>(transmissionIdOrdinal),
                DeliveryReference: await reader.IsDBNullAsync(deliveryReferenceOrdinal) ? null : await reader.GetFieldValueAsync<string>(deliveryReferenceOrdinal),
                Recipient: await reader.IsDBNullAsync(recipientOrdinal) ? null : await reader.GetFieldValueAsync<string>(recipientOrdinal),
                Type: await reader.GetFieldValueAsync<string>(reader.GetOrdinal("type")),
                Channel: await reader.GetFieldValueAsync<string>(reader.GetOrdinal("channel")),
                Destination: await reader.GetFieldValueAsync<string>(destinationOrdinal),
                Resource: await reader.IsDBNullAsync(resourceOrdinal) ? null : await reader.GetFieldValueAsync<string>(resourceOrdinal),
                Status: await reader.GetFieldValueAsync<string>(statusOrdinal),
                RequestedSendTime: await reader.GetFieldValueAsync<DateTime>(requestedSendTimeOrdinal),
                LastUpdateTime: await reader.GetFieldValueAsync<DateTime>(lastUpdateTimeOrdinal)));
        }

        return entries;
    }

    /// <summary>
    /// Creates an order and email notification through the factory's DI-resolved repositories and data source,
    /// simulating the full cron job and consumer flow.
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

    /// <summary>
    /// Creates an order and SMS notification through the factory's DI-resolved repositories and data source.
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
    /// Executes a raw SQL query against the database identified by the connection string.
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
    /// Executes a raw SQL query against the database identified by the connection string and returns a scalar value.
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
