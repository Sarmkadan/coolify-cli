#nullable enable
using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CoolifyCli.Http;
using FluentAssertions;
using Xunit;

namespace CoolifyCli.Tests;

/// <summary>
/// Tests for ResiliencePolicy retry, per-attempt timeout, cancellation and circuit-breaker
/// integration. Attempts are plain delegates, so no network is touched. Retries that would
/// otherwise wait on the exponential backoff use <c>RetryAfter = TimeSpan.Zero</c> to stay fast.
/// </summary>
public class ResiliencePolicyTests
{
    private static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ExecuteAsync_ShouldCallSendOnce_WhenFirstAttemptIsFinal()
    {
        var policy = new ResiliencePolicy();
        var calls = 0;

        var result = await policy.ExecuteAsync<string>(
            _ =>
            {
                calls++;
                return Task.FromResult(ResilientOutcome<string>.Final("ok"));
            },
            LongTimeout,
            reason => reason);

        result.Should().Be("ok");
        calls.Should().Be(1);
        policy.State.Should().Be(CircuitBreakerState.Closed);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldAttemptMaxAttempts_ThenReportUnavailable_WhenEveryOutcomeRetries()
    {
        var policy = new ResiliencePolicy();
        var calls = 0;

        var result = await policy.ExecuteAsync<string>(
            _ =>
            {
                calls++;
                return Task.FromResult(ResilientOutcome<string>.Retry("partial", TimeSpan.Zero));
            },
            LongTimeout,
            reason => reason);

        calls.Should().Be(ResiliencePolicy.MaxAttempts);
        result.Should().Contain("retried 3x");
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRetryHttpRequestException_AndIncludeItsMessageInReason()
    {
        var policy = new ResiliencePolicy();
        var calls = 0;

        var result = await policy.ExecuteAsync<string>(
            _ =>
            {
                calls++;
                throw new HttpRequestException("connection reset by peer");
            },
            LongTimeout,
            reason => reason);

        calls.Should().Be(ResiliencePolicy.MaxAttempts);
        result.Should().Contain("retried 3x").And.Contain("connection reset by peer");
    }

    [Fact]
    public async Task ExecuteAsync_ShouldCutOffHungAttempt_AndTreatItAsRetryableFailure()
    {
        var policy = new ResiliencePolicy();
        var calls = 0;

        var result = await policy.ExecuteAsync<string>(
            async token =>
            {
                calls++;
                await Task.Delay(Timeout.Infinite, token);
                return ResilientOutcome<string>.Final("never returned");
            },
            TimeSpan.FromMilliseconds(20),
            reason => reason);

        calls.Should().Be(ResiliencePolicy.MaxAttempts);
        result.Should().Contain("retried 3x");
    }

    [Fact]
    public async Task ExecuteAsync_ShouldThrowOperationCanceled_AndStayClosed_WhenCancelledDuringBackoff()
    {
        // failureThreshold 1: a counted failure would open the circuit, so Closed proves the Release path.
        var policy = new ResiliencePolicy(failureThreshold: 1);
        using var cts = new CancellationTokenSource();
        var calls = 0;

        Func<Task> act = () => policy.ExecuteAsync<string>(
            _ =>
            {
                calls++;
                cts.Cancel();
                return Task.FromResult(ResilientOutcome<string>.Retry("partial"));
            },
            LongTimeout,
            reason => reason,
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Be(1);
        policy.State.Should().Be(CircuitBreakerState.Closed);

        var next = await policy.ExecuteAsync<string>(
            _ => Task.FromResult(ResilientOutcome<string>.Final("ok")),
            LongTimeout,
            reason => reason);

        next.Should().Be("ok");
    }

    [Fact]
    public async Task ExecuteAsync_ShouldOpenCircuit_AndShortCircuitWithoutSending_AfterThresholdExhausted()
    {
        var policy = new ResiliencePolicy(failureThreshold: 1, breakDuration: TimeSpan.FromMinutes(1));

        await policy.ExecuteAsync<string>(
            _ => Task.FromResult(ResilientOutcome<string>.Retry("partial", TimeSpan.Zero)),
            LongTimeout,
            reason => reason);

        policy.State.Should().Be(CircuitBreakerState.Open);

        var calls = 0;
        var result = await policy.ExecuteAsync<string>(
            _ =>
            {
                calls++;
                return Task.FromResult(ResilientOutcome<string>.Final("should not run"));
            },
            LongTimeout,
            reason => reason);

        calls.Should().Be(0);
        result.Should().Contain("circuit breaker open");
    }

    [Fact]
    public async Task ExecuteAsync_ShouldAllowHalfOpenTrial_AndCloseCircuit_WhenTrialSucceeds()
    {
        var policy = new ResiliencePolicy(failureThreshold: 1, breakDuration: TimeSpan.FromMilliseconds(250));

        await policy.ExecuteAsync<string>(
            _ => Task.FromResult(ResilientOutcome<string>.Retry("partial", TimeSpan.Zero)),
            LongTimeout,
            reason => reason);

        policy.State.Should().Be(CircuitBreakerState.Open);

        await Task.Delay(350);
        policy.State.Should().Be(CircuitBreakerState.HalfOpen);

        var result = await policy.ExecuteAsync<string>(
            _ => Task.FromResult(ResilientOutcome<string>.Final("ok")),
            LongTimeout,
            reason => reason);

        result.Should().Be("ok");
        policy.State.Should().Be(CircuitBreakerState.Closed);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRethrowNonTransientException_AndCountItAsFailure()
    {
        var policy = new ResiliencePolicy(failureThreshold: 1, breakDuration: TimeSpan.FromMinutes(1));

        Func<Task> act = () => policy.ExecuteAsync<string>(
            _ => throw new InvalidOperationException("boom"),
            LongTimeout,
            reason => reason);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        policy.State.Should().Be(CircuitBreakerState.Open);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldHonourRetryAfter_BeforeNextAttempt()
    {
        var policy = new ResiliencePolicy();
        var calls = 0;
        var stopwatch = Stopwatch.StartNew();

        var result = await policy.ExecuteAsync<string>(
            _ =>
            {
                calls++;
                var outcome = calls == 1
                    ? ResilientOutcome<string>.Retry("partial", TimeSpan.FromMilliseconds(300))
                    : ResilientOutcome<string>.Final("ok");
                return Task.FromResult(outcome);
            },
            LongTimeout,
            reason => reason);

        stopwatch.Stop();

        result.Should().Be("ok");
        calls.Should().Be(2);
        // Lower bound only: default exponential backoff would also wait at least 250 ms, so
        // this does not prove the header was used. The cap test below covers the upper side.
        stopwatch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(290));
    }

    [Fact]
    public async Task ExecuteAsync_ShouldCapServerRequestedDelay_AndStillHonourCancellation()
    {
        // TimeSpan.MaxValue is rejected by Task.Delay, so this only passes when the policy caps the
        // delay (to 30 s) before waiting. The 30 s value itself is not observed; waiting for it would
        // be too slow, so the caller's token cancels the wait after 100 ms.
        var policy = new ResiliencePolicy();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var calls = 0;

        Func<Task> act = () => policy.ExecuteAsync<string>(
            _ =>
            {
                calls++;
                return Task.FromResult(ResilientOutcome<string>.Retry("partial", TimeSpan.MaxValue));
            },
            LongTimeout,
            reason => reason,
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public void IsRetryableStatusCode_ShouldReturnTrue_ForTransientStatusCodes(HttpStatusCode statusCode) =>
        ResiliencePolicy.IsRetryableStatusCode(statusCode).Should().BeTrue();

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.OK)]
    public void IsRetryableStatusCode_ShouldReturnFalse_ForNonTransientStatusCodes(HttpStatusCode statusCode) =>
        ResiliencePolicy.IsRetryableStatusCode(statusCode).Should().BeFalse();
}
