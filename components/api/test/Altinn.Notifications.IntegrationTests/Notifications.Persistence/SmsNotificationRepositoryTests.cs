using Altinn.Notifications.Core.Configuration;
using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Exceptions;
using Altinn.Notifications.Core.Models;
using Altinn.Notifications.Core.Models.Notification;
using Altinn.Notifications.Core.Models.NotificationTemplate;
using Altinn.Notifications.Core.Models.Orders;
using Altinn.Notifications.Core.Persistence;
using Altinn.Notifications.IntegrationTests.Utils;
using Altinn.Notifications.Persistence.Repository;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Moq;

using Npgsql;

using Xunit;

namespace Altinn.Notifications.IntegrationTests.Notifications.Persistence;

[Collection(GlobalStateSerialCollection.Name)]
public sealed class SmsNotificationRepositoryTests : IAsyncLifetime
{
    private static readonly UnitOfWorkRepository _unitOfWorkRepository = new(ServiceUtil.GetSharedDataSource());

    private readonly List<Guid> _orderIdsToCleanup = [];

    private static async Task PersistSubstitutedSenderWithUnitOfWorkAsync(SmsNotificationRepository repo, Guid notificationId, string sender)
    {
        IUnitOfWorkRepository unitOfWorkRepository = (IUnitOfWorkRepository)ServiceUtil
            .GetServices([typeof(IUnitOfWorkRepository)])
            .First(i => i.GetType() == typeof(UnitOfWorkRepository));

        UnitOfWork unitOfWork = await unitOfWorkRepository.StartUnitOfWork();

        try
        {
            await repo.PersistSubstitutedSender(unitOfWork, notificationId, sender);
            await unitOfWorkRepository.CommitUnitOfWork(unitOfWork);
        }
        catch
        {
            await unitOfWorkRepository.RollbackUnitOfWork(unitOfWork);
            throw;
        }
    }

    private static async Task<Sms?> ExecuteClaimUntilMatchInUnitOfWorkAsync(
        Func<UnitOfWork, CancellationToken, Task<Sms?>> claim,
        Func<Sms, bool> isMatch,
        CancellationToken cancellationToken,
        int maxAttempts = 200,
        bool commitOnMatch = false)
    {
        await using var connection = await ServiceUtil.GetSharedDataSource().OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        UnitOfWork unitOfWork = new()
        {
            Connection = connection,
            Transaction = transaction
        };

        for (int i = 0; i < maxAttempts; i++)
        {
            Sms? result = await claim(unitOfWork, cancellationToken);

            if (result is not null && isMatch(result))
            {
                if (commitOnMatch)
                {
                    await transaction.CommitAsync(cancellationToken);
                }
                else
                {
                    await transaction.RollbackAsync(cancellationToken);
                }

                return result;
            }
        }

        await transaction.RollbackAsync(cancellationToken);
        return null;
    }

    private static async Task<Sms?> ClaimSingleNotificationWithUnitOfWorkAsync(
        SmsNotificationRepository repo,
        SendingTimePolicy sendingTimePolicy,
        bool commit)
    {
        IUnitOfWorkRepository unitOfWorkRepository = (IUnitOfWorkRepository)ServiceUtil
            .GetServices([typeof(IUnitOfWorkRepository)])
            .First(i => i.GetType() == typeof(UnitOfWorkRepository));

        UnitOfWork unitOfWork = await unitOfWorkRepository.StartUnitOfWork();

        try
        {
            Sms? sms = await repo.GetNewNotification(unitOfWork, TestContext.Current.CancellationToken, sendingTimePolicy);

            if (commit)
            {
                await unitOfWorkRepository.CommitUnitOfWork(unitOfWork);
            }
            else
            {
                await unitOfWorkRepository.RollbackUnitOfWork(unitOfWork);
            }

            return sms;
        }
        catch
        {
            await unitOfWorkRepository.RollbackUnitOfWork(unitOfWork);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_orderIdsToCleanup.Count == 0)
        {
            return;
        }

        foreach (var orderId in _orderIdsToCleanup)
        {
            await PostgreUtil.DeleteStatusFeedFromDb(orderId);
            await PostgreUtil.DeleteNotificationLogFromDb(orderId);
            await PostgreUtil.DeleteOrderFromDb(orderId);
        }
    }

    public ValueTask InitializeAsync()
    {
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")] // Empty body
    [InlineData("Custom SMS Body")]
    public async Task GetNewNotification_WithCustomization_UsesStoredBodyOrTemplateFallback(string? customBody)
    {
        // Arrange
        string defaultBody = "sms-body";

        SmsNotificationRepository sut = ServiceUtil
           .GetServices([typeof(ISmsNotificationRepository)])
           .OfType<SmsNotificationRepository>()
           .First();
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        await PostgreUtil.UpdateNotificationCustomizedContent<SmsNotification>(smsNotification.Id, null, customBody ?? string.Empty);

        // Act
        Sms? result = await ExecuteClaimUntilMatchInUnitOfWorkAsync(
            (unitOfWork, cancellationToken) => sut.GetNewNotification(unitOfWork, cancellationToken, SendingTimePolicy.Daytime),
            sms => sms.NotificationId == smsNotification.Id,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(smsNotification.Id, result.NotificationId);
        Assert.Equal(string.IsNullOrEmpty(customBody) ? defaultBody : customBody, result.Message);
    }

    [Fact]
    public async Task GetNewNotification_ShouldReturnUnprocessedSmsNotification()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: SendingTimePolicy.Anytime);

        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        Sms? smsToBeSent = await ClaimSingleNotificationWithUnitOfWorkAsync(repo, SendingTimePolicy.Anytime, commit: true);

        // Assert
        Assert.NotNull(smsToBeSent);
        Assert.Equal(smsNotification.Id, smsToBeSent.NotificationId);
    }

    [Fact]
    public async Task GetNewNotification_WhenNoNotificationMatchesPolicy_ReturnsNull()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: SendingTimePolicy.Anytime);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        Sms? claimed = await ExecuteClaimUntilMatchInUnitOfWorkAsync(
            (unitOfWork, cancellationToken) =>
                repo.GetNewNotification(unitOfWork, cancellationToken, SendingTimePolicy.Daytime),
            sms => sms.NotificationId == smsNotification.Id,
            TestContext.Current.CancellationToken,
            maxAttempts: 50);

        // Assert
        Assert.Null(claimed);
        Assert.Equal(SmsNotificationResultType.New.ToString(), await SelectSmsNotificationStatus(smsNotification.Id));
    }

    [Theory]
    [InlineData(SendingTimePolicy.Anytime)]
    [InlineData(SendingTimePolicy.Daytime)]
    public async Task GetNewNotification_ShouldReturnCreatorNameMatchingOrderCreator(SendingTimePolicy sendingTimePolicy)
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: sendingTimePolicy);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        Sms? smsToBeSent = await ClaimSingleNotificationWithUnitOfWorkAsync(repo, sendingTimePolicy, commit: true);

        // Assert
        Assert.NotNull(smsToBeSent);
        Assert.Equal(smsNotification.Id, smsToBeSent.NotificationId);
        Assert.Equal(order.Creator.ShortName, smsToBeSent.Creator);
    }

    [Theory]
    [InlineData(SendingTimePolicy.Anytime)]
    [InlineData(SendingTimePolicy.Daytime)]
    public async Task GetNewNotification_WithSendingPolicy_ShouldReturnEligibleSmsNotifications(SendingTimePolicy sendingTimePolicy)
    {
        // Arrange
        SendingTimePolicy wrongPolicy = sendingTimePolicy == SendingTimePolicy.Anytime
            ? SendingTimePolicy.Daytime
            : SendingTimePolicy.Anytime;

        (NotificationOrder wrongOrder, SmsNotification wrongSmsNotification) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: wrongPolicy);
        (NotificationOrder matchingOrder, SmsNotification matchingSmsNotification) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: sendingTimePolicy);
        _orderIdsToCleanup.Add(wrongOrder.Id);
        _orderIdsToCleanup.Add(matchingOrder.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        Sms? smsToBeSent = await ExecuteClaimUntilMatchInUnitOfWorkAsync(
            (unitOfWork, cancellationToken) => repo.GetNewNotification(unitOfWork, cancellationToken, sendingTimePolicy),
            sms => sms.NotificationId == matchingSmsNotification.Id,
            TestContext.Current.CancellationToken,
            commitOnMatch: true);

        // Assert
        Assert.NotNull(smsToBeSent);
        Assert.Equal(matchingSmsNotification.Id, smsToBeSent.NotificationId);
        Assert.Equal(SmsNotificationResultType.New.ToString(), await SelectSmsNotificationStatus(wrongSmsNotification.Id));
        Assert.Equal(SmsNotificationResultType.Sending.ToString(), await SelectSmsNotificationStatus(matchingSmsNotification.Id));
    }

    [Fact]
    public async Task SetRetryStatusAsync_SetsRetryingResultReasonAndCount()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();

        // Act
        await repo.SetRetryStatusAsync(
            unitOfWork,
            smsNotification.Id,
            "Send condition evaluation inconclusive",
            TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        string retryStatus = await SelectSmsNotificationStatus(smsNotification.Id);
        Assert.Equal(SmsNotificationResultType.Retrying.ToString(), retryStatus);

        string retryReason = await PostgreUtil.RunSqlReturnOutput<string>(
            $"SELECT retryreason FROM notifications.smsnotifications WHERE alternateid = '{smsNotification.Id}'");
        Assert.Equal("Send condition evaluation inconclusive", retryReason);

        int retryCount = await PostgreUtil.RunSqlReturnOutput<int>(
            $"SELECT retrycount FROM notifications.smsnotifications WHERE alternateid = '{smsNotification.Id}'");
        Assert.Equal(1, retryCount);
    }

    [Theory]
    [InlineData(SendingTimePolicy.Anytime)]
    [InlineData(SendingTimePolicy.Daytime)]
    public async Task GetNewRetryNotification_WithSendingPolicyClaimsOnlyMatchingRetry(SendingTimePolicy sendingTimePolicy)
    {
        // Arrange
        SendingTimePolicy wrongPolicy = sendingTimePolicy == SendingTimePolicy.Anytime
            ? SendingTimePolicy.Daytime
            : SendingTimePolicy.Anytime;

        (NotificationOrder wrongOrder, SmsNotification wrongSmsNotification) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: wrongPolicy);
        (NotificationOrder matchingOrder, SmsNotification matchingSmsNotification) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: sendingTimePolicy);
        _orderIdsToCleanup.Add(wrongOrder.Id);
        _orderIdsToCleanup.Add(matchingOrder.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        UnitOfWork retrySetupUnitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.SetRetryStatusAsync(retrySetupUnitOfWork, wrongSmsNotification.Id, "wrong policy", TestContext.Current.CancellationToken);
        await repo.SetRetryStatusAsync(retrySetupUnitOfWork, matchingSmsNotification.Id, "matching policy", TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(retrySetupUnitOfWork);

        await PostgreUtil.RunSql(
            "UPDATE notifications.smsnotifications SET resulttime = clock_timestamp() - interval '1 hour' WHERE alternateid IN (@wrongId, @matchingId)",
            new NpgsqlParameter("@wrongId", wrongSmsNotification.Id),
            new NpgsqlParameter("@matchingId", matchingSmsNotification.Id));

        // Act
        Sms? claimed = await ExecuteClaimUntilMatchInUnitOfWorkAsync(
            (unitOfWork, cancellationToken) => repo.GetNewRetryNotification(unitOfWork, cancellationToken, sendingTimePolicy),
            sms => sms.NotificationId == matchingSmsNotification.Id,
            TestContext.Current.CancellationToken,
            commitOnMatch: true);

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(matchingSmsNotification.Id, claimed.NotificationId);
        string wrongStatus = await SelectSmsNotificationStatus(wrongSmsNotification.Id);
        string matchingStatus = await SelectSmsNotificationStatus(matchingSmsNotification.Id);
        Assert.Equal(SmsNotificationResultType.Retrying.ToString(), wrongStatus);
        Assert.Equal(SmsNotificationResultType.Sending.ToString(), matchingStatus);
    }

    [Theory]
    [InlineData("https://example.no/sms-condition", true)]
    [InlineData(null, false)]
    public async Task GetConditionEndpointAsync_ReturnsConfiguredEndpointOrNull(string? endpointValue, bool hasEndpoint)
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        if (hasEndpoint)
        {
            await PostgreUtil.RunSql(
                "UPDATE notifications.orders SET notificationorder = jsonb_set(COALESCE(notificationorder, '{}'::jsonb), '{ConditionEndpoint}', to_jsonb(@endpoint::text)) WHERE alternateid = @orderId",
                new NpgsqlParameter("@endpoint", endpointValue),
                new NpgsqlParameter("@orderId", order.Id));
        }

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();

        // Act
        Uri? endpoint = await repo.GetConditionEndpointAsync(
            unitOfWork,
            smsNotification.Id,
            TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.RollbackUnitOfWork(unitOfWork);

        // Assert
        Assert.Equal(hasEndpoint ? new Uri(endpointValue!) : null, endpoint);
    }

    [Theory]
    [InlineData("10 seconds", false)]
    [InlineData("315 seconds", true)]
    public async Task TerminateExpiredNotifications_WithGracePeriod_UpdatesStatusBasedOnExpiryTime(string timeInterval, bool markedAsTTL)
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository sut = (SmsNotificationRepository)ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .First(i => i.GetType() == typeof(SmsNotificationRepository));

        // modify the notification to simulate an expired notification
        await PostgreUtil.UpdateResultAndExpiryTimeNotification(smsNotification, timeInterval);

        // Act
        await sut.TerminateExpiredNotifications();

        // Assert
        var result = await SelectSmsNotificationStatus(smsNotification.Id);

        Assert.NotNull(result);

        if (markedAsTTL)
        {
            Assert.Equal(SmsNotificationResultType.Failed_TTL.ToString(), result);
        }
        else
        {
            Assert.Equal(SmsNotificationResultType.Accepted.ToString(), result);
        }
    }

    [Fact]
    public async Task GetNewNotification_ShouldTransitionStatusFromNewToSending_WhenUnitOfWorkCommits()
    {
        // Arrange
        SmsNotificationRepository repo = ServiceUtil.GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>().First();

        (NotificationOrder order, SmsNotification sms) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: SendingTimePolicy.Anytime);
        _orderIdsToCleanup.Add(order.Id);

        // Act
        Sms? claimed = await ClaimSingleNotificationWithUnitOfWorkAsync(repo, SendingTimePolicy.Anytime, commit: true);

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(sms.Id, claimed.NotificationId);
        string status = await SelectSmsNotificationStatus(claimed.NotificationId);
        Assert.Equal(SmsNotificationResultType.Sending.ToString(), status);
    }

    [Fact]
    public async Task GetNewNotification_SecondCommittedClaimShouldNotReturnAlreadyClaimed()
    {
        // Arrange
        const int count = 2;

        SmsNotificationRepository repo = ServiceUtil.GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>().First();

        List<Guid> notificationIds = [];

        for (int i = 0; i < count; i++)
        {
            (NotificationOrder order, SmsNotification sms) =
                await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: SendingTimePolicy.Anytime);
            _orderIdsToCleanup.Add(order.Id);
            notificationIds.Add(sms.Id);
        }

        // Act
        Sms? firstClaim = await ClaimSingleNotificationWithUnitOfWorkAsync(repo, SendingTimePolicy.Anytime, commit: true);
        Sms? secondClaim = await ClaimSingleNotificationWithUnitOfWorkAsync(repo, SendingTimePolicy.Anytime, commit: true);

        // Assert
        Assert.NotNull(firstClaim);
        Assert.NotNull(secondClaim);
        Assert.NotEqual(firstClaim.NotificationId, secondClaim.NotificationId);
        Assert.Contains(firstClaim.NotificationId, notificationIds);
        Assert.Contains(secondClaim.NotificationId, notificationIds);
        string firstStatus = await SelectSmsNotificationStatus(firstClaim.NotificationId);
        string secondStatus = await SelectSmsNotificationStatus(secondClaim.NotificationId);
        Assert.Equal(SmsNotificationResultType.Sending.ToString(), firstStatus);
        Assert.Equal(SmsNotificationResultType.Sending.ToString(), secondStatus);
    }

    [Fact]
    public async Task GetNewNotification_WhenUnitOfWorkRollsBack_StatusRemainsNew()
    {
        // Arrange
        (NotificationOrder order, SmsNotification sms) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: SendingTimePolicy.Anytime);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil.GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>().First();

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        Sms? claimed = await repo.GetNewNotification(unitOfWork, TestContext.Current.CancellationToken, SendingTimePolicy.Anytime);
        Assert.NotNull(claimed);
        Assert.Equal(sms.Id, claimed.NotificationId);

        await using NpgsqlCommand statusCommand = new(
            "SELECT result FROM notifications.smsnotifications WHERE alternateid = @notificationId",
            unitOfWork.Connection,
            unitOfWork.Transaction);
        statusCommand.Parameters.AddWithValue("@notificationId", sms.Id);
        object? statusValue = await statusCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(statusValue);
        string statusInsideTransaction = (string)statusValue;
        await _unitOfWorkRepository.RollbackUnitOfWork(unitOfWork);

        // Assert
        Assert.Equal(SmsNotificationResultType.Sending.ToString(), statusInsideTransaction);
        string status = await SelectSmsNotificationStatus(sms.Id);
        Assert.Equal(SmsNotificationResultType.New.ToString(), status);
    }

    [Fact]
    public async Task GetNewNotification_WhenKeywordsAreUsed_ShouldAlwaysReturnCustomizedBody()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        SmsNotificationRepository sut = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();
        _orderIdsToCleanup.Add(order.Id);

        // Set customized value directly in the database to simulate keyword replacement
        string customizedBody = "Customized Body for Test";
        await PostgreUtil.UpdateNotificationCustomizedContent<SmsNotification>(smsNotification.Id, null, customizedBody);

        // Act
        Sms? itemWithCustomizedBody = await ExecuteClaimUntilMatchInUnitOfWorkAsync(
            (unitOfWork, cancellationToken) => sut.GetNewNotification(unitOfWork, cancellationToken, SendingTimePolicy.Daytime),
            sms => sms.NotificationId == smsNotification.Id,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(itemWithCustomizedBody);
        Assert.Equal(customizedBody, itemWithCustomizedBody!.Message);
    }

    [Theory]
    [InlineData(SmsNotificationResultType.Failed)]
    [InlineData(SmsNotificationResultType.Failed_Deleted)]
    [InlineData(SmsNotificationResultType.Failed_Expired)]
    [InlineData(SmsNotificationResultType.Failed_Rejected)]
    [InlineData(SmsNotificationResultType.Failed_Undelivered)]
    [InlineData(SmsNotificationResultType.Failed_BarredReceiver)]
    [InlineData(SmsNotificationResultType.Failed_InvalidRecipient)]
    [InlineData(SmsNotificationResultType.Failed_RecipientReserved)]
    [InlineData(SmsNotificationResultType.Failed_RecipientNotIdentified)]
    public async Task ParseSmsSendOperationResult_StatusFailed_ShouldCompleteOrder_InsertStatusFeed_AndInsertNotificationLog(SmsNotificationResultType resultType)
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendersReference: null, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        SmsSendOperationResult sendOperationResult = new()
        {
            SendResult = resultType,
            NotificationId = smsNotification.Id,
            GatewayReference = Guid.NewGuid().ToString()
        };

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, sendOperationResult.NotificationId, sendOperationResult.SendResult, sendOperationResult.GatewayReference, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        var status = await SelectSmsNotificationStatus(smsNotification.Id);
        var completedCount = await SelectOrdersCompletedCount(order);
        var statusFeedCount = await PostgreUtil.SelectStatusFeedEntryCount(order.Id);
        var notificationLogCount = await PostgreUtil.SelectNotificationLogEntryCount(order.Id);

        Assert.Equal(resultType.ToString(), status);
        Assert.Equal(1, completedCount);
        Assert.Equal(1, statusFeedCount);
        Assert.Equal(1, notificationLogCount);
    }

    [Fact]
    public async Task TerminateExpiredNotifications_ShouldSetNotificationToFailed_CompleteOrder_InsertToFeed_AndInsertNotificationLog()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // modify the notification to simulate an expired notification
        string sql = $@"
            UPDATE notifications.smsnotifications
            SET result = 'Accepted',
                expirytime = NOW() - INTERVAL '3 day'
            WHERE alternateid = '{smsNotification.Id}';";

        await PostgreUtil.RunSql(sql);

        // Act
        await repo.TerminateExpiredNotifications();

        // Assert
        var result = await SelectSmsNotificationStatus(smsNotification.Id);
        var statusFeedCount = await PostgreUtil.SelectStatusFeedEntryCount(order.Id);
        var notificationLogCount = await PostgreUtil.SelectNotificationLogEntryCount(order.Id);
        var orderStatus = await PostgreUtil.RunSqlReturnOutput<string>($"SELECT processedstatus FROM notifications.orders WHERE alternateid = '{order.Id}'");

        Assert.NotNull(result);
        Assert.Equal(SmsNotificationResultType.Failed_TTL.ToString(), result);
        Assert.Equal(1, statusFeedCount);
        Assert.Equal(1, notificationLogCount);
        Assert.Equal(OrderProcessingStatus.Completed.ToString(), orderStatus);
    }

    [Fact]
    public async Task UpdateSendStatusDelivered_WithNotificationId_ShouldCompleteOrder_InsertStatusFeed_AndInsertNotificationLog()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, smsNotification.Id, SmsNotificationResultType.Delivered, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        var completedCount = await SelectOrdersCompletedCount(order);
        var statusFeedCount = await PostgreUtil.SelectStatusFeedEntryCount(order.Id);
        var notificationLogCount = await PostgreUtil.SelectNotificationLogEntryCount(order.Id);

        Assert.Equal(1, completedCount);
        Assert.Equal(1, statusFeedCount);
        Assert.Equal(1, notificationLogCount);
    }

    [Fact]
    public async Task UpdateSendStatusDelivered_WithGatewayRef_ShouldCompleteOrder_InsertStatusFeed_AndInsertNotificationLog()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        string gatewayReference = Guid.NewGuid().ToString();

        string setGatewaySql = $@"Update notifications.smsnotifications
                SET gatewayreference = '{gatewayReference}'
                WHERE alternateid = '{smsNotification.Id}'";

        await PostgreUtil.RunSql(setGatewaySql);

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, null, SmsNotificationResultType.Delivered, gatewayReference, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        var completedCount = await SelectOrdersCompletedCount(order);
        var statusFeedCount = await PostgreUtil.SelectStatusFeedEntryCount(order.Id);
        var notificationLogCount = await PostgreUtil.SelectNotificationLogEntryCount(order.Id);

        Assert.Equal(1, completedCount);
        Assert.Equal(1, statusFeedCount);
        Assert.Equal(1, notificationLogCount);
    }

    [Fact]
    public async Task UpdateSendStatus_WithNotificationId_ShouldUpdateNotificationStatusAndGatewayReference()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        string gatewayReference = Guid.NewGuid().ToString();

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, smsNotification.Id, SmsNotificationResultType.Accepted, gatewayReference, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        string sql = $@"SELECT count(1) 
              FROM notifications.smsnotifications sms
              WHERE sms.alternateid = '{smsNotification.Id}' 
              AND sms.result  = '{SmsNotificationResultType.Accepted}' 
              AND sms.gatewayreference = '{gatewayReference}'";

        int actualCount = await PostgreUtil.RunSqlReturnOutput<int>(sql);

        Assert.Equal(1, actualCount);
    }

    [Fact]
    public async Task UpdateSendStatus_WithNotificationId_ShouldUpdateNotificationStatus()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, smsNotification.Id, SmsNotificationResultType.Accepted, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        string sql = $@"SELECT count(1) 
              FROM notifications.smsnotifications sms
              WHERE sms.alternateid = '{smsNotification.Id}' 
              AND sms.result  = '{SmsNotificationResultType.Accepted}'";

        int actualCount = await PostgreUtil.RunSqlReturnOutput<int>(sql);

        Assert.Equal(1, actualCount);
    }

    [Fact]
    public async Task UpdateSmsNotificationResult_ShouldSupportAllEnumValuesInDatabase()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        // Act & Assert
        foreach (SmsNotificationResultType resultType in Enum.GetValues<SmsNotificationResultType>())
        {
            try
            {
                string sql = $@"
                UPDATE notifications.smsnotifications 
                SET result = '{resultType}'
                WHERE alternateid = '{smsNotification.Id}';";

                await PostgreUtil.RunSql(sql);
            }
            catch (Exception ex)
            {
                Assert.Fail($"Exception thrown for SmsNotificationResultType: {resultType}. Exception: {ex.Message}");
            }
        }
    }

    [Fact]
    public async Task TerminateExpiredNotifications_ShouldSetNotificationToFailed_CompleteOrder_AndInsertToFeed()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // modify the notification to simulate an expired notification
        string sql = $@"
            UPDATE notifications.smsnotifications 
            SET result = 'Accepted', 
                expirytime = NOW() - INTERVAL '3 day' 
            WHERE alternateid = '{smsNotification.Id}';";

        await PostgreUtil.RunSql(sql);

        // Act
        await repo.TerminateExpiredNotifications();

        // Assert
        var result = await SelectSmsNotificationStatus(smsNotification.Id);
        Assert.NotNull(result);
        Assert.Equal(SmsNotificationResultType.Failed_TTL.ToString(), result);

        var count = await PostgreUtil.SelectStatusFeedEntryCount(order.Id);
        Assert.Equal(1, count); // Ensure that the status feed entry was created

        var orderStatus = await PostgreUtil.RunSqlReturnOutput<string>($"SELECT processedstatus FROM notifications.orders WHERE alternateid = '{order.Id}'");
        Assert.Equal(OrderProcessingStatus.Completed.ToString(), orderStatus);
    }

    [Fact]
    public async Task UpdateSendStatus_WithInvalidNotificationId_ThrowsInvalidNotificationIdentifierException()
    {
        // Arrange
        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        Guid emptyGuid = Guid.Empty;
        SmsNotificationResultType resultType = SmsNotificationResultType.Failed;

        // Act & Assert
        var exception = await Assert.ThrowsAsync<InvalidNotificationIdentifierException>(async () =>
        {
            await repo.UpdateSendStatusAsync(new UnitOfWork(), emptyGuid, resultType, cancellationToken: TestContext.Current.CancellationToken);
        });

        Assert.Equal("The provided SMS identifier is invalid.", exception.Message);
    }

    [Fact]
    public async Task UpdateSendStatus_WithNullNotificationIdAndWhitespaceGatewayReference_ThrowsInvalidNotificationIdentifierException()
    {
        // Arrange
        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act & Assert
        var exception = await Assert.ThrowsAsync<InvalidNotificationIdentifierException>(async () =>
        {
            await repo.UpdateSendStatusAsync(new UnitOfWork(), null, SmsNotificationResultType.Accepted, "   ", cancellationToken: TestContext.Current.CancellationToken);
        });

        Assert.Equal("The provided SMS identifier is invalid.", exception.Message);
    }

    [Fact]
    public async Task UpdateSendStatus_WithoutNotificationId_WithGatewayRef()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        string gatewayReference = Guid.NewGuid().ToString();

        string setGateqwaySql = $@"Update notifications.smsnotifications 
                SET gatewayreference = '{gatewayReference}'
                WHERE alternateid = '{smsNotification.Id}'";

        await PostgreUtil.RunSql(setGateqwaySql);

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, Guid.Empty, SmsNotificationResultType.Accepted, gatewayReference, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        string sql = $@"SELECT count(1) 
              FROM notifications.smsnotifications sms
              WHERE sms.alternateid = '{smsNotification.Id}'
              AND sms.result = '{SmsNotificationResultType.Accepted}'
              AND sms.gatewayreference = '{gatewayReference}'";

        int actualCount = await PostgreUtil.RunSqlReturnOutput<int>(sql);

        Assert.Equal(1, actualCount);
    }

    [Fact]
    public async Task UpdateSendStatusDelivered_WithNotificationId_OrderStatusIsSetToCompleted()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, smsNotification.Id, SmsNotificationResultType.Delivered, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        string sql = $@"SELECT count(1) 
              FROM notifications.orders o
              WHERE o.alternateid = '{order.Id}'
              AND o.processedstatus = '{OrderProcessingStatus.Completed}'";

        int actualCount = await PostgreUtil.RunSqlReturnOutput<int>(sql);

        Assert.Equal(1, actualCount);
    }

    [Fact]
    public async Task UpdateSendStatusDelivered_WithGatewayRef_OrderStatusIsSetToCompleted()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        string gatewayReference = Guid.NewGuid().ToString();

        string setGateqwaySql = $@"Update notifications.smsnotifications 
                SET gatewayreference = '{gatewayReference}'
                WHERE alternateid = '{smsNotification.Id}'";

        await PostgreUtil.RunSql(setGateqwaySql);

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, null, SmsNotificationResultType.Delivered, gatewayReference, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        string sql = $@"SELECT count(1) 
              FROM notifications.orders o
              WHERE o.alternateid = '{order.Id}'
              AND o.processedstatus = '{OrderProcessingStatus.Completed}'";

        int actualCount = await PostgreUtil.RunSqlReturnOutput<int>(sql);

        Assert.Equal(1, actualCount);
    }

    [Fact]
    public async Task UpdateSendStatus_UsingNonExistingGatewayRef_ThrowsNotificationNotFoundException()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = (SmsNotificationRepository)ServiceUtil
          .GetServices([typeof(ISmsNotificationRepository)])
          .First(i => i.GetType() == typeof(SmsNotificationRepository));

        string gatewayReference = Guid.NewGuid().ToString();
        string nonExistingGatewayReference = Guid.NewGuid().ToString();

        string setGateqwaySql = $@"Update notifications.smsnotifications 
                SET gatewayreference = '{gatewayReference}'
                WHERE alternateid = '{smsNotification.Id}'";

        await PostgreUtil.RunSql(setGateqwaySql);

        // Act & Assert
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        var exception = await Assert.ThrowsAsync<NotificationNotFoundException>(async () =>
        {
            await repo.UpdateSendStatusAsync(
                unitOfWork,
                notificationId: null,
                gatewayReference: nonExistingGatewayReference,
                result: SmsNotificationResultType.Delivered,
                cancellationToken: TestContext.Current.CancellationToken);
        });
        await _unitOfWorkRepository.RollbackUnitOfWork(unitOfWork);

        Assert.Equal(NotificationChannel.Sms, exception.Channel);
        Assert.Equal(SendStatusIdentifierType.GatewayReference, exception.IdentifierType);
        Assert.Equal(nonExistingGatewayReference, exception.Identifier);
        Assert.Equal(SmsNotificationResultType.New.ToString(), await SelectSmsNotificationStatus(smsNotification.Id));
        string storedGatewayReference = await PostgreUtil.RunSqlReturnOutput<string>(
            $"SELECT gatewayreference FROM notifications.smsnotifications WHERE alternateid = '{smsNotification.Id}'");
        Assert.Equal(gatewayReference, storedGatewayReference);
    }

    [Fact]
    public async Task UpdateSendStatus_GivenExpiredNotification_ThrowsNotificationExpiredException()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = (SmsNotificationRepository)ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .First(i => i.GetType() == typeof(SmsNotificationRepository));

        var expiryTime = DateTime.UtcNow.AddMinutes(-10);
        var originalResultTime = DateTime.UtcNow.AddHours(-2);
        string originalGatewayReference = Guid.NewGuid().ToString();

        // Update the expiry time to be in the past (expired 10 minutes ago)
        string setExpirySql = $@"UPDATE notifications.smsnotifications
                SET expirytime = @expirytime,
                    gatewayreference = @gatewayReference,
                    resulttime = @resulttime
                WHERE alternateid = @notificationId";
        await PostgreUtil.RunSql(
            setExpirySql,
            new Npgsql.NpgsqlParameter("@expirytime", expiryTime),
            new NpgsqlParameter("@gatewayReference", originalGatewayReference),
            new NpgsqlParameter("@resulttime", originalResultTime),
            new NpgsqlParameter("@notificationId", smsNotification.Id));

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        var ex = await Assert.ThrowsAsync<NotificationExpiredException>(() =>
            repo.UpdateSendStatusAsync(unitOfWork, smsNotification.Id, SmsNotificationResultType.Delivered, gatewayReference: null, cancellationToken: TestContext.Current.CancellationToken));

        await using NpgsqlCommand stateCommand = new(
            "SELECT result, resulttime, gatewayreference FROM notifications.smsnotifications WHERE alternateid = @notificationId",
            unitOfWork.Connection,
            unitOfWork.Transaction);
        stateCommand.Parameters.AddWithValue("@notificationId", smsNotification.Id);
        await using NpgsqlDataReader stateReader = await stateCommand.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await stateReader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(SmsNotificationResultType.New.ToString(), stateReader.GetString(0));
        Assert.Equal(originalResultTime, stateReader.GetDateTime(1), TimeSpan.FromSeconds(1));
        Assert.Equal(originalGatewayReference, stateReader.GetString(2));
        await stateReader.CloseAsync();

        await _unitOfWorkRepository.RollbackUnitOfWork(unitOfWork);

        // Assert: exception details
        Assert.Equal(NotificationChannel.Sms, ex.Channel);
        Assert.Equal(SendStatusIdentifierType.NotificationId, ex.IdentifierType);
        Assert.Equal(smsNotification.Id.ToString(), ex.Identifier);

        // Assert: notification status was not updated (remains New)
        string sql = $@"
        SELECT result
        FROM notifications.smsnotifications
        WHERE alternateid = '{smsNotification.Id}'";

        string result = await PostgreUtil.RunSqlReturnOutput<string>(sql);
        Assert.Equal(SmsNotificationResultType.New.ToString(), result);

        string gatewayReference = await PostgreUtil.RunSqlReturnOutput<string>(
            $"SELECT gatewayreference FROM notifications.smsnotifications WHERE alternateid = '{smsNotification.Id}'");
        Assert.Equal(originalGatewayReference, gatewayReference);

        DateTime resultTime = await PostgreUtil.RunSqlReturnOutput<DateTime>(
            $"SELECT resulttime FROM notifications.smsnotifications WHERE alternateid = '{smsNotification.Id}'");
        Assert.Equal(originalResultTime, resultTime, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task UpdateSendStatus_SmsFailedWhileEmailPending_LogsTheFailedSmsAndWritesNoStatusFeed()
    {
        // Arrange
        (Guid orderId, _, SmsNotification sms) = await CreateOrderWithPendingEmailAndSmsAsync();
        SmsNotificationRepository sut = GetSmsRepository();

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await sut.UpdateSendStatusAsync(unitOfWork, sms.Id, SmsNotificationResultType.Failed_RecipientReserved, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        await AssertLoggedAsync(orderId, ("Sms", sms.Recipient.MobileNumber!, "Failed_RecipientReserved"));
        Assert.Equal(0, await PostgreUtil.SelectStatusFeedEntryCount(orderId));
    }

    [Fact]
    public async Task TerminateExpiredNotifications_WhileEmailPending_LogsOnlyTheExpiredSms()
    {
        // Arrange
        (Guid orderId, _, SmsNotification sms) = await CreateOrderWithPendingEmailAndSmsAsync();
        SmsNotificationRepository sut = GetSmsRepository();

        await PostgreUtil.RunSql($@"
            UPDATE notifications.smsnotifications
            SET result = 'Accepted',
                expirytime = NOW() - INTERVAL '3 day'
            WHERE alternateid = '{sms.Id}';");

        // Act
        await sut.TerminateExpiredNotifications();

        // Assert
        await AssertLoggedAsync(orderId, ("Sms", sms.Recipient.MobileNumber!, "Failed_TTL"));
        Assert.Equal(0, await PostgreUtil.SelectStatusFeedEntryCount(orderId));
    }

    private static SmsNotificationRepository GetSmsRepository()
    {
        return ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();
    }

    private async Task<(Guid OrderId, EmailNotification Email, SmsNotification Sms)> CreateOrderWithPendingEmailAndSmsAsync()
    {
        OrderRepository orderRepo = ServiceUtil
            .GetServices([typeof(IOrderRepository)])
            .OfType<OrderRepository>()
            .First();

        EmailNotificationRepository emailRepo = ServiceUtil
            .GetServices([typeof(IEmailNotificationRepository)])
            .OfType<EmailNotificationRepository>()
            .First();

        NotificationOrder order = new()
        {
            Id = Guid.NewGuid(),
            Created = DateTime.UtcNow,
            Creator = new("ttd"),
            SendersReference = $"log-per-notification-{Guid.NewGuid():N}",
            Type = OrderType.Notification,
            Templates =
            [
                new EmailTemplate("noreply@altinn.no", "Subject", "Body", EmailContentType.Plain),
                new SmsTemplate("Altinn", "sms-body")
            ]
        };

        _orderIdsToCleanup.Add(order.Id);
        await orderRepo.Create(order);
        await PostgreUtil.SetProcessingStatus(order.Id, OrderProcessingStatus.Processing);

        var email = new EmailNotification { Id = Guid.NewGuid(), OrderId = order.Id, RequestedSendTime = DateTime.UtcNow, Recipient = new() { ToAddress = $"{Guid.NewGuid():N}@example.com" }, SendResult = new(EmailNotificationResultType.New, DateTime.UtcNow) };
        var sms = new SmsNotification { Id = Guid.NewGuid(), OrderId = order.Id, RequestedSendTime = DateTime.UtcNow, Recipient = new() { MobileNumber = "+4791111111" }, SendResult = new(SmsNotificationResultType.New, DateTime.UtcNow) };

        await PostgreUtil.InsertEmailNotification(email, DateTime.UtcNow.AddDays(1));
        await PostgreUtil.InsertSmsNotification(sms, DateTime.UtcNow.AddDays(1));

        return (order.Id, email, sms);
    }

    private static async Task AssertLoggedAsync(Guid shipmentId, params (string Channel, string Destination, string Status)[] expected)
    {
        var logged = (await PostgreUtil.GetNotificationLogEntries(shipmentId))
            .Select(e => (e.Channel, e.Destination, e.Status))
            .Order()
            .ToList();

        Assert.Equal(expected.Order().ToList(), logged);
    }

    [Fact]
    public async Task UpdateSendStatusAsync_OnClaimedRowInSameUnitOfWork_SetsResultAndCompletesOrder()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: SendingTimePolicy.Anytime, simulateConsumers: true, simulateCronJob: true);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        Sms? claimed = await ExecuteClaimUntilMatchInUnitOfWorkAsync(
            (unitOfWork, cancellationToken) => ClaimAndSetContentTooLarge(repo, unitOfWork, smsNotification.Id, cancellationToken),
            sms => sms.NotificationId == smsNotification.Id,
            TestContext.Current.CancellationToken,
            commitOnMatch: true);

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(SmsNotificationResultType.Failed_ContentTooLarge.ToString(), await SelectSmsNotificationStatus(smsNotification.Id));
        Assert.Equal(1, await SelectOrdersCompletedCount(order));
        Assert.Equal(1, await PostgreUtil.SelectStatusFeedEntryCount(order.Id));
    }

    [Fact]
    public async Task UpdateSendStatusAsync_WhenUnitOfWorkIsRolledBack_LeavesResultUnchanged()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification(sendingTimePolicy: SendingTimePolicy.Anytime);
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        Sms? claimed = await ClaimAndSetContentTooLarge(
            repo,
            unitOfWork,
            smsNotification.Id,
            TestContext.Current.CancellationToken);

        await using NpgsqlCommand statusCommand = new(
            "SELECT result FROM notifications.smsnotifications WHERE alternateid = @notificationId",
            unitOfWork.Connection,
            unitOfWork.Transaction);
        statusCommand.Parameters.AddWithValue("@notificationId", smsNotification.Id);
        object? statusValue = await statusCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(statusValue);
        Assert.Equal(SmsNotificationResultType.Failed_ContentTooLarge.ToString(), (string)statusValue);

        await _unitOfWorkRepository.RollbackUnitOfWork(unitOfWork);

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(SmsNotificationResultType.New.ToString(), await SelectSmsNotificationStatus(smsNotification.Id));
    }

    [Fact]
    public async Task UpdateSendStatusAsync_GivenNonExistentNotificationId_ThrowsNotificationNotFoundException()
    {
        // Arrange
        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        Guid nonExistentNotificationId = Guid.NewGuid();

        await using var connection = await ServiceUtil.GetSharedDataSource().OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var unitOfWork = new UnitOfWork
        {
            Connection = connection,
            Transaction = transaction
        };

        // Act
        var ex = await Assert.ThrowsAsync<NotificationNotFoundException>(
            () => repo.UpdateSendStatusAsync(unitOfWork, nonExistentNotificationId, SmsNotificationResultType.Failed_ContentTooLarge, cancellationToken: TestContext.Current.CancellationToken));
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(NotificationChannel.Sms, ex.Channel);
        Assert.Equal(SendStatusIdentifierType.NotificationId, ex.IdentifierType);
        Assert.Equal(nonExistentNotificationId.ToString(), ex.Identifier);
    }

    [Fact]
    public async Task UpdateSendStatusAsync_GivenNonExistentNotificationIdAndGatewayReference_ReportsNotificationId()
    {
        // Arrange
        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        Guid nonExistentNotificationId = Guid.NewGuid();
        string gatewayReference = Guid.NewGuid().ToString();
        (NotificationOrder otherOrder, SmsNotification otherSmsNotification) =
            await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(otherOrder.Id);

        await PostgreUtil.RunSql(
            "UPDATE notifications.smsnotifications SET gatewayreference = @gatewayReference WHERE alternateid = @notificationId",
            new NpgsqlParameter("@gatewayReference", gatewayReference),
            new NpgsqlParameter("@notificationId", otherSmsNotification.Id));

        await using var connection = await ServiceUtil.GetSharedDataSource().OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var unitOfWork = new UnitOfWork
        {
            Connection = connection,
            Transaction = transaction
        };

        // Act
        var ex = await Assert.ThrowsAsync<NotificationNotFoundException>(
            () => repo.UpdateSendStatusAsync(unitOfWork, nonExistentNotificationId, SmsNotificationResultType.Accepted, gatewayReference: gatewayReference, cancellationToken: TestContext.Current.CancellationToken));
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(NotificationChannel.Sms, ex.Channel);
        Assert.Equal(SendStatusIdentifierType.NotificationId, ex.IdentifierType);
        Assert.Equal(nonExistentNotificationId.ToString(), ex.Identifier);
        Assert.Equal(SmsNotificationResultType.New.ToString(), await SelectSmsNotificationStatus(otherSmsNotification.Id));

        string storedGatewayReference = await PostgreUtil.RunSqlReturnOutput<string>(
            $"SELECT gatewayreference FROM notifications.smsnotifications WHERE alternateid = '{otherSmsNotification.Id}'");
        Assert.Equal(gatewayReference, storedGatewayReference);
    }

    [Fact]
    public async Task UpdateSendStatusAsync_GivenEmptyNotificationId_ThrowsInvalidNotificationIdentifierException()
    {
        // Arrange
        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        var exception = await Assert.ThrowsAsync<InvalidNotificationIdentifierException>(
            () => repo.UpdateSendStatusAsync(new UnitOfWork(), Guid.Empty, SmsNotificationResultType.Failed_ContentTooLarge, cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal("The provided SMS identifier is invalid.", exception.Message);
    }

    // Updates the claimed row on the claiming transaction, which holds the row lock. A separate connection would block.
    private static async Task<Sms?> ClaimAndSetContentTooLarge(SmsNotificationRepository repo, UnitOfWork unitOfWork, Guid notificationId, CancellationToken cancellationToken)
    {
        Sms? claimed = await repo.GetNewNotification(unitOfWork, cancellationToken, SendingTimePolicy.Anytime);
        if (claimed?.NotificationId == notificationId)
        {
            await repo.UpdateSendStatusAsync(unitOfWork, notificationId, SmsNotificationResultType.Failed_ContentTooLarge, cancellationToken: cancellationToken);
        }

        return claimed;
    }

    private static async Task<int> SelectOrdersCompletedCount(NotificationOrder order)
    {
        string sql = $@"SELECT count(1) 
              FROM notifications.orders o
              WHERE o.alternateid = '{order.Id}'
              AND o.processedstatus = '{OrderProcessingStatus.Completed}'";
        int actualCount = await PostgreUtil.RunSqlReturnOutput<int>(sql);
        return actualCount;
    }

    private static async Task<string> SelectSmsNotificationStatus(Guid notificationId)
    {
        string sql = $"select result from notifications.smsnotifications where alternateid = '{notificationId}'";
        return await PostgreUtil.RunSqlReturnOutput<string>(sql);
    }

    [Fact]
    public async Task UpdateSendStatus_WithDeliveryReport_PersistsDeliveryReportToDatabase()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        string gatewayReference = Guid.NewGuid().ToString();
        string deliveryReport = """{"messageId":"test-gw","status":"Delivered","deliveryStatusDetails":{"statusMessage":"OK"}}""";

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, smsNotification.Id, SmsNotificationResultType.Delivered, gatewayReference, deliveryReport, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert — result and gatewayReference updated
        Assert.Equal(SmsNotificationResultType.Delivered.ToString(), await SelectSmsNotificationStatus(smsNotification.Id));

        string storedGatewayReference = await PostgreUtil.RunSqlReturnOutput<string>(
            $"SELECT gatewayreference FROM notifications.smsnotifications WHERE alternateid = '{smsNotification.Id}'");
        Assert.Equal(gatewayReference, storedGatewayReference);

        // Assert — delivery report JSON is persisted and round-trips correctly
        string reportSql = $@"
            SELECT deliveryreport::text FROM notifications.smsnotifications
            WHERE alternateid = '{smsNotification.Id}'";

        string? persistedReport = await PostgreUtil.RunSqlReturnOutput<string?>(reportSql);
        Assert.NotNull(persistedReport);

        using var expected = System.Text.Json.JsonDocument.Parse(deliveryReport);
        using var actual = System.Text.Json.JsonDocument.Parse(persistedReport!);
        Assert.True(System.Text.Json.JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
    }

    [Fact]
    public async Task UpdateSendStatus_WithNullDeliveryReport_LeavesDeliveryReportColumnNull()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        string gatewayReference = Guid.NewGuid().ToString();

        // Act — no delivery report supplied
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(unitOfWork, smsNotification.Id, SmsNotificationResultType.Accepted, gatewayReference, deliveryReport: null, cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert — deliveryreport column should remain NULL
        Assert.Equal(SmsNotificationResultType.Accepted.ToString(), await SelectSmsNotificationStatus(smsNotification.Id));
        string storedGatewayReference = await PostgreUtil.RunSqlReturnOutput<string>(
            $"SELECT gatewayreference FROM notifications.smsnotifications WHERE alternateid = '{smsNotification.Id}'");
        Assert.Equal(gatewayReference, storedGatewayReference);

        string sql = $@"
            SELECT deliveryreport::text FROM notifications.smsnotifications
            WHERE alternateid = '{smsNotification.Id}'";

        string? persistedReport = await PostgreUtil.RunSqlReturnOutput<string?>(sql);
        Assert.Null(persistedReport);
    }

    [Fact]
    public async Task UpdateSendStatus_WithWhitespaceDeliveryReport_LeavesDeliveryReportColumnNull()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        string gatewayReference = Guid.NewGuid().ToString();

        // Act
        UnitOfWork unitOfWork = await _unitOfWorkRepository.StartUnitOfWork();
        await repo.UpdateSendStatusAsync(
            unitOfWork,
            smsNotification.Id,
            SmsNotificationResultType.Accepted,
            gatewayReference: gatewayReference,
            deliveryReport: "   ",
            cancellationToken: TestContext.Current.CancellationToken);
        await _unitOfWorkRepository.CommitUnitOfWork(unitOfWork);

        // Assert
        Assert.Equal(SmsNotificationResultType.Accepted.ToString(), await SelectSmsNotificationStatus(smsNotification.Id));
        string storedGatewayReference = await PostgreUtil.RunSqlReturnOutput<string>(
            $"SELECT gatewayreference FROM notifications.smsnotifications WHERE alternateid = '{smsNotification.Id}'");
        Assert.Equal(gatewayReference, storedGatewayReference);

        string reportSql = $@"
            SELECT deliveryreport::text FROM notifications.smsnotifications
            WHERE alternateid = '{smsNotification.Id}'";

        string? persistedReport = await PostgreUtil.RunSqlReturnOutput<string?>(reportSql);
        Assert.Null(persistedReport);
    }

    [Fact]
    public async Task PersistSubstitutedSender_ValidNotificationId_PersistsSubstitutedSenderToDatabase()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);
        (NotificationOrder siblingOrder, SmsNotification siblingSmsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(siblingOrder.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        const string substitutedSender = "+4775006000";

        // Act
        await PersistSubstitutedSenderWithUnitOfWorkAsync(repo, smsNotification.Id, substitutedSender);

        // Assert
        string sql = "SELECT substitutedsender FROM notifications.smsnotifications WHERE alternateid = @id";

        string? persistedSubstitutedSender = await PostgreUtil.RunSqlReturnOutput<string?>(sql, new NpgsqlParameter("@id", smsNotification.Id));
        Assert.Equal(substitutedSender, persistedSubstitutedSender);

        string? siblingSubstitutedSender = await PostgreUtil.RunSqlReturnOutput<string?>(
            "SELECT substitutedsender FROM notifications.smsnotifications WHERE alternateid = @id",
            new NpgsqlParameter("@id", siblingSmsNotification.Id));
        Assert.Null(siblingSubstitutedSender);
    }

    [Fact]
    public async Task PersistSubstitutedSender_CalledTwice_OverwritesPreviousSubstitutedSender()
    {
        // Arrange
        (NotificationOrder order, SmsNotification smsNotification) = await PostgreUtil.PopulateDBWithOrderAndSmsNotification();
        _orderIdsToCleanup.Add(order.Id);

        SmsNotificationRepository repo = ServiceUtil
            .GetServices([typeof(ISmsNotificationRepository)])
            .OfType<SmsNotificationRepository>()
            .First();

        // Act
        await PersistSubstitutedSenderWithUnitOfWorkAsync(repo, smsNotification.Id, "+4775006000");
        string sql = "SELECT substitutedsender FROM notifications.smsnotifications WHERE alternateid = @id";
        string? firstSender = await PostgreUtil.RunSqlReturnOutput<string?>(sql, new NpgsqlParameter("@id", smsNotification.Id));

        await PersistSubstitutedSenderWithUnitOfWorkAsync(repo, smsNotification.Id, "+4775006001");

        // Assert
        Assert.Equal("+4775006000", firstSender);

        string? persistedSubstitutedSender = await PostgreUtil.RunSqlReturnOutput<string?>(sql, new NpgsqlParameter("@id", smsNotification.Id));
        Assert.Equal("+4775006001", persistedSubstitutedSender);
    }

    [Fact]
    public async Task PersistSubstitutedSender_UnknownNotificationId_DoesNotThrowAndLogsWarning()
    {
        // Arrange
        var loggerMock = new Mock<ILogger<SmsNotificationRepository>>();
        Guid unknownNotificationId = Guid.NewGuid();
        var repo = new SmsNotificationRepository(
            ServiceUtil.GetSharedDataSource(),
            loggerMock.Object,
            Options.Create(new NotificationConfig()));

        // Act — no matching row, but this is a best-effort write, so no exception is expected.
        await PersistSubstitutedSenderWithUnitOfWorkAsync(repo, unknownNotificationId, "+4775006000");

        // Assert
        loggerMock.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) =>
                    v != null
                    && v.ToString() == $"No rows were updated when persisting substituted sender for SMS notification with ID {unknownNotificationId}. This may indicate that the notification does not exist."),
                null,
                It.Is<Func<It.IsAnyType, Exception?, string>>((v, t) => true)),
            Times.Once);
    }

    [Fact]
    public async Task PersistSubstitutedSender_InvalidUnitOfWork_ThrowsInvalidOperationException()
    {
        // Arrange
        var loggerMock = new Mock<ILogger<SmsNotificationRepository>>();
        var repo = new SmsNotificationRepository(
            ServiceUtil.GetSharedDataSource(),
            loggerMock.Object,
            Options.Create(new NotificationConfig()));

        UnitOfWork invalidUnitOfWork = new();

        // Act
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.PersistSubstitutedSender(invalidUnitOfWork, Guid.NewGuid(), "+4775006000"));

        // Assert
        Assert.Equal("Connection property has not been initialized.", exception.Message);
    }

    [Fact]
    public async Task PersistSubstitutedSender_EmptyNotificationId_ThrowsInvalidNotificationIdentifierExceptionBeforePersisting()
    {
        // Arrange
        var repo = new SmsNotificationRepository(
            ServiceUtil.GetSharedDataSource(),
            Mock.Of<ILogger<SmsNotificationRepository>>(),
            Options.Create(new NotificationConfig()));

        // Act
        var exception = await Assert.ThrowsAsync<InvalidNotificationIdentifierException>(
            () => repo.PersistSubstitutedSender(new UnitOfWork(), Guid.Empty, "+4775006000"));

        // Assert
        Assert.Equal("The provided SMS identifier is invalid.", exception.Message);
    }

    [Fact]
    public async Task PersistSubstitutedSender_NullSender_ThrowsArgumentNullExceptionBeforePersisting()
    {
        // Arrange
        var repo = new SmsNotificationRepository(
            ServiceUtil.GetSharedDataSource(),
            Mock.Of<ILogger<SmsNotificationRepository>>(),
            Options.Create(new NotificationConfig()));

        // Act & Assert - validation happens before the try/catch, so the exception propagates
        // directly and is neither wrapped in InvalidOperationException nor logged.
        ArgumentNullException exception = await Assert.ThrowsAsync<ArgumentNullException>(
            () => repo.PersistSubstitutedSender(new UnitOfWork(), Guid.NewGuid(), null!));
        Assert.Equal("sender", exception.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task PersistSubstitutedSender_EmptyOrWhitespaceSender_ThrowsArgumentExceptionBeforePersisting(string sender)
    {
        // Arrange
        var repo = new SmsNotificationRepository(
            ServiceUtil.GetSharedDataSource(),
            Mock.Of<ILogger<SmsNotificationRepository>>(),
            Options.Create(new NotificationConfig()));

        // Act & Assert - validation happens before the try/catch, so the exception propagates
        // directly and is neither wrapped in InvalidOperationException nor logged.
        ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(
            () => repo.PersistSubstitutedSender(new UnitOfWork(), Guid.NewGuid(), sender));
        Assert.Equal("sender", exception.ParamName);
    }
}
