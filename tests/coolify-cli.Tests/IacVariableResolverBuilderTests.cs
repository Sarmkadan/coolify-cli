#nullable enable

namespace CoolifyCli.Tests;

using CoolifyCli.Commands;
using CoolifyCli.Services;
using FluentAssertions;
using Moq;
using Xunit;

public class IacVariableResolverBuilderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "iac-vars-" + Guid.NewGuid().ToString("N"));
    private readonly ILogger _logger = new Mock<ILogger>().Object;

    public IacVariableResolverBuilderTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string WriteEnvFile(string name, params string[] lines)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllLines(path, lines);
        return path;
    }

    private static string UniqueEnvName() => "IAC_VARS_TEST_" + Guid.NewGuid().ToString("N");

    [Fact]
    public void Build_VarBeatsEnvFileAndEnvFileBeatsProcessEnvironment()
    {
        var fromVar = UniqueEnvName();
        var fromFile = UniqueEnvName();
        var fromProcess = UniqueEnvName();
        var file = WriteEnvFile("precedence.env", $"{fromVar}=file", $"{fromFile}=file");
        System.Environment.SetEnvironmentVariable(fromVar, "process");
        System.Environment.SetEnvironmentVariable(fromFile, "process");
        System.Environment.SetEnvironmentVariable(fromProcess, "process");
        try
        {
            var (resolver, error) = IacVariableResolverBuilder.Build(
                [file], [$"{fromVar}=var"], _logger);

            error.Should().BeNull();
            var (expanded, unresolved) = resolver!.Expand(
                $"a: ${{{fromVar}}}\nb: ${{{fromFile}}}\nc: ${{{fromProcess}}}");

            unresolved.Should().BeEmpty();
            expanded.Should().Be("a: var\nb: file\nc: process");
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(fromVar, null);
            System.Environment.SetEnvironmentVariable(fromFile, null);
            System.Environment.SetEnvironmentVariable(fromProcess, null);
        }
    }

    [Fact]
    public void Build_LaterEnvFileWinsOverEarlierOne()
    {
        var key = UniqueEnvName();
        var first = WriteEnvFile("base.env", $"{key}=base");
        var second = WriteEnvFile("prod.env", $"{key}=prod");

        var (resolver, error) = IacVariableResolverBuilder.Build([first, second], null, _logger);

        error.Should().BeNull();
        resolver!.Expand($"${{{key}}}").ExpandedYaml.Should().Be("prod");
    }

    [Fact]
    public void Build_MissingEnvFile_ReturnsErrorNamingThePath()
    {
        var missing = Path.Combine(_dir, "does-not-exist.env");

        var (resolver, error) = IacVariableResolverBuilder.Build([missing], null, _logger);

        resolver.Should().BeNull();
        error.Should().Contain("Env file not found").And.Contain(missing);
    }

    [Fact]
    public void Build_MissingEnvFileAmongValidOnes_FailsTheWholeBuild()
    {
        var present = WriteEnvFile("ok.env", "X=1");
        var missing = Path.Combine(_dir, "missing.env");

        var (resolver, error) = IacVariableResolverBuilder.Build([present, missing], null, _logger);

        resolver.Should().BeNull();
        error.Should().Contain(missing);
    }

    [Theory]
    [InlineData("NOEQUALS")]
    [InlineData("=value")]
    [InlineData("   =value")]
    [InlineData("")]
    public void Build_MalformedVar_ReturnsValidationError(string entry)
    {
        var (resolver, error) = IacVariableResolverBuilder.Build(null, [entry], _logger);

        resolver.Should().BeNull();
        error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Build_MalformedVar_DoesNotEchoTheValue()
    {
        const string secret = "s3cr3t-token-value";

        var (_, error) = IacVariableResolverBuilder.Build(null, [secret], _logger);

        error.Should().NotBeNullOrEmpty();
        error.Should().NotContain(secret);
    }

    [Fact]
    public void Build_VarWithEmptyValueAndEqualsInValue_IsAccepted()
    {
        var empty = UniqueEnvName();
        var withEquals = UniqueEnvName();

        var (resolver, error) = IacVariableResolverBuilder.Build(
            null, [$"{empty}=", $"{withEquals}=a=b"], _logger);

        error.Should().BeNull();
        resolver!.Expand($"[${{{empty}}}][${{{withEquals}}}]").ExpandedYaml.Should().Be("[][a=b]");
    }

    [Fact]
    public void Build_RepeatedVar_LastValueWins()
    {
        var key = UniqueEnvName();

        var (resolver, _) = IacVariableResolverBuilder.Build(null, [$"{key}=first", $"{key}=second"], _logger);

        resolver!.Expand($"${{{key}}}").ExpandedYaml.Should().Be("second");
    }

    [Fact]
    public void Build_TemplateWithDbHost_ResolvesFromVar()
    {
        var (resolver, error) = IacVariableResolverBuilder.Build(null, ["DB_HOST=db.internal"], _logger);

        error.Should().BeNull();
        var (expanded, unresolved) = resolver!.Expand("connection: postgres://${DB_HOST}:5432/app");

        unresolved.Should().BeEmpty();
        expanded.Should().Be("connection: postgres://db.internal:5432/app");
    }

    [Fact]
    public void Build_CalledTwice_DoesNotLeakOverridesBetweenResolvers()
    {
        var key = UniqueEnvName();
        var (first, _) = IacVariableResolverBuilder.Build(null, [$"{key}=leaked"], _logger);
        var (second, _) = IacVariableResolverBuilder.Build(null, null, _logger);

        first!.Expand($"${{{key}}}").ExpandedYaml.Should().Be("leaked");

        var (_, unresolved) = second!.Expand($"${{{key}}}");
        unresolved.Should().ContainSingle().Which.Should().Be(key);
    }

    [Fact]
    public void Build_NoInputs_ReturnsResolverWithProcessEnvironmentOnly()
    {
        var (resolver, error) = IacVariableResolverBuilder.Build(null, null, _logger);

        error.Should().BeNull();
        resolver.Should().NotBeNull();
    }
}
