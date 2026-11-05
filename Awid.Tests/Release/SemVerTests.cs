using Awid.Release;

namespace Awid.Tests.Release;

public sealed class SemVerTests
{
    [Theory]
    [InlineData("0.1.10", "0.1.9")]          // numeric, not alphabetical
    [InlineData("0.2.0", "0.1.99")]
    [InlineData("1.0.0", "0.99.99")]
    [InlineData("1.0.0", "1.0.0-rc.2")]      // a stable release outranks its prereleases
    [InlineData("1.0.0-rc.10", "1.0.0-rc.2")]
    [InlineData("1.0.0-rc.1", "1.0.0-beta.9")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha")]
    [InlineData("1.0.0-alpha.beta", "1.0.0-alpha.1")]  // alphanumeric identifiers outrank numeric ones
    public void Orders_by_semantic_version_precedence(string newer, string older)
    {
        Assert.True(SemVer.Parse(newer).CompareTo(SemVer.Parse(older)) > 0, $"{newer} should be newer than {older}");
        Assert.True(SemVer.Parse(older).CompareTo(SemVer.Parse(newer)) < 0);
    }

    [Fact]
    public void Equal_versions_compare_equal()
    {
        Assert.Equal(0, SemVer.Parse("0.1.1").CompareTo(SemVer.Parse("0.1.1")));
        Assert.Equal(0, SemVer.Parse("1.0.0-rc.1").CompareTo(SemVer.Parse("1.0.0-rc.1")));
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("v1.0.0")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0-01")]
    [InlineData("1.0.0+build.1")]
    [InlineData("1.0.0/../x")]
    [InlineData("")]
    public void Rejects_anything_that_is_not_a_release_version(string value) => Assert.False(SemVer.TryParse(value, out _));

    [Fact]
    public void Knows_prereleases() => Assert.True(SemVer.Parse("0.2.0-rc.1").IsPrerelease && !SemVer.Parse("0.2.0").IsPrerelease);
}
