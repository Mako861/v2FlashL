namespace ServiceLib.Tests.Common;

/// <summary>
/// The window title and About must show the mod revision (8.0.5-06), not only
/// the three-part upstream base version (8.0.5).
/// </summary>
public class VersionDisplayTests
{
    private static Version AssemblyVersion =>
        System.Reflection.Assembly.GetAssembly(typeof(Utils))!.GetName().Version!;

    [Test]
    public async Task GetVersionInfo_KeepsTheModRevision()
    {
        var version = AssemblyVersion;
        var expected = version.Revision > 0 ? version.ToString(4) : version.ToString(3);

        await Utils.GetVersionInfo().Should().BeEqualTo(expected);
    }

    [Test]
    public async Task GetDisplayVersion_UsesDashRevisionNotationForFourPartVersions()
    {
        var version = AssemblyVersion;
        var expected = version.Revision > 0
            ? $"{version.Major}.{version.Minor}.{version.Build}-{version.Revision:00}"
            : version.ToString(3);

        await Utils.GetDisplayVersion().Should().BeEqualTo(expected);
        await Utils.GetVersion().Should().Contain(expected);
        await Utils.GetVersion(false).Should().Contain(expected);
    }
}
