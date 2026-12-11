#nullable enable
namespace CoolifyCli.Commands;

using CoolifyCli.Services;

/// <summary>
/// Builds the per-invocation <see cref="TemplateVariableResolver"/> for the <c>iac</c> subcommands
/// from the repeatable <c>--env-file</c> and <c>--var</c> options. Kept free of
/// <c>System.CommandLine</c> types so the parsing and precedence rules can be unit-tested directly.
/// </summary>
internal static class IacVariableResolverBuilder
{
    /// <summary>
    /// Creates a new resolver whose sources, highest precedence first, are <paramref name="vars"/>,
    /// then the variables loaded from <paramref name="envFiles"/>, then the process environment.
    /// </summary>
    /// <param name="envFiles">
    /// Paths to <c>.env</c> files. Every path must exist; a missing file fails the whole build.
    /// When a key appears in several files, the file listed last wins.
    /// </param>
    /// <param name="vars">
    /// <c>KEY=VALUE</c> entries. The key is trimmed and must be non-empty; the value is used as written
    /// (it may be empty and may contain <c>=</c>). A repeated key takes its last value.
    /// </param>
    /// <param name="logger">Logger passed to the resolver.</param>
    /// <returns>
    /// On success, the resolver and a <see langword="null"/> error. On failure, a <see langword="null"/>
    /// resolver and a message describing the first invalid input. Variable values are never echoed
    /// in the message.
    /// </returns>
    internal static (TemplateVariableResolver? Resolver, string? Error) Build(
        IEnumerable<string>? envFiles,
        IEnumerable<string>? vars,
        ILogger logger)
    {
        var files = envFiles?.ToList() ?? [];
        foreach (var path in files)
        {
            if (!File.Exists(path))
                return (null, $"Env file not found: '{path}'");
        }

        var overrides = new List<(string Key, string Value)>();
        foreach (var entry in vars ?? [])
        {
            var eq = entry.IndexOf('=');
            var key = eq < 0 ? string.Empty : entry[..eq].Trim();
            if (key.Length == 0)
                return (null, "Invalid --var entry: expected KEY=VALUE with a non-empty key.");

            overrides.Add((key, entry[(eq + 1)..]));
        }

        var resolver = new TemplateVariableResolver(logger);

        // LoadDotEnvFile never replaces an existing key, so loading the last file first makes it win.
        for (var i = files.Count - 1; i >= 0; i--)
            resolver.LoadDotEnvFile(files[i]);

        // SetOverride replaces, so --var entries beat anything loaded from files; the last duplicate wins.
        foreach (var (key, value) in overrides)
            resolver.SetOverride(key, value);

        return (resolver, null);
    }
}
