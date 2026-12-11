using Moq;
using Moq.Protected;
using System.Net;
using System.Text.Json;
using Xunit;
using FluentAssertions;
using CoolifyCli.Services;
using CoolifyCli.Models;

namespace CoolifyCli.Tests;

/// <summary>
/// Tests for the HealthCheckService class.
/// </summary>
public class HealthCheckServiceTests
{
    private const string BaseUrl = "https://api.coolify.io";
    private const string ApplicationsPath = "/api/v1/applications";
    private const string BulkHealthPath = "/api/v1/applications/health/bulk";

    private readonly Mock<ILogger> _loggerMock;
    private readonly Mock<HttpMessageHandler> _httpMessageHandlerMock;
    private readonly List<string> _requestedUrls = new();
    private readonly HealthCheckService _service;

    /// <summary>
    /// Initializes a new instance of the <see cref="HealthCheckServiceTests"/> class.
    /// </summary>
    public HealthCheckServiceTests()
    {
        _loggerMock = new Mock<ILogger>();
        _httpMessageHandlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        var httpClient = new HttpClient(_httpMessageHandlerMock.Object);

        // baseUrl and apiKey are required by CoolifyApiClient constructor
        var apiClient = new CoolifyApiClient(httpClient, BaseUrl, "test-key");
        _service = new HealthCheckService(apiClient, _loggerMock.Object);
    }

    /// <summary>
    /// Routes every outgoing request through <paramref name="route"/> by path and query, and records the path and query of each request.
    /// </summary>
    private void SetupRoutes(Func<Uri, HttpResponseMessage> route)
    {
        _httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .Returns<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                var uri = request.RequestUri!;
                _requestedUrls.Add(uri.PathAndQuery);
                return Task.FromResult(route(uri));
            });
    }

    /// <summary>
    /// Routes the applications list to <paramref name="apps"/> and each <c>/health</c> call to the status for that id.
    /// Ids missing from <paramref name="statuses"/> get a 404, as does any other path.
    /// </summary>
    private static HttpResponseMessage RouteSummary(Uri uri, List<ApplicationDeployment> apps, IReadOnlyDictionary<int, HealthStatus> statuses)
    {
        if (uri.AbsolutePath == ApplicationsPath)
        {
            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(apps));
        }

        foreach (var (id, status) in statuses)
        {
            if (uri.AbsolutePath == HealthPath(id))
            {
                var health = new ServiceHealth { ServiceId = $"svc-{id}", Status = status };
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(health));
            }
        }

        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static string HealthPath(int applicationId) => $"/api/v1/applications/{applicationId}/health";

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string body) =>
        new() { StatusCode = statusCode, Content = new StringContent(body) };

    private static List<ApplicationDeployment> AppsWithIds(params int[] ids) =>
        ids.Select(id => new ApplicationDeployment { Id = id, Name = $"app{id}" }).ToList();

    /// <summary>
    /// Tests that GetHealthSummaryAsync counts each status bucket, rounds percentages to one decimal place,
    /// and lists the ServiceId of every non-healthy service.
    /// </summary>
    [Fact]
    public async Task GetHealthSummaryAsync_ShouldCountStatusesAndRoundPercentages_WhenStatusesAreMixed()
    {
        // Arrange: 6 apps -> Healthy 2 (33.3%), each other status 1 (16.7%)
        var statuses = new Dictionary<int, HealthStatus>
        {
            [1] = HealthStatus.Healthy,
            [2] = HealthStatus.Healthy,
            [3] = HealthStatus.Unhealthy,
            [4] = HealthStatus.Degraded,
            [5] = HealthStatus.Critical,
            [6] = HealthStatus.Unknown
        };
        var apps = AppsWithIds(1, 2, 3, 4, 5, 6);
        SetupRoutes(uri => RouteSummary(uri, apps, statuses));

        // Act
        var result = await _service.GetHealthSummaryAsync();

        // Assert
        result.Success.Should().BeTrue();
        var summary = result.Data!;
        summary.TotalServices.Should().Be(6);
        summary.HealthyCount.Should().Be(2);
        summary.UnhealthyCount.Should().Be(1);
        summary.DegradedCount.Should().Be(1);
        summary.CriticalCount.Should().Be(1);
        summary.UnknownCount.Should().Be(1);

        summary.HealthyPercentage.Should().BeApproximately(33.3, 0.01);
        summary.UnhealthyPercentage.Should().BeApproximately(16.7, 0.01);
        summary.DegradedPercentage.Should().BeApproximately(16.7, 0.01);
        summary.CriticalPercentage.Should().BeApproximately(16.7, 0.01);
        summary.UnknownPercentage.Should().BeApproximately(16.7, 0.01);

        summary.UnhealthyServiceNames.Should().BeEquivalentTo(new[] { "svc-3", "svc-4", "svc-5", "svc-6" });
    }

    /// <summary>
    /// Tests that GetHealthSummaryAsync returns a 404 error with the 'Failed to retrieve applications' message
    /// when the applications list call fails, and makes no health calls.
    /// </summary>
    [Fact]
    public async Task GetHealthSummaryAsync_ShouldReturnNotFoundError_WhenApplicationsListFails()
    {
        // Arrange
        SetupRoutes(uri => Json(HttpStatusCode.NotFound, "{}"));

        // Act
        var result = await _service.GetHealthSummaryAsync();

        // Assert
        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(404);
        result.Errors.Should().ContainSingle().Which.Should().Be("Failed to retrieve applications");
        _requestedUrls.Should().Equal(ApplicationsPath);
    }

    /// <summary>
    /// Tests that GetHealthSummaryAsync with zero applications reports zero totals and zero percentages without dividing by zero,
    /// and makes no health calls.
    /// </summary>
    [Fact]
    public async Task GetHealthSummaryAsync_ShouldReturnZeroPercentages_WhenThereAreNoApplications()
    {
        // Arrange
        var apps = new List<ApplicationDeployment>();
        SetupRoutes(uri => RouteSummary(uri, apps, new Dictionary<int, HealthStatus>()));

        // Act
        var result = await _service.GetHealthSummaryAsync();

        // Assert
        result.Success.Should().BeTrue();
        var summary = result.Data!;
        summary.TotalServices.Should().Be(0);
        summary.HealthyCount.Should().Be(0);
        summary.UnhealthyCount.Should().Be(0);
        summary.DegradedCount.Should().Be(0);
        summary.CriticalCount.Should().Be(0);
        summary.UnknownCount.Should().Be(0);
        summary.HealthyPercentage.Should().Be(0);
        summary.UnhealthyPercentage.Should().Be(0);
        summary.DegradedPercentage.Should().Be(0);
        summary.CriticalPercentage.Should().Be(0);
        summary.UnknownPercentage.Should().Be(0);
        summary.UnhealthyServiceNames.Should().BeEmpty();
        _requestedUrls.Should().Equal(ApplicationsPath);
    }

    /// <summary>
    /// Tests that an application whose health call fails is counted in TotalServices but in no status bucket.
    /// </summary>
    [Fact]
    public async Task GetHealthSummaryAsync_ShouldCountFailedHealthCallOnlyInTotal_WhenOneHealthCallFails()
    {
        // Arrange: app 2 has no status entry, so its /health call returns 404
        var statuses = new Dictionary<int, HealthStatus>
        {
            [1] = HealthStatus.Healthy,
            [3] = HealthStatus.Unhealthy
        };
        var apps = AppsWithIds(1, 2, 3);
        SetupRoutes(uri => RouteSummary(uri, apps, statuses));

        // Act
        var result = await _service.GetHealthSummaryAsync();

        // Assert
        result.Success.Should().BeTrue();
        var summary = result.Data!;
        summary.TotalServices.Should().Be(3);
        summary.HealthyCount.Should().Be(1);
        summary.UnhealthyCount.Should().Be(1);
        summary.DegradedCount.Should().Be(0);
        summary.CriticalCount.Should().Be(0);
        summary.UnknownCount.Should().Be(0);
        summary.UnhealthyServiceNames.Should().BeEquivalentTo(new[] { "svc-3" });

        summary.HealthyPercentage.Should().BeApproximately(33.3, 0.01);
        summary.UnhealthyPercentage.Should().BeApproximately(33.3, 0.01);

        // Current behaviour, asserted as-is: the failed app is in TotalServices but in no bucket,
        // so the percentages sum to 66.6 rather than 100. Candidate bug - do not fix in this test change.
        var bucketSum = summary.HealthyPercentage + summary.UnhealthyPercentage + summary.DegradedPercentage
            + summary.CriticalPercentage + summary.UnknownPercentage;
        bucketSum.Should().BeApproximately(66.6, 0.01);
    }

    /// <summary>
    /// Tests that CheckApplicationHealthAsync rejects a non-positive application id before making any request.
    /// </summary>
    [Fact]
    public async Task CheckApplicationHealthAsync_ShouldThrowArgumentOutOfRange_WhenIdIsNotPositive()
    {
        // Act
        var act = () => _service.CheckApplicationHealthAsync(0);

        // Assert
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// Tests that CheckBulkHealthAsync rejects an empty id list.
    /// </summary>
    [Fact]
    public async Task CheckBulkHealthAsync_ShouldThrowArgumentException_WhenListIsEmpty()
    {
        // Act
        var act = () => _service.CheckBulkHealthAsync(new List<int>());

        // Assert
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("applicationIds");
    }

    /// <summary>
    /// Tests that CheckBulkHealthAsync rejects a list containing a non-positive id.
    /// </summary>
    [Fact]
    public async Task CheckBulkHealthAsync_ShouldThrowArgumentOutOfRange_WhenAnyIdIsNotPositive()
    {
        // Act
        var act = () => _service.CheckBulkHealthAsync(new List<int> { 1, 0 });

        // Assert
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        _requestedUrls.Should().BeEmpty();
    }

    /// <summary>
    /// Tests that CheckBulkHealthAsync sends the ids as a comma-separated query parameter.
    /// </summary>
    [Fact]
    public async Task CheckBulkHealthAsync_ShouldJoinIdsWithCommas_WhenIdsAreValid()
    {
        // Arrange
        SetupRoutes(uri => uri.AbsolutePath == BulkHealthPath
            ? Json(HttpStatusCode.OK, "{}")
            : Json(HttpStatusCode.NotFound, "{}"));

        // Act
        var result = await _service.CheckBulkHealthAsync(new List<int> { 3, 5, 7 });

        // Assert
        result.Success.Should().BeTrue();
        _requestedUrls.Should().Equal($"{BulkHealthPath}?ids=3,5,7");
    }

    /// <summary>
    /// Tests that GetHealthHistoryAsync rejects a number of days outside 1..90.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(91)]
    public async Task GetHealthHistoryAsync_ShouldThrowArgumentOutOfRange_WhenDaysOutsideRange(int days)
    {
        // Act
        var act = () => _service.GetHealthHistoryAsync(1, days);

        // Assert
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        _requestedUrls.Should().BeEmpty();
    }

    /// <summary>
    /// Tests that GetApplicationAlertsAsync omits the severity query when none is given.
    /// </summary>
    [Fact]
    public async Task GetApplicationAlertsAsync_ShouldNotAppendSeverity_WhenSeverityIsNotGiven()
    {
        // Arrange
        SetupRoutes(uri => Json(HttpStatusCode.OK, "[]"));

        // Act
        await _service.GetApplicationAlertsAsync(5);

        // Assert
        _requestedUrls.Should().Equal("/api/v1/applications/5/alerts");
    }

    /// <summary>
    /// Tests that GetApplicationAlertsAsync appends the severity query when one is given.
    /// </summary>
    [Fact]
    public async Task GetApplicationAlertsAsync_ShouldAppendSeverity_WhenSeverityIsGiven()
    {
        // Arrange
        SetupRoutes(uri => Json(HttpStatusCode.OK, "[]"));

        // Act
        await _service.GetApplicationAlertsAsync(5, "critical");

        // Assert
        _requestedUrls.Should().Equal("/api/v1/applications/5/alerts?severity=critical");
    }

    /// <summary>
    /// Tests that MonitorHealthAsync yields nothing and makes no request when the interval is outside 5..300.
    /// </summary>
    [Theory]
    [InlineData(4)]
    [InlineData(301)]
    public async Task MonitorHealthAsync_ShouldYieldNothing_WhenIntervalOutsideRange(int intervalSeconds)
    {
        // Act
        var items = new List<ServiceHealth>();
        await foreach (var health in _service.MonitorHealthAsync(1, intervalSeconds))
        {
            items.Add(health);
        }

        // Assert
        items.Should().BeEmpty();
        _requestedUrls.Should().BeEmpty();
    }

    /// <summary>
    /// Tests that MonitorHealthAsync throws on the first MoveNextAsync call when the application id is not positive.
    /// </summary>
    [Fact]
    public async Task MonitorHealthAsync_ShouldThrowOnFirstMoveNext_WhenIdIsNotPositive()
    {
        // Arrange: creating the enumerator must not throw; validation runs on the first MoveNextAsync
        await using var enumerator = _service.MonitorHealthAsync(0).GetAsyncEnumerator();

        // Act
        var act = () => enumerator.MoveNextAsync().AsTask();

        // Assert
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// Tests that cancelling the token after the first yielded item ends the stream without throwing.
    /// </summary>
    [Fact]
    public async Task MonitorHealthAsync_ShouldEndStreamWithoutThrowing_WhenCancelledAfterFirstItem()
    {
        // Arrange
        SetupRoutes(uri => uri.AbsolutePath == HealthPath(1)
            ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new ServiceHealth { ServiceId = "svc-1", Status = HealthStatus.Healthy }))
            : Json(HttpStatusCode.NotFound, "{}"));
        using var cts = new CancellationTokenSource();

        // Act
        var items = new List<ServiceHealth>();
        await foreach (var health in _service.MonitorHealthAsync(1, 5, cts.Token))
        {
            items.Add(health);
            cts.Cancel();
        }

        // Assert
        items.Should().ContainSingle().Which.ServiceId.Should().Be("svc-1");
        _requestedUrls.Should().Equal(HealthPath(1));
    }
}
