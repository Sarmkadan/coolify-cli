#nullable enable
namespace CoolifyCli.Commands;

using CoolifyCli.Models;

/// <summary>
/// Evaluates a <see cref="ServiceHealth"/> snapshot against the fixed alert thresholds used by <c>monitoring alerts</c>,
/// and filters the resulting alerts by severity. Free of <c>System.CommandLine</c> and I/O so it can be unit-tested directly.
/// </summary>
internal static class AlertEvaluator
{
    /// <summary>
    /// Severity values accepted by <c>--severity</c>, compared case-insensitively.
    /// </summary>
    internal static readonly string[] ValidSeverities = ["all", "info", "warning", "critical"];

    /// <summary>
    /// Returns <c>true</c> when <paramref name="severity"/> is one of <see cref="ValidSeverities"/> (case-insensitive).
    /// </summary>
    /// <param name="severity">The severity value supplied on the command line; <c>null</c> is invalid.</param>
    internal static bool IsValidSeverity(string? severity) =>
        severity is not null && ValidSeverities.Contains(severity, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Evaluates CPU (%), memory (MB) and error rate (%) against thresholds. A value must strictly exceed a
    /// threshold to raise an alert: CPU &gt; 90 is critical and CPU &gt; 75 is warning; memory &gt; 900 is critical
    /// and memory &gt; 768 is warning; error rate &gt; 10 is critical and error rate &gt; 5 is warning.
    /// </summary>
    /// <param name="health">The health snapshot to evaluate.</param>
    /// <returns>Alerts in CPU, Memory, ErrorRate order; empty when no threshold is exceeded.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="health"/> is <c>null</c>.</exception>
    internal static List<(string Type, string Message, string Severity)> Evaluate(ServiceHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);

        var alerts = new List<(string Type, string Message, string Severity)>();

        // CPU alerts
        if (health.CpuUsagePercent > 90)
            alerts.Add(("CPU", $"CPU usage critical: {health.CpuUsagePercent:F1}%", "critical"));
        else if (health.CpuUsagePercent > 75)
            alerts.Add(("CPU", $"CPU usage high: {health.CpuUsagePercent:F1}%", "warning"));

        // Memory alerts
        if (health.MemoryUsageMb > 900)
            alerts.Add(("Memory", $"Memory usage critical: {health.MemoryUsageMb:F1}MB", "critical"));
        else if (health.MemoryUsageMb > 768)
            alerts.Add(("Memory", $"Memory usage high: {health.MemoryUsageMb:F1}MB", "warning"));

        // Error rate alerts
        if (health.ErrorRatePercent > 10)
            alerts.Add(("ErrorRate", $"Error rate critical: {health.ErrorRatePercent:F1}%", "critical"));
        else if (health.ErrorRatePercent > 5)
            alerts.Add(("ErrorRate", $"Error rate high: {health.ErrorRatePercent:F1}%", "warning"));

        return alerts;
    }

    /// <summary>
    /// Filters alerts to one severity. <c>"all"</c> returns every alert; any other value matches
    /// <see cref="ValidSeverities"/> entries case-insensitively and returns an empty list when nothing matches.
    /// </summary>
    /// <param name="alerts">The alerts to filter.</param>
    /// <param name="severity">The requested severity; must already be validated with <see cref="IsValidSeverity"/>.</param>
    /// <returns>The matching alerts, in their original order.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="alerts"/> is <c>null</c>.</exception>
    internal static List<(string Type, string Message, string Severity)> FilterBySeverity(
        IEnumerable<(string Type, string Message, string Severity)> alerts,
        string severity)
    {
        ArgumentNullException.ThrowIfNull(alerts);

        return severity.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? alerts.ToList()
            : alerts.Where(a => a.Severity.Equals(severity, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
