using System.Security.Cryptography;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli;

/// <summary>
/// The push mechanism against REAL Docker and a REAL registry that enforces authentication (<c>registry:2</c> with htpasswd): the real <see cref="ProcessDockerRunner"/>, the real
/// <see cref="IsolatedDockerSession"/> with a pinned <c>DOCKER_HOST</c>, and what real docker prints. It answers what the fakes cannot: does Docker use the credential from a
/// temporary <c>DOCKER_CONFIG</c> that holds only an <c>auths</c> entry (and so not the user's credential helper), without touching the user's own configuration, does the digest
/// come back in the format the CLI parses, and is the failure text <see cref="RegistryPusher.IsAuthenticationFailure"/> looks for what docker really says?
///
/// The registry runs inside a throw-away Docker-in-Docker daemon (<c>docker:dind</c>, privileged), on that daemon's own loopback: Docker treats <c>127.0.0.1</c> registries as
/// insecure (plain HTTP), and a daemon in a VM (Docker Desktop) cannot reach a port published on the host's loopback.
///
/// Skipped (it returns without asserting) when docker, or the images it needs, are not available, so the suite does not need Docker. Run it where Docker is present
/// (Docker Desktop on Windows and macOS, Linux Engine) for the platform matrix.
/// </summary>
public sealed class RealDockerPushTests
{
    private const string User = "awid-t-test";
    private const string Password = "S3cret-pass-for-test";

    private static async Task<(int Exit, string Out, string Err)> DockerAsync(IReadOnlyDictionary<string, string?>? env, params string[] args)
    {
        var result = await new ProcessDockerRunner().RunAsync(args, new DockerEnvironment(env ?? new Dictionary<string, string?>()), null, null, null, default);
        return (result.ExitCode, result.Stdout, result.Stderr);
    }

    [Fact]
    public async Task A_push_with_only_an_isolated_config_authenticates_against_a_real_registry_and_leaves_the_users_docker_untouched()
    {
        if ((await DockerAsync(null, "info", "--format", "{{.ServerVersion}}")).Exit != 0 || (await DockerAsync(null, "pull", "--quiet", "docker:dind")).Exit != 0)
            return;   // no Docker (or no way to get the daemon image): nothing to test here

        var userConfig = Path.Combine(Environment.GetEnvironmentVariable("DOCKER_CONFIG") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker"), "config.json");
        var before = File.Exists(userConfig) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(userConfig))) : "";
        var dind = "awid-test-dind-" + Guid.NewGuid().ToString("N")[..8];
        var temp = Path.Combine(Path.GetTempPath(), "awid-real-docker", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Assert.Equal(0, (await DockerAsync(null, "run", "-d", "--privileged", "--name", dind, "-e", "DOCKER_TLS_CERTDIR=", "-p", "127.0.0.1::2375", "docker:dind")).Exit);
            var daemonPort = (await DockerAsync(null, "port", dind, "2375/tcp")).Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Split(':').Last().Trim();
            var daemon = $"tcp://127.0.0.1:{daemonPort}";
            var inDind = new Dictionary<string, string?> { ["DOCKER_HOST"] = daemon };
            var ready = false;
            for (var i = 0; i < 60 && !ready; i++)
            {
                ready = (await DockerAsync(inDind, "info")).Exit == 0;
                if (!ready) await Task.Delay(1000);
            }

            if (!ready) return;   // the nested daemon did not come up on this machine

            foreach (var image in new[] { "registry:2", "httpd:2", "alpine:3.20" })
                if ((await DockerAsync(inDind, "pull", "--quiet", image)).Exit != 0) return;

            var htpasswd = (await DockerAsync(inDind, "run", "--rm", "--entrypoint", "htpasswd", "httpd:2", "-Bbn", User, Password)).Out.Trim();
            Assert.Contains(User + ":", htpasswd);
            var authDirectory = Path.Combine(temp, "auth");
            Directory.CreateDirectory(authDirectory);
            await File.WriteAllTextAsync(Path.Combine(authDirectory, "htpasswd"), htpasswd + "\n");
            Assert.Equal(0, (await DockerAsync(inDind, "create", "--name", "reg", "--network", "host", "-e", "REGISTRY_AUTH=htpasswd", "-e", "REGISTRY_AUTH_HTPASSWD_REALM=test",
                "-e", "REGISTRY_AUTH_HTPASSWD_PATH=/auth/htpasswd", "registry:2")).Exit);
            Assert.Equal(0, (await DockerAsync(inDind, "cp", authDirectory, "reg:/")).Exit);   // /auth/htpasswd, before the registry starts
            Assert.Equal(0, (await DockerAsync(inDind, "start", "reg")).Exit);
            await Task.Delay(2000);

            const string host = "127.0.0.1:5000";   // the nested daemon's own loopback: treated as an insecure (HTTP) registry
            var repository = $"{host}/{Guid.NewGuid():D}/app";
            Assert.Equal(0, (await DockerAsync(inDind, "tag", "alpine:3.20", $"{repository}:latest")).Exit);
            var docker = new ProcessDockerRunner();
            var endpoint = new DockerEndpoint(DockerEndpointKind.Pinned, daemon);

            // 1. A wrong password is refused, and docker's own words are what the CLI looks for.
            await using (var wrong = IsolatedDockerSession.Create(host, User, "wrong-password", endpoint, temp))
            {
                var refused = await docker.RunAsync(["push", $"{repository}:latest"], wrong.Environment, null, null, null, default);
                Assert.NotEqual(0, refused.ExitCode);
                Assert.True(RegistryPusher.IsAuthenticationFailure(refused.Stderr), "docker said: " + refused.Stderr);
            }

            // 2. The right credential in an isolated config pushes, and the digest comes back in the format the CLI parses.
            string directory;
            await using (var session = IsolatedDockerSession.Create(host, User, Password, endpoint, temp))
            {
                directory = session.ConfigDirectory!;
                var pushed = await docker.RunAsync(["push", $"{repository}:latest"], session.Environment, null, null, null, default);
                Assert.True(pushed.ExitCode == 0, pushed.Stdout + pushed.Stderr);
                var inspect = await docker.RunAsync(["inspect", "--format", "{{json .RepoDigests}}", $"{repository}:latest"], session.Environment, null, null, null, default);
                var digest = RegistryPusher.SelectDigest(inspect.Stdout, repository);
                Assert.NotNull(digest);
                Assert.Matches("^.+@sha256:[0-9a-f]{64}$", digest);
                Assert.DoesNotContain(Password, pushed.Stdout + pushed.Stderr + inspect.Stdout + inspect.Stderr);
            }

            Assert.False(Directory.Exists(directory));   // disposed: gone

            // 3. The same push in an environment WITHOUT the isolated config is not authenticated: the credential reached nothing else.
            var plain = await docker.RunAsync(["push", $"{repository}:latest"], new DockerEnvironment(inDind), null, null, null, default);
            Assert.NotEqual(0, plain.ExitCode);
            Assert.Equal(before, File.Exists(userConfig) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(userConfig))) : "");   // the user's own docker configuration is byte-for-byte unchanged
        }
        finally
        {
            await DockerAsync(null, "rm", "-f", "-v", dind);
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
