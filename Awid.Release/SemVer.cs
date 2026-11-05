using System.Text.RegularExpressions;

namespace Awid.Release;

/// <summary>
/// A release version with Semantic Versioning 2.0 precedence: 0.1.10 is newer than 0.1.9, and 1.0.0 is newer
/// than 1.0.0-rc.2. Build metadata (+...) is not accepted: release tags never carry it.
/// </summary>
public sealed partial class SemVer : IComparable<SemVer>
{
    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*))?$")]
    private static partial Regex Pattern();

    private SemVer(long major, long minor, long patch, string[] prerelease, string text)
    {
        Major = major; Minor = minor; Patch = patch; Prerelease = prerelease; Text = text;
    }

    public long Major { get; }
    public long Minor { get; }
    public long Patch { get; }
    public IReadOnlyList<string> Prerelease { get; }
    public bool IsPrerelease => Prerelease.Count > 0;
    public string Text { get; }

    public static bool TryParse(string? value, out SemVer version)
    {
        version = null!;
        var match = value is null ? null : Pattern().Match(value);
        if (match is null || !match.Success) return false;
        if (!long.TryParse(match.Groups[1].Value, out var major) || !long.TryParse(match.Groups[2].Value, out var minor) || !long.TryParse(match.Groups[3].Value, out var patch)) return false;
        var pre = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : [];
        version = new SemVer(major, minor, patch, pre, value!);
        return true;
    }

    public static SemVer Parse(string value) =>
        TryParse(value, out var version) ? version : throw new FormatException($"'{value}' is not a version of the form <major>.<minor>.<patch>[-<prerelease>].");

    public int CompareTo(SemVer? other)
    {
        if (other is null) return 1;
        var core = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (core != 0) return core;
        // A version without a prerelease outranks the same version with one.
        if (!IsPrerelease || !other.IsPrerelease) return other.IsPrerelease.CompareTo(IsPrerelease);
        for (var i = 0; i < Math.Min(Prerelease.Count, other.Prerelease.Count); i++)
        {
            var a = Prerelease[i];
            var b = other.Prerelease[i];
            var aNumeric = a.All(char.IsAsciiDigit);
            var bNumeric = b.All(char.IsAsciiDigit);
            var c = aNumeric && bNumeric ? decimal.Parse(a).CompareTo(decimal.Parse(b))
                : aNumeric ? -1                      // numeric identifiers rank below alphanumeric ones
                : bNumeric ? 1
                : string.CompareOrdinal(a, b);
            if (c != 0) return Math.Sign(c);
        }
        return Prerelease.Count.CompareTo(other.Prerelease.Count);
    }

    public override string ToString() => Text;
}
