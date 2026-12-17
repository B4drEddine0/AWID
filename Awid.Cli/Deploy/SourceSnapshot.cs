using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Awid.Cli.Deploy;

/// <summary>
/// The source of an app as its Docker build sees it, packed for the platform (<c>awid deploy push --save-source</c>): <c>source.json</c>, the Dockerfile and the build context. Docker itself
/// exports the context (an image that is nothing but <c>COPY . /</c>), so <c>.dockerignore</c> means exactly what it means in the build that was just made.
/// </summary>
public sealed class SourceSnapshot(IDockerRunner docker, string projectDirectory, string? temporaryRoot = null)
{
    public const long MaxBytes = 50L * 1024 * 1024;

    /// <summary>Writes the archive to a new temporary file and returns its path; null with the reason when Docker could not export the context.</summary>
    public async Task<(string? Path, string? Problem)> CreateAsync(string? dockerfile, string image, IReadOnlyDictionary<string, string> args, IReadOnlyList<string> secrets, CancellationToken ct)
    {
        var directory = Directory.CreateDirectory(Path.Combine(temporaryRoot ?? Path.GetTempPath(), "awid-source-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var dockerfilePath = Path.Combine(projectDirectory, dockerfile ?? "Dockerfile");
            var export = Path.Combine(directory, "Dockerfile");
            await File.WriteAllTextAsync(export, "FROM scratch\nCOPY . /\n", ct);
            // BuildKit reads <Dockerfile>.dockerignore before .dockerignore: the project's own must be found next to this Dockerfile too.
            if (File.Exists(dockerfilePath + ".dockerignore")) File.Copy(dockerfilePath + ".dockerignore", export + ".dockerignore");

            var context = Path.Combine(directory, "context.tar");
            var result = await docker.RunAsync(["build", "--quiet", "-f", export, "--output", $"type=tar,dest={context}", projectDirectory], DockerEnvironment.Inherit, null, null, null, ct);
            if (result.ExitCode != 0 || !File.Exists(context)) return (null, "Docker could not export the build context.");

            var archive = Path.Combine(temporaryRoot ?? Path.GetTempPath(), "awid-source-" + Guid.NewGuid().ToString("N") + ".tgz");
            await PackAsync(context, dockerfilePath, archive, image, args, secrets, ct);
            return (archive, null);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static async Task PackAsync(string contextTar, string dockerfile, string archive, string image, IReadOnlyDictionary<string, string> args, IReadOnlyList<string> secrets, CancellationToken ct)
    {
        await using var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write);
        await using var gzip = new GZipStream(file, CompressionLevel.Optimal);
        await using var output = new TarWriter(gzip, TarEntryFormat.Pax);

        var manifest = JsonSerializer.SerializeToUtf8Bytes(new { image, args, secrets });
        await WriteFileAsync(output, "source.json", manifest, ct);
        await WriteFileAsync(output, "Dockerfile", await File.ReadAllBytesAsync(dockerfile, ct), ct);
        await output.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, "context") { Mode = (UnixFileMode)0b111_101_101 }, ct);

        await using var input = new TarReader(File.OpenRead(contextTar));
        while (await input.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            var name = entry.Name.Replace('\\', '/');
            while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            name = name.Trim('/');
            if (name.Length == 0 || entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.SymbolicLink or TarEntryType.HardLink)) continue;

            var type = entry.EntryType == TarEntryType.V7RegularFile ? TarEntryType.RegularFile : entry.EntryType;
            var copy = new PaxTarEntry(type, "context/" + name) { Mode = entry.Mode, ModificationTime = entry.ModificationTime };
            if (type == TarEntryType.SymbolicLink) copy.LinkName = entry.LinkName;
            else if (type == TarEntryType.HardLink) copy.LinkName = "context/" + entry.LinkName.TrimStart('.', '/');
            else if (type == TarEntryType.RegularFile) copy.DataStream = entry.DataStream ?? Stream.Null;
            await output.WriteEntryAsync(copy, ct);
        }
    }

    private static Task WriteFileAsync(TarWriter tar, string name, byte[] content, CancellationToken ct) =>
        tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content), Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead }, ct);
}
