using Altinn.Notifications.Core.Enums;

namespace Altinn.Notifications.IntegrationTests.Utils.Asb;

/// <summary>
/// Represents a row from the deaddeliveryreports table, used for test assertions.
/// </summary>
public record DeadDeliveryReportRow(
    long Id,
    DeliveryReportChannel Channel,
    string? Reason,
    int AttemptCount,
    bool Resolved,
    DateTime? FirstSeen = null,
    DateTime? LastAttempt = null);
