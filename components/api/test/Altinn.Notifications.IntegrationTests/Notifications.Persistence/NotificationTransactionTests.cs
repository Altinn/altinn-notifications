using Altinn.Notifications.Core.Configuration;
using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Models;
using Altinn.Notifications.Core.Models.Notification;
using Altinn.Notifications.Core.Persistence;
using Altinn.Notifications.IntegrationTests;
using Altinn.Notifications.IntegrationTests.Utils;
using Altinn.Notifications.Persistence.Repository;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Npgsql;

using Xunit;

namespace Altinn.Notifications.IntegrationTests.Notifications.Persistence;

[Collection(GlobalStateSerialCollection.Name)]
public sealed class NotificationTransactionTests : IAsyncLifetime
{
    private readonly List<Guid> _orderIds = [];

    private static NpgsqlDataSource DataSource => ServiceUtil.GetSharedDataSource();

    private static EmailNotificationRepository EmailRepository => ServiceUtil.GetServices([typeof(IEmailNotificationRepository)])
        .OfType<EmailNotificationRepository>().Single();

    private static SmsNotificationRepository SmsRepository => ServiceUtil.GetServices([typeof(ISmsNotificationRepository)])
        .OfType<SmsNotificationRepository>().Single();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var orderId in _orderIds)
        {
            await PostgreUtil.DeleteStatusFeedFromDb(orderId);
            await PostgreUtil.DeleteNotificationLogFromDb(orderId);
        }

        await PostgreUtil.DeleteOrdersByAlternateIds(_orderIds);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task UpdateSendStatus_WaitsForOrderBeforeLockingNotification(bool email, bool byReference)
    {
        var (orderId, notificationId) = await CreateShipmentAsync(email);
        var reference = Guid.NewGuid().ToString();
        var table = email ? "emailnotifications" : "smsnotifications";
        var referenceColumn = email ? "operationid" : "gatewayreference";
        await PostgreUtil.RunSql(
            $"UPDATE notifications.{table} SET {referenceColumn} = @reference WHERE alternateid = @id",
            new NpgsqlParameter("reference", reference),
            new NpgsqlParameter("id", notificationId));

        await using var parentConnection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var parentTransaction = await parentConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await LockOrderAsync(parentConnection, parentTransaction, orderId);

        await using var updateConnection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var updateTransaction = await updateConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var unitOfWork = new UnitOfWork { Connection = updateConnection, Transaction = updateTransaction };
        Guid? lookupId = byReference ? null : notificationId;
        Task update = email
            ? EmailRepository.UpdateSendStatusAsync(unitOfWork, lookupId, EmailNotificationResultType.Delivered, reference, cancellationToken: TestContext.Current.CancellationToken)
            : SmsRepository.UpdateSendStatusAsync(unitOfWork, lookupId, SmsNotificationResultType.Delivered, reference, cancellationToken: TestContext.Current.CancellationToken);

        try
        {
            await WaitForBlockedByAsync(updateConnection.ProcessID, parentConnection.ProcessID);

            // The updater must not hold the child lock while waiting for the parent.
            await using var command = new NpgsqlCommand(
                $"SELECT _id FROM notifications.{table} WHERE alternateid = @id FOR UPDATE NOWAIT",
                parentConnection,
                parentTransaction);
            command.Parameters.AddWithValue("id", notificationId);
            Assert.NotNull(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            await parentTransaction.RollbackAsync(TestContext.Current.CancellationToken);
            await update;
        }

        await updateTransaction.CommitAsync(TestContext.Current.CancellationToken);
        await AssertCompletedAsync(orderId, 1);
    }

    [Theory]
    [InlineData("claim_anytime_email", true, 1, false, false)]
    [InlineData("claim_daytime_email", true, 2, false, false)]
    [InlineData("claim_composed_email", true, 1, true, false)]
    [InlineData("claim_retry_anytime_email", true, 1, false, true)]
    [InlineData("claim_retry_daytime_email", true, 2, false, true)]
    [InlineData("claim_retry_composed_email", true, 1, true, true)]
    [InlineData("claim_anytime_sms_v2", false, 1, false, false)]
    [InlineData("claim_daytime_sms_v2", false, 2, false, false)]
    [InlineData("claim_retry_anytime_sms", false, 1, false, true)]
    [InlineData("claim_retry_daytime_sms", false, 2, false, true)]
    public async Task Claim_PreservesNotificationOnlyLocking(
        string function, bool email, int policy, bool composed, bool retry)
    {
        var (orderId, notificationId) = await CreateShipmentAsync(email, policy: policy, composed: composed, retry: retry);
        await using var parentConnection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var parentTransaction = await parentConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await LockOrderAsync(parentConnection, parentTransaction, orderId);

        await using var claimConnection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var claimTransaction = await claimConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await ClaimUntilMatchAsync(claimConnection, claimTransaction, function, retry, notificationId);

        var table = email ? "emailnotifications" : "smsnotifications";
        await using var probe = DataSource.CreateCommand(
            $"SELECT _id FROM notifications.{table} WHERE alternateid = @id FOR UPDATE NOWAIT");
        probe.Parameters.AddWithValue("id", notificationId);
        var exception = await Assert.ThrowsAsync<PostgresException>(
            () => probe.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, exception.SqlState);
        await claimTransaction.RollbackAsync(TestContext.Current.CancellationToken);
        await parentTransaction.RollbackAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminateExpiredNotifications_SkipsBusyOrderAndProcessesItOnNextRun(bool email)
    {
        var (lockedOrderId, lockedNotificationId) = await CreateShipmentAsync(email, expired: true);
        var (availableOrderId, _) = await CreateShipmentAsync(email, expired: true);
        await using var parentConnection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var parentTransaction = await parentConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await LockOrderAsync(parentConnection, parentTransaction, lockedOrderId);

        Task terminate = email ? EmailRepository.TerminateExpiredNotifications() : SmsRepository.TerminateExpiredNotifications();
        try
        {
            await terminate.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await AssertCompletedAsync(availableOrderId, 1);
            Assert.Empty(await PostgreUtil.GetNotificationLogEntries(lockedOrderId));
            Assert.Equal(0, await PostgreUtil.SelectStatusFeedEntryCount(lockedOrderId));
            string result = await PostgreUtil.RunSqlReturnOutput<string>(
                $"SELECT result::text FROM notifications.{(email ? "emailnotifications" : "smsnotifications")} WHERE alternateid = @id",
                new NpgsqlParameter("id", lockedNotificationId));
            Assert.Equal(email ? "Succeeded" : "Accepted", result);
        }
        finally
        {
            await parentTransaction.RollbackAsync(TestContext.Current.CancellationToken);
            await terminate;
        }

        if (email)
        {
            await EmailRepository.TerminateExpiredNotifications();
        }
        else
        {
            await SmsRepository.TerminateExpiredNotifications();
        }

        await AssertCompletedAsync(lockedOrderId, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminateExpiredNotifications_SkipsBusyNotificationAndProcessesItOnNextRun(bool email)
    {
        var (lockedOrderId, lockedNotificationId) = await CreateShipmentAsync(email, expired: true);
        var (availableOrderId, availableNotificationId) = await CreateShipmentAsync(email, expired: true);
        await PrioritizeExpiredAsync(email, lockedNotificationId, 102);
        await PrioritizeExpiredAsync(email, availableNotificationId, 101);
        var repository = CreateTerminationRepository(email, limit: 2);
        var table = email ? "emailnotifications" : "smsnotifications";
        await using var connection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT _id FROM notifications.{table} WHERE alternateid = @id FOR UPDATE",
            connection,
            transaction);
        command.Parameters.AddWithValue("id", lockedNotificationId);
        Assert.NotNull(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));

        try
        {
            await repository.TerminateExpiredNotifications().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await AssertCompletedAsync(availableOrderId, 1);
            await AssertPendingExpiryAsync(email, lockedOrderId, lockedNotificationId);
        }
        finally
        {
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        await repository.TerminateExpiredNotifications();
        await AssertCompletedAsync(lockedOrderId, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminateExpiredNotifications_SiblingNotificationsProduceOneCompletedFeed(bool email)
    {
        var (orderId, _) = await CreateShipmentAsync(email, expired: true);
        await AddNotificationAsync(orderId, email, expired: true);
        await AddNotificationAsync(orderId, email, expired: true);

        if (email)
        {
            await EmailRepository.TerminateExpiredNotifications();
        }
        else
        {
            await SmsRepository.TerminateExpiredNotifications();
        }

        await AssertCompletedAsync(orderId, 3);
    }

    [Fact]
    public async Task ConcurrentEmailAndSmsResults_CompleteOnceAndLogBothNotifications()
    {
        var (orderId, emailId) = await CreateShipmentAsync(email: true);
        var smsId = await AddNotificationAsync(orderId, email: false);
        await using var firstConnection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var firstTransaction = await firstConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var firstUnitOfWork = new UnitOfWork { Connection = firstConnection, Transaction = firstTransaction };
        await EmailRepository.UpdateSendStatusAsync(firstUnitOfWork, emailId, EmailNotificationResultType.Delivered, cancellationToken: TestContext.Current.CancellationToken);

        await using var secondConnection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var secondTransaction = await secondConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var secondUnitOfWork = new UnitOfWork { Connection = secondConnection, Transaction = secondTransaction };
        Task secondUpdate = SmsRepository.UpdateSendStatusAsync(secondUnitOfWork, smsId, SmsNotificationResultType.Delivered, cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            await WaitForBlockedByAsync(secondConnection.ProcessID, firstConnection.ProcessID);
        }
        finally
        {
            await firstTransaction.CommitAsync(TestContext.Current.CancellationToken);
            await secondUpdate;
        }

        await secondTransaction.CommitAsync(TestContext.Current.CancellationToken);
        await AssertCompletedAsync(orderId, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateSendStatus_RollbackRestoresNotificationOrderLogAndFeed(bool email)
    {
        var (orderId, notificationId) = await CreateShipmentAsync(email);
        await using var connection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var unitOfWork = new UnitOfWork { Connection = connection, Transaction = transaction };
        if (email)
        {
            await EmailRepository.UpdateSendStatusAsync(unitOfWork, notificationId, EmailNotificationResultType.Delivered, cancellationToken: TestContext.Current.CancellationToken);
        }
        else
        {
            await SmsRepository.UpdateSendStatusAsync(unitOfWork, notificationId, SmsNotificationResultType.Delivered, cancellationToken: TestContext.Current.CancellationToken);
        }

        await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        var table = email ? "emailnotifications" : "smsnotifications";
        string result = await PostgreUtil.RunSqlReturnOutput<string>(
            $"SELECT result::text FROM notifications.{table} WHERE alternateid = @id",
            new NpgsqlParameter("id", notificationId));
        string status = await PostgreUtil.RunSqlReturnOutput<string>(
            "SELECT processedstatus::text FROM notifications.orders WHERE alternateid = @id",
            new NpgsqlParameter("id", orderId));
        Assert.Equal("New", result);
        Assert.Equal("Processed", status);
        Assert.Empty(await PostgreUtil.GetNotificationLogEntries(orderId));
        Assert.Equal(0, await PostgreUtil.SelectStatusFeedEntryCount(orderId));
    }

    [Fact]
    public async Task OverlappingTtlBatches_SkipOrdersHeldByTheOtherChannel()
    {
        var (firstOrderId, firstEmailId) = await CreateShipmentAsync(email: true, expired: true);
        var firstSmsId = await AddNotificationAsync(firstOrderId, email: false, expired: true);
        var (secondOrderId, secondSmsId) = await CreateShipmentAsync(email: false, expired: true);
        var secondEmailId = await AddNotificationAsync(secondOrderId, email: true, expired: true);
        await PostgreUtil.RunSql(
            """
            UPDATE notifications.emailnotifications
            SET expirytime = now() - interval '100 years' WHERE alternateid = @email;
            UPDATE notifications.smsnotifications
            SET expirytime = now() - interval '100 years' WHERE alternateid = @sms;
            """,
            new NpgsqlParameter("email", firstEmailId),
            new NpgsqlParameter("sms", secondSmsId));

        await using var firstConnection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var firstTransaction = await firstConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var secondConnection = await DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var secondTransaction = await secondConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { firstEmailId }, await ExpireBatchAsync(firstConnection, firstTransaction, "EMAIL"));
        Assert.Equal(new[] { secondSmsId }, await ExpireBatchAsync(secondConnection, secondTransaction, "SMS"));
        Assert.DoesNotContain(secondEmailId, await ExpireBatchAsync(firstConnection, firstTransaction, "EMAIL"));
        Assert.DoesNotContain(firstSmsId, await ExpireBatchAsync(secondConnection, secondTransaction, "SMS"));

        await firstTransaction.RollbackAsync(TestContext.Current.CancellationToken);
        await secondTransaction.RollbackAsync(TestContext.Current.CancellationToken);
        await EmailRepository.TerminateExpiredNotifications();
        await SmsRepository.TerminateExpiredNotifications();
        await AssertCompletedAsync(firstOrderId, 2);
        await AssertCompletedAsync(secondOrderId, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminateExpiredNotifications_RespectsPerCallLimitAndContinuesOnNextCall(bool email)
    {
        var (firstOrderId, firstId) = await CreateShipmentAsync(email, expired: true);
        var (secondOrderId, secondId) = await CreateShipmentAsync(email, expired: true);
        var (thirdOrderId, thirdId) = await CreateShipmentAsync(email, expired: true);
        await PrioritizeExpiredAsync(email, firstId, 102);
        await PrioritizeExpiredAsync(email, secondId, 101);
        await PrioritizeExpiredAsync(email, thirdId, 100);
        var repository = CreateTerminationRepository(email, limit: 2);

        await repository.TerminateExpiredNotifications();

        await AssertCompletedAsync(firstOrderId, 1);
        await AssertCompletedAsync(secondOrderId, 1);
        await AssertPendingExpiryAsync(email, thirdOrderId, thirdId);

        await repository.TerminateExpiredNotifications();
        await AssertCompletedAsync(thirdOrderId, 1);
        await repository.TerminateExpiredNotifications();
        await AssertCompletedAsync(thirdOrderId, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminateExpiredNotifications_FailedFeedRollsBackEntireBatch(bool email)
    {
        var (firstOrderId, firstId) = await CreateShipmentAsync(email, expired: true);
        var (secondOrderId, secondId) = await CreateShipmentAsync(email, expired: true);
        await PrioritizeExpiredAsync(email, firstId, 102);
        await PrioritizeExpiredAsync(email, secondId, 101);
        var repository = CreateTerminationRepository(email, limit: 2);
        long secondInternalId = await PostgreUtil.RunSqlReturnOutput<long>(
            "SELECT _id FROM notifications.orders WHERE alternateid = @id",
            new NpgsqlParameter("id", secondOrderId));
        string triggerName = $"ttl_feed_failure_{Guid.NewGuid():N}";
        await using var admin = await ServiceUtil.GetSharedAdminDataSource().OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var createTrigger = new NpgsqlCommand(
            $"""
            CREATE FUNCTION pg_temp.{triggerName}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'Injected TTL feed failure';
            END;
            $$;
            CREATE TRIGGER {triggerName} BEFORE INSERT ON notifications.statusfeed
            FOR EACH ROW WHEN (NEW.orderid = {secondInternalId})
            EXECUTE FUNCTION pg_temp.{triggerName}();
            """,
            admin);
        await createTrigger.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        try
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(() => repository.TerminateExpiredNotifications());
            Assert.Equal("Injected TTL feed failure", exception.MessageText);
            await AssertPendingExpiryAsync(email, firstOrderId, firstId);
            await AssertPendingExpiryAsync(email, secondOrderId, secondId);
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand($"DROP TRIGGER {triggerName} ON notifications.statusfeed", admin);
            await cleanup.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await repository.TerminateExpiredNotifications();
        await AssertCompletedAsync(firstOrderId, 1);
        await AssertCompletedAsync(secondOrderId, 1);
    }

    private static NotificationRepositoryBase CreateTerminationRepository(bool email, int limit)
    {
        var config = Options.Create(new NotificationConfig { TerminationBatchSize = limit });
        if (email)
        {
            return new EmailNotificationRepository(DataSource, NullLogger<EmailNotificationRepository>.Instance, config);
        }

        return new SmsNotificationRepository(DataSource, NullLogger<SmsNotificationRepository>.Instance, config);
    }

    private static async Task PrioritizeExpiredAsync(bool email, Guid notificationId, int years)
    {
        var table = email ? "emailnotifications" : "smsnotifications";
        await PostgreUtil.RunSql(
            $"UPDATE notifications.{table} SET expirytime = now() - make_interval(years => @years) WHERE alternateid = @id",
            new NpgsqlParameter("years", years),
            new NpgsqlParameter("id", notificationId));
    }

    private static async Task AssertPendingExpiryAsync(bool email, Guid orderId, Guid notificationId)
    {
        var table = email ? "emailnotifications" : "smsnotifications";
        string result = await PostgreUtil.RunSqlReturnOutput<string>(
            $"SELECT result::text FROM notifications.{table} WHERE alternateid = @id",
            new NpgsqlParameter("id", notificationId));
        string status = await PostgreUtil.RunSqlReturnOutput<string>(
            "SELECT processedstatus::text FROM notifications.orders WHERE alternateid = @id",
            new NpgsqlParameter("id", orderId));
        Assert.Equal(email ? "Succeeded" : "Accepted", result);
        Assert.Equal("Processed", status);
        Assert.Empty(await PostgreUtil.GetNotificationLogEntries(orderId));
        Assert.Equal(0, await PostgreUtil.SelectStatusFeedEntryCount(orderId));
    }

    private static async Task<List<Guid>> ExpireBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source)
    {
        await using var command = new NpgsqlCommand(
            "SELECT * FROM notifications.updateexpirednotifications_v2(@source, 1, 0)",
            connection,
            transaction)
        {
            CommandTimeout = 5
        };
        command.Parameters.AddWithValue("source", source);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task<(Guid OrderId, Guid NotificationId)> CreateShipmentAsync(
        bool email, int policy = 1, bool composed = false, bool retry = false, bool expired = false)
    {
        var order = email
            ? TestdataUtil.NotificationOrder_EmailTemplate_OneRecipient()
            : TestdataUtil.NotificationOrder_SmsTemplate_OneRecipient();
        order.Id = Guid.NewGuid();
        order.EmailSendingTimePolicy = (SendingTimePolicy)policy;
        order.SmsSendingTimePolicy = (SendingTimePolicy)policy;
        var repository = ServiceUtil.GetServices([typeof(IOrderRepository)]).OfType<OrderRepository>().Single();
        await repository.Create(order);
        _orderIds.Add(order.Id);
        await PostgreUtil.SetProcessingStatus(order.Id, OrderProcessingStatus.Processed);
        var notificationId = await AddNotificationAsync(order.Id, email, expired);

        var table = email ? "emailnotifications" : "smsnotifications";
        var composedAssignment = email ? ", iscomposed = @composed" : string.Empty;
        await using var command = DataSource.CreateCommand(
            $"UPDATE notifications.{table} SET resulttime = now() - interval '1 day'{composedAssignment} WHERE alternateid = @id");
        command.Parameters.AddWithValue("id", notificationId);
        if (email)
        {
            command.Parameters.AddWithValue("composed", composed);
        }

        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        if (retry)
        {
            await PostgreUtil.RunSql(
                $"UPDATE notifications.{table} SET result = 'Retrying' WHERE alternateid = @id",
                new NpgsqlParameter("id", notificationId));
        }

        return (order.Id, notificationId);
    }

    private static async Task<Guid> AddNotificationAsync(Guid orderId, bool email, bool expired = false)
    {
        var id = Guid.NewGuid();
        var expiry = expired ? DateTime.UtcNow.AddDays(-1) : DateTime.UtcNow.AddMinutes(10);
        if (email)
        {
            await PostgreUtil.InsertEmailNotification(
                new EmailNotification
                {
                    Id = id,
                    OrderId = orderId,
                    RequestedSendTime = DateTime.UtcNow,
                    Recipient = new() { ToAddress = "locking@example.com" },
                    SendResult = new(expired ? EmailNotificationResultType.Succeeded : EmailNotificationResultType.New, DateTime.UtcNow)
                },
                expiry);
        }
        else
        {
            await PostgreUtil.InsertSmsNotification(
                new SmsNotification
                {
                    Id = id,
                    OrderId = orderId,
                    RequestedSendTime = DateTime.UtcNow,
                    Recipient = new() { MobileNumber = "+4791111111" },
                    SendResult = new(expired ? SmsNotificationResultType.Accepted : SmsNotificationResultType.New, DateTime.UtcNow)
                },
                expiry);
        }

        return id;
    }

    private static async Task LockOrderAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orderId)
    {
        await using var command = new NpgsqlCommand("SELECT _id FROM notifications.orders WHERE alternateid = @id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("id", orderId);
        Assert.NotNull(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    private static async Task WaitForBlockedByAsync(int blockedPid, int blockerPid)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await using var command = DataSource.CreateCommand("SELECT @blocker = ANY(pg_blocking_pids(@blocked))");
        command.Parameters.AddWithValue("blocker", blockerPid);
        command.Parameters.AddWithValue("blocked", blockedPid);
        while (!Equals(true, await command.ExecuteScalarAsync(timeout.Token)))
        {
            await Task.Yield();
        }
    }

    private static async Task ClaimUntilMatchAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string function, bool retry, Guid expectedId, Guid? blockedId = null)
    {
        var arguments = retry ? "interval '1 minute'" : string.Empty;
        for (int attempt = 0; attempt < 200; attempt++)
        {
            await using var command = new NpgsqlCommand($"SELECT alternateid FROM notifications.{function}({arguments})", connection, transaction);
            var result = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
            Assert.NotNull(result);
            var id = Assert.IsType<Guid>(result);
            Assert.NotEqual(blockedId, id);
            if (id == expectedId)
            {
                return;
            }
        }

        Assert.Fail($"Claim did not return notification {expectedId} within 200 attempts.");
    }

    private static async Task AssertCompletedAsync(Guid orderId, int notificationCount)
    {
        string status = await PostgreUtil.RunSqlReturnOutput<string>(
            "SELECT processedstatus::text FROM notifications.orders WHERE alternateid = @id",
            new NpgsqlParameter("id", orderId));
        Assert.Equal("Completed", status);
        Assert.Equal(1, await PostgreUtil.SelectStatusFeedEntryCount(orderId));
        Assert.Equal(notificationCount, (await PostgreUtil.GetNotificationLogEntries(orderId)).Count);
    }
}
