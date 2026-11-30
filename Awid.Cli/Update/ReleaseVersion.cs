using System.Text.RegularExpressions;

namespace Awid.Cli.Update;

/// <summary>
/// A release version with Semantic Versioning 2.0 precedence (0.1.10 is newer than 0.1.9, 1.0.0 newer than 1.0.0-rc.2). The same rules as the publisher's
/// <c>Awid.Release.SemVer</c>, which decides what becomes <c>latest.json</c> (a test keeps the two in agreement). Build metadata (+...) is not accepted: release tags never carry it.
/// </summary>
public sealed partial class ReleaseVersion : IComparable<ReleaseVersion>
{
    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*))?$")]
    private static partial Regex Pattern();

    private ReleaseVersion(long major, long minor, long patch, string[] prerelease, string text)
    {
        Major = major; Minor = minor; Patch = patch; Prerelease = prerelease; Text = text;
    }

    public long Major { get; }
    public long Minor { get; }
    public long Patch { get; }
    public IReadOnlyList<string> Prerelease { get; }
    public bool IsPrerelease => Prerelease.Count > 0;
    public string Text { get; }

    /// <summary>Accepts an optional leading "v" (as in a tag).</summary>
    public static bool TryParse(string? value, out ReleaseVersion version)
    {
        version = null!;
        if (value is null) return false;
        var text = value.StartsWith('v') ? value[1..] : value;
        var match = Pattern().Match(text);
        if (!match.Success) return false;
        if (!long.TryParse(match.Groups[1].Value, out var major) || !long.TryParse(match.Groups[2].Value, out var minor) || !long.TryParse(match.Groups[3].Value, out var patch)) return false;
        version = new ReleaseVersion(major, minor, patch, match.Groups[4].Success ? match.Groups[4].Value.Split('.') : [], text);
        return true;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        var core = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (core != 0) return Math.Sign(core);
        if (!IsPrerelease || !other.IsPrerelease) return other.IsPrerelease.CompareTo(IsPrerelease);   // 1.0.0 > 1.0.0-rc.1
        for (var i = 0; i < Math.Min(Prerelease.Count, other.Prerelease.Count); i++)
        {
            var a = Prerelease[i];
            var b = other.Prerelease[i];
            var aNumeric = a.All(char.IsAsciiDigit);
            var bNumeric = b.All(char.IsAsciiDigit);
            var c = aNumeric && bNumeric ? decimal.Parse(a).CompareTo(decimal.Parse(b))
                : aNumeric ? -1
                : bNumeric ? 1
                : string.CompareOrdinal(a, b);
            if (c != 0) return Math.Sign(c);
        }
        return Prerelease.Count.CompareTo(other.Prerelease.Count);
    }

    public override string ToString() => Text;
}
