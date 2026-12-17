using System.Text;

namespace Awid.Tests.Cli.Init;

/// <summary>
/// BuildKit secrets with the REAL docker, built the way 'awid deploy push' builds (--secret id=NAME,env=NAME): the value is usable during the build and is found nowhere afterwards - not in the
/// image's history, not in any layer of the saved image, not in the build output. Runs only with AWID_DOCKER_SMOKE=1.
/// </summary>
[Trait("Category", "DockerSmoke")]
public sealed class BuildSecretSmokeTests
{
    private const string Token = "npm_REAL_BUILD_SECRET_8f3a91c2d7e4";

    [DockerSmokeFact]
    public void A_build_secret_is_used_during_the_build_and_never_enters_the_image_its_history_or_the_build_output()
    {
        using var p = new ProjectFixture(("Dockerfile", """
            FROM node:24-alpine
            RUN --mount=type=secret,id=NPM_TOKEN test "$(wc -c < /run/secrets/NPM_TOKEN)" -gt 10 && echo "secret-was-available" > /proof.txt
            CMD ["cat", "/proof.txt"]
            """));
        var tag = "awid-impl-secret-" + Guid.NewGuid().ToString("N")[..8];
        var tar = Path.Combine(p.Dir, "image.tar");
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = p.Dir };
            foreach (var a in new[] { "build", "--no-cache", "--progress=plain", "--secret", "id=NPM_TOKEN,env=NPM_TOKEN", "-t", tag, "." }) info.ArgumentList.Add(a);
            info.Environment["NPM_TOKEN"] = Token;
            using var process = System.Diagnostics.Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(600_000), "build timed out");
            var output = stdout.Result + stderr.Result;
            Assert.True(process.ExitCode == 0, output);

            Assert.DoesNotContain(Token, output);                                                                    // not in the build output

            var history = DockerSmoke.Run("history", "--no-trunc", tag).Output;
            Assert.DoesNotContain(Token, history);                                                                   // not in the history
            Assert.Equal("secret-was-available", DockerSmoke.Run("run", "--rm", tag).Output.Trim());                // it WAS usable while building

            Assert.Equal(0, DockerSmoke.Run("save", "-o", tar, tag).Code);
            Assert.False(ContainsBytes(tar, Encoding.UTF8.GetBytes(Token)), "the secret is inside the saved image");  // not in any layer
        }
        finally
        {
            DockerSmoke.Run("rmi", "-f", tag);
        }
    }

    /// <summary>Layers are tar files inside the saved tar, possibly compressed: look in the raw bytes and in every nested tar entry.</summary>
    internal static bool ContainsBytes(string tarPath, byte[] needle)
    {
        if (IndexOf(File.ReadAllBytes(tarPath), needle) >= 0) return true;
        using var stream = File.OpenRead(tarPath);
        using var reader = new System.Formats.Tar.TarReader(stream);
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.DataStream is null) continue;
            using var memory = new MemoryStream();
            entry.DataStream.CopyTo(memory);
            var bytes = memory.ToArray();
            if (IndexOf(bytes, needle) >= 0) return true;
            if (entry.Name.EndsWith("layer.tar", StringComparison.Ordinal) || entry.Name.StartsWith("blobs/", StringComparison.Ordinal))
            {
                try
                {
                    using var inner = new System.Formats.Tar.TarReader(new MemoryStream(bytes));
                    while (inner.GetNextEntry() is { } file)
                    {
                        if (file.DataStream is null) continue;
                        using var content = new MemoryStream();
                        file.DataStream.CopyTo(content);
                        if (IndexOf(content.ToArray(), needle) >= 0) return true;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException) { /* a blob that is not a tar (config, manifest): already searched as raw bytes */ }
            }
        }
        return false;
    }

    private static int IndexOf(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle);
}
