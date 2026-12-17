using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using Awid.Cli.Deploy;
using Awid.Cli.Deploy.Env;

namespace Awid.Tests.Cli;

/// <summary>What a push builds with: one order of precedence, nothing replaced silently, no secret in a build argument.</summary>
public class BuildInputsTests
{
    private static readonly Dictionary<string, string> None = new();
    private static BuildVariableDto Plain(string name, string value) => new(name, false, value);
    private static BuildVariableDto Secret(string name) => new(name, true, null);

    [Fact]
    public void The_command_line_wins_over_the_dashboard_which_wins_over_awid_toml_and_each_replacement_is_said()
    {
        var inputs = DeployCommand.MergeBuildInputs(
            new Dictionary<string, string> { ["A"] = "toml", ["B"] = "toml", ["C"] = "toml", ["SAME"] = "x" }, new Dictionary<string, string> { ["A"] = "cli" }, [],
            [Plain("A", "dash"), Plain("B", "dash"), Plain("D", ""), Plain("SAME", "x")], "", _ => null);

        Assert.Equal(new Dictionary<string, string> { ["A"] = "cli", ["B"] = "dash", ["C"] = "toml", ["D"] = "", ["SAME"] = "x" }, inputs.Args);
        Assert.Equal("Build variables from the dashboard: B, D, SAME.", inputs.Notes[0]);
        Assert.Contains(inputs.Notes, n => n.Contains("'B' is set in awid.toml and in the dashboard: the dashboard's value is used", StringComparison.Ordinal));
        Assert.Contains(inputs.Notes, n => n.Contains("--build-arg A replaces the dashboard's value for this push only", StringComparison.Ordinal));
        Assert.DoesNotContain(inputs.Notes, n => n.Contains("'SAME' is set", StringComparison.Ordinal));
        // What is recorded with a saved source is the push's OWN: the dashboard's values are read again by every build.
        Assert.Equal(new Dictionary<string, string> { ["A"] = "cli", ["B"] = "toml", ["C"] = "toml", ["SAME"] = "x" }, inputs.OwnArgs);
        Assert.Null(inputs.Problem);
    }

    [Fact]
    public void A_dashboard_secret_is_never_a_build_argument_and_is_read_from_this_shell()
    {
        const string dockerfile = "RUN --mount=type=secret,id=NPM_TOKEN npm ci\n";
        var toml = new Dictionary<string, string> { ["NPM_TOKEN"] = "leak" };

        var found = DeployCommand.MergeBuildInputs(toml, None, [], [Secret("NPM_TOKEN"), Secret("UNUSED")], dockerfile, n => n == "NPM_TOKEN" ? "v" : null);
        Assert.Equal(["NPM_TOKEN"], found.Secrets);
        Assert.Empty(found.Args);
        Assert.Empty(found.OwnArgs);
        Assert.Null(found.Problem);

        var missing = DeployCommand.MergeBuildInputs(None, None, [], [Secret("NPM_TOKEN")], dockerfile, _ => null);
        Assert.Contains("set it in this shell and push again", missing.Problem, StringComparison.Ordinal);

        // A longer name that starts the same is another secret.
        Assert.Null(DeployCommand.MergeBuildInputs(None, None, [], [Secret("NPM_TOKEN")], "RUN --mount=type=secret,id=NPM_TOKEN_2 x", _ => null).Problem);
    }

    public static TheoryData<string, string> DotEnvCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var c in JsonDocument.Parse(File.ReadAllText(RepositoryFile("dashboard/src/dotenv-cases.json"))).RootElement.EnumerateArray()) data.Add(c.GetProperty("what").GetString()!, c.GetRawText());
        return data;
    }

    [Theory]
    [MemberData(nameof(DotEnvCases))]
    public void A_dotenv_file_is_read_as_the_dashboard_reads_it(string what, string json)
    {
        _ = what;
        var c = JsonDocument.Parse(json).RootElement;
        string[] List(string name) => c.TryGetProperty(name, out var list) ? [.. list.EnumerateArray().Select(x => x.GetString()!)] : [];

        var read = DotEnvFile.Parse(c.GetProperty("text").GetString()!);

        Assert.Equal(c.GetProperty("values").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!), read.Values);
        Assert.Equal(List("problems"), read.Problems);
        Assert.Equal(List("references"), read.References);
    }

    [Fact]
    public async Task A_saved_source_is_the_build_context_the_dockerfile_and_the_names_of_the_secrets_only()
    {
        var root = Directory.CreateTempSubdirectory("awid-src-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Dockerfile"), "FROM scratch\n");
            var context = Path.Combine(root, "context.tar");
            await using (var tar = new TarWriter(File.Create(context)))
            {
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, "./src/"));
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "src/a.txt") { DataStream = new MemoryStream("hi"u8.ToArray()) });
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.HardLink, "src/b.txt") { LinkName = "src/a.txt" });
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.Fifo, "pipe"));
            }
            var archive = Path.Combine(root, "out.tgz");
            await SourceSnapshot.PackAsync(context, Path.Combine(root, "Dockerfile"), archive, "r/u/app@sha256:1", new Dictionary<string, string> { ["A"] = "1" }, ["NPM_TOKEN"], default);

            var entries = new Dictionary<string, (TarEntryType Type, string Content, string Link)>();
            await using var reader = new TarReader(new GZipStream(File.OpenRead(archive), CompressionMode.Decompress));
            while (await reader.GetNextEntryAsync(copyData: true) is { } e) entries[e.Name] = (e.EntryType, e.DataStream is null ? "" : await new StreamReader(e.DataStream).ReadToEndAsync(), e.LinkName);

            Assert.Equal(["source.json", "Dockerfile", "context", "context/src", "context/src/a.txt", "context/src/b.txt"], entries.Keys);
            Assert.Equal("{\"image\":\"r/u/app@sha256:1\",\"args\":{\"A\":\"1\"},\"secrets\":[\"NPM_TOKEN\"]}", entries["source.json"].Content);
            Assert.Equal("hi", entries["context/src/a.txt"].Content);
            Assert.Equal("context/src/a.txt", entries["context/src/b.txt"].Link);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string RepositoryFile(string path)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        return Path.Combine(directory!.FullName, path);
    }
}
