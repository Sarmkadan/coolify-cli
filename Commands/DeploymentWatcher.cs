#nullable enable
namespace CoolifyCli.Commands;

using CoolifyCli.Infrastructure;
using CoolifyCli.Models;

/// <summary>
/// Polls a deployment status source until the deployment reaches a terminal state, the watch times out,
/// the caller cancels, or the API reports an error, and maps that outcome to a process exit code.
/// Free of <c>System.CommandLine</c> and the console so it can be unit-tested directly.
/// </summary>
internal static class DeploymentWatcher
{
    /// <summary>
    /// Watches a deployment and writes each status transition to <paramref name="output"/>.
    /// The first observed status is always written, even if it is <see cref="DeploymentStatus.Pending"/>.
    /// </summary>
    /// <param name="statusSource">Fetches the current deployment state; called once per poll.</param>
    /// <param name="output">Receives status transitions, the timeout or cancellation notice, and API errors.</param>
    /// <param name="delay">Waits between polls. Must throw <see cref="OperationCanceledException"/> when its token is cancelled.</param>
    /// <param name="intervalSeconds">Delay between polls, in seconds.</param>
    /// <param name="timeoutSeconds">Maximum watch duration, in seconds, measured from the start of the call.</param>
    /// <param name="ct">Caller cancellation token, for example Ctrl+C. Cancellation is reported as <see cref="Constants.ExitCodes.GeneralError"/>.</param>
    /// <returns>
    /// <see cref="Constants.ExitCodes.Success"/> when the deployment is <see cref="DeploymentStatus.Deployed"/>;
    /// <see cref="Constants.ExitCodes.GeneralError"/> when it ends in <see cref="DeploymentStatus.Failed"/>,
    /// <see cref="DeploymentStatus.Rollback"/> or <see cref="DeploymentStatus.Stopped"/>, or the watch was cancelled;
    /// <see cref="Constants.ExitCodes.Timeout"/> when the timeout elapsed first;
    /// <see cref="Constants.ExitCodes.ApiError"/> when a status request failed.
    /// </returns>
    internal static async Task<int> WatchAsync(
        Func<Task<ApiResponse<DeploymentContext>>> statusSource,
        TextWriter output,
        Func<TimeSpan, CancellationToken, Task> delay,
        int intervalSeconds,
        int timeoutSeconds,
        CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var token = linkedCts.Token;

        var startTime = DateTime.UtcNow;
        DeploymentStatus? lastStatus = null;
        int? exitCode = null;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var response = await statusSource();

                if (!response.Success || response.Data is null)
                {
                    output.WriteLine($"✗ Failed to retrieve deployment status: {response.Message}");
                    exitCode = Constants.ExitCodes.ApiError;
                    break;
                }

                var deployment = response.Data;
                var currentStatus = deployment.TargetStatus;

                if (currentStatus != lastStatus)
                {
                    var statusSymbol = currentStatus switch
                    {
                        DeploymentStatus.Deployed => "✅",
                        DeploymentStatus.Failed => "❌",
                        DeploymentStatus.Rollback => "🔄",
                        DeploymentStatus.Maintenance => "⚠️",
                        DeploymentStatus.Stopped => "⏹️",
                        _ => "📊"
                    };

                    output.WriteLine($"[{statusSymbol}] [{DateTime.UtcNow:HH:mm:ss}] Status: {currentStatus}");

                    if (!string.IsNullOrEmpty(deployment.Application.Name))
                    {
                        output.WriteLine($"      Application: {deployment.Application.Name}");
                    }

                    if (!string.IsNullOrEmpty(deployment.Application.Description))
                    {
                        output.WriteLine($"      Description: {deployment.Application.Description}");
                    }

                    if (deployment.StartedAt != default)
                    {
                        output.WriteLine($"      Started: {deployment.StartedAt:yyyy-MM-dd HH:mm:ss} UTC");
                    }

                    if (deployment.CompletedAt.HasValue)
                    {
                        output.WriteLine($"      Completed: {deployment.CompletedAt.Value:yyyy-MM-dd HH:mm:ss} UTC");
                        output.WriteLine($"      Duration: {deployment.GetDuration().TotalSeconds:F1}s");
                    }

                    var errorLogs = deployment.DeploymentLogs
                        .Where(l => l.Level == LogLevel.Error || l.Level == LogLevel.Fatal)
                        .ToList();

                    if (errorLogs.Count == 1)
                    {
                        output.WriteLine($"      Error: {errorLogs[0].Message}");
                    }
                    else if (errorLogs.Count > 1)
                    {
                        output.WriteLine($"      Errors: {errorLogs.Count} error(s) occurred");
                    }

                    output.WriteLine();
                    lastStatus = currentStatus;

                    if (currentStatus is DeploymentStatus.Deployed or DeploymentStatus.Failed or DeploymentStatus.Rollback or DeploymentStatus.Stopped)
                    {
                        exitCode = currentStatus == DeploymentStatus.Deployed
                            ? Constants.ExitCodes.Success
                            : Constants.ExitCodes.GeneralError;
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                output.WriteLine($"✗ Error polling deployment status: {ex.Message}");
                exitCode = Constants.ExitCodes.ApiError;
                break;
            }

            try
            {
                await delay(TimeSpan.FromSeconds(intervalSeconds), token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        if (exitCode is { } code)
        {
            return code;
        }

        if (ct.IsCancellationRequested)
        {
            output.WriteLine("✗ Deployment watch cancelled");
            return Constants.ExitCodes.GeneralError;
        }

        output.WriteLine($"✗ Deployment watch timed out after {timeoutSeconds} seconds");
        return Constants.ExitCodes.Timeout;
    }
}
