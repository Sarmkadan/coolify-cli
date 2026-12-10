#nullable enable

namespace CoolifyCli.Tests;

using CoolifyCli.Commands;
using CoolifyCli.Infrastructure;
using CoolifyCli.Models;
using FluentAssertions;
using Xunit;

public class DeploymentWatcherTests
{
    private static readonly TimeSpan NoDelay = TimeSpan.FromMilliseconds(1);

    private static Task NoWait(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    private static ApiResponse<DeploymentContext> Status(DeploymentStatus status) =>
        new()
        {
            Success = true,
            Data = new DeploymentContext
            {
                TargetStatus = status,
                Application = new ApplicationDeployment { Name = "web" }
            }
        };

    private static Func<Task<ApiResponse<DeploymentContext>>> Sequence(params DeploymentStatus[] statuses)
    {
        var index = 0;
        return () =>
        {
            var status = statuses[Math.Min(index, statuses.Length - 1)];
            index++;
            return Task.FromResult(Status(status));
        };
    }

    [Fact]
    public async Task WatchAsync_PendingThenDeployed_ReturnsSuccessAndPrintsFirstStatus()
    {
        var output = new StringWriter();

        var exitCode = await DeploymentWatcher.WatchAsync(
            Sequence(DeploymentStatus.Pending, DeploymentStatus.Deployed),
            output, NoWait, 1, 60, CancellationToken.None);

        exitCode.Should().Be(Constants.ExitCodes.Success);
        var text = output.ToString();
        text.Should().Contain("Status: Pending");
        text.Should().Contain("Status: Deployed");
    }

    [Fact]
    public async Task WatchAsync_PendingThenFailed_ReturnsNonZeroExitCode()
    {
        var output = new StringWriter();

        var exitCode = await DeploymentWatcher.WatchAsync(
            Sequence(DeploymentStatus.Pending, DeploymentStatus.Failed),
            output, NoWait, 1, 60, CancellationToken.None);

        exitCode.Should().NotBe(Constants.ExitCodes.Success);
        exitCode.Should().Be(Constants.ExitCodes.GeneralError);
        output.ToString().Should().Contain("Status: Failed");
    }

    [Fact]
    public async Task WatchAsync_Timeout_ReturnsTimeoutExitCodeAndPrintsTimeoutMessage()
    {
        var output = new StringWriter();

        var exitCode = await DeploymentWatcher.WatchAsync(
            Sequence(DeploymentStatus.InProgress),
            output, (_, token) => Task.Delay(NoDelay, token), 1, 1, CancellationToken.None);

        exitCode.Should().Be(Constants.ExitCodes.Timeout);
        output.ToString().Should().Contain("Deployment watch timed out after 1 seconds");
        output.ToString().Should().NotContain("cancelled");
    }

    [Fact]
    public async Task WatchAsync_ApiError_ReturnsApiErrorExitCodeWithoutTimeoutMessage()
    {
        var output = new StringWriter();
        Func<Task<ApiResponse<DeploymentContext>>> failing =
            () => Task.FromResult(ApiResponse<DeploymentContext>.ErrorResponse("boom", 500));

        var exitCode = await DeploymentWatcher.WatchAsync(
            failing, output, NoWait, 1, 60, CancellationToken.None);

        exitCode.Should().Be(Constants.ExitCodes.ApiError);
        var text = output.ToString();
        text.Should().Contain("Failed to retrieve deployment status");
        text.Should().NotContain("timed out");
    }

    [Fact]
    public async Task WatchAsync_StatusSourceThrows_ReturnsApiErrorWithoutTimeoutMessage()
    {
        var output = new StringWriter();
        Func<Task<ApiResponse<DeploymentContext>>> throwing =
            () => throw new HttpRequestException("connection refused");

        var exitCode = await DeploymentWatcher.WatchAsync(
            throwing, output, NoWait, 1, 60, CancellationToken.None);

        exitCode.Should().Be(Constants.ExitCodes.ApiError);
        output.ToString().Should().Contain("connection refused");
        output.ToString().Should().NotContain("timed out");
    }

    [Fact]
    public async Task WatchAsync_CallerCancelled_ReturnsGeneralErrorAndPrintsCancelledMessage()
    {
        var output = new StringWriter();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var exitCode = await DeploymentWatcher.WatchAsync(
            Sequence(DeploymentStatus.InProgress),
            output, NoWait, 1, 60, cts.Token);

        exitCode.Should().Be(Constants.ExitCodes.GeneralError);
        output.ToString().Should().Contain("Deployment watch cancelled");
        output.ToString().Should().NotContain("timed out");
    }
}
