using System.Data;

using Altinn.Notifications.Core.Configuration;
using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Exceptions;
using Altinn.Notifications.Core.Models;
using Altinn.Notifications.Core.Models.Notification;
using Altinn.Notifications.Core.Models.Orders;
using Altinn.Notifications.Core.Persistence;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;
using NpgsqlTypes;

namespace Altinn.Notifications.Persistence.Repository;

/// <summary>
/// Implements the repository logic for SMS notifications.
/// </summary>
public class SmsNotificationRepository : NotificationRepositoryBase, ISmsNotificationRepository
{
    private const string _smsSourceIdentifier = "SMS";
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<SmsNotificationRepository> _logger;

    private const string _claimAnytimeSmsSql = "select * from notifications.claim_anytime_sms_v2()";
    private const string _claimDaytimeSmsSql = "select * from notifications.claim_daytime_sms_v2()";
    private const string _claimRetryAnytimeSmsSql = "select * from notifications.claim_retry_anytime_sms($1)"; // (_retry_delay)
    private const string _claimRetryDaytimeSmsSql = "select * from notifications.claim_retry_daytime_sms($1)"; // (_retry_delay)
    private const string _getConditionEndpointSql = "select o.notificationorder->>'ConditionEndpoint' from notifications.smsnotifications n join notifications.orders o on o._id = n._orderid where n.alternateid = $1"; // (_alternateid)
    private const string _setRetrySql = "call notifications.updatesmsretry($1, $2)"; // (_alternateid, _retryreason)
    private const string _insertNewSmsNotificationSql = "call notifications.insertsmsnotification_v3($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)"; // (_orderid, _alternateid, _recipientorgno, _recipientnin, _mobilenumber, _customizedbody, _result, _resulttime, _expirytime, _sendingtimepolicy)
    private const string _getSmsInsertValuesSql = "SELECT _id, notificationorder FROM notifications.orders WHERE alternateid = $1";

    private const string _persistSubstitutedSenderSql = "update notifications.smsnotifications set substitutedsender = $2 where alternateid = $1"; // (_alternateid, _substitutedsender)
    private const string _updateSmsNotificationSql = "select * from notifications.updatesmsnotification_v3($1, $2, $3, $4)"; // (_result, _gatewayreference, _alternateid, _deliveryreport)

    /// <inheritdoc/>
    protected override string SourceIdentifier => _smsSourceIdentifier;

    /// <inheritdoc/>
    protected override NotificationChannel Channel => NotificationChannel.Sms;

    /// <summary>
    /// Initializes a new instance of the <see cref="SmsNotificationRepository"/> class.
    /// </summary>
    /// <param name="dataSource">The npgsql data source.</param>
    /// <param name="logger">The logger associated with this implementation of the ISmsNotificationRepository</param>
    /// <param name="config">The notification configuration</param>
    public SmsNotificationRepository(NpgsqlDataSource dataSource, ILogger<SmsNotificationRepository> logger, IOptions<NotificationConfig> config) : base(dataSource, logger, config)
    {
        _dataSource = dataSource;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task AddNotification(SmsNotification notification, DateTime expiry)
    {
        await using NpgsqlCommand valueCommand = _dataSource.CreateCommand(_getSmsInsertValuesSql);
        valueCommand.Parameters.AddWithValue(NpgsqlDbType.Uuid, notification.OrderId);

        await using NpgsqlDataReader valueReader = await valueCommand.ExecuteReaderAsync();
        if (!await valueReader.ReadAsync())
        {
            throw new InvalidOperationException($"Order {notification.OrderId} not found when adding SMS notification");
        }

        long internalId = valueReader.GetInt64(0);
        NotificationOrder order = await valueReader.GetFieldValueAsync<NotificationOrder>(1);
        short sendingTimePolicy = order.SmsSendingTimePolicy == SendingTimePolicy.Anytime ? (short)1 : (short)2;

        await using NpgsqlCommand pgcom = _dataSource.CreateCommand(_insertNewSmsNotificationSql);

        pgcom.Parameters.AddWithValue(NpgsqlDbType.Bigint, internalId);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Uuid, notification.Id);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, notification.Recipient.OrganizationNumber ?? (object)DBNull.Value);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, notification.Recipient.NationalIdentityNumber ?? (object)DBNull.Value);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, notification.Recipient.MobileNumber);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, notification.Recipient.CustomizedBody ?? (object)DBNull.Value);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, notification.SendResult.Result.ToString());
        pgcom.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, notification.SendResult.ResultTime);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, expiry);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Smallint, sendingTimePolicy);

        await pgcom.ExecuteNonQueryAsync();
    }

    /// <inheritdoc/>
    public async Task<Sms?> GetNewNotification(UnitOfWork unitOfWork, CancellationToken cancellationToken, SendingTimePolicy sendingTimePolicy = SendingTimePolicy.Daytime)
    {
        string claimSmsForSending = sendingTimePolicy switch
        {
            SendingTimePolicy.Anytime => _claimAnytimeSmsSql,
            _ => _claimDaytimeSmsSql,
        };

        await using var command = new NpgsqlCommand(claimSmsForSending, unitOfWork.Connection, unitOfWork.Transaction);
        return await ReadNewSmsAsync(command, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<Sms?> GetNewRetryNotification(UnitOfWork unitOfWork, CancellationToken cancellationToken, SendingTimePolicy sendingTimePolicy = SendingTimePolicy.Daytime)
    {
        string claimSql = sendingTimePolicy switch
        {
            SendingTimePolicy.Anytime => _claimRetryAnytimeSmsSql,
            _ => _claimRetryDaytimeSmsSql,
        };

        await using var command = new NpgsqlCommand(claimSql, unitOfWork.Connection, unitOfWork.Transaction);
        command.Parameters.AddWithValue(NpgsqlDbType.Interval, RetryDelay);
        return await ReadNewSmsAsync(command, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Uri?> GetConditionEndpointAsync(UnitOfWork unitOfWork, Guid notificationId, CancellationToken cancellationToken)
    {
        return ReadConditionEndpointAsync(unitOfWork, _getConditionEndpointSql, notificationId, cancellationToken);
    }

    /// <inheritdoc/>
    public Task SetRetryStatusAsync(UnitOfWork unitOfWork, Guid notificationId, string retryReason, CancellationToken cancellationToken)
    {
        return SetRetryAsync(unitOfWork, _setRetrySql, notificationId, retryReason, cancellationToken);
    }

    private static async Task<Sms?> ReadNewSmsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new Sms(
            await reader.GetFieldValueAsync<Guid>("alternateid", cancellationToken),
            await reader.GetFieldValueAsync<string>("sendernumber", cancellationToken),
            await reader.GetFieldValueAsync<string>("mobilenumber", cancellationToken),
            await reader.GetFieldValueAsync<string>("body", cancellationToken),
            await reader.GetFieldValueAsync<string>("creatorname", cancellationToken));
    }

    /// <inheritdoc/>
    public async Task UpdateSendStatusAsync(UnitOfWork unitOfWork, Guid? notificationId, SmsNotificationResultType result, string? gatewayReference = null, string? deliveryReport = null, CancellationToken cancellationToken = default)
    {
        var hasNotificationId = notificationId is Guid id && id != Guid.Empty;
        var hasGatewayReference = !string.IsNullOrWhiteSpace(gatewayReference);
        if (!hasGatewayReference && !hasNotificationId)
        {
            throw new InvalidNotificationIdentifierException("The provided SMS identifier is invalid.");
        }

        var (identifier, identifierType) = hasNotificationId
            ? (notificationId!.Value.ToString(), SendStatusIdentifierType.NotificationId)
            : (gatewayReference!, SendStatusIdentifierType.GatewayReference);

        await ExecuteUpdateAsync(
            unitOfWork,
            _updateSmsNotificationSql,
            pgcom =>
            {
                pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, result.ToString());
                pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, string.IsNullOrWhiteSpace(gatewayReference) ? DBNull.Value : gatewayReference);
                pgcom.Parameters.AddWithValue(NpgsqlDbType.Uuid, hasNotificationId ? notificationId!.Value : DBNull.Value);
                pgcom.Parameters.AddWithValue(NpgsqlDbType.Jsonb, string.IsNullOrWhiteSpace(deliveryReport) ? DBNull.Value : deliveryReport);
            },
            identifier,
            identifierType,
            isIntermediateStatus: result == SmsNotificationResultType.Accepted,
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task PersistSubstitutedSender(UnitOfWork unitOfWork, Guid notificationId, string sender)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sender);
        if (notificationId == Guid.Empty)
        {
            throw new InvalidNotificationIdentifierException("The provided SMS identifier is invalid.");
        }

        await using NpgsqlCommand pgcom = new(_persistSubstitutedSenderSql, unitOfWork.Connection, unitOfWork.Transaction);

        pgcom.Parameters.AddWithValue(NpgsqlDbType.Uuid, notificationId);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, sender);

        var rowsAffected = await pgcom.ExecuteNonQueryAsync();

        if (rowsAffected == 0)
        {
            _logger.LogWarning("No rows were updated when persisting substituted sender for SMS notification with ID {NotificationId}. This may indicate that the notification does not exist.", notificationId);
        }
    }
}
