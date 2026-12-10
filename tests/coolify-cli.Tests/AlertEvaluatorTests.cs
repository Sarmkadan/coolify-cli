#nullable enable

namespace CoolifyCli.Tests;

using CoolifyCli.Commands;
using CoolifyCli.Models;
using FluentAssertions;
using Xunit;

public class AlertEvaluatorTests
{
    private static ServiceHealth Health(double cpu = 0, double memoryMb = 0, double errorRate = 0) =>
        new() { ServiceId = "system", CpuUsagePercent = cpu, MemoryUsageMb = memoryMb, ErrorRatePercent = errorRate };

    [Theory]
    [InlineData(75.0, null)]
    [InlineData(75.1, "warning")]
    [InlineData(90.0, "warning")]
    [InlineData(90.1, "critical")]
    public void Evaluate_CpuBoundaries_SeverityMatchesThreshold(double cpu, string? expectedSeverity)
    {
        AssertSingleAlertOrNone("CPU", AlertEvaluator.Evaluate(Health(cpu: cpu)), expectedSeverity);
    }

    [Theory]
    [InlineData(768.0, null)]
    [InlineData(768.1, "warning")]
    [InlineData(900.0, "warning")]
    [InlineData(900.1, "critical")]
    public void Evaluate_MemoryBoundaries_SeverityMatchesThreshold(double memoryMb, string? expectedSeverity)
    {
        AssertSingleAlertOrNone("Memory", AlertEvaluator.Evaluate(Health(memoryMb: memoryMb)), expectedSeverity);
    }

    [Theory]
    [InlineData(5.0, null)]
    [InlineData(5.1, "warning")]
    [InlineData(10.0, "warning")]
    [InlineData(10.1, "critical")]
    public void Evaluate_ErrorRateBoundaries_SeverityMatchesThreshold(double errorRate, string? expectedSeverity)
    {
        AssertSingleAlertOrNone("ErrorRate", AlertEvaluator.Evaluate(Health(errorRate: errorRate)), expectedSeverity);
    }

    private static void AssertSingleAlertOrNone(
        string expectedType,
        List<(string Type, string Message, string Severity)> alerts,
        string? expectedSeverity)
    {
        if (expectedSeverity is null)
        {
            alerts.Should().BeEmpty();
            return;
        }

        alerts.Should().ContainSingle();
        alerts[0].Type.Should().Be(expectedType);
        alerts[0].Severity.Should().Be(expectedSeverity);
    }

    [Fact]
    public void Evaluate_HealthyMetrics_ReturnsNoAlerts()
    {
        AlertEvaluator.Evaluate(Health(cpu: 10, memoryMb: 100, errorRate: 1)).Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_AllMetricsCritical_ReturnsOneAlertPerMetricInOrder()
    {
        var alerts = AlertEvaluator.Evaluate(Health(cpu: 95, memoryMb: 950, errorRate: 20));

        alerts.Select(a => a.Type).Should().Equal("CPU", "Memory", "ErrorRate");
        alerts.Select(a => a.Severity).Should().AllBe("critical");
    }

    [Fact]
    public void Evaluate_NullHealth_Throws()
    {
        var act = () => AlertEvaluator.Evaluate(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("all")]
    [InlineData("info")]
    [InlineData("warning")]
    [InlineData("critical")]
    [InlineData("CRITICAL")]
    public void IsValidSeverity_KnownValues_ReturnsTrue(string severity)
    {
        AlertEvaluator.IsValidSeverity(severity).Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("error")]
    [InlineData("crit")]
    [InlineData(null)]
    public void IsValidSeverity_UnknownValues_ReturnsFalse(string? severity)
    {
        AlertEvaluator.IsValidSeverity(severity).Should().BeFalse();
    }

    [Fact]
    public void FilterBySeverity_All_ReturnsEveryAlert()
    {
        var alerts = AlertEvaluator.Evaluate(Health(cpu: 95, memoryMb: 800, errorRate: 6));

        AlertEvaluator.FilterBySeverity(alerts, "all").Should().HaveCount(3);
        AlertEvaluator.FilterBySeverity(alerts, "ALL").Should().HaveCount(3);
    }

    [Fact]
    public void FilterBySeverity_Critical_ReturnsOnlyCriticalAlerts()
    {
        var alerts = AlertEvaluator.Evaluate(Health(cpu: 95, memoryMb: 800, errorRate: 6));

        var filtered = AlertEvaluator.FilterBySeverity(alerts, "critical");

        filtered.Should().ContainSingle().Which.Type.Should().Be("CPU");
    }

    [Fact]
    public void FilterBySeverity_Warning_ReturnsOnlyWarningAlerts()
    {
        var alerts = AlertEvaluator.Evaluate(Health(cpu: 95, memoryMb: 800, errorRate: 6));

        var filtered = AlertEvaluator.FilterBySeverity(alerts, "Warning");

        filtered.Select(a => a.Type).Should().Equal("Memory", "ErrorRate");
        filtered.Select(a => a.Severity).Should().AllBe("warning");
    }

    [Fact]
    public void FilterBySeverity_Info_ReturnsEmptyBecauseNoInfoAlertsAreRaised()
    {
        var alerts = AlertEvaluator.Evaluate(Health(cpu: 95, memoryMb: 950, errorRate: 20));

        AlertEvaluator.FilterBySeverity(alerts, "info").Should().BeEmpty();
    }
}
