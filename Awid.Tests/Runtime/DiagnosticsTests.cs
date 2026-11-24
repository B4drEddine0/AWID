using System.Net;
using System.Text.Json;
using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>Stage 1.5 (monitoring): the diagnostics an operator or an alert reads. Counts, reserved capacity, the firewall verdict and the last reconciliation; never configuration, environment or credentials.</summary>
public sealed class DiagnosticsTests
{
    [Fact]
    public async Task An_empty_runtime_manager_reports_zero_and_its_firewall_verdict()
    {
        var rig = new Rig();

        var d = await rig.Diagnostics.BuildAsync(default);

        Assert.Equal((0, true, 0L, 0.0, 0L, 0L), (d.Deployments, d.FirewallOk, d.ReservedMemoryMb, d.ReservedCpuCores, d.ReservedDiskMb, d.TenantImageBytes));
        Assert.Null(d.LastReconcileAt);
        Assert.Empty(d.Stopping);
    }

    [Fact]
    public async Task Reserved_capacity_and_statuses_follow_what_is_running()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A, "app-a", b => b.MemoryMb = 128), default);
        await rig.Deployments.StartAsync(Rig.Request(Rig.B, "app-b", b => b.MemoryMb = 256), default);
        rig.Registry.RecordSuccess(Rig.A);

        var d = await rig.Diagnostics.BuildAsync(default);

        Assert.Equal(2, d.Deployments);
        Assert.Equal(384, d.ReservedMemoryMb);
        Assert.Equal(0.5, d.ReservedCpuCores);
        Assert.Equal(1024, d.ReservedDiskMb);
        Assert.Equal(1, d.DeploymentsByStatus["Running"]);
        Assert.Equal(1, d.DeploymentsByStatus["Starting"]);
    }

    [Fact]
    public async Task A_closed_firewall_and_a_missing_capacity_configuration_are_visible()
    {
        var rig = new Rig(o => o.CapacityMode = CapacityMode.Enforced);
        rig.Gate.Ok = false;

        var d = await rig.Diagnostics.BuildAsync(default);

        Assert.False(d.FirewallOk);
        Assert.Contains("not verified", d.Firewall);
        Assert.Equal("Enforced", d.CapacityMode);
        Assert.Contains("MaxTenants", d.CapacityProblem);
    }

    [Fact]
    public async Task A_teardown_that_has_begun_and_the_last_reconciliation_are_reported()
    {
        var rig = new Rig();
        rig.Registry.BeginStopping(Rig.A);

        Assert.Equal([Rig.A], (await rig.Diagnostics.BuildAsync(default)).Stopping);
        await rig.Reconciler.ReconcileAsync(default);                           // finishes the interrupted delete

        var d = await rig.Diagnostics.BuildAsync(default);
        Assert.Empty(d.Stopping);
        Assert.NotNull(d.LastReconcileAt);
        Assert.Contains("deletes finished 1", d.LastReconcile);
    }
    [Fact]
    public async Task The_report_carries_no_configuration_environment_or_credentials()
    {
        var rig = new Rig();
        rig.Credentials.Login = new Docker.DotNet.Models.AuthConfig { Username = "robot-user", Password = "S3cr3t-do-not-print" };
        await rig.Deployments.StartAsync(Rig.Request(Rig.A) with { EnvVars = new Dictionary<string, string> { ["API_KEY"] = "tenant-secret-value" } }, default);
        await rig.Reconciler.ReconcileAsync(default);

        var json = JsonSerializer.Serialize(await rig.Diagnostics.BuildAsync(default));

        Assert.DoesNotContain("tenant-secret-value", json);
        Assert.DoesNotContain("S3cr3t", json);
        Assert.DoesNotContain("robot-user", json);
        Assert.DoesNotContain("API_KEY", json);
    }

    [Fact]
    public async Task Docker_being_unreadable_fails_the_report_rather_than_reporting_zero()
    {
        var rig = new Rig();
        rig.Docker.Faults["ListContainersAsync"] = new InvalidOperationException("daemon unreachable");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Diagnostics.BuildAsync(default));
    }

    [LinuxFact]
    public async Task The_endpoint_answers_json_and_503_when_docker_is_down()
    {
        var rig = new Rig();
        await rig.Deployments.StartAsync(Rig.Request(Rig.A), default);
        await using var host = await RuntimeApiHost.StartAsync(rig);

        var ok = await host.Client.GetAsync("diagnostics");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement.GetProperty("deployments").GetInt32());

        rig.Docker.Faults["ListContainersAsync"] = new InvalidOperationException("daemon unreachable");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client.GetAsync("diagnostics")).StatusCode);
    }
}
