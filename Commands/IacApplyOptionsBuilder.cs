#nullable enable
namespace CoolifyCli.Commands;

using CoolifyCli.Infrastructure;

/// <summary>
/// Maps the parsed <c>iac apply</c> flags onto <see cref="IacTemplateOptions"/>. Kept free of
/// <c>System.CommandLine</c> types so the mapping can be unit-tested directly.
/// </summary>
internal static class IacApplyOptionsBuilder
{
    /// <summary>
    /// Builds the <see cref="IacTemplateOptions"/> for <c>iac apply</c>. With <paramref name="ci"/>
    /// the CI profile is the base (auto-approve, fail-fast, diff hidden, JSON output), but an
    /// explicit <paramref name="dry"/> and an explicitly supplied <paramref name="format"/> still
    /// override it. Without <paramref name="ci"/> each flag maps directly to its option.
    /// </summary>
    /// <param name="dry">Whether <c>--dry-run</c> was passed.</param>
    /// <param name="yes">Whether <c>--yes</c> was passed; ignored in CI mode, which always auto-approves.</param>
    /// <param name="ci">Whether <c>--ci</c> was passed.</param>
    /// <param name="format">The resolved <c>--format</c> value; <see langword="null"/> falls back to <c>text</c> outside CI mode.</param>
    /// <param name="formatSpecified">
    /// <see langword="true"/> only when the user typed <c>--format</c>; the built-in default does not count.
    /// </param>
    /// <returns>A new options instance; never <see langword="null"/>.</returns>
    internal static IacTemplateOptions BuildApplyOptions(
        bool dry,
        bool yes,
        bool ci,
        string? format,
        bool formatSpecified)
    {
        if (!ci)
        {
            return new IacTemplateOptions
            {
                DryRun = dry,
                AutoApprove = yes,
                OutputFormat = format ?? "text",
                ShowDiff = true
            };
        }

        var options = IacTemplateOptions.CiMode;
        options.DryRun = dry;
        if (formatSpecified && format is not null)
            options.OutputFormat = format;

        return options;
    }
}
