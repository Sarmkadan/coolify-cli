#nullable enable

namespace CoolifyCli.Tests;

using CoolifyCli.Commands;
using CoolifyCli.Infrastructure;
using FluentAssertions;
using Xunit;

public class IacApplyOptionsBuilderTests
{
    [Fact]
    public void BuildApplyOptions_CiWithDryRun_KeepsDryRunTrue()
    {
        var options = IacApplyOptionsBuilder.BuildApplyOptions(
            dry: true, yes: false, ci: true, format: "json", formatSpecified: false);

        options.DryRun.Should().BeTrue();
        options.AutoApprove.Should().BeTrue();
    }

    [Fact]
    public void BuildApplyOptions_CiAlone_UsesJsonOutputAndAutoApprove()
    {
        var options = IacApplyOptionsBuilder.BuildApplyOptions(
            dry: false, yes: false, ci: true, format: "text", formatSpecified: false);

        options.DryRun.Should().BeFalse();
        options.AutoApprove.Should().BeTrue();
        options.FailFast.Should().BeTrue();
        options.ShowDiff.Should().BeFalse();
        options.OutputFormat.Should().Be("json");
    }

    [Fact]
    public void BuildApplyOptions_CiWithExplicitFormat_UsesSpecifiedFormat()
    {
        var options = IacApplyOptionsBuilder.BuildApplyOptions(
            dry: false, yes: false, ci: true, format: "text", formatSpecified: true);

        options.OutputFormat.Should().Be("text");
    }

    [Fact]
    public void BuildApplyOptions_NonCi_MapsFlagsOneToOne()
    {
        var options = IacApplyOptionsBuilder.BuildApplyOptions(
            dry: true, yes: true, ci: false, format: "json", formatSpecified: true);

        options.DryRun.Should().BeTrue();
        options.AutoApprove.Should().BeTrue();
        options.OutputFormat.Should().Be("json");
        options.ShowDiff.Should().BeTrue();
    }

    [Fact]
    public void BuildApplyOptions_NonCiWithoutFlags_UsesInteractiveDefaults()
    {
        var options = IacApplyOptionsBuilder.BuildApplyOptions(
            dry: false, yes: false, ci: false, format: null, formatSpecified: false);

        options.DryRun.Should().BeFalse();
        options.AutoApprove.Should().BeFalse();
        options.OutputFormat.Should().Be("text");
        options.ShowDiff.Should().BeTrue();
    }
}
