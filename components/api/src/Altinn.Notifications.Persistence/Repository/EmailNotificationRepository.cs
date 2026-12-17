using System.Data;
using System.Text.Json;

using Altinn.Notifications.Core;
using Altinn.Notifications.Core.Configuration;
using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Exceptions;
using Altinn.Notifications.Core.Models;
using Altinn.Notifications.Core.Models.Files;
using Altinn.Notifications.Core.Persistence;
using Altinn.Notifications.Persistence.Extensions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;
using NpgsqlTypes;

namespace Altinn.Notifications.Persistence.Repository;

/// <summary>
/// Implements persistence operations for email notifications.
/// </summary>
/// <param name="dataSource">The npgsql data source.</param>
/// <param name="logger">The logger associated with this implementation of the IEmailNotificationRepository</param>
/// <param name="config">The notification configuration</param>
public class EmailNotificationRepository(NpgsqlDataSource dataSource, ILogger<EmailNotificationRepository> logger, IOptions<NotificationConfig> config) : NotificationRepositoryBase(dataSource, logger, config), IEmailNotificationRepository
{
    private const string _emailSourceIdentifier = "EMAIL";
    private const string _claimAnytimeEmailSql = "SELECT * FROM notifications.claim_anytime_email()";
    private const string _claimDaytimeEmailSql = "SELECT * FROM notifications.claim_daytime_email()";
    private const string _getComposedEmailNotificationSql = "SELECT * FROM notifications.claim_composed_email()";
    private const string _claimRetryAnytimeEmailSql = "SELECT * FROM notifications.claim_retry_anytime_email($1)"; // $1=retry delay
    private const string _claimRetryDaytimeEmailSql = "SELECT * FROM notifications.claim_retry_daytime_email($1)"; // $1=retry delay
    private const string _claimRetryComposedEmailSql = "SELECT * FROM notifications.claim_retry_composed_email($1)"; // $1=retry delay
    private const string _getConditionEndpointSql = "SELECT o.notificationorder->>'ConditionEndpoint' FROM notifications.emailnotifications n JOIN notifications.orders o ON o._id = n._orderid WHERE n.alternateid = $1"; // $1=alternateid
    private const string _setRetrySql = "CALL notifications.updateemailretry($1, $2)"; // $1=alternateid, $2=retryreason
    private const string _updateEmailNotificationSql = "select * from notifications.updateemailnotification_v4($1, $2, $3, $4, $5)"; // $1=result, $2=operationid, $3=alternateid, $4=deliveryreport, $5=total_attachment_size_bytes

    /// <inheritdoc/>
    protected override string SourceIdentifier => _emailSourceIdentifier;

    /// <inheritdoc/>
    protected override NotificationChannel Channel => NotificationChannel.Email;

    /// <inheritdoc/>
    public async Task UpdateSendStatusAsync(UnitOfWork unitOfWork, Guid? notificationId, EmailNotificationResultType status, string? operationId = null, string? deliveryReport = null, long? totalAttachmentSizeBytes = null, CancellationToken cancellationToken = default)
    {
        var hasNotificationId = notificationId is Guid id && id != Guid.Empty;
        var hasOperationId = !string.IsNullOrWhiteSpace(operationId);
        if (!hasOperationId && !hasNotificationId)
        {
            throw new InvalidNotificationIdentifierException("The provided Email identifier is invalid.");
        }

        var (identifier, identifierType) = hasNotificationId
            ? (notificationId!.Value.ToString(), SendStatusIdentifierType.NotificationId)
            : (operationId!, SendStatusIdentifierType.OperationId);

        await ExecuteUpdateAsync(
            unitOfWork,
            _updateEmailNotificationSql,
            pgcom =>
            {
                pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, status.ToString());
                pgcom.Parameters.AddWithValue(NpgsqlDbType.Text, string.IsNullOrWhiteSpace(operationId) ? DBNull.Value : operationId);
                pgcom.Parameters.AddWithValue(NpgsqlDbType.Uuid, hasNotificationId ? notificationId!.Value : DBNull.Value);
                pgcom.Parameters.AddWithValue(NpgsqlDbType.Jsonb, string.IsNullOrWhiteSpace(deliveryReport) ? DBNull.Value : deliveryReport);
                pgcom.Parameters.AddWithValue(NpgsqlDbType.Bigint, (object?)totalAttachmentSizeBytes ?? DBNull.Value);
            },
            identifier,
            identifierType,
            isIntermediateStatus: status == EmailNotificationResultType.Succeeded,
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<Email?> GetNewNotificationAsync(UnitOfWork unitOfWork, CancellationToken cancellationToken, SendingTimePolicy sendingTimePolicy = SendingTimePolicy.Anytime)
    {
        string claimEmailForSending = sendingTimePolicy switch
        {
            SendingTimePolicy.Daytime => _claimDaytimeEmailSql,
            _ => _claimAnytimeEmailSql,
        };

        await using NpgsqlCommand pgcom = new(claimEmailForSending, unitOfWork.Connection, unitOfWork.Transaction);
        return await ReadNewNotificationAsync(pgcom, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<ComposedEmail?> GetNewComposedNotificationAsync(UnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand pgcom = new(_getComposedEmailNotificationSql, unitOfWork.Connection, unitOfWork.Transaction);
        return await ReadNewComposedNotificationAsync(pgcom, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<Email?> GetNewRetryNotificationAsync(UnitOfWork unitOfWork, CancellationToken cancellationToken, SendingTimePolicy sendingTimePolicy = SendingTimePolicy.Anytime)
    {
        string claimSql = sendingTimePolicy switch
        {
            SendingTimePolicy.Daytime => _claimRetryDaytimeEmailSql,
            _ => _claimRetryAnytimeEmailSql,
        };

        await using NpgsqlCommand pgcom = new(claimSql, unitOfWork.Connection, unitOfWork.Transaction);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Interval, RetryDelay);
        return await ReadNewNotificationAsync(pgcom, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<ComposedEmail?> GetNewComposedRetryNotificationAsync(UnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand pgcom = new(_claimRetryComposedEmailSql, unitOfWork.Connection, unitOfWork.Transaction);
        pgcom.Parameters.AddWithValue(NpgsqlDbType.Interval, RetryDelay);
        return await ReadNewComposedNotificationAsync(pgcom, cancellationToken);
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

    private static async Task<Email?> ReadNewNotificationAsync(NpgsqlCommand pgcom, CancellationToken cancellationToken)
    {
        await using NpgsqlDataReader reader = await pgcom.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        EmailContentType emailContentType = Enum.Parse<EmailContentType>(reader.GetValue<string>("contenttype"));

        return new Email(
            await reader.GetFieldValueAsync<Guid>("alternateid", cancellationToken),
            await reader.GetFieldValueAsync<string>("subject", cancellationToken),
            await reader.GetFieldValueAsync<string>("body", cancellationToken),
            await reader.GetFieldValueAsync<string>("fromaddress", cancellationToken),
            await reader.GetFieldValueAsync<string>("toaddress", cancellationToken),
            emailContentType);
    }

    private static async Task<ComposedEmail?> ReadNewComposedNotificationAsync(NpgsqlCommand pgcom, CancellationToken cancellationToken)
    {
        await using NpgsqlDataReader reader = await pgcom.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        EmailContentType contentType = Enum.Parse<EmailContentType>(await reader.GetFieldValueAsync<string>("contenttype", cancellationToken));

        var attachmentsJson = await reader.GetFieldValueAsync<string>("attachments", cancellationToken);
        var attachments = JsonSerializer.Deserialize<List<SasFileReference>>(attachmentsJson, JsonSerializerOptionsProvider.Options)
            ?? [];

        return new ComposedEmail(
            await reader.GetFieldValueAsync<Guid>("alternateid", cancellationToken),
            await reader.GetFieldValueAsync<string>("subject", cancellationToken),
            await reader.GetFieldValueAsync<string>("body", cancellationToken),
            await reader.GetFieldValueAsync<string>("fromaddress", cancellationToken),
            await reader.GetFieldValueAsync<string>("toaddress", cancellationToken),
            contentType,
            attachments);
    }
}
