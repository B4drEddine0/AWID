using System.Net;
using System.Reflection;
using Awid.Runtime;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace Awid.Tests.Runtime;

/// <summary>
/// An in-memory Docker Engine, behind the real <see cref="IDockerClient"/> interface (built with DispatchProxy, so no mocking
/// package is needed). It models only what the Runtime Manager uses: networks (create / list / inspect / connect /
/// disconnect / delete), containers (create / start / stop / remove / inspect / list) and image pulls. It keeps state, so a
/// test can create, tear down, interrupt and recover. Faults are injected by call name.
///
/// WHAT THIS IS NOT: it is not Docker. Docker's real behaviour (bridge creation, iptables, address allocation) is checked in
/// the isolated Linux VM with real Docker 29 (Stage 2). The few places where it mimics Docker on purpose are commented.
/// </summary>
public sealed class FakeDocker
{
    public sealed class FakeNetwork
    {
        public string Id = Guid.NewGuid().ToString("N") + "0123456789abcdef0123456789abcdef";
        public string Name = "";
        public string Driver = "bridge";
        public bool EnableIPv6;
        public bool Internal;
        public Dictionary<string, string> Options = new();
        public Dictionary<string, string> Labels = new();
        public int Index;
        public int NextHost = 2;
        public Dictionary<string, string> Endpoints = new();   // container name -> IPv4
        /// <summary>Overrides the IPv4 subnets reported by inspect (default: one /24 inside the tenant pool).</summary>
        public List<string>? Subnets;
    }

    public sealed class FakeContainer
    {
        public string Id = Guid.NewGuid().ToString("N") + "0123456789abcdef0123456789abcdef";
        public string Name = "";
        public bool Running;
        public long RestartCount;
        public CreateContainerParameters? Parameters;
        /// <summary>The ID of the image the container was created from (what Docker reports as the container's Image).</summary>
        public string ImageId = "";
        /// <summary>What inspect reports for HostConfig; null = what was requested. A test sets it to simulate Docker not applying a limit.</summary>
        public HostConfig? AppliedHostConfig;
        public List<string> MountDestinations = [];
        public string? GlobalIPv6;
    }

    /// <summary>An image as the fake registry and the host's local image store hold it.</summary>
    public sealed class FakeImage
    {
        public string Canonical = "";          // host/repo@sha256:...
        public string Id = "";                 // the local image ID (sha256:...)
        public List<string> Volumes = [];      // VOLUME paths declared by the image
        public List<string>? RepoDigests;      // null = [Canonical]; a test overrides it to simulate a digest mismatch
        public long SizeBytes;                 // what the engine reports as the image size
    }

    /// <summary>How a failed pull is reported: Docker reports most registry failures inside the 200 response's progress stream.</summary>
    public enum PullFailure { InProgressStream, HttpError }

    private int _networkIndex;

    /// <summary>Images the (fake) registry holds, by canonical reference. With <see cref="AutoRegistry"/> any reference not listed is created on demand.</summary>
    public Dictionary<string, FakeImage> RegistryImages { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Images already on the host (pulled earlier, or cached from another tenant), by canonical reference.</summary>
    public Dictionary<string, FakeImage> LocalImages { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When true (default) every well-formed reference exists in the registry (an image without volumes); tests of the pull policy turn it off.</summary>
    public bool AutoRegistry { get; set; } = true;

    /// <summary>When set, a pull succeeds only with exactly this user name and secret; otherwise it fails with "unauthorized".</summary>
    public (string User, string Secret)? RegistryLogin { get; set; }

    public PullFailure PullFailureMode { get; set; } = PullFailure.InProgressStream;

    /// <summary>The auth config of every pull, in order (null = anonymous).</summary>
    public List<AuthConfig?> PullAuths { get; } = [];

    /// <summary>Runs inside a pull (under the fake's lock): a test advances a clock or closes the firewall in the middle of a long pull.</summary>
    public Action<string>? OnPull { get; set; }

    /// <summary>When set, a pull waits for this task (or its cancellation): a start that is held in the middle of its image pull.</summary>
    public Task? PullBlock { get; set; }

    /// <summary>When set, WaitContainerAsync never returns on its own (a test container that does not finish).</summary>
    public Task? WaitBlock { get; set; }

    /// <summary>Volumes on the host: name to the container that owns it (anonymous), or null (named, created by someone else).</summary>
    public Dictionary<string, string?> Volumes { get; } = new();

    /// <summary>Warnings the next create call returns (consumed).</summary>
    public List<string> NextCreateWarnings { get; } = [];

    /// <summary>Runs after create, so a test can change what Docker "applied" (<see cref="FakeContainer.AppliedHostConfig"/>) or add a mount.</summary>
    public Action<FakeContainer>? OnCreate { get; set; }

    /// <summary>Runs inside a container list call AFTER its answer was computed and BEFORE the caller receives it: whatever happens here is not in that answer.</summary>
    public Action? AfterListContainers { get; set; }
    /// <summary>A real engine refuses (without force) to delete an image a container uses; a test turns this off to prove the code does not rely on it.</summary>
    public bool EngineRefusesInUseImageDelete { get; set; } = true;

    /// <summary>When true, an image's declared volumes are NOT shown by image inspect (but the container still gets the anonymous volumes): Docker's own truth is only visible at create.</summary>
    public bool HideImageVolumes { get; set; }

    /// <summary>Containers removed with RemoveVolumes = true, in order.</summary>
    public List<string> RemovedWithVolumes { get; } = [];

    public static string ImageIdOf(string canonical) => "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();

    public FakeImage AddRegistryImage(string canonical, params string[] volumes)
    {
        var image = new FakeImage { Canonical = canonical, Id = ImageIdOf(canonical), Volumes = [.. volumes] };
        RegistryImages[canonical] = image;
        return image;
    }

    public FakeImage AddLocalImage(string canonical, params string[] volumes)
    {
        var image = new FakeImage { Canonical = canonical, Id = ImageIdOf(canonical), Volumes = [.. volumes] };
        LocalImages[canonical] = image;
        return image;
    }

    public Dictionary<string, FakeNetwork> Networks { get; } = new();           // by name
    public Dictionary<string, FakeContainer> Containers { get; } = new();       // by name
    public List<string> Calls { get; } = [];
    public IDockerClient Client { get; }

    /// <summary>Call name (e.g. "ConnectNetworkAsync") to an exception thrown by that call. Removed after use unless <see cref="FaultsAreSticky"/>.</summary>
    public Dictionary<string, Exception> Faults { get; } = new();
    public bool FaultsAreSticky { get; set; }

    /// <summary>Held while a call takes effect; tests that read the fake's state while operations run take it too.</summary>
    public object Sync { get; } = new();

    /// <summary>Each call returns this long after it took effect (default none).</summary>
    public TimeSpan Latency { get; set; }

    /// <summary>Latency of one kind of call (by method name, e.g. "RemoveContainerAsync"), instead of <see cref="Latency"/>: the call takes effect, and answers this much later.</summary>
    public Dictionary<string, TimeSpan> MethodLatency { get; } = new();

    /// <summary>Holds the ANSWER of a kind of call (by method name) until its gate completes. The call has already taken effect (its snapshot is taken); only the reply waits. Deterministic where a latency is only a bet on timing.</summary>
    public Dictionary<string, Func<Task>> AnswerGates { get; } = new();

    /// <summary>Runs after a container has started, so a test can give it an IPv6 address or an extra network attachment.</summary>
    public Action<FakeContainer>? OnStart { get; set; }

    public FakeDocker(string caddyName = "awid-deploy-caddy-1")
    {
        Client = DispatchProxy.Create<IDockerClient, DockerProxy>();
        ((DockerProxy)(object)Client).Init(this, "Client");

        // The infrastructure that already exists on the Deploy VM: Caddy on awid-infra.
        var infra = AddNetwork("awid-deploy_infra-net", new Dictionary<string, string> { [TenantNaming.BridgeNameOption] = "awid-infra" }, new Dictionary<string, string>());
        var caddy = AddContainer(caddyName, running: true);
        infra.Endpoints[caddy.Name] = $"172.30.0.{infra.NextHost++}";
    }

    public FakeNetwork AddNetwork(string name, Dictionary<string, string> options, Dictionary<string, string> labels, bool ipv6 = false, bool isInternal = false)
    {
        var n = new FakeNetwork { Name = name, Options = options, Labels = labels, EnableIPv6 = ipv6, Internal = isInternal, Index = ++_networkIndex };
        Networks[name] = n;
        return n;
    }

    public FakeContainer AddContainer(string name, bool running)
    {
        var c = new FakeContainer { Name = name, Running = running };
        Containers[name] = c;
        return c;
    }

    /// <summary>A well-formed tenant network, as <see cref="NetworkManager"/> creates it.</summary>
    public FakeNetwork AddTenantNetwork(string deploymentId, Action<FakeNetwork>? tweak = null)
    {
        var n = AddNetwork(NetworkManager.NetworkName(deploymentId),
            new Dictionary<string, string>
            {
                [TenantNaming.BridgeNameOption] = TenantNaming.BridgeName(deploymentId),
                [TenantNaming.IccOption] = "true",
                [TenantNaming.MasqueradeOption] = "true",
            },
            new Dictionary<string, string> { [TenantNaming.ManagedLabel] = "true", [TenantNaming.DeploymentIdLabel] = deploymentId });
        tweak?.Invoke(n);
        return n;
    }

    public bool IsAttached(string networkName, string container) => Networks.TryGetValue(networkName, out var n) && n.Endpoints.ContainsKey(container);

    // ---- the proxy ----------------------------------------------------------------------------------------------------------

    public class DockerProxy : DispatchProxy
    {
        private FakeDocker _owner = null!;
        private string _kind = "";
        private readonly Dictionary<string, object> _children = new();

        public void Init(FakeDocker owner, string kind) { _owner = owner; _kind = kind; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var name = method!.Name;
            args ??= [];

            if (_kind == "Client")
            {
                switch (name)
                {
                    case "get_Networks": return Child<INetworkOperations>("Networks");
                    case "get_Containers": return Child<IContainerOperations>("Containers");
                    case "get_Images": return Child<IImageOperations>("Images");
                    case "Dispose": return null;
                    default: throw new NotSupportedException($"FakeDocker: IDockerClient.{name} is not modelled");
                }
            }

            object? result;
            lock (_owner.Sync)   // the fake is shared by tests that run lifecycle operations concurrently
            {
                _owner.Calls.Add(_owner.Describe(_kind, name, args));
                if (_owner.Faults.TryGetValue(name, out var fault))
                {
                    if (!_owner.FaultsAreSticky) _owner.Faults.Remove(name);
                    throw fault;
                }

                result = _kind switch
                {
                    "Networks" => _owner.HandleNetworks(name, args),
                    "Containers" => _owner.HandleContainers(name, args),
                    "Images" => _owner.HandleImages(name, args),
                    _ => throw new NotSupportedException(_kind),
                };
            }
            if (_owner.AnswerGates.TryGetValue(name, out var voidGate) && method.ReturnType == typeof(Task))
                return AfterGateVoid(voidGate);   // a call without a result (a container removal): it has taken effect, its answer waits
            if (_owner.AnswerGates.TryGetValue(name, out var answerGate) && method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
                return typeof(DockerProxy).GetMethod(nameof(AfterGate), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(null, [answerGate, result]);
            return Wrap(method.ReturnType, result, _owner.MethodLatency.TryGetValue(name, out var methodLatency) ? methodLatency : _owner.Latency);
        }

        private T Child<T>(string kind) where T : class
        {
            if (_children.TryGetValue(kind, out var existing)) return (T)existing;
            var child = DispatchProxy.Create<T, DockerProxy>();
            ((DockerProxy)(object)child).Init(_owner, kind);
            _children[kind] = child;
            return child;
        }

        private static async Task<T> AfterGate<T>(Func<Task> gate, T value) { await gate(); return value; }

        private static async Task AfterGateVoid(Func<Task> gate) { await gate(); }

        private static async Task<T> After<T>(TimeSpan delay, T value) { await Task.Delay(delay); return value; }

        private static object? Wrap(Type returnType, object? value, TimeSpan latency)
        {
            // With a latency every call completes later than it took effect, so concurrent callers interleave exactly as they would
            // against a real daemon (a check made before another caller's create has landed).
            if (value is Task running && returnType.IsInstanceOfType(running)) return running;   // a handler that blocks (a held image pull, a container that does not finish)
            if (returnType == typeof(Task)) return latency > TimeSpan.Zero ? Task.Delay(latency) : Task.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = returnType.GetGenericArguments()[0];
                return latency > TimeSpan.Zero
                    ? typeof(DockerProxy).GetMethod(nameof(After), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(inner).Invoke(null, [latency, value])
                    : typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [value]);
            }
            return value;
        }
    }

    private string Describe(string kind, string method, object?[] args) => kind switch
    {
        "Networks" when method is "ConnectNetworkAsync" or "DisconnectNetworkAsync" =>
            $"Networks.{method.Replace("NetworkAsync", "")} {NameOf((string)args[0]!)} {(args[1] as NetworkConnectParameters)?.Container ?? (args[1] as NetworkDisconnectParameters)?.Container}",
        "Networks" when method is "InspectNetworkAsync" or "DeleteNetworkAsync" => $"Networks.{method.Replace("NetworkAsync", "")} {NameOf((string)args[0]!)}",
        "Networks" when method == "CreateNetworkAsync" => $"Networks.Create {((NetworksCreateParameters)args[0]!).Name}",
        "Networks" => $"Networks.{method}",
        "Containers" when args.Length > 0 && args[0] is string s => $"Containers.{method.Replace("ContainerAsync", "")} {ContainerNameOf(s)}",
        "Containers" when method == "CreateContainerAsync" => $"Containers.Create {((CreateContainerParameters)args[0]!).Name}",
        _ => $"{kind}.{method}",
    };

    private string NameOf(string idOrName) => Networks.Values.FirstOrDefault(n => n.Id == idOrName || n.Name == idOrName)?.Name ?? idOrName;
    private string ContainerNameOf(string idOrName) => Containers.Values.FirstOrDefault(c => c.Id == idOrName || c.Name == idOrName)?.Name ?? idOrName;

    private static Exception NetworkNotFound(string what) => new DockerNetworkNotFoundException(HttpStatusCode.NotFound, $"network {what} not found");
    private static Exception ContainerNotFound(string what) => new DockerContainerNotFoundException(HttpStatusCode.NotFound, $"container {what} not found");

    private FakeNetwork FindNetwork(string idOrName) =>
        Networks.Values.FirstOrDefault(n => n.Id == idOrName || n.Name == idOrName) ?? throw NetworkNotFound(idOrName);

    private FakeContainer FindContainer(string idOrName) =>
        Containers.Values.FirstOrDefault(c => c.Id == idOrName || c.Name == idOrName) ?? throw ContainerNotFound(idOrName);

    private NetworkResponse ToResponse(FakeNetwork n, bool includeContainers) => new()
    {
        ID = n.Id,
        Name = n.Name,
        Driver = n.Driver,
        EnableIPv6 = n.EnableIPv6,
        Internal = n.Internal,
        Options = new Dictionary<string, string>(n.Options),
        Labels = new Dictionary<string, string>(n.Labels),
        IPAM = new IPAM { Config = (n.Subnets ?? [$"172.31.{n.Index}.0/24"]).Select(s => new IPAMConfig { Subnet = s }).ToList() },
        // Like Docker: the list call omits the attached containers, inspect includes them.
        Containers = includeContainers
            ? n.Endpoints.ToDictionary(e => FindContainer(e.Key).Id, e => new EndpointResource { Name = e.Key, IPv4Address = e.Value + "/24" })
            : new Dictionary<string, EndpointResource>(),
    };

    private object? HandleNetworks(string method, object?[] args)
    {
        switch (method)
        {
            case "ListNetworksAsync":
            {
                var filters = ((NetworksListParameters)args[0]!).Filters;
                IEnumerable<FakeNetwork> all = Networks.Values;
                if (filters is not null && filters.TryGetValue("label", out var labelFilter))
                    all = all.Where(n => labelFilter.Keys.All(f => { var kv = f.Split('=', 2); return n.Labels.TryGetValue(kv[0], out var v) && (kv.Length == 1 || v == kv[1]); }));
                if (filters is not null && filters.TryGetValue("name", out var nameFilter))
                    all = all.Where(n => nameFilter.Keys.Any(f => n.Name.Contains(f)));
                return (IList<NetworkResponse>)all.Select(n => ToResponse(n, includeContainers: false)).ToList();
            }
            case "InspectNetworkAsync":
                return ToResponse(FindNetwork((string)args[0]!), includeContainers: true);
            case "CreateNetworkAsync":
            {
                var p = (NetworksCreateParameters)args[0]!;
                if (Networks.ContainsKey(p.Name)) throw new InvalidOperationException($"network with name {p.Name} already exists");
                var bridge = p.Options is not null && p.Options.TryGetValue(TenantNaming.BridgeNameOption, out var b) ? b : null;
                if (bridge is not null && Networks.Values.Any(n => n.Options.GetValueOrDefault(TenantNaming.BridgeNameOption) == bridge))
                    throw new InvalidOperationException($"bridge name {bridge} is already in use");   // Docker/the kernel refuse a duplicate interface name
                var n = AddNetwork(p.Name, new Dictionary<string, string>(p.Options ?? new Dictionary<string, string>()), new Dictionary<string, string>(p.Labels ?? new Dictionary<string, string>()), p.EnableIPv6, p.Internal);
                n.Driver = p.Driver;
                return new NetworksCreateResponse { ID = n.Id };
            }
            case "DeleteNetworkAsync":
            {
                var n = FindNetwork((string)args[0]!);
                if (n.Endpoints.Count > 0) throw new InvalidOperationException($"network {n.Name} has active endpoints");   // Docker refuses
                Networks.Remove(n.Name);
                return null;
            }
            case "ConnectNetworkAsync":
            {
                var n = FindNetwork((string)args[0]!);
                var c = FindContainer(((NetworkConnectParameters)args[1]!).Container);
                if (!n.Endpoints.ContainsKey(c.Name)) n.Endpoints[c.Name] = $"172.31.{n.Index}.{n.NextHost++}";
                return null;
            }
            case "DisconnectNetworkAsync":
            {
                var n = FindNetwork((string)args[0]!);
                n.Endpoints.Remove(((NetworkDisconnectParameters)args[1]!).Container);
                return null;
            }
            default: throw new NotSupportedException($"FakeDocker: INetworkOperations.{method} is not modelled");
        }
    }

    private object? HandleContainers(string method, object?[] args)
    {
        switch (method)
        {
            case "ListContainersAsync":
            {
                var p = (ContainersListParameters)args[0]!;
                IEnumerable<FakeContainer> all = Containers.Values;
                if (p.All != true) all = all.Where(c => c.Running);
                if (p.Filters is not null && p.Filters.TryGetValue("label", out var lf))
                    all = all.Where(c => c.Parameters?.Labels is { } l && lf.Keys.All(f => { var kv = f.Split('=', 2); return l.TryGetValue(kv[0], out var v) && (kv.Length == 1 || v == kv[1]); }));
                var answer = (IList<ContainerListResponse>)all.Select(c => new ContainerListResponse
                {
                    ID = c.Id,
                    ImageID = c.ImageId,
                    Names = ["/" + c.Name],
                    Labels = c.Parameters?.Labels ?? new Dictionary<string, string>(),
                    State = c.Running ? "running" : "exited",
                    NetworkSettings = new SummaryNetworkSettings
                    {
                        Networks = Networks.Values.Where(n => n.Endpoints.ContainsKey(c.Name)).ToDictionary(n => n.Name, n => new EndpointSettings { IPAddress = n.Endpoints[c.Name] }),
                    },
                }).ToList();
                AfterListContainers?.Invoke();   // what happens now is not in the answer
                return answer;
            }
            case "CreateContainerAsync":
            {
                var p = (CreateContainerParameters)args[0]!;
                if (Containers.ContainsKey(p.Name)) throw new InvalidOperationException($"container name {p.Name} is already in use");
                if (!LocalImages.TryGetValue(p.Image ?? "", out var image))
                    throw new DockerImageNotFoundException(HttpStatusCode.NotFound, $"No such image: {p.Image}");   // Docker does not pull on create
                var c = AddContainer(p.Name, running: false);
                c.Parameters = p;
                c.ImageId = image.Id;
                foreach (var destination in image.Volumes)
                {
                    Volumes["anon-" + Guid.NewGuid().ToString("N")] = c.Name;   // an image VOLUME becomes an anonymous volume of the container
                    c.MountDestinations.Add(destination);
                }
                OnCreate?.Invoke(c);
                var warnings = NextCreateWarnings.ToList();
                NextCreateWarnings.Clear();
                return new CreateContainerResponse { ID = c.Id, Warnings = warnings };
            }
            case "StartContainerAsync":
            {
                var c = FindContainer((string)args[0]!);
                c.Running = true;
                var mode = c.Parameters?.HostConfig?.NetworkMode;
                if (mode is not null && Networks.TryGetValue(mode, out var n) && !n.Endpoints.ContainsKey(c.Name))
                    n.Endpoints[c.Name] = $"172.31.{n.Index}.{n.NextHost++}";
                OnStart?.Invoke(c);
                return true;
            }
            case "WaitContainerAsync":
                return WaitBlock is { } wait ? Task.Run(async () => { await wait.WaitAsync((CancellationToken)args[1]!); return new ContainerWaitResponse { StatusCode = 0 }; }) : new ContainerWaitResponse { StatusCode = 0 };
            case "StopContainerAsync":
                FindContainer((string)args[0]!).Running = false;
                return true;
            case "RemoveContainerAsync":
            {
                var c = FindContainer((string)args[0]!);
                foreach (var n in Networks.Values) n.Endpoints.Remove(c.Name);
                Containers.Remove(c.Name);
                // Like Docker: only with the remove-volumes flag are the container's ANONYMOUS volumes removed; named volumes never are.
                if (args.Length > 1 && args[1] is ContainerRemoveParameters { RemoveVolumes: true })
                {
                    RemovedWithVolumes.Add(c.Name);
                    foreach (var v in Volumes.Where(kv => kv.Value == c.Name).Select(kv => kv.Key).ToList()) Volumes.Remove(v);
                }
                return null;
            }
            case "InspectContainerAsync":
            {
                var c = FindContainer((string)args[0]!);
                var networks = Networks.Values.Where(n => n.Endpoints.ContainsKey(c.Name)).ToDictionary(
                    n => n.Name, n => new EndpointSettings { IPAddress = n.Endpoints[c.Name], GlobalIPv6Address = c.GlobalIPv6 ?? "" });
                return new ContainerInspectResponse
                {
                    ID = c.Id,
                    Name = "/" + c.Name,
                    RestartCount = c.RestartCount,
                    State = new ContainerState { Running = c.Running, Status = c.Running ? "running" : "exited" },
                    Image = c.ImageId,
                    Mounts = c.MountDestinations.Select(d => new MountPoint { Destination = d }).ToList(),
                    HostConfig = c.AppliedHostConfig ?? c.Parameters?.HostConfig,
                    Config = new Config { Image = c.Parameters?.Image, Env = c.Parameters?.Env, Labels = c.Parameters?.Labels },
                    NetworkSettings = new NetworkSettings { Networks = networks },
                };
            }
            default: throw new NotSupportedException($"FakeDocker: IContainerOperations.{method} is not modelled");
        }
    }

    private object? HandleImages(string method, object?[] args)
    {
        switch (method)
        {
            case "CreateImageAsync":
            {
                var p = (ImagesCreateParameters)args[0]!;
                var auth = args[1] as AuthConfig;
                var progress = args[2] as IProgress<JSONMessage>;
                var ct = (CancellationToken)args[3]!;
                var canonical = string.IsNullOrEmpty(p.Tag) ? p.FromImage : $"{p.FromImage}@{p.Tag}";
                PullAuths.Add(auth);
                OnPull?.Invoke(canonical);
                if (PullBlock is { } block)
                    return Task.Run(async () => { await block.WaitAsync(ct); lock (Sync) Pull(canonical, auth, progress); }, ct);
                Pull(canonical, auth, progress);
                return null;
            }
            case "ListImagesAsync":
                return (IList<ImagesListResponse>)LocalImages.Values.GroupBy(i => i.Id).Select(g => g.First()).Select(i => new ImagesListResponse
                {
                    ID = i.Id, Size = i.SizeBytes, RepoDigests = (i.RepoDigests ?? [i.Canonical]).ToList(),
                }).ToList();
            case "DeleteImageAsync":
            {
                var name = (string)args[0]!;
                var id = LocalImages.Values.FirstOrDefault(i => i.Id == name || i.Canonical == name)?.Id ?? throw new DockerImageNotFoundException(HttpStatusCode.NotFound, $"No such image: {name}");
                var force = (args[1] as ImageDeleteParameters)?.Force == true;
                if (!force && EngineRefusesInUseImageDelete && Containers.Values.Any(c => c.ImageId == id)) throw new DockerApiException(HttpStatusCode.Conflict, "conflict: unable to delete image (must be forced) - image is being used by a container");
                foreach (var key in LocalImages.Where(kv => kv.Value.Id == id).Select(kv => kv.Key).ToList()) LocalImages.Remove(key);
                return (IList<IDictionary<string, string>>)new List<IDictionary<string, string>>();
            }
            case "InspectImageAsync":
            {
                var name = (string)args[0]!;
                if (!LocalImages.TryGetValue(name, out var image))
                    throw new DockerImageNotFoundException(HttpStatusCode.NotFound, $"No such image: {name}");
                return new ImageInspectResponse
                {
                    ID = image.Id,
                    Size = image.SizeBytes,
                    RepoDigests = image.RepoDigests ?? [image.Canonical],
                    Config = new Config { Volumes = HideImageVolumes ? null : image.Volumes.ToDictionary(v => v, _ => default(EmptyStruct)) },
                };
            }
            default: throw new NotSupportedException($"FakeDocker: IImageOperations.{method} is not modelled");
        }
    }

    private void Pull(string canonical, AuthConfig? auth, IProgress<JSONMessage>? progress)
    {
        if (RegistryLogin is { } login && (auth is null || auth.Username != login.User || auth.Password != login.Secret))
        {
            FailPull(HttpStatusCode.Unauthorized, "unauthorized: authentication required", progress);
            return;
        }
        if (!RegistryImages.TryGetValue(canonical, out var image))
        {
            if (!AutoRegistry) { FailPull(HttpStatusCode.NotFound, $"manifest unknown: {canonical}", progress); return; }
            image = new FakeImage { Canonical = canonical, Id = ImageIdOf(canonical) };
            RegistryImages[canonical] = image;
        }
        LocalImages[canonical] = image;
        progress?.Report(new JSONMessage { Status = $"Status: Downloaded newer image for {canonical}" });
    }

    private void FailPull(HttpStatusCode status, string message, IProgress<JSONMessage>? progress)
    {
        if (PullFailureMode == PullFailure.HttpError) throw new DockerApiException(status, message);
        // Docker answers 200 and puts the failure into the stream.
        progress?.Report(new JSONMessage { Error = new JSONError { Message = message }, ErrorMessage = message });
    }
}
