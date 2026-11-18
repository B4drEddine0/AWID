using System.Net;
using System.Text.Json;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>
/// N6: every path that EXPOSES a tenant (joining Caddy to its network, writing its route) reads the CURRENT firewall verdict immediately before it
/// does so and fails closed. The check lives in the two exposure primitives themselves, so start, restart and reconciler all have it, and a path added
/// later cannot forget it. Removals and teardown are never gated.
/// </summary>
public sealed class ExposureGateTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    // ---- the primitives -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_route_is_not_written_while_the_verdict_is_not_good()
    {
        var rig = new Rig();
        rig.Gate.Ok = false;

        await Assert.ThrowsAsync<FirewallNotVerifiedException>(() => rig.Caddy.UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default));

        Assert.DoesNotContain(rig.CaddyAdmin.Log, l => l.StartsWith("PUT") || l.StartsWith("PATCH"));   // not a single write reached Caddy
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task Caddy_is_not_attached_to_a_tenant_network_while_the_verdict_is_not_good()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        rig.Gate.Ok = false;

        await Assert.ThrowsAsync<FirewallNotVerifiedException>(() => rig.Networks.AttachCaddyAsync(Rig.A, default));

        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Networks.Connect"));
        Assert.False(rig.Docker.IsAttached(Tenant(Rig.A), Rig.CaddyName));
    }

    [Fact]
    public async Task Each_exposure_reads_the_verdict_at_that_moment()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        rig.Gate.Script.Enqueue(true);    // good for the attach ...
        rig.Gate.Script.Enqueue(false);   // ... gone again by the route

        await rig.Networks.AttachCaddyAsync(Rig.A, default);
        await Assert.ThrowsAsync<FirewallNotVerifiedException>(() => rig.Caddy.UpsertRouteAsync(Rig.A, "my-app", "172.31.2.5", 8080, default));

        Assert.Equal(2, rig.Gate.Checks);
    }

    [Fact]
    public async Task Removals_and_teardown_are_never_gated()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        rig.Gate.Ok = false;

        await rig.Deployments.StopAsync(Rig.A, default);   // a closed firewall must never stop a tenant from being removed

        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task An_attach_that_changes_nothing_because_caddy_is_already_there_exposes_nothing_and_needs_no_verdict()
    {
        var rig = new Rig();
        await rig.Networks.EnsureNetworkAsync(Rig.A, default);
        await rig.Networks.AttachCaddyAsync(Rig.A, default);
        rig.Gate.Ok = false;

        await rig.Networks.AttachCaddyAsync(Rig.A, default);   // no-op

        Assert.Equal(1, rig.Docker.Calls.Count(c => c.StartsWith("Networks.Connect")));
    }

    // ---- a verdict that expires during a long image pull ------------------------------------------------------------------------------

    /// <summary>A REAL <see cref="FirewallVerifier"/> over a status file the test writes, with a clock the test moves.</summary>
    private sealed class RealGate : IDisposable
    {
        private static readonly string V4 = new('1', 64);
        private static readonly string V6 = new('2', 64);
        private const string Boot = "3c0d7a9e-0000-4000-8000-000000000001";

        private readonly string _dir = Directory.CreateTempSubdirectory("awid-gate-").FullName;
        public ClockHandle Clock { get; } = new(new DateTimeOffset(2026, 11, 16, 15, 0, 0, TimeSpan.Zero));
        public FirewallVerifier Verifier { get; }
        public string Status => Path.Combine(_dir, "status.json");

        public RealGate()
        {
            File.WriteAllText(Path.Combine(_dir, "boot_id"), Boot);
            var options = new RuntimeOptions { FirewallStatusFile = Status, BootIdPath = Path.Combine(_dir, "boot_id"), FirewallExpectedV4Sha256 = V4, FirewallExpectedV6Sha256 = V6 };
            Verifier = new FirewallVerifier(Options.Create(options), NullLogger<FirewallVerifier>.Instance, Clock);
            Write(ok: true);
        }

        /// <summary>What the root-owned verifier writes at the current time.</summary>
        public void Write(bool ok) => File.WriteAllText(Status, JsonSerializer.Serialize(new FirewallStatus
        {
            Schema = 1, Ok = ok, GeneratedAt = Clock.GetUtcNow(), BootId = Boot, V4FileSha256 = V4, V6FileSha256 = V6,
            V4ChainSha256 = new string('a', 64), V6ChainSha256 = new string('b', 64), HostInput = true, XtPhysdev = "loaded", BrNetfilter = "loaded",
            Failures = ok ? [] : ["verification failed"],
        }));

        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }
    }

    private sealed class ClockHandle(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task A_verdict_that_expires_during_the_image_pull_publishes_nothing_and_the_start_cleans_up()
    {
        using var gate = new RealGate();
        var rig = new Rig(docker: null, caddy: null, gate: gate.Verifier);
        rig.Docker.OnPull = _ => gate.Clock.Advance(TimeSpan.FromMinutes(3));   // the pull takes minutes; the verifier's record is only valid for 90 seconds

        var ex = await Assert.ThrowsAsync<FirewallNotVerifiedException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("stale", ex.Message);
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Networks.Connect"));         // Caddy never joined the network
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));                                                // no route
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);                       // and the container that was created is removed
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
        Assert.Null(rig.Registry.Get(Rig.A));
    }

    [Fact]
    public async Task The_same_start_succeeds_when_the_verdict_stays_current_through_the_pull()
    {
        using var gate = new RealGate();
        var rig = new Rig(docker: null, caddy: null, gate: gate.Verifier);
        rig.Docker.OnPull = _ => { gate.Clock.Advance(TimeSpan.FromSeconds(60)); gate.Write(ok: true); };   // the verifier's timer ran meanwhile

        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);

        Assert.NotNull(rig.CaddyAdmin.Route(Rig.A));
    }

    [Fact]
    public async Task A_verifier_that_reports_failure_during_the_pull_stops_the_exposure()
    {
        using var gate = new RealGate();
        var rig = new Rig(docker: null, caddy: null, gate: gate.Verifier);
        rig.Docker.OnPull = _ => { gate.Clock.Advance(TimeSpan.FromSeconds(30)); gate.Write(ok: false); };

        var ex = await Assert.ThrowsAsync<FirewallNotVerifiedException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("verifier reported", ex.Message);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
    }

    // ---- the verdict closing at the other points of the start -------------------------------------------------------------------------

    [Fact]
    public async Task The_verdict_closing_after_the_container_started_but_before_caddy_attached_removes_the_container()
    {
        var rig = new Rig();
        rig.Gate.Script.Enqueue(true);    // the early check
        rig.Gate.Script.Enqueue(false);   // the attach

        await Assert.ThrowsAsync<FirewallNotVerifiedException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
        Assert.Null(rig.Registry.Get(Rig.A));
    }

    [Fact]
    public async Task The_verdict_closing_between_the_attach_and_the_route_removes_the_unrouted_container_and_its_attachment()
    {
        var rig = new Rig();
        rig.Gate.Script.Enqueue(true);    // early check
        rig.Gate.Script.Enqueue(true);    // attach
        rig.Gate.Script.Enqueue(false);   // route

        await Assert.ThrowsAsync<FirewallNotVerifiedException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);   // (which also detached Caddy)
        Assert.Null(rig.Registry.Get(Rig.A));
    }

    [Fact]
    public async Task A_restart_whose_verdict_closes_at_the_exposure_is_not_counted_and_leaves_no_stray_container()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        rig.Registry.RecordSuccess(Rig.A);
        rig.Probe.AllUnhealthy = true;
        rig.Gate.Script.Enqueue(true);    // TryRestart's own check
        rig.Gate.Script.Enqueue(true);    // the early check inside the container manager
        rig.Gate.Script.Enqueue(false);   // the route

        var outcome = await rig.Deployments.TryRestartAsync(Rig.A, default);

        Assert.Equal(RestartOutcome.GateClosed, outcome);
        Assert.Equal(0, rig.Registry.Get(Rig.A)!.RestartCount);                       // an attempt that did not really happen is not counted
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);             // nothing is left running unrouted
    }

    [Fact]
    public async Task The_reconciler_does_not_re_expose_a_tenant_when_the_verdict_closes_during_its_round()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        rig.CaddyAdmin.Restart();                                                     // Caddy lost its routes
        foreach (var n in rig.Docker.Networks.Values.Where(n => n.Name.StartsWith("deploy-"))) n.Endpoints.Remove(Rig.CaddyName);   // and its attachment
        var restarted = new Rig(docker: rig.Docker, caddy: rig.CaddyAdmin);
        restarted.Gate.Script.Enqueue(true);                                          // the round's own check: good ...
        restarted.Gate.Ok = false;                                                    // ... and gone before the first exposure

        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Empty(report.Reattached);
        Assert.Empty(report.RoutesUpserted);
        Assert.Null(restarted.CaddyAdmin.Route(Rig.A));
        Assert.False(restarted.Docker.IsAttached(Tenant(Rig.A), Rig.CaddyName));
        Assert.Contains(report.Problems, p => p.Contains("not verified"));
    }

    [Fact]
    public async Task The_reconciler_exposes_again_once_the_verdict_is_back()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        rig.CaddyAdmin.Restart();
        var restarted = new Rig(docker: rig.Docker, caddy: rig.CaddyAdmin);
        restarted.Gate.Ok = false;
        await restarted.Reconciler.ReconcileAsync(default);
        Assert.Null(restarted.CaddyAdmin.Route(Rig.A));

        restarted.Gate.Ok = true;
        var report = await restarted.Reconciler.ReconcileAsync(default);

        Assert.Equal([Rig.A], report.RoutesUpserted);
    }

    // ---- no other way to expose ------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_two_exposure_primitives_check_the_verdict_before_they_write_and_nothing_else_writes_a_route_or_attaches_caddy()
    {
        var caddy = RepoSource.Code("Awid.Runtime/CaddyClient.cs");
        var network = RepoSource.Code("Awid.Runtime/NetworkManager.cs");
        Assert.True(caddy.IndexOf("gate.CheckAsync", StringComparison.Ordinal) is var cg and > 0 && cg < caddy.IndexOf("PatchAsJsonAsync", StringComparison.Ordinal));
        Assert.True(caddy.IndexOf("gate.CheckAsync", StringComparison.Ordinal) < caddy.IndexOf("PutAsJsonAsync", StringComparison.Ordinal));
        Assert.True(network.IndexOf("gate.CheckAsync", StringComparison.Ordinal) is var ng and > 0 && ng < network.IndexOf("ConnectNetworkAsync", StringComparison.Ordinal));

        // The only places in the Runtime Manager that write to Caddy's route list or connect a network: those two methods.
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(RepoSource.Path("Awid.Runtime/CaddyClient.cs"))!, "*.cs"))
        {
            var code = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            if (name != "CaddyClient.cs") { Assert.DoesNotContain("PatchAsJsonAsync", code); Assert.DoesNotContain("PutAsJsonAsync", code); }
            if (name != "NetworkManager.cs") Assert.DoesNotContain("ConnectNetworkAsync", code.Replace("DisconnectNetworkAsync", ""));
        }

        // Every caller of the primitives is a path that was exercised above: start, restart and the reconciler.
        var callers = Directory.GetFiles(Path.GetDirectoryName(RepoSource.Path("Awid.Runtime/CaddyClient.cs"))!, "*.cs")
            .Where(f => { var t = File.ReadAllText(f); return t.Contains(".UpsertRouteAsync(") || t.Contains(".AttachCaddyAsync("); })
            .Select(Path.GetFileName).OrderBy(n => n).ToArray();
        Assert.Equal(["ContainerManager.cs", "DeploymentService.cs", "RuntimeReconciler.cs"], callers);
    }

    [Fact]
    public void The_ungated_network_reconciliation_that_could_attach_caddy_no_longer_exists()
    {
        Assert.DoesNotContain("ReconcileNetworksAsync", RepoSource.Code("Awid.Runtime/ContainerManager.cs"));
        Assert.DoesNotContain("public async Task<NetworkReconcileReport>", RepoSource.Code("Awid.Runtime/NetworkManager.cs"));
    }
}
