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
/// Collection that disables parallel execution for tests which set process environment variables.
/// </summary>
[CollectionDefinition("InfrastructureTemplateEnvironment", DisableParallelization = true)]
public sealed class InfrastructureTemplateEnvironmentCollection
{
}

/// <summary>
/// Tests for the live-state handling in <see cref="InfrastructureTemplateEngine"/>.
/// </summary>
[Collection("InfrastructureTemplateEnvironment")]
public class InfrastructureTemplateEngineTests
{
    private const string AppsPath = "/api/v1/applications";
    private const string DbsPath = "/api/v1/databases";
    private const string TestDbPassword = "TemplateTest-Pass-1";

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

    /// <summary>
    /// Tests that a missing template file is reported as 404.
    /// </summary>
    [Fact]
    public async Task LoadTemplateAsync_ShouldReturn404_WhenFileIsMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.yaml");

        var result = await _engine.LoadTemplateAsync(path);

        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(404);
        result.Message.Should().Contain("Template file not found");
    }

    /// <summary>
    /// Tests that a whitespace-only template file is rejected with 400.
    /// </summary>
    [Fact]
    public async Task LoadTemplateAsync_ShouldReturn400_WhenFileIsEmpty()
    {
        await WithTempFileAsync("   \n\t\n", async path =>
        {
            var result = await _engine.LoadTemplateAsync(path);

            result.Success.Should().BeFalse();
            result.StatusCode.Should().Be(400);
            result.Message.Should().Be("Template file is empty.");
        });
    }

    /// <summary>
    /// Tests that malformed YAML is rejected with 400 and the error carries the line/column position.
    /// </summary>
    [Fact]
    public async Task LoadTemplateAsync_ShouldReturn400WithPosition_WhenYamlIsMalformed()
    {
        // The flow mapping on line 1 is never closed, so the parser fails on line 2.
        const string malformed = "metadata: {name: demo\napplications: [\n";

        await WithTempFileAsync(malformed, async path =>
        {
            var result = await _engine.LoadTemplateAsync(path);

            result.Success.Should().BeFalse();
            result.StatusCode.Should().Be(400);
            result.Message.Should().StartWith("YAML parse error at ");
            result.Message.Should().Contain("Line:");
        });
    }

    /// <summary>
    /// Tests that a valid camelCase template file is parsed into the template model.
    /// </summary>
    [Fact]
    public async Task LoadTemplateAsync_ShouldParseCamelCaseTemplate_WhenFileIsValid()
    {
        const string yaml = """
            apiVersion: v2
            kind: CoolifyInfrastructure
            metadata:
              name: demo-stack
              environment: staging
            applications:
              - name: web
                repository: https://example.com/web.git
                branch: develop
                environmentId: env-1
                ports: [3000, 8080]
                healthCheck:
                  url: https://example.com/health
                  intervalSeconds: 60
            databases:
              - name: main-db
                type: PostgreSQL
                version: "16"
                maxConnections: 50
            """;

        await WithTempFileAsync(yaml, async path =>
        {
            var result = await _engine.LoadTemplateAsync(path);

            result.Success.Should().BeTrue();
            var template = result.Data!;
            template.Metadata.Name.Should().Be("demo-stack");
            template.Metadata.Environment.Should().Be("staging");

            var app = template.Applications.Should().ContainSingle().Subject;
            app.Name.Should().Be("web");
            app.Branch.Should().Be("develop");
            app.EnvironmentId.Should().Be("env-1");
            app.Ports.Should().Equal(3000, 8080);
            app.HealthCheck!.Url.Should().Be("https://example.com/health");
            app.HealthCheck.IntervalSeconds.Should().Be(60);

            var db = template.Databases.Should().ContainSingle().Subject;
            db.Name.Should().Be("main-db");
            db.Type.Should().Be(DatabaseType.PostgreSQL);
            db.Version.Should().Be("16");
            db.MaxConnections.Should().Be(50);
        });
    }

    /// <summary>
    /// Tests that a resource present in the template but not live is classified as Added.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldClassifyAddedModifiedUnchangedAndRemoved()
    {
        SeedLiveState(
            apps:
            [
                LiveApp(1, "api", "https://example.com/api.git", "main"),
                LiveApp(2, "worker", "https://example.com/worker.git", "main"),
                LiveApp(3, "shop", "https://example.com/shop.git", "main"),
                LiveApp(4, "legacy-cron", "https://example.com/cron.git", "main")
            ]);

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "diff-stack" },
            Applications =
            [
                TemplateApp("web", "https://example.com/web.git"),                  // not live -> Added
                TemplateApp("API", "https://example.com/api.git", "release"),       // branch differs -> Modified
                TemplateApp("Worker", "https://example.com/worker-v2.git"),         // repository differs -> Modified
                TemplateApp("Shop", "https://example.com/shop.git", "main")         // identical, name case differs -> Unchanged
            ]
        };

        var result = await _engine.ComputeDiffAsync(template);

        result.Success.Should().BeTrue();
        var diff = result.Data!;

        diff.Added.Select(e => e.Name).Should().Equal("web");
        diff.Added.Single().ResourceType.Should().Be("Application");

        diff.Modified.Select(e => e.Name).Should().Equal("API", "Worker");
        diff.Modified[0].ChangeDescription.Should().Contain("branch: 'main' → 'release'");
        diff.Modified[1].ChangeDescription.Should().Contain("repository: 'https://example.com/worker.git'");

        diff.Unchanged.Select(e => e.Name).Should().Equal("Shop");

        // Live-only resources are reported as orphans; api/worker/shop must not appear here.
        diff.Removed.Select(e => e.Name).Should().Equal("legacy-cron");

        diff.HasChanges.Should().BeTrue();
    }

    /// <summary>
    /// Tests that a template name differing only by case matches the live resource and is not reported as added or removed.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldMatchNamesCaseInsensitively_WhenNothingElseDiffers()
    {
        SeedLiveState(apps: [LiveApp(1, "web", "https://example.com/web.git", "main")]);

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "case-stack" },
            Applications = [TemplateApp("WEB", "https://example.com/web.git")]
        };

        var result = await _engine.ComputeDiffAsync(template);

        result.Success.Should().BeTrue();
        result.Data!.Added.Should().BeEmpty();
        result.Data.Modified.Should().BeEmpty();
        result.Data.Removed.Should().BeEmpty();
        result.Data.Unchanged.Select(e => e.Name).Should().Equal("WEB");
        result.Data.HasChanges.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a template whose every compared field matches the live resources yields no Modified entries.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldReportNoModifications_WhenTemplateMatchesLive()
    {
        SeedLiveState(apps: [MatchingLiveApp()], dbs: [MatchingLiveDb()]);

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "synced-stack" },
            Applications = [MatchingTemplateApp()],
            Databases = [MatchingTemplateDb()]
        };

        var result = await _engine.ComputeDiffAsync(template);

        result.Success.Should().BeTrue();
        result.Data!.Modified.Should().BeEmpty();
        result.Data.Unchanged.Select(e => e.Name).Should().Equal("web", "pg-main");
    }

    /// <summary>
    /// Tests that the same set of ports listed in a different order is not reported as drift.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldIgnorePortOrder_WhenPortSetsMatch()
    {
        var live = MatchingLiveApp();
        live.Ports = ["8080", "3000"];
        SeedLiveState(apps: [live]);

        var template = SingleResourceStack(app: MatchingTemplateApp() with { Ports = [3000, 8080] });

        var result = await _engine.ComputeDiffAsync(template);

        result.Success.Should().BeTrue();
        result.Data!.Modified.Should().BeEmpty();
        result.Data.Unchanged.Select(e => e.Name).Should().Equal("web");
    }

    /// <summary>
    /// Tests that a changed port set is reported as a Modified application with the old and new ports.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldReportModified_WhenPortsDiffer()
    {
        SeedLiveState(apps: [MatchingLiveApp()]);

        var template = SingleResourceStack(app: MatchingTemplateApp() with { Ports = [3000, 9090] });

        var result = await _engine.ComputeDiffAsync(template);

        var entry = result.Data!.Modified.Should().ContainSingle().Subject;
        entry.Name.Should().Be("web");
        entry.ChangeDescription.Should().Be("ports: [3000] → [3000, 9090]");
    }

    /// <summary>
    /// Tests that a changed build command is reported as a Modified application.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldReportModified_WhenBuildCommandDiffers()
    {
        SeedLiveState(apps: [MatchingLiveApp()]);

        var template = SingleResourceStack(app: MatchingTemplateApp() with { BuildCommand = "npm run build" });

        var result = await _engine.ComputeDiffAsync(template);

        var entry = result.Data!.Modified.Should().ContainSingle().Subject;
        entry.ChangeDescription.Should().Be("buildCommand: 'npm ci' → 'npm run build'");
    }

    /// <summary>
    /// Tests that a changed start command is reported as a Modified application.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldReportModified_WhenStartCommandDiffers()
    {
        SeedLiveState(apps: [MatchingLiveApp()]);

        var template = SingleResourceStack(app: MatchingTemplateApp() with { StartCommand = "node dist/server.js" });

        var result = await _engine.ComputeDiffAsync(template);

        var entry = result.Data!.Modified.Should().ContainSingle().Subject;
        entry.ChangeDescription.Should().Be("startCommand: 'npm start' → 'node dist/server.js'");
    }

    /// <summary>
    /// Tests that a changed health-check interval is reported as a Modified application.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldReportModified_WhenHealthCheckIntervalDiffers()
    {
        SeedLiveState(apps: [MatchingLiveApp()]);

        var template = SingleResourceStack(app: MatchingTemplateApp() with
        {
            HealthCheck = new IacHealthCheckSpec { Url = "/health", IntervalSeconds = 60 }
        });

        var result = await _engine.ComputeDiffAsync(template);

        var entry = result.Data!.Modified.Should().ContainSingle().Subject;
        entry.ChangeDescription.Should().Be("healthCheck.intervalSeconds: 30 → 60");
    }

    /// <summary>
    /// Tests that build command, start command and health-check interval are not compared when the template omits them,
    /// matching what apply writes.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldNotReportOmittedCommandsOrHealthCheck()
    {
        var live = MatchingLiveApp();
        live.HealthCheckIntervalSeconds = 45;
        SeedLiveState(apps: [live]);

        var template = SingleResourceStack(app: MatchingTemplateApp() with
        {
            BuildCommand = null,
            StartCommand = null,
            HealthCheck = null
        });

        var result = await _engine.ComputeDiffAsync(template);

        result.Data!.Modified.Should().BeEmpty();
        result.Data.Unchanged.Select(e => e.Name).Should().Equal("web");
    }

    /// <summary>
    /// Tests that enabling backups in the template is reported as a Modified database.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldReportModified_WhenBackupEnabledDiffers()
    {
        var live = MatchingLiveDb();
        live.EnableBackups = false;
        SeedLiveState(dbs: [live]);

        var template = SingleResourceStack(db: MatchingTemplateDb() with
        {
            Backup = new IacBackupSpec { Enabled = true, RetentionDays = 30, Schedule = "0 2 * * *" }
        });

        var result = await _engine.ComputeDiffAsync(template);

        var entry = result.Data!.Modified.Should().ContainSingle().Subject;
        entry.ResourceType.Should().Be("Database");
        entry.ChangeDescription.Should().Be("backup.enabled: False → True");
    }

    /// <summary>
    /// Tests that a changed backup schedule is reported as a Modified database.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldReportModified_WhenBackupScheduleDiffers()
    {
        SeedLiveState(dbs: [MatchingLiveDb()]);

        var template = SingleResourceStack(db: MatchingTemplateDb() with
        {
            Backup = new IacBackupSpec { Enabled = true, RetentionDays = 30, Schedule = "0 3 * * *" }
        });

        var result = await _engine.ComputeDiffAsync(template);

        var entry = result.Data!.Modified.Should().ContainSingle().Subject;
        entry.ChangeDescription.Should().Be("backup.schedule: '0 2 * * *' → '0 3 * * *'");
    }

    /// <summary>
    /// Tests that retention drift is reported even when backups are disabled, because apply writes retention whenever a backup block is present.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldReportModified_WhenRetentionDiffersWhileBackupsDisabled()
    {
        var live = MatchingLiveDb();
        live.EnableBackups = false;
        live.BackupRetentionDays = 7;
        SeedLiveState(dbs: [live]);

        var template = SingleResourceStack(db: MatchingTemplateDb() with
        {
            Backup = new IacBackupSpec { Enabled = false, RetentionDays = 14 }
        });

        var result = await _engine.ComputeDiffAsync(template);

        var entry = result.Data!.Modified.Should().ContainSingle().Subject;
        entry.ChangeDescription.Should().Contain("backup.retentionDays: 7 → 14");
    }

    /// <summary>
    /// Tests that a changed database version is reported as a Modified database.
    /// </summary>
    [Fact]
    public async Task ComputeDiffAsync_ShouldReportModified_WhenDatabaseVersionDiffers()
    {
        SeedLiveState(dbs: [MatchingLiveDb()]);

        var template = SingleResourceStack(db: MatchingTemplateDb() with { Version = "17" });

        var result = await _engine.ComputeDiffAsync(template);

        var entry = result.Data!.Modified.Should().ContainSingle().Subject;
        entry.ChangeDescription.Should().Be("version: '16' → '17'");
    }

    /// <summary>
    /// Tests that a dry run reports one operation per pending change and sends no POST or PUT requests.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldReportOneOperationPerChange_WhenDryRun()
    {
        SeedLiveState(
            apps: [LiveApp(1, "api", "https://example.com/api.git", "develop")],
            dbs: [LiveDb(1, "legacy-db")]);

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "dry-stack" },
            Applications =
            [
                TemplateApp("web", "https://example.com/web.git"),
                TemplateApp("api", "https://example.com/api.git", "main")
            ],
            Databases = [TemplateDb("pg-main")]
        };

        var result = await _engine.ApplyTemplateAsync(template, new IacTemplateOptions { DryRun = true });

        result.Success.Should().BeTrue();
        var operations = result.Data!.Operations;
        operations.Select(o => (o.ResourceType, o.ResourceName, o.Action)).Should().Equal(
            ("Application", "web", "Create"),
            ("Database", "pg-main", "Create"),
            ("Application", "api", "Update"));
        operations.Should().OnlyContain(o => o.Succeeded && o.Message == "Dry run — no changes applied");

        NonGetRequests().Should().BeEmpty();
    }

    /// <summary>
    /// Tests that environment variables declared on a new application are sent in the create request,
    /// and that their values are never written to the logger.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldSendEnvironmentVariables_WhenCreatingApplication()
    {
        const string secretValue = "marker-value-7731";
        SeedLiveState();
        _handler.Respond(HttpMethod.Post, AppsPath, HttpStatusCode.OK, "{\"id\":5,\"name\":\"web\"}");

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "env-create-stack" },
            Applications =
            [
                TemplateApp("web", "https://example.com/web.git") with
                {
                    Environment = new() { ["NODE_ENV"] = "production", ["API_KEY_VALUE"] = secretValue }
                }
            ]
        };

        var result = await _engine.ApplyTemplateAsync(template);

        result.Success.Should().BeTrue();
        result.Data!.Operations.Should().ContainSingle()
            .Which.Succeeded.Should().BeTrue();
        SentEnvironment(HttpMethod.Post, AppsPath).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["NODE_ENV"] = "production",
            ["API_KEY_VALUE"] = secretValue
        });
        _loggerMock.Invocations.SelectMany(i => i.Arguments)
            .Select(a => a?.ToString() ?? string.Empty)
            .Should().NotContain(text => text.Contains(secretValue, StringComparison.Ordinal));
    }

    /// <summary>
    /// Tests that updating an application merges template variables over the live ones: template values
    /// win for declared keys, and live-only keys are kept in the update request.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldMergeTemplateVariablesOverLive_WhenUpdatingApplication()
    {
        var live = MatchingLiveApp();
        live.EnvironmentId = "env-1";
        live.EnvironmentVariables = new() { ["NODE_ENV"] = "development", ["LEGACY_FLAG"] = "on" };
        SeedLiveState(apps: [live]);
        _handler.Respond(HttpMethod.Put, "/api/v1/applications/1", HttpStatusCode.OK,
            "{\"id\":1,\"name\":\"web\"}");

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "env-update-stack" },
            Applications =
            [
                MatchingTemplateApp() with
                {
                    Branch = "release", // differs from live, so the application is Modified
                    Environment = new() { ["NODE_ENV"] = "production", ["PORT"] = "8080" }
                }
            ]
        };

        var result = await _engine.ApplyTemplateAsync(template);

        result.Success.Should().BeTrue();
        result.Data!.Operations.Should().ContainSingle()
            .Which.Succeeded.Should().BeTrue();
        SentEnvironment(HttpMethod.Put, "/api/v1/applications/1").Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["NODE_ENV"] = "production",
            ["PORT"] = "8080",
            ["LEGACY_FLAG"] = "on"
        });
    }

    /// <summary>
    /// Tests that an invalid environment key on a new application fails that operation without any write.
    /// </summary>
    [Theory]
    [InlineData("BAD-KEY")]
    [InlineData("SERVICE_FQDN_WEB")]
    public async Task ApplyTemplateAsync_ShouldFailOperationAndSendNothing_WhenCreatedEnvironmentKeyIsInvalid(string key)
    {
        SeedLiveState();

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "env-invalid-create" },
            Applications =
            [
                TemplateApp("web", "https://example.com/web.git") with
                {
                    Environment = new() { [key] = "value" }
                }
            ]
        };

        var result = await _engine.ApplyTemplateAsync(template);

        result.Success.Should().BeTrue();
        var operation = result.Data!.Operations.Should().ContainSingle().Subject;
        operation.Succeeded.Should().BeFalse();
        operation.Message.Should().Contain(key);
        NonGetRequests().Should().BeEmpty();
    }

    /// <summary>
    /// Tests that an invalid environment key on an existing application fails that operation without any write.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldFailOperationAndSendNothing_WhenUpdatedEnvironmentKeyIsInvalid()
    {
        var live = MatchingLiveApp();
        live.EnvironmentId = "env-1";
        SeedLiveState(apps: [live]);

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "env-invalid-update" },
            Applications =
            [
                MatchingTemplateApp() with
                {
                    Branch = "release",
                    Environment = new() { ["1BAD"] = "value" }
                }
            ]
        };

        var result = await _engine.ApplyTemplateAsync(template);

        result.Success.Should().BeTrue();
        var operation = result.Data!.Operations.Should().ContainSingle().Subject;
        operation.Succeeded.Should().BeFalse();
        operation.Message.Should().Contain("1BAD");
        NonGetRequests().Should().BeEmpty();
    }

    /// <summary>
    /// Tests that a dry run with environment variables on both a create and an update sends no writes.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldSendNoWrites_WhenDryRunWithEnvironmentVariables()
    {
        SeedLiveState(apps: [LiveApp(1, "api", "https://example.com/api.git", "develop")]);

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "env-dry-run" },
            Applications =
            [
                TemplateApp("web", "https://example.com/web.git") with
                {
                    Environment = new() { ["NODE_ENV"] = "production" }
                },
                TemplateApp("api", "https://example.com/api.git", "main") with
                {
                    Environment = new() { ["LOG_LEVEL"] = "info" }
                }
            ]
        };

        var result = await _engine.ApplyTemplateAsync(template, new IacTemplateOptions { DryRun = true });

        result.Success.Should().BeTrue();
        result.Data!.Operations.Should().HaveCount(2)
            .And.OnlyContain(o => o.Succeeded && o.Message == "Dry run — no changes applied");
        NonGetRequests().Should().BeEmpty();
    }

    /// <summary>
    /// Tests that an invalid template is rejected with 422 before any live state is read or changed.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldReturn422AndSendNothing_WhenTemplateIsInvalid()
    {
        SeedLiveState();

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "invalid-stack" },
            Applications = [new IacTemplateApplication { Name = "web", Repository = string.Empty }]
        };

        var result = await _engine.ApplyTemplateAsync(template, new IacTemplateOptions { SkipValidation = false });

        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(422);
        result.Message.Should().Contain("Template validation failed");
        _handler.Requests.Should().BeEmpty();
    }

    /// <summary>
    /// Tests that a template matching the live environment returns the in-sync success with no operations.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldReturnInSync_WhenNothingDiffers()
    {
        SeedLiveState(
            apps: [LiveApp(1, "web", "https://example.com/web.git", "main")],
            dbs: [LiveDb(1, "pg-main")]);

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "synced-stack" },
            Applications = [TemplateApp("web", "https://example.com/web.git")],
            Databases = [TemplateDb("pg-main")]
        };

        var result = await _engine.ApplyTemplateAsync(template);

        result.Success.Should().BeTrue();
        result.Message.Should().Contain("already in sync");
        result.Data!.Operations.Should().BeEmpty();
        // Current behaviour: TemplateApplyResult.Success requires at least one operation, so an
        // in-sync result reports false on the payload even though the response itself succeeded.
        result.Data.Success.Should().BeFalse();
        NonGetRequests().Should().BeEmpty();
    }

    /// <summary>
    /// Tests that a database create without its root-password variable fails and names the exact variable.
    /// </summary>
    [Theory]
    [InlineData("alpha-db", "COOLIFY_DB_ALPHA_DB_ROOT_PASSWORD")]
    [InlineData("reports.v2", "COOLIFY_DB_REPORTS_V2_ROOT_PASSWORD")]
    [InlineData("my db", "COOLIFY_DB_MY_DB_ROOT_PASSWORD")]
    public async Task ApplyTemplateAsync_ShouldFailAndNameVariable_WhenDatabaseRootPasswordIsMissing(
        string dbName, string expectedVariable)
    {
        SeedLiveState();
        _handler.Respond(HttpMethod.Post, DbsPath, HttpStatusCode.OK, "{\"id\":7}");

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "secret-stack" },
            Databases = [TemplateDb(dbName)]
        };

        var result = await WithEnvironmentAsync(
            new Dictionary<string, string?> { [expectedVariable] = null },
            () => _engine.ApplyTemplateAsync(template));

        var operation = result.Data!.Operations.Should().ContainSingle().Subject;
        operation.Succeeded.Should().BeFalse();
        operation.Message.Should().Contain(expectedVariable);
        _handler.Requests.Where(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == DbsPath)
            .Should().BeEmpty();
    }

    /// <summary>
    /// Tests that the same naming rule resolves the root password from the environment and creates the database.
    /// </summary>
    [Theory]
    [InlineData("alpha-db", "COOLIFY_DB_ALPHA_DB_ROOT_PASSWORD")]
    [InlineData("reports.v2", "COOLIFY_DB_REPORTS_V2_ROOT_PASSWORD")]
    [InlineData("my db", "COOLIFY_DB_MY_DB_ROOT_PASSWORD")]
    public async Task ApplyTemplateAsync_ShouldCreateDatabase_WhenRootPasswordVariableIsSet(
        string dbName, string variable)
    {
        SeedLiveState();
        _handler.Respond(HttpMethod.Post, DbsPath, HttpStatusCode.OK, "{\"id\":7}");

        var template = new InfrastructureTemplate
        {
            Metadata = new IacTemplateMetadata { Name = "secret-stack" },
            Databases = [TemplateDb(dbName)]
        };

        var result = await WithEnvironmentAsync(
            new Dictionary<string, string?> { [variable] = TestDbPassword },
            () => _engine.ApplyTemplateAsync(template));

        result.Data!.Operations.Should().ContainSingle()
            .Which.Succeeded.Should().BeTrue();
        _handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == DbsPath)
            .Should().Be(1);
    }

    /// <summary>
    /// Tests that with FailFast enabled, resources after a failed database create are not attempted.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldSkipLaterResources_WhenFailFastAndDatabaseFails()
    {
        SeedLiveState();
        _handler.Respond(HttpMethod.Post, AppsPath, HttpStatusCode.OK, "{\"id\":42,\"name\":\"web\"}");

        var result = await WithEnvironmentAsync(NoRootPasswords(), () =>
            _engine.ApplyTemplateAsync(FailFastTemplate(), new IacTemplateOptions { FailFast = true }));

        // web is created first (applications precede databases), alpha-db fails, beta-db is never reached.
        result.Data!.Operations.Select(o => (o.ResourceName, o.Succeeded)).Should().Equal(
            ("web", true),
            ("alpha-db", false));
        result.Data.Operations.Should().NotContain(o => o.ResourceName == "beta-db");
        PostCount(DbsPath).Should().Be(0);
    }

    /// <summary>
    /// Tests that with FailFast disabled, resources after a failed database create are still attempted.
    /// </summary>
    [Fact]
    public async Task ApplyTemplateAsync_ShouldContinueAfterFailure_WhenFailFastDisabled()
    {
        SeedLiveState();
        _handler.Respond(HttpMethod.Post, AppsPath, HttpStatusCode.OK, "{\"id\":42,\"name\":\"web\"}");

        var result = await WithEnvironmentAsync(NoRootPasswords(), () =>
            _engine.ApplyTemplateAsync(FailFastTemplate(), new IacTemplateOptions { FailFast = false }));

        var ops = result.Data!.Operations;
        ops.Select(o => (o.ResourceName, o.Succeeded)).Should().Equal(
            ("web", true),
            ("alpha-db", false),
            ("beta-db", false));

        // beta-db was attempted: its failure names its own variable, not a skipped placeholder.
        ops[2].Message.Should().Contain("COOLIFY_DB_BETA_DB_ROOT_PASSWORD");
        PostCount(AppsPath).Should().Be(1);
        PostCount(DbsPath).Should().Be(0);
    }

    /// <summary>
    /// Tests that exporting live state maps numeric ports only, drops non-positive and non-numeric ports,
    /// and defaults an empty branch to <c>main</c>.
    /// </summary>
    [Fact]
    public async Task ExportCurrentStateAsync_ShouldMapPortsAndDefaultBranch()
    {
        SeedLiveState(
            apps:
            [
                new ApplicationDeployment
                {
                    Id = 1,
                    Name = "api",
                    Repository = "https://example.com/api.git",
                    Branch = string.Empty,
                    Ports = ["8080", "abc", "0", "443", "-5"],
                    HealthCheckUrl = "https://example.com/health",
                    HealthCheckIntervalSeconds = 45
                }
            ],
            dbs:
            [
                new DatabaseConfiguration
                {
                    Id = 2,
                    Name = "main-db",
                    Type = DatabaseType.PostgreSQL,
                    Version = string.Empty,
                    MaxConnections = 50,
                    EnableBackups = false
                }
            ]);

        var result = await _engine.ExportCurrentStateAsync();

        result.Success.Should().BeTrue();
        var exported = result.Data!;

        var app = exported.Applications.Should().ContainSingle().Subject;
        app.Branch.Should().Be("main");
        app.Ports.Should().Equal(8080, 443);
        app.HealthCheck!.Url.Should().Be("https://example.com/health");
        app.HealthCheck.IntervalSeconds.Should().Be(45);

        var db = exported.Databases.Should().ContainSingle().Subject;
        db.Version.Should().BeNull();
        db.Backup!.Enabled.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a template serialised with <see cref="InfrastructureTemplateEngine.SerializeToYaml"/> loads back
    /// through <see cref="InfrastructureTemplateEngine.LoadTemplateAsync"/> with the same content.
    /// </summary>
    [Fact]
    public async Task SerializeToYaml_ShouldRoundTripThroughLoadTemplateAsync()
    {
        SeedLiveState(
            apps: [LiveApp(1, "api", "https://example.com/api.git", "release")],
            dbs: [LiveDb(2, "main-db")]);

        var exported = await _engine.ExportCurrentStateAsync();
        var yaml = InfrastructureTemplateEngine.SerializeToYaml(exported.Data!);

        yaml.Should().Contain("applications:");
        yaml.Should().Contain("databases:");

        await WithTempFileAsync(yaml, async path =>
        {
            var loaded = await _engine.LoadTemplateAsync(path);

            loaded.Success.Should().BeTrue();
            var template = loaded.Data!;
            template.Metadata.Name.Should().Be(exported.Data!.Metadata.Name);
            var app = template.Applications.Should().ContainSingle().Subject;
            app.Name.Should().Be("api");
            app.Repository.Should().Be("https://example.com/api.git");
            app.Branch.Should().Be("release");

            var db = template.Databases.Should().ContainSingle().Subject;
            db.Name.Should().Be("main-db");
            db.Type.Should().Be(DatabaseType.PostgreSQL);
            db.Version.Should().Be("16");
        });
    }

    // ─── Helpers for the tests above ──────────────────────────────────────────

    /// <summary>
    /// Registers canned GET responses for the applications and databases list endpoints.
    /// </summary>
    private void SeedLiveState(
        IEnumerable<ApplicationDeployment>? apps = null,
        IEnumerable<DatabaseConfiguration>? dbs = null)
    {
        _handler.Respond(HttpMethod.Get, AppsPath, HttpStatusCode.OK,
            JsonSerializer.Serialize((apps ?? []).ToList()));
        _handler.Respond(HttpMethod.Get, DbsPath, HttpStatusCode.OK,
            JsonSerializer.Serialize((dbs ?? []).ToList()));
    }

    private static ApplicationDeployment LiveApp(int id, string name, string repository, string branch) => new()
    {
        Id = id,
        Name = name,
        Repository = repository,
        Branch = branch,
        Ports = ["3000"]
    };

    /// <summary>
    /// Live application whose compared fields all match <see cref="MatchingTemplateApp"/>.
    /// </summary>
    private static ApplicationDeployment MatchingLiveApp() => new()
    {
        Id = 1,
        Name = "web",
        Repository = "https://example.com/web.git",
        Branch = "main",
        Ports = ["3000"],
        BuildCommand = "npm ci",
        StartCommand = "npm start",
        HealthCheckUrl = "/health",
        HealthCheckIntervalSeconds = 30
    };

    /// <summary>
    /// Template application whose compared fields all match <see cref="MatchingLiveApp"/>.
    /// </summary>
    private static IacTemplateApplication MatchingTemplateApp() => new()
    {
        Name = "web",
        Repository = "https://example.com/web.git",
        Branch = "main",
        EnvironmentId = "env-1",
        Ports = [3000],
        BuildCommand = "npm ci",
        StartCommand = "npm start",
        HealthCheck = new IacHealthCheckSpec { Url = "/health", IntervalSeconds = 30 }
    };

    /// <summary>
    /// Live database whose compared fields all match <see cref="MatchingTemplateDb"/>.
    /// </summary>
    private static DatabaseConfiguration MatchingLiveDb() => new()
    {
        Id = 2,
        Name = "pg-main",
        Type = DatabaseType.PostgreSQL,
        Version = "16",
        MaxConnections = 100,
        ConnectionTimeoutSeconds = 30,
        EnableBackups = true,
        BackupRetentionDays = 30,
        BackupSchedule = "0 2 * * *"
    };

    /// <summary>
    /// Template database whose compared fields all match <see cref="MatchingLiveDb"/>.
    /// </summary>
    private static IacTemplateDatabase MatchingTemplateDb() => new()
    {
        Name = "pg-main",
        Type = DatabaseType.PostgreSQL,
        Version = "16",
        MaxConnections = 100,
        Backup = new IacBackupSpec { Enabled = true, RetentionDays = 30, Schedule = "0 2 * * *" }
    };

    /// <summary>
    /// Template containing at most one application and one database, for single-resource diff tests.
    /// </summary>
    private static InfrastructureTemplate SingleResourceStack(
        IacTemplateApplication? app = null,
        IacTemplateDatabase? db = null) => new()
    {
        Metadata = new IacTemplateMetadata { Name = "drift-stack" },
        Applications = app is null ? [] : [app],
        Databases = db is null ? [] : [db]
    };

    private static DatabaseConfiguration LiveDb(int id, string name) => new()
    {
        Id = id,
        Name = name,
        Type = DatabaseType.PostgreSQL,
        Version = "16"
    };

    private static IacTemplateApplication TemplateApp(string name, string repository, string branch = "main") => new()
    {
        Name = name,
        Repository = repository,
        Branch = branch,
        EnvironmentId = "env-1",
        Ports = [3000]
    };

    private static IacTemplateDatabase TemplateDb(string name) => new()
    {
        Name = name,
        Type = DatabaseType.PostgreSQL
    };

    /// <summary>
    /// Template with a new application followed by two new databases, used by the FailFast tests.
    /// Applications are reconciled before databases, so the database order is alpha-db then beta-db.
    /// </summary>
    private static InfrastructureTemplate FailFastTemplate() => new()
    {
        Metadata = new IacTemplateMetadata { Name = "failfast-stack" },
        Applications = [TemplateApp("web", "https://example.com/web.git")],
        Databases = [TemplateDb("alpha-db"), TemplateDb("beta-db")]
    };

    private static Dictionary<string, string?> NoRootPasswords() => new()
    {
        ["COOLIFY_DB_ALPHA_DB_ROOT_PASSWORD"] = null,
        ["COOLIFY_DB_BETA_DB_ROOT_PASSWORD"] = null
    };

    private IEnumerable<HttpRequestMessage> NonGetRequests() =>
        _handler.Requests.Where(r => r.Method != HttpMethod.Get);

    /// <summary>
    /// Returns the environment variables object from the last request with the given method and path.
    /// </summary>
    private Dictionary<string, string>? SentEnvironment(HttpMethod method, string path)
    {
        var request = _handler.Requests.Last(r => r.Method == method && r.RequestUri!.AbsolutePath == path);
        using var doc = JsonDocument.Parse(_handler.Bodies[request]);
        return doc.RootElement.GetProperty("environmentVariables").Deserialize<Dictionary<string, string>>();
    }

    private int PostCount(string path) =>
        _handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == path);

    /// <summary>
    /// Sets the given environment variables (a null value removes the variable), runs the action,
    /// and restores the original values even when the action throws.
    /// </summary>
    private static async Task<T> WithEnvironmentAsync<T>(
        IReadOnlyDictionary<string, string?> variables,
        Func<Task<T>> action)
    {
        var originals = variables.Keys.ToDictionary(k => k, k => System.Environment.GetEnvironmentVariable(k));
        try
        {
            foreach (var (name, value) in variables)
                System.Environment.SetEnvironmentVariable(name, value);

            return await action();
        }
        finally
        {
            foreach (var (name, value) in originals)
                System.Environment.SetEnvironmentVariable(name, value);
        }
    }

    /// <summary>
    /// Writes <paramref name="content"/> to a temporary YAML file, runs the action with its path,
    /// and deletes the file afterwards.
    /// </summary>
    private static async Task WithTempFileAsync(string content, Func<string, Task> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"template-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(path, content);
        try
        {
            await action(path);
        }
        finally
        {
            File.Delete(path);
        }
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

        /// <summary>The JSON body of each request that carried content, keyed by the request.</summary>
        public Dictionary<HttpRequestMessage, string> Bodies { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>Registers a canned response for the given method and path.</summary>
        public void Respond(HttpMethod method, string path, HttpStatusCode status, string body) =>
            _routes[(method.Method, path)] = (status, body);

        /// <inheritdoc/>
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);

            if (request.Content is not null)
                Bodies[request] = await request.Content.ReadAsStringAsync(cancellationToken);

            var key = (request.Method.Method, request.RequestUri!.AbsolutePath);
            if (!_routes.TryGetValue(key, out var route))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            return new HttpResponseMessage(route.Status)
            {
                Content = new StringContent(route.Body, Encoding.UTF8, "application/json")
            };
        }
    }
}
