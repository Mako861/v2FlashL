using System.Text.RegularExpressions;

namespace v2rayN.WebAPI.Services;

internal static class CoreExecutableVersionCheck
{
    private static readonly Regex VersionPattern = new(
        @"\b[vV]?\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.]+)?(?:\+[0-9A-Za-z.]+)?\b",
        RegexOptions.CultureInvariant);

    public static bool IsValid(string? versionOutput, string expectedName) =>
        !string.IsNullOrWhiteSpace(versionOutput)
        && versionOutput.Contains(expectedName, StringComparison.OrdinalIgnoreCase)
        && VersionPattern.IsMatch(versionOutput);

    public static bool MatchesVersion(string? versionOutput, string expectedName, SemanticVersion expectedVersion)
    {
        if (!IsValid(versionOutput, expectedName)) return false;
        var match = VersionPattern.Match(versionOutput!);
        return match.Success && SemanticVersion.TryParse(match.Value, out var actual)
            && expectedVersion.Equals(actual);
    }
}
