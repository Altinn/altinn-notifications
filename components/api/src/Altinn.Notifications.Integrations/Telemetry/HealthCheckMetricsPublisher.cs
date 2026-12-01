using System.Diagnostics.Metrics;

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Altinn.Notifications.Integrations.Telemetry;

/// <summary>
/// Publishes the result of each registered health check as a gauge metric,
/// making dependency health visible in monitoring even when no requests reach the application.
/// </summary>
public sealed class HealthCheckMetricsPublisher : IHealthCheckPublisher, IDisposable
{
    /// <summary>
    /// The name of the tag that holds the health check name.
    /// </summary>
    public const string CheckTagName = "check";

    /// <summary>
    /// The name of the meter that holds the health check metrics.
    /// </summary>
    public const string MeterName = "Altinn.Notifications.HealthCheck";

    /// <summary>
    /// The name of the gauge. The value is 2 when the check is healthy, 1 when it is degraded and 0 when it is unhealthy.
    /// </summary>
    public const string StatusGaugeName = "notifications_health_check_status";

    private readonly Meter _meter;

    private readonly Gauge<int> _statusGauge;

    /// <summary>
    /// Initializes a new instance of the <see cref="HealthCheckMetricsPublisher"/> class.
    /// </summary>
    public HealthCheckMetricsPublisher()
    {
        _meter = new Meter(MeterName);
        _statusGauge = _meter.CreateGauge<int>(StatusGaugeName, description: "Health check status per check. 2 is healthy, 1 is degraded, 0 is unhealthy.");
    }

    /// <inheritdoc />
    public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
    {
        foreach ((string name, HealthReportEntry entry) in report.Entries)
        {
            _statusGauge.Record(ToGaugeValue(entry.Status), new KeyValuePair<string, object?>(CheckTagName, name));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _meter.Dispose();
    }

    /// <summary>
    /// Maps a health status to the value recorded on the status gauge.
    /// </summary>
    /// <param name="status">The status reported by a health check.</param>
    /// <returns>2 when healthy, 1 when degraded and 0 when unhealthy. Any other status is treated as unhealthy.</returns>
    private static int ToGaugeValue(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => 2,
        HealthStatus.Degraded => 1,
        _ => 0
    };
}
