using System.Text.Json.Nodes;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>A deployment's address is its route and nothing else: a change never touches the container, two deployments never share a host, and what is served survives restarts and updates.</summary>
public sealed class SubdomainRoutingTests
{
    private const string A = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string B = "b1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";

    private static string[] HostsOf(JsonObject? route) => route?["match"]?[0]?["host"]?.AsArray().Select(h => (string)h!).ToArray() ?? [];

    private static string Upstream(Rig rig) => (string)rig.CaddyAdmin.Route(A)!["handle"]![1]!["upstreams"]![0]!["dial"]!;

    [Fact]
    public async Task The_new_address_is_served_next_to_the_old_one_by_the_same_container_and_custom_domains_stay()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await rig.Deployments.SetCustomHostnamesAsync(A, ["www.example.com"], default);
        var container = Upstream(rig);

        Assert.True(await rig.Deployments.SetSubdomainsAsync(A, ["store", "shop"], default));
        Assert.Equal(["store.awid.tech", "shop.awid.tech", "www.example.com"], HostsOf(rig.CaddyAdmin.Route(A)));
        Assert.Equal(container, Upstream(rig));

        await rig.Deployments.SetSubdomainsAsync(A, ["store"], default);   // the transition is over
        Assert.Equal(["store.awid.tech", "www.example.com"], HostsOf(rig.CaddyAdmin.Route(A)));
        Assert.Equal(container, Upstream(rig));
    }

    [Fact]
    public async Task An_address_another_deployment_serves_is_refused_and_both_routes_stay_as_they_were()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await rig.Deployments.StartAsync(Rig.Request(B, "blog"), default);

        await Assert.ThrowsAsync<CaddyClient.HostnameInUseException>(() => rig.Deployments.SetSubdomainsAsync(B, ["shop", "blog"], default));
        Assert.Equal(["shop.awid.tech"], HostsOf(rig.CaddyAdmin.Route(A)));
        Assert.Equal(["blog.awid.tech"], HostsOf(rig.CaddyAdmin.Route(B)));
    }

    [Theory]
    [InlineData("deploy")]
    [InlineData("Shop")]
    [InlineData("a.b")]
    [InlineData("*")]
    public async Task Only_a_valid_free_to_use_name_reaches_a_route(string bad)
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Deployments.SetSubdomainsAsync(A, [bad], default));
        Assert.Equal(["shop.awid.tech"], HostsOf(rig.CaddyAdmin.Route(A)));
    }

    [Fact]
    public async Task A_restart_of_the_runtime_manager_keeps_the_address_and_a_deleted_one_leaves_nothing_behind()
    {
        var first = new Rig();
        await first.Deployments.StartAsync(Rig.Request(A, "shop"), default);
        await first.Deployments.SetSubdomainsAsync(A, ["store", "shop"], default);

        var second = new Rig(docker: first.Docker, caddy: first.CaddyAdmin);
        await second.Reconciler.ReconcileAsync(default);
        Assert.Equal(["store.awid.tech", "shop.awid.tech"], HostsOf(second.CaddyAdmin.Route(A)));

        await second.Deployments.StopAsync(A, default);
        Assert.Empty(second.CaddyAdmin.HostsOf("store.awid.tech"));
        await second.Deployments.StartAsync(Rig.Request(B, "store"), default);
        Assert.Equal(["store.awid.tech"], HostsOf(second.CaddyAdmin.Route(B)));
    }

    private static BuildSpec Spec(params (string Name, string Value)[] secrets) => new()
    {
        Destination = "reg.example.test/0b0e/app:t1", RegistryHost = "reg.example.test", RegistryUsername = "user", RegistryPassword = "push-password-1",
        Secrets = secrets.ToDictionary(s => s.Name, s => s.Value),
    };

    [Theory]
    [InlineData("token is abcd-1234", "token is ***")]
    [InlineData("level=info msg=\"Running: [/bin/sh -c echo abcd-1234]\"", null)]
    [InlineData("level=info msg=\"RUN npm ci\"", "==> RUN npm ci")]
    [InlineData("level=error msg=\"bad \\\"abcd-1234\\\"\"", "error: bad \"***\"")]
    [InlineData("Pushing reg.example.test/0b0e/app:t1", "Pushing 0b0e/app:t1")]
    [InlineData("login reg.example.test with push-password-1", "login AWID managed registry with ***")]
    [InlineData("second line: -----END KEY-----", "second line: ***")]
    public void A_build_log_never_shows_a_secret_or_the_registry(string line, string? shown) =>
        Assert.Equal(shown, ImageBuilder.CleanLogLine(line, Spec(("TOKEN", "abcd-1234"), ("KEY", "-----BEGIN KEY-----\n-----END KEY-----"))));

    [Theory]
    [InlineData("evil.example/0b0e/app:t1")]
    [InlineData("reg.example.test.evil/0b0e/app:t1")]
    [InlineData("reg.example.test/0b0e/app:t1 --privileged")]
    [InlineData("reg.example.test/app:t1")]
    public void A_build_can_only_push_to_the_registry(string destination) => Assert.NotNull(ImageBuilder.SpecProblem(Spec() with { Destination = destination }));

    [Fact]
    public void Build_variable_names_cannot_smuggle_paths_or_options_and_credentials_are_not_printed()
    {
        Assert.Null(ImageBuilder.SpecProblem(Spec(("TOKEN", "x"))));
        Assert.NotNull(ImageBuilder.SpecProblem(Spec(("../../etc/passwd", "x"))));
        Assert.NotNull(ImageBuilder.SpecProblem(Spec() with { Args = new Dictionary<string, string> { ["A=B --x"] = "1" } }));
        Assert.DoesNotContain("push-password-1", Spec(("TOKEN", "abcd-1234")).ToString(), StringComparison.Ordinal);
    }
}
