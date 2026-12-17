using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Awid.Deploy.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary><c>source.json</c> inside a source archive: what else the push used to build.</summary>
public sealed record SourceManifest
{
    /// <summary>The image that push built from this source.</summary>
    public string Image { get; init; } = "";
    /// <summary>The build arguments from awid.toml and the command line (not the dashboard's).</summary>
    public IReadOnlyDictionary<string, string> Args { get; init; } = new Dictionary<string, string>();
    /// <summary>Names of the build secrets that came from the pushing machine.</summary>
    public IReadOnlyList<string> Secrets { get; init; } = [];
}

/// <summary>The archive is not one <c>awid deploy push</c> makes; the message is for its sender.</summary>
public sealed class SourceArchiveException(string message) : Exception(message);

/// <summary>
/// Saved sources on disk: <c>source.json</c>, <c>Dockerfile</c> and <c>context/…</c> in a tar.gz, encrypted in chunks with the key ring that protects the environments (its own purpose, bound to
/// the deployment, the file and the chunk's position; the last chunk says so, so a file that was cut short does not open).
/// </summary>
public sealed partial class SourceArchive(IDataProtectionProvider protection, IOptions<DeployOptions> options)
{
    private const int ChunkSize = 1024 * 1024;
    private const long MaxUnpackedBytes = 1024L * 1024 * 1024;
    private const int MaxEntries = 100_000;
    private const string Purpose = "Awid.Deploy.SavedSource.v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string PathOf(string fileName) => Path.Combine(options.Value.SourceDirectory, fileName);

    private IDataProtector Protector(string deploymentId, string fileName) => protection.CreateProtector(Purpose, deploymentId, fileName);

    /// <summary>Stores what the request carries; returns the new file's name and size. Throws <see cref="SourceArchiveException"/> when it is larger than allowed.</summary>
    public async Task<(string FileName, long Size)> WriteAsync(string deploymentId, Stream source, CancellationToken ct)
    {
        CreateDirectory();
        var fileName = $"{Guid.NewGuid():N}.src";
        var protector = Protector(deploymentId, fileName);
        long size = 0;
        try
        {
            await using var file = new FileStream(PathOf(fileName), OwnerOnly(FileMode.CreateNew, FileAccess.Write));
            var buffer = new byte[ChunkSize];
            for (var index = 0; ; index++)
            {
                var read = await source.ReadAtLeastAsync(buffer, ChunkSize, throwOnEndOfStream: false, ct);
                if ((size += read) > options.Value.MaxSourceBytes)
                    throw new SourceArchiveException($"The source is larger than {options.Value.MaxSourceBytes / 1024 / 1024} MB (compressed). Leave out what the build does not need with a .dockerignore file.");
                var last = read < ChunkSize;
                var plain = new byte[5 + read];
                BinaryPrimitives.WriteInt32BigEndian(plain, index);
                plain[4] = last ? (byte)1 : (byte)0;
                buffer.AsSpan(0, read).CopyTo(plain.AsSpan(5));
                var sealedChunk = protector.Protect(plain);
                var length = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(length, sealedChunk.Length);
                await file.WriteAsync(length, ct);
                await file.WriteAsync(sealedChunk, ct);
                if (last) return (fileName, size);
            }
        }
        catch
        {
            Delete(fileName);
            throw;
        }
    }

    /// <summary>Writes the archive (as it was received) to <paramref name="destination"/>.</summary>
    public async Task ReadAsync(string deploymentId, string fileName, Stream destination, CancellationToken ct)
    {
        var protector = Protector(deploymentId, fileName);
        await using var file = new FileStream(PathOf(fileName), FileMode.Open, FileAccess.Read);
        var length = new byte[4];
        for (var index = 0; ; index++)
        {
            await file.ReadExactlyAsync(length, ct);
            var size = BinaryPrimitives.ReadInt32BigEndian(length);
            if (size is <= 0 or > ChunkSize * 2) throw new InvalidDataException("A saved source is damaged.");
            var chunk = new byte[size];
            await file.ReadExactlyAsync(chunk, ct);
            var plain = protector.Unprotect(chunk);
            if (plain.Length < 5 || BinaryPrimitives.ReadInt32BigEndian(plain) != index) throw new InvalidDataException("A saved source is damaged.");
            await destination.WriteAsync(plain.AsMemory(5), ct);
            if (plain[4] == 1) return;
        }
    }

    public bool Exists(string fileName) => File.Exists(PathOf(fileName));

    public void Delete(string fileName)
    {
        try { File.Delete(PathOf(fileName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the sweep tries again */ }
    }

    /// <summary>The files no record names (an upload that was interrupted, a deployment that is gone), older than an hour, deleted.</summary>
    public int Sweep(IReadOnlySet<string> known)
    {
        if (!Directory.Exists(options.Value.SourceDirectory)) return 0;
        var old = new DirectoryInfo(options.Value.SourceDirectory).EnumerateFiles("*.src").Where(f => !known.Contains(f.Name) && f.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)).ToList();
        foreach (var file in old) Delete(file.Name);
        return old.Count;
    }

    /// <summary>Reads a stored archive through and returns its manifest and the names its Dockerfile uses. Throws <see cref="SourceArchiveException"/> for anything but what the CLI makes.</summary>
    public async Task<(SourceManifest Manifest, SourceNames Names)> InspectAsync(string deploymentId, string fileName, CancellationToken ct)
    {
        var pipe = new System.IO.Pipelines.Pipe();
        var feed = Task.Run(async () =>
        {
            Exception? failure = null;
            try { await ReadAsync(deploymentId, fileName, pipe.Writer.AsStream(leaveOpen: true), ct); }
            catch (Exception ex) { failure = ex; }
            await pipe.Writer.CompleteAsync(failure);
        }, CancellationToken.None);

        SourceManifest? manifest = null;
        string? dockerfile = null;
        try
        {
            await using var gzip = new GZipStream(pipe.Reader.AsStream(), CompressionMode.Decompress);
            await using var tar = new TarReader(gzip);
            long total = 0;
            var count = 0;
            while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
            {
                if (++count > MaxEntries || (total += entry.Length) > MaxUnpackedBytes) throw new SourceArchiveException("The source holds too many or too large files. Leave out what the build does not need with a .dockerignore file.");
                var name = entry.Name.TrimEnd('/');
                if (name.Split('/').Contains("..") || name.StartsWith('/') || name is not ("source.json" or "Dockerfile" or "context") && !name.StartsWith("context/", StringComparison.Ordinal))
                    throw new SourceArchiveException("The source archive has an unexpected entry.");
                if (entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.SymbolicLink)
                    && !(entry.EntryType is TarEntryType.HardLink && entry.LinkName.StartsWith("context/", StringComparison.Ordinal) && !entry.LinkName.Split('/').Contains("..")))
                    throw new SourceArchiveException("The source holds something that is not a file, a directory or a link.");
                if (name is "source.json" or "Dockerfile")
                {
                    if (entry.DataStream is null || entry.Length is 0 or > 1024 * 1024) throw new SourceArchiveException("The source archive is not complete.");
                    using var reader = new StreamReader(entry.DataStream);
                    var text = await reader.ReadToEndAsync(ct);
                    if (name == "Dockerfile") dockerfile = text; else manifest = JsonSerializer.Deserialize<SourceManifest>(text, Json);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException) { throw new SourceArchiveException("The source archive could not be read."); }
        finally
        {
            await pipe.Reader.CompleteAsync();
            await feed;
        }

        if (manifest?.Args is null || manifest.Secrets is null || dockerfile is null) throw new SourceArchiveException("The source archive is not complete.");
        return (manifest, new SourceNames(ArgsOf(dockerfile), SecretsOf(dockerfile), [.. manifest.Secrets.Distinct(StringComparer.Ordinal)]));
    }

    [GeneratedRegex(@"^[ \t]*ARG[ \t]+(?<rest>.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex ArgLine();

    [GeneratedRegex(@"(?:^|\s)(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:=(?:""[^""]*""|'[^']*'|\S*))?")]
    private static partial Regex ArgName();

    [GeneratedRegex(@"--mount=(?<options>\S*type=secret\S*)")]
    private static partial Regex SecretMount();

    public static IReadOnlyList<string> ArgsOf(string dockerfile) =>
        [.. ArgLine().Matches(dockerfile).SelectMany(m => ArgName().Matches(m.Groups["rest"].Value)).Select(m => m.Groups["name"].Value).Distinct(StringComparer.Ordinal)];

    public static IReadOnlyList<string> SecretsOf(string dockerfile) =>
        [.. SecretMount().Matches(dockerfile).SelectMany(m => m.Groups["options"].Value.Split(',')).Select(o => o.Trim('"', '\'')).Where(o => o.StartsWith("id=", StringComparison.Ordinal))
            .Select(o => o[3..]).Distinct(StringComparer.Ordinal)];

    private void CreateDirectory()
    {
        var path = options.Value.SourceDirectory;
        if (Directory.Exists(path)) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static FileStreamOptions OwnerOnly(FileMode mode, FileAccess access)
    {
        var result = new FileStreamOptions { Mode = mode, Access = access, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows()) result.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return result;
    }
}
