using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Awid.Release;

/// <summary>
/// What install.ps1 reads: releases/v/&lt;version&gt;/manifest.json, and releases/latest.json for the newest stable
/// release (same shape). It names files, never URLs: the installer builds every download URL itself.
/// The content is deterministic, so publishing the same release twice produces identical bytes.
/// </summary>
public sealed record ReleaseManifest(
    [property: JsonPropertyName("schema")] int Schema,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("files")] IReadOnlyList<ReleaseFile> Files)
{
    public const int CurrentSchema = 1;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public byte[] ToJson() => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this, Options) + "\n");

    /// <summary>Reads a manifest and checks it is one this tool could have written; null if it is not.</summary>
    public static ReleaseManifest? TryRead(byte[] json)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<ReleaseManifest>(json);
            return manifest is { Schema: CurrentSchema, Version: not null, Files: not null } && SemVer.TryParse(manifest.Version, out _) ? manifest : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed record ReleaseFile(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("os")] string Os,
    [property: JsonPropertyName("arch")] string Arch,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256);
