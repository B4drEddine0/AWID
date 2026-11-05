using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Awid.Release;

namespace Awid.Tests.Release;

public sealed class PublisherTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("awid-release").FullName;
    private readonly FakeBlobStorage _storage = new();
    private readonly HttpClient _http;

    public PublisherTests() => _http = new HttpClient(_storage);

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Publishes_the_versioned_files_first_and_latest_json_last()
    {
        var result = await Publish("0.1.1");

        Assert.Equal(LatestOutcome.Updated, result.Latest);
        var puts = _storage.Log.Where(l => l.StartsWith("PUT ")).ToList();
        Assert.Equal(["PUT v/0.1.1/awid-0.1.1-win-x64.zip", "PUT v/0.1.1/awid-0.1.1-win-x64.zip.sha256", "PUT v/0.1.1/install.ps1", "PUT v/0.1.1/manifest.json", "PUT install.ps1", "PUT latest.json"], puts);

        var latest = ReleaseManifest.TryRead(_storage.Blobs["latest.json"].Data)!;
        Assert.Equal("0.1.1", latest.Version);
        Assert.Equal(_storage.Blobs["v/0.1.1/manifest.json"].Data, _storage.Blobs["latest.json"].Data);
        var file = Assert.Single(latest.Files);
        Assert.Equal("awid-0.1.1-win-x64.zip", file.Name);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(_storage.Blobs["v/0.1.1/awid-0.1.1-win-x64.zip"].Data)), file.Sha256);

        Assert.Equal("public, max-age=31536000, immutable", _storage.Blobs["v/0.1.1/awid-0.1.1-win-x64.zip"].CacheControl);
        Assert.Equal("no-cache", _storage.Blobs["latest.json"].CacheControl);
        Assert.Equal("no-cache", _storage.Blobs["install.ps1"].CacheControl);
        Assert.Equal("application/zip", _storage.Blobs["v/0.1.1/awid-0.1.1-win-x64.zip"].ContentType);

        // Every file was read back anonymously, the way visitors read it, before latest.json moved.
        var firstLatestPut = _storage.Log.IndexOf("PUT latest.json");
        Assert.All(puts.Take(4), put => Assert.InRange(_storage.Log.IndexOf("GET anon:" + put[4..]), 0, firstLatestPut));
    }

    [Fact]
    public async Task An_older_release_never_replaces_a_newer_latest()
    {
        await Publish("0.2.0", installer: "# installer from 0.2.0\n");
        var result = await Publish("0.1.9", installer: "# installer from 0.1.9\n");

        Assert.Equal(LatestOutcome.KeptNewer, result.Latest);
        Assert.Equal("0.2.0", LatestVersion());
        Assert.Equal("# installer from 0.2.0\n", Encoding.ASCII.GetString(_storage.Blobs["install.ps1"].Data));
        Assert.True(_storage.Blobs.ContainsKey("v/0.1.9/manifest.json"));   // still installable with -Version 0.1.9
    }

    [Fact]
    public async Task Versions_are_compared_semantically_not_as_text()
    {
        await Publish("0.1.9");
        Assert.Equal(LatestOutcome.Updated, (await Publish("0.1.10")).Latest);
        Assert.Equal("0.1.10", LatestVersion());
        Assert.Equal(LatestOutcome.KeptNewer, (await Publish("0.1.2")).Latest);
        Assert.Equal("0.1.10", LatestVersion());
    }

    [Fact]
    public async Task A_prerelease_never_becomes_latest()
    {
        Assert.Equal(LatestOutcome.SkippedPrerelease, (await Publish("0.2.0-rc.1")).Latest);
        Assert.False(_storage.Blobs.ContainsKey("latest.json"));
        Assert.False(_storage.Blobs.ContainsKey("install.ps1"));

        await Publish("0.1.0");
        Assert.Equal(LatestOutcome.SkippedPrerelease, (await Publish("0.3.0-beta.2")).Latest);
        Assert.Equal("0.1.0", LatestVersion());
        Assert.True(_storage.Blobs.ContainsKey("v/0.3.0-beta.2/manifest.json"));
    }

    [Fact]
    public async Task Publishing_the_same_release_again_changes_nothing()
    {
        await Publish("0.1.1");
        var before = _storage.Blobs.ToDictionary(b => b.Key, b => b.Value.ETag);

        var again = await Publish("0.1.1");

        Assert.Equal(LatestOutcome.AlreadyCurrent, again.Latest);
        Assert.Empty(again.Created);
        Assert.Equal(4, again.AlreadyPresent.Count);
        Assert.Equal(before, _storage.Blobs.ToDictionary(b => b.Key, b => b.Value.ETag));
    }

    [Fact]
    public async Task A_published_file_is_never_overwritten_with_different_content()
    {
        _storage.Seed("v/0.1.1/awid-0.1.1-win-x64.zip", "an earlier, different build"u8.ToArray());

        var error = await Assert.ThrowsAsync<ReleaseException>(() => Publish("0.1.1"));

        Assert.Contains("already published with different content", error.Message);
        Assert.Equal("an earlier, different build"u8.ToArray(), _storage.Blobs["v/0.1.1/awid-0.1.1-win-x64.zip"].Data);
        Assert.False(_storage.Blobs.ContainsKey("latest.json"));
        Assert.False(_storage.Blobs.ContainsKey("v/0.1.1/manifest.json"));
    }

    [Fact]
    public async Task A_failed_upload_leaves_latest_json_on_the_previous_release()
    {
        await Publish("0.1.0");
        _storage.Intercept = r => r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.EndsWith("v/0.1.1/awid-0.1.1-win-x64.zip.sha256")
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        await Assert.ThrowsAsync<ReleaseException>(() => Publish("0.1.1"));

        Assert.Equal("0.1.0", LatestVersion());
        Assert.False(_storage.Blobs.ContainsKey("v/0.1.1/manifest.json"));   // the version has no manifest: incomplete, not listed
    }

    [Fact]
    public async Task A_file_that_reads_back_differently_stops_the_release()
    {
        await Publish("0.1.0");
        _storage.Intercept = r => r.Method == HttpMethod.Get && r.Headers.Authorization is null && r.RequestUri!.AbsolutePath.EndsWith("v/0.1.1/awid-0.1.1-win-x64.zip")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("truncated"u8.ToArray()) } : null;

        var error = await Assert.ThrowsAsync<ReleaseException>(() => Publish("0.1.1"));

        Assert.Contains("does not match", error.Message);
        Assert.Equal("0.1.0", LatestVersion());
    }

    [Fact]
    public async Task A_release_not_publicly_readable_at_awid_dev_stops_before_latest()
    {
        _storage.Intercept = r => r.RequestUri!.Host == "awid.dev" ? new HttpResponseMessage(HttpStatusCode.NotFound) : null;

        var error = await Assert.ThrowsAsync<ReleaseException>(() => Publish("0.1.1", publicUrl: new Uri(FakeBlobStorage.PublicUrl)));

        Assert.Contains("not publicly readable", error.Message);
        Assert.False(_storage.Blobs.ContainsKey("latest.json"));
    }

    [Fact]
    public async Task A_concurrent_change_to_latest_json_is_not_overwritten()
    {
        await Publish("0.1.0");
        _storage.Intercept = r =>
        {
            // Someone else publishes between our read of latest.json and our write.
            if (r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.EndsWith("/latest.json")) _storage.Seed("latest.json", _storage.Blobs["latest.json"].Data);
            return null;
        };

        var error = await Assert.ThrowsAsync<ReleaseException>(() => Publish("0.1.1"));

        Assert.Contains("changed while publishing", error.Message);
        Assert.Equal("0.1.0", LatestVersion());
    }

    public enum Broken { MissingChecksum, MissingArchive, ChecksumMismatch, WrongNameInChecksum, ExtraFileInArchive, NotAZip, EmptyArchive }

    [Theory]
    [InlineData(Broken.MissingChecksum)]
    [InlineData(Broken.MissingArchive)]
    [InlineData(Broken.ChecksumMismatch)]
    [InlineData(Broken.WrongNameInChecksum)]
    [InlineData(Broken.ExtraFileInArchive)]
    [InlineData(Broken.NotAZip)]
    [InlineData(Broken.EmptyArchive)]
    public async Task An_incomplete_or_inconsistent_release_uploads_nothing(Broken broken)
    {
        var dist = Dist("0.1.1");
        var zip = Path.Combine(dist, "awid-0.1.1-win-x64.zip");
        var sum = zip + ".sha256";
        switch (broken)
        {
            case Broken.MissingChecksum: File.Delete(sum); break;
            case Broken.MissingArchive: File.Delete(zip); break;
            case Broken.ChecksumMismatch: File.WriteAllText(sum, new string('0', 64) + "  awid-0.1.1-win-x64.zip\n"); break;
            case Broken.WrongNameInChecksum: File.WriteAllText(sum, File.ReadAllText(sum).Replace("awid-0.1.1", "awid-0.1.0")); break;
            case Broken.ExtraFileInArchive: WriteZip(zip, ("awid.exe", "MZ"), ("readme.txt", "hi")); WriteChecksum(zip); break;
            case Broken.NotAZip: File.WriteAllText(zip, "not a zip"); WriteChecksum(zip); break;
            case Broken.EmptyArchive: File.WriteAllBytes(zip, []); break;
        }

        await Assert.ThrowsAsync<ReleaseException>(() => Publisher().PublishAsync(new PublishRequest("0.1.1", "v0.1.1", dist, Installer("# ok\n"))));

        Assert.DoesNotContain(_storage.Log, l => l.StartsWith("PUT "));
    }

    [Fact]
    public async Task Refuses_a_non_ascii_installer_or_a_tag_that_does_not_match()
    {
        await Assert.ThrowsAsync<ReleaseException>(() => Publisher().PublishAsync(new PublishRequest("0.1.1", "v0.1.1", Dist("0.1.1"), Installer("# café\n"))));
        await Assert.ThrowsAsync<ReleaseException>(() => Publisher().PublishAsync(new PublishRequest("0.1.1", "v0.1.2", Dist("0.1.1"), Installer("# ok\n"))));
        await Assert.ThrowsAsync<FormatException>(() => Publisher().PublishAsync(new PublishRequest("0.1", "v0.1", Dist("0.1.1"), Installer("# ok\n"))));
        Assert.DoesNotContain(_storage.Log, l => l.StartsWith("PUT "));
    }

    [Fact]
    public async Task An_unreadable_latest_json_is_left_for_a_person_to_fix()
    {
        _storage.Seed("latest.json", "{ not a manifest"u8.ToArray());
        await Assert.ThrowsAsync<ReleaseException>(() => Publish("0.1.1"));
        Assert.Equal("{ not a manifest"u8.ToArray(), _storage.Blobs["latest.json"].Data);
    }

    private Publisher Publisher() => new(new BlobContainer(_http, new Uri(FakeBlobStorage.ContainerUrl), "test-token"));

    private Task<PublishResult> Publish(string version, string installer = "# installer\n", Uri? publicUrl = null) =>
        Publisher().PublishAsync(new PublishRequest(version, $"v{version}", Dist(version), Installer(installer), publicUrl));

    private string LatestVersion() => ReleaseManifest.TryRead(_storage.Blobs["latest.json"].Data)!.Version;

    // One build per version, like CI: republishing a version republishes the same bytes.
    private readonly Dictionary<string, string> _dists = new();

    private string Dist(string version)
    {
        if (_dists.TryGetValue(version, out var built)) return built;
        var dir = Directory.CreateDirectory(Path.Combine(_root, "dist-" + version + "-" + Guid.NewGuid().ToString("N"))).FullName;
        var zip = Path.Combine(dir, $"awid-{version}-win-x64.zip");
        WriteZip(zip, ("awid.exe", $"MZ fake awid {version}"));
        WriteChecksum(zip);
        return _dists[version] = dir;
    }

    private string Installer(string content)
    {
        var path = Path.Combine(_root, "install-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static void WriteZip(string path, params (string Name, string Content)[] entries)
    {
        File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(Encoding.ASCII.GetBytes(content));
        }
    }

    private static void WriteChecksum(string zip) =>
        File.WriteAllText(zip + ".sha256", $"{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zip)))}  {Path.GetFileName(zip)}\n");
}
