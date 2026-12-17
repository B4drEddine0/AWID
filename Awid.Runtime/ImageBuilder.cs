using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>What to build. The credential may push to the owner's namespace only; build secrets reach the build as files that are not part of the image.</summary>
public sealed record BuildSpec
{
    /// <summary>Where the image goes: <c>{registry host}/{owner}/{name}:{tag}</c>.</summary>
    public required string Destination { get; init; }
    public required string RegistryHost { get; init; }
    public required string RegistryUsername { get; init; }
    public required string RegistryPassword { get; init; }
    public IReadOnlyDictionary<string, string> Args { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Secrets { get; init; } = new Dictionary<string, string>();

    /// <summary>A record prints its members; this one holds credentials.</summary>
    public override string ToString() => $"BuildSpec {{ Destination = {Destination}, Args = {Args.Count}, Secrets = {Secrets.Count} }}";
}

public enum BuildState { Running, Succeeded, Failed }

/// <param name="Digest">The pushed image's digest (<c>sha256:…</c>), only when it succeeded.</param>
/// <param name="Log">The tail of the build's output, values of build secrets removed.</param>
public sealed record BuildStatusResponse(string BuildId, BuildState State, string? Digest, string? Error, string Log);

/// <summary>The builder is not configured, or another build holds it.</summary>
public sealed class BuilderUnavailableException(string message, bool busy = false) : InvalidOperationException(message)
{
    public bool Busy { get; } = busy;
}

/// <summary>
/// Builds a tenant's image on this host, from the source the tenant saved. The Dockerfile is as untrusted as the app, so the build runs under the same boundary as a tenant container:
/// an ordinary container (kaniko, which needs no Docker socket, no user namespace and no privilege) on its own tenant-style network, where the host firewall's tenant rules apply, with
/// memory, CPU, PID and disk limits and a deadline. It gets the capabilities a package manager needs inside its own container (file ownership, switching user) and nothing else.
///
/// One build at a time; state is in memory. A restart of this process ends a running build: leftovers are removed at start and the Deploy API, which then gets a 404, reports it.
/// </summary>
public sealed partial class ImageBuilder(
    IDockerClient docker, NetworkManager networks, IFirewallGate firewall, KeyedLocks locks, IOptions<RuntimeOptions> options, ILogger<ImageBuilder> logger)
{
    public const string BuildLabel = "awid.build-id";
    public const int MaxLogLength = 200_000;
    private const string WorkDirectory = "/kaniko/awid";   // under /kaniko, which the builder never snapshots into the image

    private static readonly string[] Capabilities = ["CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "SETUID", "SETGID", "SETFCAP", "SYS_CHROOT", "KILL"];

    private sealed class Build(string id, CancellationTokenSource cancellation)
    {
        public string Id { get; } = id;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public StringBuilder Log { get; } = new();
        public BuildState State = BuildState.Running;
        public string? Digest, Error;
        public DateTimeOffset? Finished;
    }

    private readonly ConcurrentDictionary<string, Build> _builds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _slot = new(1, 1);

    public bool Enabled => options.Value.BuilderImage.Length > 0;

    /// <summary>Whether an ID is a build's (its network looks like a tenant's, and must not be reported as an unknown deployment).</summary>
    public bool IsBuild(string id) => _builds.ContainsKey(id);

    /// <summary>Starts a build; <paramref name="source"/> is a tar.gz holding <c>Dockerfile</c> and <c>context/</c>. Returns once the source is in place and the build runs.</summary>
    public async Task StartAsync(string buildId, BuildSpec spec, Stream source, CancellationToken ct)
    {
        TenantNaming.RequireDeploymentId(buildId);
        if (!Enabled) throw new BuilderUnavailableException("Image builds are not enabled on this host.");
        if (SpecProblem(spec) is { } problem) throw new ArgumentException(problem, nameof(spec));
        var gate = await firewall.CheckAsync(ct);
        if (!gate.Ok) throw new FirewallNotVerifiedException(gate.Reason);
        if (!await _slot.WaitAsync(0, ct)) throw new BuilderUnavailableException("Another build is running.", busy: true);

        foreach (var old in _builds.Values.Where(b => b.Finished < DateTimeOffset.UtcNow.AddHours(-1)).ToList()) _builds.TryRemove(old.Id, out _);

        var build = new Build(buildId, new CancellationTokenSource(options.Value.BuildTimeout));
        IDisposable? held = null;
        string? containerId = null;
        try
        {
            if (!_builds.TryAdd(buildId, build)) throw new BuilderUnavailableException("This build was already started.");
            held = await locks.LockAsync(KeyedLocks.DeploymentKey(buildId), ct);   // the reconciler leaves the build's network alone while this is held
            await networks.EnsureNetworkAsync(buildId, ct);
            containerId = await CreateAsync(buildId, spec, ct);
            using (var setup = Setup(spec))
                await docker.Containers.ExtractArchiveToContainerAsync(containerId, new ContainerPathStatParameters { Path = "/" }, setup, ct);
            await docker.Containers.ExtractArchiveToContainerAsync(containerId, new ContainerPathStatParameters { Path = WorkDirectory }, source, ct);
            await docker.Containers.StartContainerAsync(containerId, new ContainerStartParameters(), ct);
        }
        catch
        {
            _builds.TryRemove(buildId, out _);
            await CleanUpAsync(buildId, containerId);
            held?.Dispose();
            _slot.Release();
            throw;
        }

        logger.LogInformation("Build {BuildId} started: {Destination}, {Args} argument(s), {Secrets} secret(s)", buildId, spec.Destination, spec.Args.Count, spec.Secrets.Count);
        _ = Task.Run(() => FollowAsync(build, containerId, spec, held), CancellationToken.None);
    }

    public BuildStatusResponse? Get(string buildId)
    {
        if (!_builds.TryGetValue(buildId, out var build)) return null;
        lock (build.Log) return new BuildStatusResponse(buildId, build.State, build.Digest, build.Error, build.Log.ToString());
    }

    /// <summary>Ends a build (its container is removed). Idempotent.</summary>
    public void Cancel(string buildId)
    {
        if (_builds.TryGetValue(buildId, out var build) && build.State == BuildState.Running) build.Cancellation.Cancel();
    }

    /// <summary>At start: containers of builds an earlier process ran. Their networks are then orphans the reconciler removes.</summary>
    public async Task RemoveLeftoversAsync(CancellationToken ct)
    {
        var left = await docker.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>> { ["label"] = new Dictionary<string, bool> { [BuildLabel] = true } },
        }, ct);
        foreach (var container in left)
        {
            await docker.Containers.RemoveContainerAsync(container.ID, new ContainerRemoveParameters { Force = true, RemoveVolumes = true }, ct);
            logger.LogWarning("Removed the container of a build that an earlier process left running ({Container})", container.ID[..12]);
        }
    }

    [GeneratedRegex(@"^[a-z0-9.-]+(:[0-9]{1,5})?/[a-z0-9-]{1,64}/[a-z0-9]([a-z0-9-]*[a-z0-9])?:[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}\z")]
    private static partial Regex DestinationPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,254}\z")]
    private static partial Regex NamePattern();

    public static string? SpecProblem(BuildSpec spec) =>
        !DestinationPattern().IsMatch(spec.Destination) || !spec.Destination.StartsWith(spec.RegistryHost + "/", StringComparison.Ordinal) ? "The destination is not an image in the registry."
        : spec.Args.Keys.Concat(spec.Secrets.Keys).Any(n => !NamePattern().IsMatch(n)) ? "A build variable name is not valid."
        : spec.Args.Values.Concat(spec.Secrets.Values).Any(v => v.Contains('\0')) ? "A build variable value contains a NUL character."
        : null;

    private async Task<string> CreateAsync(string buildId, BuildSpec spec, CancellationToken ct)
    {
        var opts = options.Value;
        var arguments = new List<string>
        {
            $"--context=dir://{WorkDirectory}/context", $"--dockerfile={WorkDirectory}/Dockerfile", $"--destination={spec.Destination}", $"--digest-file={WorkDirectory}/digest",
            "--log-format=text", "--log-timestamp=false", "--snapshot-mode=redo", "--push-retry=2", "--image-download-retry=2",
        };
        if (opts.BuildAllowInsecureRegistry) arguments.Add($"--insecure-registry={spec.RegistryHost}");
        foreach (var (name, value) in spec.Args) { arguments.Add("--build-arg"); arguments.Add($"{name}={value}"); }
        foreach (var name in spec.Secrets.Keys) { arguments.Add("--secret"); arguments.Add($"id={name},src={WorkDirectory}/secrets/{name}"); }

        var memory = (long)opts.BuildMemoryMb * 1024 * 1024;
        var created = await docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = $"awid-build-{buildId}",
            Image = opts.BuilderImage,
            Cmd = arguments,
            Labels = new Dictionary<string, string> { [BuildLabel] = buildId },   // not the managed label: it is neither a tenant nor part of the tenants' capacity
            HostConfig = new HostConfig
            {
                Memory = memory,
                MemorySwap = memory,
                NanoCPUs = (long)(opts.BuildCpuCores * 1_000_000_000),
                CPUShares = 256,   // running apps come first when the CPU is contended
                PidsLimit = opts.BuildPids,
                StorageOpt = opts.BuildDiskMb > 0 ? new Dictionary<string, string> { ["size"] = $"{opts.BuildDiskMb}m" } : null,
                NetworkMode = NetworkManager.NetworkName(buildId),
                CapDrop = ["ALL"],
                CapAdd = [.. Capabilities],
                SecurityOpt = ["no-new-privileges:true"],
                Privileged = false,
                RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.No },
            },
        }, ct);
        return created.ID;
    }

    /// <summary>The registry login and the build secrets, as files readable only inside the build container.</summary>
    private static MemoryStream Setup(BuildSpec spec)
    {
        var stream = new MemoryStream();
        using (var tar = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            void Directory(string path) => tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, path) { Mode = (UnixFileMode)0b111_000_000 });
            void File(string path, string text) => tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path)
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite, DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)),
            });

            var login = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{spec.RegistryUsername}:{spec.RegistryPassword}"));
            Directory("kaniko/.docker");
            File("kaniko/.docker/config.json", JsonSerializer.Serialize(new { auths = new Dictionary<string, object> { [spec.RegistryHost] = new { auth = login } } }));
            Directory("kaniko/awid");
            Directory("kaniko/awid/secrets");
            foreach (var (name, value) in spec.Secrets) File($"kaniko/awid/secrets/{name}", value);
        }
        stream.Position = 0;
        return stream;
    }

    private async Task FollowAsync(Build build, string containerId, BuildSpec spec, IDisposable held)
    {
        var ct = build.Cancellation.Token;
        string? error = null, digest = null;
        try
        {
            var logs = PumpLogAsync(build, containerId, spec, ct);
            var exit = await docker.Containers.WaitContainerAsync(containerId, ct);
            await Task.WhenAny(logs, Task.Delay(TimeSpan.FromSeconds(10), ct));   // the last lines

            if (exit.StatusCode != 0)
            {
                var state = (await docker.Containers.InspectContainerAsync(containerId, ct)).State;
                error = state?.OOMKilled == true || exit.StatusCode == 137
                    ? $"The build needed more than {options.Value.BuildMemoryMb} MB of memory and was stopped."
                    : "The build failed. The log says why.";
            }
            else
            {
                digest = await ReadDigestAsync(containerId, ct);
                if (digest is null) error = "The build finished but did not report its image.";
            }
        }
        catch (OperationCanceledException)
        {
            error = "The build was stopped (it was cancelled, or ran longer than " + $"{options.Value.BuildTimeout.TotalMinutes:0} minutes).";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Build {BuildId} could not be followed", build.Id);
            error = "The build could not be completed. Try again.";
        }
        finally
        {
            await CleanUpAsync(build.Id, containerId);
            lock (build.Log)
            {
                build.Digest = digest;
                build.Error = error;
                build.Finished = DateTimeOffset.UtcNow;
                build.State = error is null ? BuildState.Succeeded : BuildState.Failed;
            }
            held.Dispose();
            _slot.Release();
            build.Cancellation.Dispose();
            logger.LogInformation("Build {BuildId} {Outcome}", build.Id, error is null ? "succeeded" : "failed: " + error);
        }
    }

    private async Task PumpLogAsync(Build build, string containerId, BuildSpec spec, CancellationToken ct)
    {
        try
        {
            using var stream = await docker.Containers.GetContainerLogsAsync(containerId, false, new ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Follow = true }, ct);
            var buffer = new byte[16 * 1024];
            var decoders = new Dictionary<MultiplexedStream.TargetStream, (Decoder Decoder, StringBuilder Line)>();
            while (true)
            {
                var read = await stream.ReadOutputAsync(buffer, 0, buffer.Length, ct);
                if (read.EOF) break;
                if (!decoders.TryGetValue(read.Target, out var state)) decoders[read.Target] = state = (Encoding.UTF8.GetDecoder(), new StringBuilder());
                var chars = new char[Encoding.UTF8.GetMaxCharCount(read.Count)];
                var count = state.Decoder.GetChars(buffer, 0, read.Count, chars, 0);
                for (var i = 0; i < count; i++)
                {
                    if (chars[i] != '\n' && state.Line.Length < 8_000) { state.Line.Append(chars[i]); continue; }
                    Append(build, state.Line.ToString(), spec);
                    state.Line.Clear();
                    if (chars[i] != '\n') state.Line.Append(chars[i]);
                }
            }
            foreach (var (_, line) in decoders.Values) if (line.Length > 0) Append(build, line.ToString(), spec);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or DockerApiException or HttpRequestException) { /* the container is gone; what was read stays */ }
    }

    private static void Append(Build build, string line, BuildSpec spec)
    {
        if (CleanLogLine(line, spec) is not { } text) return;
        lock (build.Log)
        {
            build.Log.Append(text).Append('\n');
            if (build.Log.Length > MaxLogLength) build.Log.Remove(0, build.Log.Length - MaxLogLength * 3 / 4).Insert(0, "[… earlier output removed …]\n");
        }
    }

    [GeneratedRegex("^(?:time=\"[^\"]*\" )?level=(?<level>[a-z]+) msg=(?:\"(?<quoted>(?:[^\"\\\\]|\\\\.)*)\"|(?<plain>\\S+))")]
    private static partial Regex BuilderLine();

    private static readonly string[] Noise =
        ["Cmd: ", "Args: ", "Running: ", "Taking snapshot", "Initializing snapshotter", "Unpacking rootfs", "credential providers", "Saving files for later", "Deleting filesystem", "shared-base:", "Returning cached",
         "Retrieving image", "Built cross stage", "Resolved base name", "No files changed", "Skipping unpacking"];

    /// <summary>One line as its owner sees it: the builder's own decoration and bookkeeping removed, and no secret value ever, in whatever line it appears. Null: not worth showing.</summary>
    public static string? CleanLogLine(string line, BuildSpec spec)
    {
        line = line.TrimEnd('\r');
        if (BuilderLine().Match(line) is { Success: true } match)
        {
            line = match.Groups["plain"].Success ? match.Groups["plain"].Value : match.Groups["quoted"].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
            if (Noise.Any(n => line.StartsWith(n, StringComparison.Ordinal))) return null;
            line = match.Groups["level"].Value is "info" or "debug" ? "==> " + line : $"{match.Groups["level"].Value}: {line}";
        }
        foreach (var secret in spec.Secrets.Values.Append(spec.RegistryPassword).SelectMany(v => v.Split('\n')).Select(v => v.Trim()).Where(v => v.Length >= 4).OrderByDescending(v => v.Length))
            line = line.Replace(secret, "***", StringComparison.Ordinal);
        return line.Replace(spec.RegistryHost + "/", "", StringComparison.OrdinalIgnoreCase).Replace(spec.RegistryHost, "AWID managed registry", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> ReadDigestAsync(string containerId, CancellationToken ct)
    {
        var archive = await docker.Containers.GetArchiveFromContainerAsync(containerId, new GetArchiveFromContainerParameters { Path = $"{WorkDirectory}/digest" }, false, ct);
        await using var stream = archive.Stream;
        await using var tar = new TarReader(stream);
        if (await tar.GetNextEntryAsync(copyData: true, ct) is not { DataStream: { } data }) return null;
        using var reader = new StreamReader(data);
        var digest = (await reader.ReadToEndAsync(ct)).Trim();
        return Regex.IsMatch(digest, @"^sha256:[0-9a-f]{64}\z") ? digest : null;
    }

    private async Task CleanUpAsync(string buildId, string? containerId)
    {
        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        if (containerId is not null)
        {
            try { await docker.Containers.RemoveContainerAsync(containerId, new ContainerRemoveParameters { Force = true, RemoveVolumes = true }, bounded.Token); }
            catch (DockerContainerNotFoundException) { }
            catch (Exception ex) { logger.LogError(ex, "The container of build {BuildId} could not be removed", buildId); }
        }
        try { await networks.RemoveNetworkAsync(buildId, bounded.Token); }
        catch (Exception ex) { logger.LogWarning(ex, "The network of build {BuildId} could not be removed; the reconciler retries", buildId); }
    }
}

/// <summary>Removes what builds of an earlier process left, once, at start.</summary>
public sealed class BuildLeftovers(ImageBuilder builder, ILogger<BuildLeftovers> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!builder.Enabled) return;
        try { await builder.RemoveLeftoversAsync(stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Leftovers of earlier builds could not be looked for"); }
    }
}
