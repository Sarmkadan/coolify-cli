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
/// Tests for the CoolifyApiClient class, specifically ProcessResponse behavior.
/// </summary>
public class CoolifyApiClientProcessResponseTests
{
    private readonly Mock<HttpMessageHandler> _httpMessageHandlerMock;
    private readonly HttpClient _httpClient;
    private readonly CoolifyApiClient _apiClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="CoolifyApiClientProcessResponseTests"/> class.
    /// </summary>
    public CoolifyApiClientProcessResponseTests()
    {
        _httpMessageHandlerMock = new Mock<HttpMessageHandler>(MockBehavior.Loose);
        _httpClient = new HttpClient(_httpMessageHandlerMock.Object);

        // baseUrl and apiKey are required by CoolifyApiClient constructor
        _apiClient = new CoolifyApiClient(_httpClient, "https://api.coolify.io", "test-key");
    }

    /// <summary>
    /// Tests that DeleteAsync returns Success when the API returns 204 No Content.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_ShouldReturnSuccess_WhenApiReturns204NoContent()
    {
        // Arrange - use a factory to create fresh response each call (avoids disposed content on retries)
        _httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.NoContent,
                Content = new StringContent("")
            });

        // Act
        var result = await _apiClient.DeleteAsync<object>("/api/v1/test/1");

        // Assert
        result.Success.Should().BeTrue();
        result.StatusCode.Should().Be(204);
    }

    /// <summary>
    /// Tests that DeleteAsync returns Success when the API returns 200 with empty body.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_ShouldReturnSuccess_WhenApiReturns200WithEmptyBody()
    {
        // Arrange - use a factory to create fresh response each call
        _httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("")
            });

        // Act
        var result = await _apiClient.DeleteAsync<object>("/api/v1/test/1");

        // Assert
        result.Success.Should().BeTrue();
        result.StatusCode.Should().Be(200);
    }

    /// <summary>
    /// Tests that a 200 response with malformed JSON returns a failure with a clear message.
    /// </summary>
    [Fact]
    public async Task GetAsync_ShouldReturnFailureWithClearMessage_WhenApiReturns200WithMalformedJson()
    {
        // Arrange
        _httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("{ invalid json }")
            });

        // Act
        var result = await _apiClient.GetAsync<string>("/api/v1/test");

        // Assert
        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(200);
        result.Message.Should().Contain("Invalid JSON response from server (HTTP 200)");
    }

    /// <summary>
    /// Tests that a 404 response with JSON error body keeps status 404.
    /// </summary>
    [Fact]
    public async Task GetAsync_ShouldKeepStatus404_WhenApiReturns404WithJsonErrorBody()
    {
        // Arrange
        var errorResponse = new { error = "Not found", message = "Resource not found" };
        var json = JsonSerializer.Serialize(errorResponse);

        _httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.NotFound,
                Content = new StringContent(json)
            });

        // Act
        var result = await _apiClient.GetAsync<string>("/api/v1/test/999");

        // Assert
        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(404);
        result.Message.Should().Contain("API error");
    }

    /// <summary>
    /// Tests that a 200 response with whitespace-only body returns Success.
    /// </summary>
    [Fact]
    public async Task GetAsync_ShouldReturnSuccess_WhenApiReturns200WithWhitespaceBody()
    {
        // Arrange
        _httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("   \n\t  ")
            });

        // Act
        var result = await _apiClient.GetAsync<string>("/api/v1/test");

        // Assert
        result.Success.Should().BeTrue();
        result.StatusCode.Should().Be(200);
    }

    /// <summary>
    /// Tests that a 201 response with empty body returns Success.
    /// </summary>
    [Fact]
    public async Task PostAsync_ShouldReturnSuccess_WhenApiReturns201WithEmptyBody()
    {
        // Arrange - use a factory to create fresh response each call
        _httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.Created,
                Content = new StringContent("")
            });

        // Act
        var result = await _apiClient.PostAsync<object>("/api/v1/test", new { name = "test" });

        // Assert
        result.Success.Should().BeTrue();
        result.StatusCode.Should().Be(201);
    }

    /// <summary>
    /// Tests that a 400 response with large HTML body is truncated in the error message.
    /// Uses 400 (non-retryable) to avoid resilience policy retries.
    /// </summary>
    [Fact]
    public async Task GetAsync_ShouldTruncateLargeErrorBody_WhenApiReturns400WithLargeHtmlBody()
    {
        // Arrange
        var largeHtml = new string('x', 1000); // Simulate large HTML error page
        _httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.BadRequest,
                Content = new StringContent(largeHtml)
            });

        // Act
        var result = await _apiClient.GetAsync<string>("/api/v1/test");

        // Assert
        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(400);
        result.Message.Should().NotBeNull();
        var message = result.Message!;
        message.Should().Contain("[truncated]");
        message.Length.Should().BeLessThan(1000); // Should be truncated
    }
}