using System.Net;
using Awid.Runtime;
using Docker.DotNet.Models;

namespace Awid.Tests.Runtime;

/// <summary>
/// The replacement of a running deployment (<see cref="DeploymentService.ReplaceAsync"/>) against the in-memory Docker and Caddy: what stays the same (ID, hostname, route, network),
/// what is rolled back when a step fails (every stage that can fail), and that a replacement, a delete, a second replacement and the health checker can never leave the registry,
/// Docker and Caddy disagreeing. THE invariant, checked by <see cref="AssertConsistent"/> after every outcome that leaves the deployment standing: the registry entry holds the ID of the
/// container Docker really has, its address, and the route points at exactly that address.
/// </summary>
public sealed class ReplaceTests
{
    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    private static readonly string NewDigest = "sha256:" + new string('1', 64);
    private static readonly string OtherDigest = "sha256:" + new string('2', 64);

    private static StartRequest Old(string? id = null, string name = "my-app") => Rig.Request(id ?? Rig.A, name);

    private static StartRequest New(string? id = null, string name = "my-app", string? digest = null, int memoryMb = 384, int port = 9090) =>
        Rig.Request(id ?? Rig.A, name, b => { b.ImageRef = Rig.Image("app2", digest: digest ?? NewDigest); b.MemoryMb = memoryMb; b.Port = port; });

    private static async Task<Rig> RunningAsync(Action<RuntimeOptions>? configure = null, params (string Id, string Name)[] deployments)
    {
        var rig = new Rig(configure);
        foreach (var (id, name) in deployments.Length > 0 ? deployments : [(Rig.A, "my-app")])
        {
            await rig.Deployments.StartAsync(Rig.Request(id, name), default);
            rig.Registry.RecordSuccess(id);   // the first health check passed
        }
        return rig;
    }

    private static int Created(Rig rig) { lock (rig.Docker.Sync) return rig.Docker.Calls.Count(c => c.StartsWith("Containers.Create")); }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), what);
    }

    private static void Enforce(RuntimeOptions o, long memory)
    {
        o.CapacityMode = CapacityMode.Enforced;
        o.Capacity = new CapacityOptions { MaxTenants = 10, MaxTotalMemoryMb = memory, MaxTotalCpuCores = 10, MaxTotalDiskMb = 100_000, MaxImageSizeMb = 100_000, MaxTotalImageStorageMb = 1_000_000 };
    }

    internal static void AssertGone(Rig rig, string id)
    {
        Assert.DoesNotContain(Tenant(id), rig.Docker.Containers.Keys);
        Assert.DoesNotContain(Tenant(id), rig.Docker.Networks.Keys);
        Assert.Null(rig.CaddyAdmin.Route(id));
        Assert.Null(rig.Registry.Get(id));
        Assert.False(rig.Registry.IsStopping(id));
    }

    /// <summary>
    /// The deployment stands, and Docker, the registry and Caddy agree: one running container under its name, which is the one the registry names, at the address the registry holds
    /// and the route points at; one route for the hostname; the entry holds the request <paramref name="expected"/>.
    /// </summary>
    internal static void AssertConsistent(Rig rig, string id, StartRequest expected, string host = "my-app.awid.tech")
    {
        var state = rig.Registry.Get(id) ?? throw new Xunit.Sdk.XunitException($"the registry has no entry for {id}");
        Assert.False(state.Provisioning);
        Assert.Equal(expected.ImageRef, state.StartRequest.ImageRef);
        Assert.Equal((expected.Port, expected.MemoryMb, expected.DeploymentName), (state.StartRequest.Port, state.StartRequest.MemoryMb, state.StartRequest.DeploymentName));

        var container = rig.Docker.Containers[Tenant(id)];
        Assert.True(container.Running);
        Assert.Equal(container.Id, state.ContainerId);                                          // never a container that no longer exists
        Assert.EndsWith(expected.ImageRef[(expected.ImageRef.IndexOf('@') + 1)..], container.Parameters!.Image);   // and it runs what the entry says
        var ip = rig.Docker.Networks[Tenant(id)].Endpoints[Tenant(id)];
        Assert.Equal(ip, state.ContainerIp);
        var route = rig.CaddyAdmin.Route(id) ?? throw new Xunit.Sdk.XunitException($"there is no route for {id}");
        Assert.Contains($"\"{ip}:{expected.Port}\"", route.ToJsonString());
        Assert.Equal([$"deploy-{id}"], rig.CaddyAdmin.HostsOf(host));                           // exactly one route serves the hostname, and it is the deployment's own
        Assert.True(rig.Docker.IsAttached(Tenant(id), Rig.CaddyName));
    }

    // ---- success ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_replacement_swaps_the_container_and_keeps_the_id_the_hostname_the_route_and_the_network()
    {
        var rig = await RunningAsync();
        var oldContainer = rig.Docker.Containers[Tenant(Rig.A)].Id;
        var networkId = rig.Docker.Networks[Tenant(Rig.A)].Id;
        var dockerCalls = rig.Docker.Calls.Count;
        var caddyCalls = rig.CaddyAdmin.Log.Count;

        var response = await rig.Deployments.ReplaceAsync(New(), default);

        Assert.Equal(Rig.A, response.DeploymentId);
        Assert.Equal("https://my-app.awid.tech", response.PublicUrl);
        Assert.NotEqual(oldContainer, response.ContainerId);
        Assert.DoesNotContain(rig.Docker.Containers.Values, c => c.Id == oldContainer);         // the old container is gone
        AssertConsistent(rig, Rig.A, New());
        Assert.Equal(networkId, rig.Docker.Networks[Tenant(Rig.A)].Id);                         // the same network, never recreated
        var docker = rig.Docker.Calls.Skip(dockerCalls).ToList();
        Assert.DoesNotContain(docker, c => c.StartsWith("Networks.Create") || c.StartsWith("Networks.Delete") || c.StartsWith("Networks.Disconnect"));
        var caddy = rig.CaddyAdmin.Log.Skip(caddyCalls).ToList();
        Assert.Contains($"PATCH /id/deploy-{Rig.A}", caddy);                                    // the route is replaced in place, not inserted again
        Assert.DoesNotContain(caddy, c => c.StartsWith("PUT ") || c.StartsWith("DELETE "));
        var state = rig.Registry.Get(Rig.A)!;
        Assert.Equal(DeploymentStatus.Running, state.Status);                                   // the new container passed its health check before the route moved: Running at once
        Assert.Equal(0, state.RestartCount);
        var labels = rig.Docker.Containers[Tenant(Rig.A)].Parameters!.Labels;
        Assert.Equal(("9090", "my-app", Rig.Owner), (labels[ContainerManager.PortLabel], labels[ContainerManager.NameLabel], labels[ContainerManager.OwnerLabel]));
    }

    [Fact]
    public async Task A_replaced_deployment_is_health_checked_and_stays_Running()
    {
        var rig = await RunningAsync();
        await rig.Deployments.ReplaceAsync(New(), default);
        Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);               // the replacement's own probe took it to Running

        await rig.Health.RunOnceAsync(default);

        Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);
        var ip = rig.Registry.Get(Rig.A)!.ContainerIp;
        Assert.Equal(2, rig.Probe.Probed.Count);                                                // the replacement's probe, then the health checker's
        Assert.All(rig.Probe.Probed, probed => Assert.Equal(ip, probed));                       // both at the NEW address
    }

    [Fact]
    public async Task A_replacement_of_a_deployment_that_keeps_crashing_replaces_it_too()
    {
        var rig = await RunningAsync();
        rig.Registry.SetStatus(Rig.A, DeploymentStatus.Failed, "it crashed");

        await rig.Deployments.ReplaceAsync(New(), default);

        AssertConsistent(rig, Rig.A, New());
        Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);
    }

    // ---- refusals: nothing is touched --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("unknown")]
    [InlineData("stopping")]
    [InlineData("deleted")]
    [InlineData("another name")]
    [InlineData("another owner")]
    public async Task A_replacement_that_is_not_possible_is_refused_and_touches_nothing(string why)
    {
        var rig = await RunningAsync();
        var request = New();
        Type expected;
        switch (why)
        {
            case "unknown": request = New(Rig.B); expected = typeof(DeploymentNotFoundException); break;
            case "stopping": rig.Registry.BeginStopping(Rig.A); expected = typeof(DeploymentStoppingException); break;
            case "deleted": await rig.Deployments.StopAsync(Rig.A, default); expected = typeof(DeploymentDeletedException); break;
            case "another name": request = New(name: "renamed"); expected = typeof(InvalidStartRequestException); break;
            default: request = Rig.Request(Rig.A, "my-app", b => { b.OwnerId = "22222222-2222-2222-2222-222222222222"; b.ImageRef = Rig.Image(owner: "22222222-2222-2222-2222-222222222222"); }); expected = typeof(InvalidStartRequestException); break;
        }

        var before = rig.Mutations.Count();
        var caddyBefore = rig.CaddyAdmin.Log.Count;
        var oldContainer = rig.Docker.Containers.GetValueOrDefault(Tenant(Rig.A))?.Id;
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => rig.Deployments.ReplaceAsync(request, default));

        Assert.IsType(expected, ex);
        Assert.Equal(before, rig.Mutations.Count());                                            // not one Docker mutation
        Assert.DoesNotContain(rig.CaddyAdmin.Log.Skip(caddyBefore), l => l.StartsWith("PUT ") || l.StartsWith("DELETE ") || l.StartsWith("PATCH "));
        if (why is "another name" or "another owner")
        {
            Assert.Equal(oldContainer, rig.Docker.Containers[Tenant(Rig.A)].Id);
            AssertConsistent(rig, Rig.A, Old());
        }
    }

    [Fact]
    public async Task A_replacement_of_a_deployment_whose_first_start_is_still_in_flight_waits_for_it_and_then_replaces_the_result()
    {
        var rig = await RunningAsync();
        var release = new TaskCompletionSource();
        rig.Docker.PullBlock = release.Task;
        var start = rig.Deployments.StartAsync(Rig.Request(Rig.B, "other-app"), default);
        await Eventually(() => rig.Docker.PullAuths.Count == 2, "the second start never reached its pull");

        var replace = rig.Deployments.ReplaceAsync(New(Rig.B, "other-app"), default);
        await Task.Delay(50);
        Assert.False(replace.IsCompleted);                                                      // it queues behind the start: the registry never shows it a half-made deployment

        release.SetResult();
        await start;
        rig.Docker.PullBlock = null;
        await replace;

        AssertConsistent(rig, Rig.B, New(Rig.B, "other-app"), host: "other-app.awid.tech");
    }

    [Fact]
    public async Task A_placeholder_entry_found_under_the_lock_is_refused_not_replaced()
    {
        // Defence in depth: a start holds the lock for its whole duration, so this cannot happen today; if it ever did, replacing a half-made deployment must not be attempted.
        var rig = await RunningAsync();
        rig.Registry.BeginProvisioning(Rig.Request(Rig.B, "other-app"));
        var mutations = rig.Mutations.Count();

        await Assert.ThrowsAsync<DeploymentNotReplaceableException>(() => rig.Deployments.ReplaceAsync(New(Rig.B, "other-app"), default));

        Assert.Equal(mutations, rig.Mutations.Count());
    }

    // ---- failure at every stage: the previous deployment comes back ------------------------------------------------------------------

    public static TheoryData<string, bool, Type> Failures => new()
    {
        // stage, whether the previous container was never touched, the failure the attempt reports
        { "firewall-closed", true, typeof(FirewallNotVerifiedException) },
        { "image-cannot-be-pulled", true, typeof(ImagePullException) },
        { "image-declares-a-volume", true, typeof(ImagePolicyException) },
        { "container-cannot-be-created", false, typeof(InvalidOperationException) },
        { "docker-does-not-apply-the-limits", false, typeof(AppliedConfigurationException) },
        { "container-cannot-be-started", false, typeof(InvalidOperationException) },
        { "route-cannot-be-replaced", false, typeof(InvalidOperationException) },
    };

    private static void Inject(Rig rig, string stage)
    {
        switch (stage)
        {
            case "firewall-closed": rig.Gate.Ok = false; break;
            case "image-cannot-be-pulled": rig.Docker.AutoRegistry = false; break;   // the old image is known to the registry, the new one is not
            case "image-declares-a-volume": rig.Docker.AddRegistryImage(Rig.Image("app2", digest: NewDigest), "/data"); break;
            case "container-cannot-be-created": rig.Docker.Faults["CreateContainerAsync"] = new InvalidOperationException("injected: create failed"); break;
            case "container-cannot-be-started": rig.Docker.Faults["StartContainerAsync"] = new InvalidOperationException("injected: start failed"); break;
            case "docker-does-not-apply-the-limits":
                rig.Docker.OnCreate = c =>
                {
                    if (c.Parameters!.Image!.EndsWith(NewDigest, StringComparison.Ordinal)) c.AppliedHostConfig = new HostConfig { Memory = 1 };   // only the NEW container is mis-applied
                };
                break;
            case "route-cannot-be-replaced":
            {
                var fired = false;
                rig.CaddyAdmin.Interceptor = r =>
                {
                    if (fired || r.Method != HttpMethod.Patch) return null;
                    fired = true;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                };
                break;
            }
            default: throw new ArgumentOutOfRangeException(nameof(stage));
        }
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_replacement_that_fails_at_any_stage_leaves_the_previous_configuration_running_registered_and_routed(string stage, bool untouched, Type failure)
    {
        var rig = await RunningAsync();
        var oldContainer = rig.Docker.Containers[Tenant(Rig.A)].Id;
        var networkId = rig.Docker.Networks[Tenant(Rig.A)].Id;
        var creates = Created(rig);
        var dockerCalls = rig.Docker.Calls.Count;
        Inject(rig, stage);

        var ex = await Assert.ThrowsAsync<ReplaceFailedException>(() => rig.Deployments.ReplaceAsync(New(), default));

        Assert.True(ex.RolledBack, $"not rolled back: {ex.RestoreProblem}");
        Assert.IsType(failure, ex.InnerException);                                              // the caller learns WHY it failed
        rig.Gate.Ok = true;
        AssertConsistent(rig, Rig.A, Old());                                                    // the previous configuration, on a container that exists
        Assert.Equal(networkId, rig.Docker.Networks[Tenant(Rig.A)].Id);
        Assert.DoesNotContain(rig.Docker.Calls.Skip(dockerCalls), c => c.StartsWith("Networks.Create") || c.StartsWith("Networks.Delete"));   // the network is never torn down by a failed replacement
        if (untouched)
        {
            Assert.Equal(oldContainer, rig.Docker.Containers[Tenant(Rig.A)].Id);               // the very same container kept running
            Assert.Equal(creates, Created(rig));
            Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);          // and its health state was not disturbed
        }
        else
        {
            Assert.NotEqual(oldContainer, rig.Docker.Containers[Tenant(Rig.A)].Id);            // a new container from the previous request ...
            Assert.Equal(DeploymentStatus.Starting, rig.Registry.Get(Rig.A)!.Status);          // ... which the health checker takes to Running
        }

        // And the deployment is fully usable afterwards: a replacement that works goes through.
        rig.Docker.OnCreate = null;
        rig.Docker.AutoRegistry = true;
        rig.CaddyAdmin.Interceptor = null;
        await rig.Deployments.ReplaceAsync(New(digest: OtherDigest), default);
        AssertConsistent(rig, Rig.A, New(digest: OtherDigest));
    }

    [Fact]
    public async Task When_the_previous_container_cannot_be_restored_either_the_deployment_is_recorded_without_a_container_and_the_health_checker_brings_it_back()
    {
        var rig = await RunningAsync();
        rig.Docker.Faults["CreateContainerAsync"] = new InvalidOperationException("injected: create keeps failing");
        rig.Docker.FaultsAreSticky = true;

        var ex = await Assert.ThrowsAsync<ReplaceFailedException>(() => rig.Deployments.ReplaceAsync(New(), default));

        Assert.False(ex.RolledBack);
        Assert.NotNull(ex.RestoreProblem);
        var state = rig.Registry.Get(Rig.A)!;
        Assert.Equal(DeploymentStatus.Failed, state.Status);
        Assert.False(state.Provisioning);
        Assert.Equal(("", ""), (state.ContainerId, state.ContainerIp));                        // it names no container: there is none
        Assert.Equal(Old().ImageRef, state.StartRequest.ImageRef);                              // and what it will try to bring back is the PREVIOUS configuration
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
        Assert.Contains(Tenant(Rig.A), rig.Docker.Networks.Keys);                               // the network is kept
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));                                               // nothing is routed to an address that is gone

        // Docker recovers; the health checker finds a deployment without a container unhealthy and restarts it from the entry.
        rig.Docker.FaultsAreSticky = false;
        rig.Docker.Faults.Clear();
        await rig.Health.RunOnceAsync(default);

        AssertConsistent(rig, Rig.A, Old());
        Assert.Equal(DeploymentStatus.Starting, rig.Registry.Get(Rig.A)!.Status);
        Assert.Empty(rig.Probe.Probed);                                                         // nothing was probed: there was no address
    }

    [Fact]
    public async Task A_failed_restoration_that_keeps_failing_ends_in_CrashLooping_like_any_restart_and_never_in_an_inconsistent_entry()
    {
        var rig = await RunningAsync(o => o.RestartFailuresBeforeCrashLoop = 3);
        rig.Docker.Faults["CreateContainerAsync"] = new InvalidOperationException("injected");
        rig.Docker.FaultsAreSticky = true;
        await Assert.ThrowsAsync<ReplaceFailedException>(() => rig.Deployments.ReplaceAsync(New(), default));

        for (var i = 0; i < 5; i++) await rig.Health.RunOnceAsync(default);

        var state = rig.Registry.Get(Rig.A)!;
        Assert.Equal(DeploymentStatus.CrashLooping, state.Status);                              // bounded: it stops trying and waits for the operator
        Assert.Equal("", state.ContainerId);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task A_delete_removes_a_deployment_recorded_without_a_container()
    {
        var rig = await RunningAsync();
        rig.Docker.Faults["CreateContainerAsync"] = new InvalidOperationException("injected");
        rig.Docker.FaultsAreSticky = true;
        await Assert.ThrowsAsync<ReplaceFailedException>(() => rig.Deployments.ReplaceAsync(New(), default));

        await rig.Deployments.StopAsync(Rig.A, default);

        AssertGone(rig, Rig.A);
    }

    // ---- the caller goes away ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_caller_that_goes_away_while_the_image_is_pulled_changes_nothing()
    {
        var rig = await RunningAsync();
        var oldContainer = rig.Docker.Containers[Tenant(Rig.A)].Id;
        var release = new TaskCompletionSource();
        rig.Docker.PullBlock = release.Task;
        using var cts = new CancellationTokenSource();
        var replace = rig.Deployments.ReplaceAsync(New(), cts.Token);
        await Eventually(() => rig.Docker.PullAuths.Count == 2, "the replacement never reached the pull");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replace);
        Assert.Equal(oldContainer, rig.Docker.Containers[Tenant(Rig.A)].Id);                    // the old container never stopped serving
        AssertConsistent(rig, Rig.A, Old());
        Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);
    }

    [Fact]
    public async Task A_caller_that_goes_away_after_the_old_container_was_removed_still_gets_the_previous_container_back()
    {
        var rig = await RunningAsync();
        using var cts = new CancellationTokenSource();
        // Cancelled right after the NEW container is created: the old one is already gone, the route is not replaced yet.
        rig.Docker.OnCreate = c => { if (c.Parameters!.Image!.EndsWith(NewDigest, StringComparison.Ordinal)) cts.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Deployments.ReplaceAsync(New(), cts.Token));

        AssertConsistent(rig, Rig.A, Old());                                                    // restored although the caller is gone
        Assert.Equal(DeploymentStatus.Starting, rig.Registry.Get(Rig.A)!.Status);
        Assert.Equal(1, rig.Docker.Containers.Keys.Count(k => k == Tenant(Rig.A)));
    }

    // ---- replacement racing deletion ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_delete_during_the_image_pull_cancels_the_replacement_and_wins()
    {
        var rig = await RunningAsync();
        var release = new TaskCompletionSource();
        rig.Docker.PullBlock = release.Task;
        var replace = rig.Deployments.ReplaceAsync(New(), default);
        await Eventually(() => rig.Docker.PullAuths.Count == 2, "the replacement never reached the pull");

        await rig.Deployments.StopAsync(Rig.A, default);                                        // cancels the pull instead of waiting behind it

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replace);
        AssertGone(rig, Rig.A);
        Assert.Equal(1, Created(rig));                                                          // the replacement never created a container
    }

    [Fact]
    public async Task A_delete_after_the_old_container_was_removed_wins_and_nothing_is_restored_or_left_behind()
    {
        var rig = await RunningAsync();
        var entered = false;
        var release = new TaskCompletionSource();
        // The removal of the old container has taken effect but its answer is held: Docker shows neither the old nor the new container.
        rig.Docker.AnswerGates["RemoveContainerAsync"] = () => { entered = true; return release.Task; };
        var replace = rig.Deployments.ReplaceAsync(New(), default);
        await Eventually(() => entered, "the replacement never reached the removal of the old container");

        var delete = rig.Deployments.StopAsync(Rig.A, default);                                 // cancels the attempt, then waits for the lock
        release.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replace);
        await delete;
        AssertGone(rig, Rig.A);                                                                 // nothing the replacement created survived the delete
        Assert.True(Created(rig) <= 2, "the previous container must not be restored for a deployment that is being deleted (one create for the start, at most one for the attempt)");
    }

    [Fact]
    public async Task A_delete_that_finished_first_makes_the_replacement_a_refusal_not_a_resurrection()
    {
        var rig = await RunningAsync();
        await rig.Deployments.StopAsync(Rig.A, default);

        await Assert.ThrowsAsync<DeploymentDeletedException>(() => rig.Deployments.ReplaceAsync(New(), default));

        AssertGone(rig, Rig.A);
        Assert.Equal(1, Created(rig));
    }

    [Fact]
    public async Task Replacements_racing_deletes_at_every_offset_always_end_with_the_deployment_gone_or_consistent_and_never_half_there()
    {
        for (var i = 0; i < 14; i++)
        {
            var rig = await RunningAsync();
            rig.Docker.Latency = TimeSpan.FromMilliseconds(1 + i % 3);   // every Docker call answers later than it took effect, so the two operations interleave
            var replace = Task.Run(async () =>
            {
                try { await rig.Deployments.ReplaceAsync(New(), default); }
                catch (Exception ex) when (ex is OperationCanceledException or ReplaceFailedException or DeploymentDeletedException or DeploymentStoppingException) { }
            });
            await Task.Delay(i * 2);

            var delete = rig.Deployments.StopAsync(Rig.A, default);
            await Task.WhenAll(replace, delete);

            AssertGone(rig, Rig.A);   // a delete always wins: whatever order they ran in, nothing is left
        }
    }

    // ---- concurrent replacements, and the health checker ------------------------------------------------------------------------------

    [Fact]
    public async Task Two_concurrent_replacements_run_one_after_the_other_and_end_consistent_with_exactly_one_container()
    {
        var rig = await RunningAsync();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(2);

        var results = await Task.WhenAll(
            rig.Deployments.ReplaceAsync(New(digest: NewDigest), default),
            rig.Deployments.ReplaceAsync(New(digest: OtherDigest), default));

        Assert.All(results, r => Assert.Equal(Rig.A, r.DeploymentId));
        Assert.Equal(3, Created(rig));                                                          // the start and the two replacements: one container each, never two at once
        var final = rig.Registry.Get(Rig.A)!.StartRequest;
        Assert.Contains(final.ImageRef, new[] { New(digest: NewDigest).ImageRef, New(digest: OtherDigest).ImageRef });
        AssertConsistent(rig, Rig.A, final);                                                    // the winner is the LAST one that ran, and everything agrees on it
        Assert.Single(rig.Docker.Containers.Keys, k => k == Tenant(Rig.A));
    }

    [Fact]
    public async Task The_health_checker_and_a_restart_leave_a_deployment_alone_while_it_is_being_replaced()
    {
        var rig = await RunningAsync();
        rig.Probe.AllUnhealthy = true;
        var release = new TaskCompletionSource();
        rig.Docker.PullBlock = release.Task;
        var replace = rig.Deployments.ReplaceAsync(New(), default);
        await Eventually(() => rig.Docker.PullAuths.Count == 2, "the replacement never reached the pull");

        await rig.Health.RunOnceAsync(default);                                                 // the placeholder is not monitored
        var restart = await rig.Deployments.TryRestartAsync(Rig.A, default);                    // and the lock is held

        Assert.Equal(RestartOutcome.Busy, restart);
        Assert.Empty(rig.Probe.Probed);
        rig.Probe.AllUnhealthy = false;                                                         // from here the replacement's own health gate must pass
        release.SetResult();
        await replace;
        Assert.Equal(0, rig.Registry.Get(Rig.A)!.RestartCount);
        Assert.Equal(2, Created(rig));                                                          // no restart created a third container
        AssertConsistent(rig, Rig.A, New());
    }

    [Fact]
    public async Task A_start_of_the_same_deployment_during_a_replacement_is_refused_afterwards_not_run_twice()
    {
        var rig = await RunningAsync();
        rig.Docker.Latency = TimeSpan.FromMilliseconds(2);
        var replace = rig.Deployments.ReplaceAsync(New(), default);
        var start = rig.Deployments.StartAsync(Old(), default);

        await replace;
        await Assert.ThrowsAsync<DeploymentExistsException>(() => start);

        Assert.Equal(2, Created(rig));
        AssertConsistent(rig, Rig.A, New());
    }

    [Fact]
    public void A_deployment_recorded_without_a_container_ignores_state_changes_while_it_is_being_deleted()
    {
        var registry = new DeploymentRegistry();
        registry.BeginStopping(Rig.A);

        registry.MarkFailedWithoutContainer(Rig.A, Old(), "x", 0);

        Assert.Null(registry.Get(Rig.A));                                                       // the tombstone wins: nothing is registered for a deployment being deleted
    }

    // ---- capacity ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_replacement_is_judged_on_the_new_limits_without_counting_the_old_container_twice()
    {
        var rig = await RunningAsync(o => Enforce(o, memory: 512), (Rig.A, "my-app"), (Rig.B, "other-app"));   // two 256 MB tenants fill the VM exactly

        await rig.Deployments.ReplaceAsync(New(memoryMb: 256), default);                        // same size: 256 (B) + 256 (new) = 512, not 768

        AssertConsistent(rig, Rig.A, New(memoryMb: 256));
    }

    [Fact]
    public async Task A_replacement_that_does_not_fit_is_refused_before_anything_is_touched()
    {
        var rig = await RunningAsync(o => Enforce(o, memory: 512), (Rig.A, "my-app"), (Rig.B, "other-app"));
        var oldContainer = rig.Docker.Containers[Tenant(Rig.A)].Id;
        var mutations = rig.Mutations.Count();

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.ReplaceAsync(New(memoryMb: 384), default));   // 256 + 384 > 512

        Assert.Contains("memory", ex.Message);
        Assert.Equal(mutations, rig.Mutations.Count());
        Assert.Equal(oldContainer, rig.Docker.Containers[Tenant(Rig.A)].Id);
        AssertConsistent(rig, Rig.A, Old());
        Assert.Equal(DeploymentStatus.Running, rig.Registry.Get(Rig.A)!.Status);
    }

    [Fact]
    public async Task While_the_old_container_is_gone_the_replacement_keeps_the_room_of_the_larger_of_old_and_new_for_a_possible_rollback()
    {
        var rig = await RunningAsync(o => Enforce(o, memory: 700), (Rig.A, "my-app"), (Rig.B, "other-app"));   // A 256 and B 256 are running
        var entered = false;
        var release = new TaskCompletionSource();
        rig.Docker.AnswerGates["RemoveContainerAsync"] = () => { entered = true; return release.Task; };
        var replace = rig.Deployments.ReplaceAsync(New(memoryMb: 128), default);               // shrinks A to 128
        await Eventually(() => entered, "the replacement never reached the removal of the old container");

        // Docker shows only B now. A newcomer of 256 would fit beside B and the NEW 128 (640), but not beside the room a rollback of A needs (256): 768 > 700.
        var refused = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.C, "third-app"), default));
        Assert.Contains("memory", refused.Message);

        release.SetResult();
        await replace;
        await rig.Deployments.StartAsync(Rig.Request(Rig.C, "third-app"), default);            // A really is 128 now: 128 + 256 + 256 = 640 fits, and the room was released
        AssertConsistent(rig, Rig.A, New(memoryMb: 128));
    }

    [Fact]
    public async Task The_reserved_room_is_released_even_when_the_replacement_and_its_restoration_both_fail()
    {
        var rig = await RunningAsync(o => Enforce(o, memory: 500));
        rig.Docker.Faults["CreateContainerAsync"] = new InvalidOperationException("injected");
        rig.Docker.FaultsAreSticky = true;
        await Assert.ThrowsAsync<ReplaceFailedException>(() => rig.Deployments.ReplaceAsync(New(memoryMb: 384), default));   // reserved 384 while it ran; A has no container now
        rig.Docker.FaultsAreSticky = false;
        rig.Docker.Faults.Clear();

        // Had the 384 leaked, 400 + 384 > 500 and this would be refused.
        await rig.Deployments.StartAsync(Rig.Request(Rig.B, "other-app", b => b.MemoryMb = 400), default);

        Assert.Contains(Tenant(Rig.B), rig.Docker.Containers.Keys);
    }
}
