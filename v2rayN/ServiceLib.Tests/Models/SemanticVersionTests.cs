namespace ServiceLib.Tests.Models;

public class SemanticVersionTests
{
    [Test]
    [Arguments("8.0.4.1", "8.0.4.1")]
    [Arguments("8.0.4", "8.0.4")]
    [Arguments("8.0.4.0", "8.0.4")]
    public async Task TryParse_ValidVersions_ReturnsStandardVersion(string input, string expected)
    {
        var parsed = SemanticVersion.TryParse(input, out var version);

        await parsed.Should().BeTrue();
        await version.Should().NotBeNull();
        await version!.ToStandardVersionString().Should().BeEqualTo(expected);
    }

    [Test]
    public async Task CompareTo_RevisionVersions_AreOrderedAfterBaseVersion()
    {
        var baseVersion = new SemanticVersion("8.0.4");
        var revisionOne = new SemanticVersion("8.0.4.1");
        var revisionTwo = new SemanticVersion("8.0.4.2");

        await (revisionTwo > revisionOne).Should().BeTrue();
        await (revisionOne > baseVersion).Should().BeTrue();
    }

    [Test]
    public async Task Equals_ZeroRevision_EqualsBaseVersion()
    {
        var baseVersion = new SemanticVersion("8.0.4");
        var zeroRevision = new SemanticVersion("8.0.4.0");

        await baseVersion.Equals(zeroRevision).Should().BeTrue();
        await baseVersion.CompareTo(zeroRevision).Should().BeEqualTo(0);
        await baseVersion.GetHashCode().Should().BeEqualTo(zeroRevision.GetHashCode());
    }

    [Test]
    [Arguments("8.0.4.1", "8.0.4-01")]
    [Arguments("8.0.4", "8.0.4")]
    public async Task ToDisplayVersionString_ReturnsExpectedFormat(string input, string expected)
    {
        var version = new SemanticVersion(input);

        await version.ToDisplayVersionString().Should().BeEqualTo(expected);
    }

    [Test]
    public async Task ToStandardVersionString_WithRevision_ReturnsFourPartVersion()
    {
        var version = new SemanticVersion("8.0.4.1");

        await version.ToStandardVersionString().Should().BeEqualTo("8.0.4.1");
    }

    [Test]
    [Arguments("8.0.4-rc.1")]
    [Arguments("8.0.4+abc")]
    public async Task PreReleaseAndBuildMetadata_ArePreserved(string input)
    {
        var version = new SemanticVersion(input);

        await version.ToStandardVersionString().Should().BeEqualTo(input);
        await version.ToDisplayVersionString().Should().BeEqualTo(input);
    }
}
