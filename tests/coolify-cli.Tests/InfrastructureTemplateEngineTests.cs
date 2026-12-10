using Moq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Xunit;
using FluentAssertions;
using CoolifyCli.Services;
using CoolifyCli.Infrastructure;
using CoolifyCli.Models;

namespace CoolifyCli.Tests;

/// <summary>
/// Tests for the live-state handling in <see cref="InfrastructureTemplateEngine"/>.
/// </summary>
public class InfrastructureTemplateEngineTests
{
    private readonly Mock<ILogger> _loggerMock = new();
    private readonly RecordingHandler _handler = new();
    private readonly InfrastructureTemplateEngine _engine;

    /// <summary>
    /// Initializes a new instance of the <see cref="InfrastructureTemplateEngineTests"/> class.
    /// </summary>
    public InfrastructureTemplateEngineTests()
    {
        var apiClient = new CoolifyApiClient(new HttpClient(_handler), "https://api.coolify.io", "test-key");
        _engine = new InfrastructureTemplateEngine(
            new ApplicationService(apiClient, _loggerMock.Object),
            new DatabaseService(apiClient, _loggerMock.Object),
            _loggerMock.Object);
    }

    /// <summary>
    /// Tests that a 401 from the applications list fails the diff instead of treating the environment as empty.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldFail_WhenApplicationsListReturnsUnauthorized()
    {
        _handler.Respond(HttpMethod.Get, "/api/v1/applications",
            HttpStatusCode.Unauthorized, "{\"message\":\"Unauthenticated.\"}");
        _handler.Respond(HttpMethod.Get, "/api/v1/databases", HttpStatusCode.OK, "[]");

        var result = await _engine.ComputeDiffAsync(CreateTemplate());

        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(401);
        result.Message.Should().Contain("Failed to list live applications");
        result.Message.Should().Contain("Unauthenticated.");
    }

    /// <summary>
    /// Tests that an unauthorized list call aborts apply before any resource is created.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldSendNoPosts_WhenApplicationsListReturnsUnauthorized()
    {
        _handler.Respond(HttpMethod.Get, "/api/v1/applications",
            HttpStatusCode.Unauthorized, "{\"message\":\"Unauthenticated.\"}");
        _handler.Respond(HttpMethod.Get, "/api/v1/databases", HttpStatusCode.OK, "[]");

        var options = new IacTemplateOptions { SkipValidation = true };
        var result = await _engine.ApplyTemplateAsync(CreateTemplate(), options);

        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(401);
        _handler.Requests.Where(r => r.Method == HttpMethod.Post).Should().BeEmpty();
    }

    /// <summary>
    /// Tests that two live applications differing only by case produce a clear duplicate-name error.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldFailWithClearError_WhenLiveApplicationNamesDuplicate()
    {
        _handler.Respond(HttpMethod.Get, "/api/v1/applications", HttpStatusCode.OK, JsonSerializer.Serialize(new[]
        {
            new ApplicationDeployment { Id = 1, Name = "web" },
            new ApplicationDeployment { Id = 2, Name = "WEB" }
        }));
        _handler.Respond(HttpMethod.Get, "/api/v1/databases", HttpStatusCode.OK, "[]");

        var result = await _engine.ComputeDiffAsync(CreateTemplate());

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("more than one application named 'WEB'");
        result.Message.Should().NotContain("same key");
    }

    /// <summary>
    /// Tests that duplicate live names abort apply before any resource is created.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldSendNoPosts_WhenLiveApplicationNamesDuplicate()
    {
        _handler.Respond(HttpMethod.Get, "/api/v1/applications", HttpStatusCode.OK, JsonSerializer.Serialize(new[]
        {
            new ApplicationDeployment { Id = 1, Name = "web" },
            new ApplicationDeployment { Id = 2, Name = "web" }
        }));
        _handler.Respond(HttpMethod.Get, "/api/v1/databases", HttpStatusCode.OK, "[]");

        var options = new IacTemplateOptions { SkipValidation = true };
        var result = await _engine.ApplyTemplateAsync(CreateTemplate(), options);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("more than one application named 'web'");
        _handler.Requests.Where(r => r.Method == HttpMethod.Post).Should().BeEmpty();
    }

    private static InfrastructureTemplate CreateTemplate() => new()
    {
        Metadata = new IacTemplateMetadata { Name = "test-stack" },
        Applications =
        [
            new IacTemplateApplication { Name = "web", Repository = "https://example.com/web.git" }
        ]
    };

    /// <summary>
    /// Fake handler that answers requests by method and path and records every request it receives.
    /// Unmatched requests fail the test with a 500 so missing stubs are visible.
    /// </summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Dictionary<(string Method, string Path), (HttpStatusCode Status, string Body)> _routes = new();

        /// <summary>Every request received, in order.</summary>
        public List<HttpRequestMessage> Requests { get; } = new();

        /// <summary>Registers a canned response for the given method and path.</summary>
        public void Respond(HttpMethod method, string path, HttpStatusCode status, string body) =>
            _routes[(method.Method, path)] = (status, body);

        /// <inheritdoc/>
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);

            var key = (request.Method.Method, request.RequestUri!.AbsolutePath);
            if (!_routes.TryGetValue(key, out var route))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            return Task.FromResult(new HttpResponseMessage(route.Status)
            {
                Content = new StringContent(route.Body, Encoding.UTF8, "application/json")
            });
        }
    }
}
