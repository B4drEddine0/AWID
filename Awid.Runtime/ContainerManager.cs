using System.Globalization;
using System.Text.RegularExpressions;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>The image could not be pulled (unauthorised, unknown digest, registry error). Nothing was created from any cached image.</summary>
public sealed class ImagePullException(string message) : InvalidOperationException(message);

/// <summary>The pulled image is not acceptable: its digest is not the requested one, or it declares a VOLUME.</summary>
public sealed class ImagePolicyException(string message) : InvalidOperationException(message);

/// <summary>Docker did not apply the requested configuration (a warning, or a limit/option that differs). The container was never started.</summary>
public sealed class AppliedConfigurationException(IReadOnlyList<string> problems)
    : InvalidOperationException("Docker did not apply the requested container configuration: " + string.Join("; ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>The limits a container was given, as read back from Docker.</summary>
public sealed record AppliedLimits(int MemoryMb, double CpuCores, int DiskMb, int PidsLimit);

/// <summary>A started container: its ID, its address on the tenant network and the limits Docker verifiably applied.</summary>
public sealed record StartedContainer(string ContainerId, string ContainerIp, AppliedLimits Applied)
{
    public void Deconstruct(out string containerId, out string containerIp) { containerId = ContainerId; containerIp = ContainerIp; }
}

/// <summary>What one managed container reserves of the VM (from Docker's own record of its limits).</summary>
public sealed record ManagedUsage(string DeploymentId, long MemoryMb, double CpuCores, long DiskMb);

/// <summary>
/// Manages the Docker lifecycle for user deployments: pull, create, start, attach Caddy, stop, remove.
/// Resource limits from <see cref="StartRequest"/> are clamped to <see cref="RuntimeOptions"/> maxima.
/// Nothing starts unless the host firewall verdict is current and good (<see cref="IFirewallGate"/>), and a start that
/// fails half way removes what it created.
///
/// IMAGE POLICY (see <see cref="ImageReference"/>): only the configured ACR, only by digest, only inside the owner's namespace. The image is
/// ALWAYS pulled, with the registry credential, and a pull whose stream reports an error is a failed start: the engine never creates a
/// container from an image that happens to be cached. After the pull the image is inspected: its repo digests must contain the requested
/// digest and it must not declare a VOLUME. After create (before start) the container is inspected again: it must run exactly that image,
/// Docker must have given no warning, and every limit and hardening option must read back as requested.
/// </summary>
public sealed partial class ContainerManager(
    IDockerClient docker,
    NetworkManager networks,
    IFirewallGate firewall,
    IRegistryCredentialSource credentials,
    ImageStorage images,
    IOptions<RuntimeOptions> options,
    ILogger<ContainerManager> logger)
{
    public static string ContainerName(string deploymentId) => TenantNaming.NetworkName(deploymentId);

    /// <summary>Label carrying the container's listen port, so a route can be rebuilt from Docker alone after a restart.</summary>
    public const string PortLabel = "awid.port";

    public const string NameLabel = "awid.deployment-name";

    /// <summary>The owner's user ID and the health-check path: with the other labels they let a restarted Runtime Manager rebuild the start request from Docker alone.</summary>
    public const string OwnerLabel = "awid.owner";

    public const string HealthPathLabel = "awid.health-path";

    /// <summary>The subdomain it was served at when the container was created (absent: its name). Only a fallback: Caddy's route and the Deploy API know a later change.</summary>
    public const string SubdomainLabel = "awid.subdomain";

    [GeneratedRegex(@"^(?<n>[0-9]+)(?<u>[kKmMgG]?)\z")]
    private static partial Regex SizePattern();

    /// <summary>The limits a (validated) request is given: finite and at least the minimum, clamped to the configured maximum. Shared with capacity admission.</summary>
    public static AppliedLimits ClampLimits(StartRequest request, RuntimeOptions opts) => new(
        Math.Clamp(request.MemoryMb, opts.MinMemoryMb, opts.MaxMemoryMb),
        Math.Clamp(request.CpuCores, opts.MinCpuCores, opts.MaxCpuCores),
        Math.Clamp(request.DiskMb, opts.MinDiskMb, opts.MaxDiskMb),
        Math.Clamp(request.PidsLimit, opts.MinPids, opts.MaxPids));

    /// <summary>
    /// Validates the request, checks the firewall, creates the network, pulls and verifies the image, creates the container, verifies what Docker
    /// applied, starts it on that network only, and attaches Caddy. Returns the container ID, its IPv4 address on the tenant network and the applied limits.
    /// </summary>
    public async Task<StartedContainer> StartAsync(StartRequest request, CancellationToken ct)
    {
        var opts = options.Value;
        var problems = RequestValidator.Validate(request, opts);
        if (problems.Count > 0) throw new ArgumentException(string.Join(" ", problems), nameof(request));
        var (image, _) = ImageReference.Parse(request.ImageRef, opts.AcrHostname, request.OwnerId);
        if (image is null) throw new ArgumentException("Invalid image reference.", nameof(request));   // unreachable after Validate; defence in depth

        var gate = await firewall.CheckAsync(ct);
        if (!gate.Ok) throw new FirewallNotVerifiedException(gate.Reason);

        // Limits are finite and at least the minimum (validated above); a request above a maximum is clamped to it. Clamp, not
        // Min: the lower bound is enforced a second time here, so no path can hand Docker a zero or negative limit.
        var effective = ClampLimits(request, opts);
        var (memoryMb, cpuCores, diskMb, pidsLimit) = (effective.MemoryMb, effective.CpuCores, effective.DiskMb, effective.PidsLimit);

        logger.LogInformation(
            "Starting container for deployment {DeploymentId}: image={Image}, memory={MemoryMb}MB, cpu={Cpu}, disk={DiskMb}MB, pids={Pids}",
            request.DeploymentId, image.Canonical, memoryMb, cpuCores, diskMb, pidsLimit);

        var networkName = NetworkManager.NetworkName(request.DeploymentId);
        var containerName = ContainerName(request.DeploymentId);

        // Ensure the deployment's isolated bridge network exists (refuses a collision or an unsafe existing network).
        var network = await networks.EnsureNetworkAsync(request.DeploymentId, ct);
        string? containerId = null;

        try
        {
            // The image store is bounded: refuse before pulling when it is full. Then pull (always, authenticated) and verify what was pulled; any failure here
            // ends the start before a container exists.
            await images.EnsureRoomAsync(ct);
            var pulled = await PullAndVerifyImageAsync(image, ct);

            // Remove any existing container with this name (idempotent restart)
            await RemoveIfExistsAsync(containerName, ct);

            var envList = request.EnvVars.Select(kv => $"{kv.Key}={kv.Value}").ToList();

            var labels = new Dictionary<string, string>
            {
                [TenantNaming.DeploymentIdLabel] = request.DeploymentId,
                [NameLabel] = request.DeploymentName,
                [PortLabel] = request.Port.ToString(CultureInfo.InvariantCulture),
                [OwnerLabel] = request.OwnerId,
                [HealthPathLabel] = request.HealthCheckPath,
                [TenantNaming.ManagedLabel] = "true",
            };
            if (request.Subdomains is { Count: > 0 } subdomains) labels[SubdomainLabel] = subdomains[0];

            var createParams = new CreateContainerParameters
            {
                Name = containerName,
                Image = image.Canonical,
                Env = envList,
                ExposedPorts = new Dictionary<string, EmptyStruct> { [$"{request.Port}/tcp"] = default },
                Labels = labels,
                HostConfig = new HostConfig
                {
                    Memory = (long)memoryMb * 1024 * 1024,
                    MemorySwap = (long)memoryMb * 1024 * 1024, // No swap
                    NanoCPUs = (long)(cpuCores * 1_000_000_000),
                    StorageOpt = new Dictionary<string, string> { ["size"] = $"{diskMb}m" },
                    PidsLimit = pidsLimit,
                    // Network: the deployment's own bridge and nothing else (Caddy is attached to it afterwards).
                    NetworkMode = networkName,
                    // Security hardening
                    ReadonlyRootfs = false, // Apps need a writable layer
                    CapDrop = ["ALL"],      // incl. NET_RAW and NET_ADMIN: no ARP/ND spoofing, no interface changes
                    CapAdd = [],
                    SecurityOpt = ["no-new-privileges:true"],
                    // No bind mounts (so never the Docker, Caddy-admin or Runtime sockets), no host network, no privileged
                    Privileged = false,
                    RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.No },
                    // Defence in depth, off by default until verified with real Docker 29: no IPv6 stack in the container.
                    Sysctls = opts.DisableContainerIpv6
                        ? new Dictionary<string, string>
                        {
                            ["net.ipv6.conf.all.disable_ipv6"] = "1",
                            ["net.ipv6.conf.default.disable_ipv6"] = "1",
                        }
                        : null,
                },
            };

            var createResponse = await docker.Containers.CreateContainerAsync(createParams, ct);
            containerId = createResponse.ID;

            // The container exists but has not run a single instruction yet: everything Docker says it applied is checked now.
            var applied = await VerifyCreatedContainerAsync(containerId, createResponse, pulled.ID, memoryMb, cpuCores, diskMb, pidsLimit, networkName, request.EnvVars, ct);

            await docker.Containers.StartContainerAsync(containerId, new ContainerStartParameters(), ct);

            // Caddy joins the tenant bridge; it is the only other member. (NetworkManager re-reads the firewall verdict right before the connect.)
            await networks.AttachCaddyAsync(request.DeploymentId, ct);

            var containerIp = await GetContainerIpAsync(containerId, networkName, ct);

            logger.LogInformation("Container {ContainerName} ({ContainerId}) started, IP={ContainerIp}", containerName, containerId[..12], containerIp);
            return new StartedContainer(containerId, containerIp, applied);
        }
        catch
        {
            await CleanUpFailedStartAsync(containerId, containerName, request.DeploymentId, network.Created);
            throw;
        }
    }

    // ---- image --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Pulls the image from the configured registry with the configured credential and returns Docker's record of it. The pull is never skipped
    /// because an image is cached, and a pull that reports an error (Docker reports most registry failures inside a 200 response's progress
    /// stream, not as an HTTP error) throws: a container is never created from a cached copy after a failed pull.
    /// </summary>
    private async Task<ImageInspectResponse> PullAndVerifyImageAsync(ImageReference image, CancellationToken ct)
    {
        using var pullScope = images.BeginPull();   // no image collection from here until the pulled image is verified (see ImageStorage.BeginPull)
        logger.LogInformation("Pulling image {Image}...", image.Canonical);

        var auth = await credentials.GetAsync(image.Host, ct);
        var progress = new PullProgress();
        try
        {
            await docker.Images.CreateImageAsync(
                new ImagesCreateParameters { FromImage = $"{image.Host}/{image.Repository}", Tag = image.Digest },
                auth,
                progress,
                ct);
        }
        catch (DockerApiException ex)
        {
            throw new ImagePullException($"Pulling {image.Canonical} failed ({(int)ex.StatusCode}): {Truncate(ex.Message)}");
        }

        if (progress.FirstError is { } error)
            throw new ImagePullException($"Pulling {image.Canonical} failed: {Truncate(error)}");

        ImageInspectResponse inspected;
        try { inspected = await docker.Images.InspectImageAsync(image.Canonical, ct); }
        catch (DockerImageNotFoundException) { throw new ImagePullException($"Image {image.Canonical} is not present after the pull."); }

        // The digest that was asked for must be one the engine records for this image: the check that the tenant runs what the owner pushed.
        if (inspected.RepoDigests is null || !inspected.RepoDigests.Any(d => string.Equals(d, image.Canonical, StringComparison.OrdinalIgnoreCase)))
            throw new ImagePolicyException($"The pulled image does not carry the requested digest {image.Digest}.");

        // VOLUME: an image-declared volume is an anonymous host directory outside the disk quota (which only bounds the writable layer).
        if (inspected.Config?.Volumes is { Count: > 0 } volumes)
            throw new ImagePolicyException($"The image declares VOLUME ({string.Join(", ", volumes.Keys.OrderBy(k => k, StringComparer.Ordinal))}); images that declare volumes are not accepted because a volume is not covered by the disk limit.");

        await images.VerifyPulledAsync(inspected, ct);   // size of this image, size of the store: an image over a limit is removed again

        return inspected;
    }

    private static string Truncate(string text) => text.Length <= 300 ? text : text[..300] + "…";

    /// <summary>Collects the errors Docker reports in the pull's progress stream. Synchronous on purpose: <see cref="Progress{T}"/> would deliver late.</summary>
    private sealed class PullProgress : IProgress<JSONMessage>
    {
        private readonly object _sync = new();
        private string? _firstError;

        public string? FirstError { get { lock (_sync) return _firstError; } }

        public void Report(JSONMessage value)
        {
            var error = value.Error?.Message;
            if (string.IsNullOrEmpty(error)) error = value.ErrorMessage;
            if (string.IsNullOrEmpty(error)) return;
            lock (_sync) _firstError ??= error;
        }
    }

    // ---- what Docker applied ------------------------------------------------------------------------------------------

    private async Task<AppliedLimits> VerifyCreatedContainerAsync(string containerId, CreateContainerResponse created, string expectedImageId,
        int memoryMb, double cpuCores, int diskMb, int pidsLimit, string networkName, IReadOnlyDictionary<string, string> envVars, CancellationToken ct)
    {
        var problems = new List<string>();
        if (created.Warnings is { Count: > 0 } warnings)
            problems.AddRange(warnings.Select(w => $"Docker warning: {w}"));

        var inspect = await docker.Containers.InspectContainerAsync(containerId, ct);
        var hc = inspect.HostConfig;
        var wantMemory = (long)memoryMb * 1024 * 1024;
        var wantNano = (long)(cpuCores * 1_000_000_000);

        if (!string.Equals(inspect.Image, expectedImageId, StringComparison.Ordinal))
            problems.Add($"the container runs image {inspect.Image}, not the verified image {expectedImageId}");
        if (hc is null) problems.Add("the host configuration cannot be read back");
        else
        {
            if (hc.Memory != wantMemory) problems.Add($"memory is {hc.Memory}, expected {wantMemory}");
            if (hc.MemorySwap != wantMemory) problems.Add($"memory+swap is {hc.MemorySwap}, expected {wantMemory} (no swap)");
            if (hc.NanoCPUs != wantNano) problems.Add($"CPU is {hc.NanoCPUs} nano-CPUs, expected {wantNano}");
            if (hc.PidsLimit != pidsLimit) problems.Add($"PID limit is {hc.PidsLimit}, expected {pidsLimit}");
            if (hc.StorageOpt is null || !hc.StorageOpt.TryGetValue("size", out var size) || !string.Equals(size, $"{diskMb}m", StringComparison.OrdinalIgnoreCase))
                problems.Add($"disk limit (storage-opt size) is '{(hc.StorageOpt is not null && hc.StorageOpt.TryGetValue("size", out var s) ? s : "unset")}', expected '{diskMb}m'");
            if (hc.Privileged) problems.Add("the container is privileged");
            if (hc.CapDrop is null || hc.CapDrop.Count != 1 || !string.Equals(hc.CapDrop[0], "ALL", StringComparison.OrdinalIgnoreCase)) problems.Add("capabilities are not dropped (CapDrop must be exactly ALL)");
            if (hc.CapAdd is { Count: > 0 }) problems.Add($"capabilities were added: {string.Join(", ", hc.CapAdd)}");
            if (hc.SecurityOpt is null || !hc.SecurityOpt.Any(o => o.StartsWith("no-new-privileges", StringComparison.Ordinal) && !o.EndsWith(":false", StringComparison.Ordinal)))
                problems.Add("no-new-privileges is not set");
            if (!string.Equals(hc.NetworkMode, networkName, StringComparison.Ordinal)) problems.Add($"network mode is '{hc.NetworkMode}', expected '{networkName}'");
            if (hc.RestartPolicy?.Name is not (null or RestartPolicyKind.No or RestartPolicyKind.Undefined)) problems.Add("a restart policy is set (the Runtime Manager owns restarts)");
            if (hc.Binds is { Count: > 0 } || hc.Mounts is { Count: > 0 }) problems.Add("the container has bind mounts");
            if (!string.IsNullOrEmpty(hc.PidMode)) problems.Add($"PID mode is '{hc.PidMode}'");
            if (!string.IsNullOrEmpty(hc.IpcMode) && !string.Equals(hc.IpcMode, "private", StringComparison.Ordinal) && !string.Equals(hc.IpcMode, "shareable", StringComparison.Ordinal))
                problems.Add($"IPC mode is '{hc.IpcMode}'");
        }
        // The environment the process will get is what Docker recorded: every variable, with exactly its value. Counts only, never a name or a value.
        if (inspect.Config?.Env is { } actual)
        {
            var recorded = actual.ToHashSet(StringComparer.Ordinal);
            var wrong = envVars.Count(kv => !recorded.Contains($"{kv.Key}={kv.Value}"));
            if (wrong > 0) problems.Add($"{wrong} of {envVars.Count} environment variables were not applied as given");
        }
        // Anonymous volumes (an image VOLUME the inspect above did not show) and every other mount: none is acceptable.
        if (inspect.Mounts is { Count: > 0 } mounts)
            problems.Add($"the container has mount(s): {string.Join(", ", mounts.Select(m => m.Destination))}");

        if (problems.Count > 0) throw new AppliedConfigurationException(problems);
        return new AppliedLimits(memoryMb, cpuCores, diskMb, pidsLimit);
    }

    // ---- stop, remove -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Stops the container (it stays, exited), without removing anything. The FIRST step of a teardown: an exited container is never
    /// re-exposed by the reconciler, so a Runtime Manager restart in the middle of a delete cannot publish the tenant again.
    /// A container that does not exist, or is already stopped, is fine; any other failure is thrown (the delete stays Stopping and is retried).
    /// </summary>
    public async Task StopContainerAsync(string deploymentId, CancellationToken ct)
    {
        TenantNaming.RequireDeploymentId(deploymentId);
        try
        {
            await docker.Containers.StopContainerAsync(ContainerName(deploymentId), new ContainerStopParameters { WaitBeforeKillSeconds = 10 }, ct);
        }
        catch (DockerContainerNotFoundException) { /* nothing to stop */ }
    }

    /// <summary>
    /// Removes the container (and only the anonymous volumes that belong to it), then detaches Caddy and removes the network. A failure is not
    /// swallowed: the caller learns the teardown is incomplete, and the reconciler finishes it later. (The Caddy route is removed by the
    /// caller BEFORE this, so traffic stops first.)
    /// </summary>
    public async Task StopAsync(string deploymentId, CancellationToken ct)
    {
        TenantNaming.RequireDeploymentId(deploymentId);
        logger.LogInformation("Stopping deployment {DeploymentId}", deploymentId);

        await RemoveIfExistsAsync(ContainerName(deploymentId), ct);
        await networks.RemoveNetworkAsync(deploymentId, ct);
    }

    /// <summary>The container that carries the deployment's name right now (its ID and whether it runs), or null when there is none. Read-only.</summary>
    public async Task<ContainerRef?> FindContainerAsync(string deploymentId, CancellationToken ct)
    {
        try
        {
            var inspect = await docker.Containers.InspectContainerAsync(ContainerName(TenantNaming.RequireDeploymentId(deploymentId)), ct);
            return new ContainerRef(inspect.ID, inspect.State?.Running == true);
        }
        catch (DockerContainerNotFoundException) { return null; }
    }

    /// <summary>
    /// Removes the deployment's container (and its anonymous volumes) and NOTHING else: the tenant network, Caddy's attachment and the route stay. For the replacement of a
    /// deployment, which keeps its network; <see cref="StopAsync"/> is the teardown. Idempotent.
    /// </summary>
    public Task RemoveContainerAsync(string deploymentId, CancellationToken ct) =>
        RemoveIfExistsAsync(ContainerName(TenantNaming.RequireDeploymentId(deploymentId)), ct);

    /// <summary>Every managed container (running or not) with what a reconciler needs, taken from Docker's labels and list output.</summary>
    public async Task<IReadOnlyList<ManagedContainer>> ListManagedContainersAsync(CancellationToken ct)
    {
        var list = await docker.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>> { ["label"] = new Dictionary<string, bool> { [$"{TenantNaming.ManagedLabel}=true"] = true } },
        }, ct);

        var result = new List<ManagedContainer>();
        foreach (var c in list)
        {
            var labels = c.Labels ?? new Dictionary<string, string>();
            if (!labels.TryGetValue(TenantNaming.DeploymentIdLabel, out var id) || !TenantNaming.IsValidDeploymentId(id)) continue;
            labels.TryGetValue(NameLabel, out var name);
            labels.TryGetValue(OwnerLabel, out var owner);
            labels.TryGetValue(HealthPathLabel, out var healthPath);
            labels.TryGetValue(SubdomainLabel, out var subdomain);
            int? port = labels.TryGetValue(PortLabel, out var p) && int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
            string? ip = null;
            if (c.NetworkSettings?.Networks is { } nets && nets.TryGetValue(NetworkManager.NetworkName(id), out var endpoint) && !string.IsNullOrEmpty(endpoint.IPAddress))
                ip = endpoint.IPAddress;
            result.Add(new ManagedContainer(c.ID, id, name, port, string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase), ip) { Owner = owner, HealthPath = healthPath, Subdomain = subdomain });
        }
        return result;
    }

    /// <summary>
    /// Rebuilds the start request of a RUNNING managed container from Docker alone (its labels, image reference, environment and applied limits), so that a
    /// restarted Runtime Manager can health-check and restart it again. Returns a problem instead when anything is missing or does not pass the same validation
    /// as a new start (image policy, limits): such a container is left as it is and reported, never guessed at.
    /// </summary>
    public async Task<(StartRequest? Request, string? Problem)> RebuildStartRequestAsync(ManagedContainer container, CancellationToken ct)
    {
        if (container.DeploymentName is null || container.Port is null || container.Owner is null || container.HealthPath is null)
            return (null, "it lacks the labels needed to rebuild its start request (created by an older version?)");

        var opts = options.Value;
        ContainerInspectResponse inspect;
        try { inspect = await docker.Containers.InspectContainerAsync(container.ContainerId, ct); }
        catch (DockerContainerNotFoundException) { return (null, "the container disappeared"); }

        var hc = inspect.HostConfig;
        if (hc is null || hc.Memory <= 0 || hc.NanoCPUs <= 0 || hc.PidsLimit is not > 0
            || hc.StorageOpt is null || !hc.StorageOpt.TryGetValue("size", out var size) || ParseSizeMb(size) is not { } diskMb)
            return (null, "its applied limits cannot be read back");

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in inspect.Config?.Env ?? [])
        {
            var eq = entry.IndexOf('=');
            if (eq > 0) env[entry[..eq]] = entry[(eq + 1)..];
        }

        var request = new StartRequest
        {
            DeploymentId = container.DeploymentId,
            DeploymentName = container.DeploymentName,
            ImageRef = inspect.Config?.Image ?? "",
            OwnerId = container.Owner,
            Port = container.Port.Value,
            MemoryMb = (int)Math.Ceiling(hc.Memory / 1048576.0),
            CpuCores = hc.NanoCPUs / 1e9,
            DiskMb = (int)diskMb,
            PidsLimit = (int)hc.PidsLimit!.Value,
            HealthCheckPath = container.HealthPath,
            EnvVars = env,
        };

        var problems = RequestValidator.Validate(request, opts);
        return problems.Count > 0 ? (null, "it does not pass the start validation: " + string.Join(" ", problems)) : (request, null);
    }

    /// <summary>
    /// What every managed container reserves, from Docker's own record of its limits (so the figures survive a Runtime Manager restart).
    /// A container whose limits cannot be read is reserved at the configured per-container MAXIMUM, never at zero.
    /// </summary>
    public async Task<IReadOnlyList<ManagedUsage>> ListManagedUsageAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var usage = new List<ManagedUsage>();
        foreach (var container in await ListManagedContainersAsync(ct))
        {
            try
            {
                var inspect = await docker.Containers.InspectContainerAsync(container.ContainerId, ct);
                var hc = inspect.HostConfig;
                var memory = hc is { Memory: > 0 } ? (long)Math.Ceiling(hc.Memory / 1048576.0) : opts.MaxMemoryMb;
                var cpu = hc is { NanoCPUs: > 0 } ? hc.NanoCPUs / 1e9 : opts.MaxCpuCores;
                var disk = (long)opts.MaxDiskMb;
                if (hc?.StorageOpt is not null && hc.StorageOpt.TryGetValue("size", out var size) && ParseSizeMb(size) is { } parsedDisk) disk = parsedDisk;
                usage.Add(new ManagedUsage(container.DeploymentId, memory, cpu, disk));
            }
            catch (DockerContainerNotFoundException) { /* removed meanwhile: it reserves nothing */ }
        }
        return usage;
    }

    private static long? ParseSizeMb(string size)
    {
        var m = SizePattern().Match(size.Trim());
        if (!m.Success || !long.TryParse(m.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
        return m.Groups["u"].Value.ToLowerInvariant() switch
        {
            "k" => (n + 1023) / 1024,
            "g" => n * 1024,
            _ => n,   // "m" or bare megabytes: the only form this Runtime Manager writes
        };
    }

    /// <summary>Returns the current status of the container for the given deployment.</summary>
    public async Task<(bool Running, int RestartCount, string? LastError)> GetStatusAsync(string deploymentId, CancellationToken ct)
    {
        var containerName = ContainerName(TenantNaming.RequireDeploymentId(deploymentId));

        try
        {
            var inspect = await docker.Containers.InspectContainerAsync(containerName, ct);
            var running = inspect.State.Running;
            var restarts = (int)inspect.RestartCount;
            var lastError = inspect.State.Error is { Length: > 0 } e ? e : null;
            return (running, restarts, lastError);
        }
        catch (DockerContainerNotFoundException)
        {
            return (false, 0, "Container not found");
        }
    }

    private async Task CleanUpFailedStartAsync(string? containerId, string containerName, string deploymentId, bool networkWasCreatedHere)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            if (containerId is not null)
                await docker.Containers.RemoveContainerAsync(containerId, new ContainerRemoveParameters { Force = true, RemoveVolumes = true }, cts.Token);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Clean-up: removing container {Container} failed", containerName); }

        // A network that already existed (a restart) is left in place; one created by this failed start is removed again.
        if (!networkWasCreatedHere) return;
        try { await networks.RemoveNetworkAsync(deploymentId, cts.Token); }
        catch (Exception ex) { logger.LogWarning(ex, "Clean-up: removing network of {DeploymentId} failed; reconciliation will retry", deploymentId); }
    }

    private async Task RemoveIfExistsAsync(string containerName, CancellationToken ct)
    {
        try
        {
            await docker.Containers.StopContainerAsync(containerName, new ContainerStopParameters { WaitBeforeKillSeconds = 10 }, ct);
        }
        catch (DockerContainerNotFoundException) { /* not running */ }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Stop attempt for {Container} failed (may not be running)", containerName);
        }

        try
        {
            // RemoveVolumes removes only the ANONYMOUS volumes attached to this container; named volumes and bind-mounted paths are never touched,
            // and no volume is ever listed, pruned or removed by name. (Images that declare volumes are refused, so there normally are none.)
            await docker.Containers.RemoveContainerAsync(containerName, new ContainerRemoveParameters { Force = true, RemoveVolumes = true }, ct);
        }
        catch (DockerContainerNotFoundException) { /* already gone */ }
    }

    /// <summary>
    /// The container's IPv4 address on its own tenant network. Strict: the container must be on that network and no other, and
    /// must have no global IPv6 address; Caddy must never be pointed at an address from another network.
    /// </summary>
    private async Task<string> GetContainerIpAsync(string containerId, string networkName, CancellationToken ct)
    {
        var inspect = await docker.Containers.InspectContainerAsync(containerId, ct);
        var attached = inspect.NetworkSettings?.Networks ?? new Dictionary<string, EndpointSettings>();

        var extra = attached.Keys.Where(n => n != networkName).ToList();
        if (extra.Count > 0)
            throw new InvalidOperationException($"Container {containerId[..12]} is attached to unexpected network(s): {string.Join(", ", extra)}");
        if (!attached.TryGetValue(networkName, out var net) || string.IsNullOrEmpty(net.IPAddress))
            throw new InvalidOperationException($"Container {containerId[..12]} has no IP address on network {networkName}");
        if (!string.IsNullOrEmpty(net.GlobalIPv6Address))
            throw new InvalidOperationException($"Container {containerId[..12]} has a global IPv6 address on {networkName}; tenant networks must be IPv4-only");

        return net.IPAddress;
    }
}

/// <summary>A container as Docker has it under a deployment's name.</summary>
public sealed record ContainerRef(string Id, bool Running);

/// <summary>What Docker says about one managed container.</summary>
public sealed record ManagedContainer(string ContainerId, string DeploymentId, string? DeploymentName, int? Port, bool Running, string? Ip)
{
    public string? Owner { get; init; }
    public string? HealthPath { get; init; }
    public string? Subdomain { get; init; }
}
