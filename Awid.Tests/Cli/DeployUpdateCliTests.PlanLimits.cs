using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli;

/// <summary>
/// The CLI checks awid.toml against the plan's limits, as the platform reports them, BEFORE it builds or pushes anything, with the same rule the platform enforces; the values
/// it sends are never reduced. When the CLI is skipped or the platform cannot say, the platform's own refusal is shown in the same words.
/// </summary>
public sealed partial class DeployUpdateCliTests
{
    private const string StarterRefusal =
        "Deployment configuration exceeds your Starter plan limits.\n\nRequested RAM: 1024 MB\nMaximum RAM: 512 MB\n\nPlease reduce the requested resources or upgrade your plan.";

    private static string Lf(string text) => text.Replace("\r\n", "\n");

    private static string WorkOf(Rig rig) => rig.Work;

    [Fact]
    public async Task A_push_above_the_starter_plan_is_refused_with_its_numbers_before_anything_is_built_pushed_or_sent()
    {
        await using var rig = await Rig.StartAsync();
        File.WriteAllText(Path.Combine(WorkOf(rig), "awid.toml"),
            $"name = \"app\"\nimage = \"{FakeGateway.Registry}/{rig.Gateway.Namespace}/app\"\nport = 9090\nmemory = 1024\ncpu = 0.25\n");
        rig.Gateway.Limits = () => FakeGateway.PlanLimits("starter", "Starter", 512, 0.25, 1024);

        var exit = await rig.PushAsync();

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains(StarterRefusal, Lf(rig.Err.ToString()));
        Assert.Empty(rig.Builds);                                                       // no build
        Assert.Empty(rig.Gateway.To("POST", "/api/registry/credentials"));              // no registry credential, no push
        Assert.Empty(rig.Posts);
        Assert.Empty(rig.Puts);
    }

    [Fact]
    public async Task One_cpu_on_starter_is_refused_and_every_excess_is_named_at_once()
    {
        await using var rig = await Rig.StartAsync();
        File.WriteAllText(Path.Combine(WorkOf(rig), "awid.toml"),
            $"name = \"app\"\nimage = \"{FakeGateway.Registry}/{rig.Gateway.Namespace}/app\"\nport = 9090\nmemory = 1024\ncpu = 1\ndisk = 4096\n");
        rig.Gateway.Limits = () => FakeGateway.PlanLimits("starter", "Starter", 512, 0.25, 1024);

        Assert.Equal(ExitCodes.Error, await rig.PushAsync());

        Assert.Contains(
            "Deployment configuration exceeds your Starter plan limits.\n\nRequested RAM: 1024 MB\nMaximum RAM: 512 MB\n\nRequested CPU: 1 CPU\nMaximum CPU: 0.25 CPU\n\n" +
            "Requested Disk: 4096 MB\nMaximum Disk: 1024 MB\n\nPlease reduce the requested resources or upgrade your plan.", Lf(rig.Err.ToString()));
        Assert.Empty(rig.Builds);
    }

    [Fact]
    public async Task Exactly_the_plan_s_limits_are_pushed_as_written()
    {
        await using var rig = await Rig.StartAsync();
        File.WriteAllText(Path.Combine(WorkOf(rig), "awid.toml"),
            $"name = \"app\"\nimage = \"{FakeGateway.Registry}/{rig.Gateway.Namespace}/app\"\nport = 9090\nmemory = 512\ncpu = 0.25\ndisk = 1024\n");
        rig.Gateway.Limits = () => FakeGateway.PlanLimits("starter", "Starter", 512, 0.25, 1024);

        var exit = await rig.PushAsync();

        Assert.True(exit == ExitCodes.Success, rig.Everything);
        var body = BodyOf(Assert.Single(rig.Posts));
        Assert.Equal((512, 0.25, 1024), (body.GetProperty("memoryMb").GetInt32(), body.GetProperty("cpuCores").GetDouble(), body.GetProperty("diskMb").GetInt32()));
        Assert.True(rig.Timeline.IndexOf("gateway GET /api/deploy/limits") < rig.Timeline.IndexOf("docker build"));
    }

    [Fact]
    public async Task An_update_above_a_pro_plan_is_refused_before_the_build_and_the_deployment_is_not_touched()
    {
        await using var rig = await Rig.StartAsync();
        File.WriteAllText(Path.Combine(WorkOf(rig), "awid.toml"),
            $"name = \"app\"\nimage = \"{FakeGateway.Registry}/{rig.Gateway.Namespace}/app\"\nport = 9090\nmemory = 512\ncpu = 0.5\n");
        rig.Script(list: _ => Ok($"[{Dep(updatedAt: Before)}]"));
        rig.Gateway.Limits = () => FakeGateway.PlanLimits("pro", "Pro", 512, 0.25, 1024);

        Assert.Equal(ExitCodes.Error, await rig.PushAsync());

        Assert.Contains("Deployment configuration exceeds your Pro plan limits.\n\nRequested CPU: 0.5 CPU\nMaximum CPU: 0.25 CPU\n", Lf(rig.Err.ToString()));
        Assert.Empty(rig.Builds);
        Assert.Empty(rig.Puts);
    }

    [Fact]
    public async Task A_free_account_is_told_why_before_anything_is_built()
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Limits = () => new GatewayReply(200, JsonSerializer.Serialize(new
        {
            access = "none", plan = (string?)null, planName = (string?)null, limits = (object?)null, title = "Paid plan required",
            detail = "AWID Deploy needs an active Starter, Pro or Business plan, and your account has none. Nothing can be deployed.",
        }));

        Assert.Equal(ExitCodes.Error, await rig.PushAsync());

        var err = rig.Err.ToString();
        Assert.Contains("Paid plan required: AWID Deploy needs an active Starter, Pro or Business plan", err);
        Assert.Contains("Nothing was built or pushed.", err);
        Assert.Empty(rig.Builds);
        Assert.Empty(rig.Posts);
    }

    [Fact]
    public async Task Without_the_limits_endpoint_the_push_goes_on_and_the_platform_s_refusal_is_shown_in_the_same_words()
    {
        await using var rig = await Rig.StartAsync();   // memory = 384; the fake platform has no /api/deploy/limits (an older platform)
        rig.Script(post: _ => new GatewayReply(422, JsonSerializer.Serialize(new
        {
            title = "Plan limit exceeded", status = 422, code = "PLAN_LIMIT_EXCEEDED", plan = "starter", planName = "Starter",
            detail = "Deployment configuration exceeds your Starter plan limits. Requested RAM: 1024 MB (maximum 512 MB). Reduce the requested resources or upgrade your plan. Nothing was created.",
            exceeded = new[] { new { resource = "memory", label = "RAM", requested = 1024, maximum = 512, unit = "MB" } },
        })));

        Assert.Equal(ExitCodes.Error, await rig.PushAsync());

        Assert.Contains(StarterRefusal, Lf(rig.Err.ToString()));
        Assert.DoesNotContain("Error: Deployment configuration", rig.Err.ToString());
    }

    [Fact]
    public async Task Deploy_limits_prints_the_plan_s_numbers()
    {
        await using var rig = await Rig.StartAsync();
        rig.Gateway.Limits = () => FakeGateway.PlanLimits("business", "Business", 512, 0.5, 2048);

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(["limits"]));

        var text = rig.Out.ToString();
        Assert.Contains("Plan: Business", text);
        Assert.Contains("Maximum RAM:  512 MB", text);
        Assert.Contains("Maximum CPU:  0.5 CPU", text);
        Assert.Contains("Maximum disk: 2048 MB", text);
    }

    [Fact]
    public async Task Deploy_create_checks_the_plan_before_sending()
    {
        await using var rig = await Rig.StartAsync(writeToml: false);
        rig.Gateway.Limits = () => FakeGateway.PlanLimits("starter", "Starter", 512, 0.25, 1024);

        var exit = await rig.RunAsync(["create", "--name", "my-app", "--image", $"{FakeGateway.Registry}/{rig.Gateway.Namespace}/app@sha256:{new string('a', 64)}", "--memory", "1024"]);

        Assert.Equal(ExitCodes.Error, exit);
        Assert.Contains(StarterRefusal, Lf(rig.Err.ToString()));
        Assert.Empty(rig.Posts);
    }

    [Theory]
    [InlineData(512, 0.25, 1024, true)]
    [InlineData(1024, 0.25, 1024, false)]
    [InlineData(512, 1.0, 1024, false)]
    [InlineData(512, 0.25, 1025, false)]
    public void The_local_rule_is_the_platform_s(int memoryMb, double cpuCores, int diskMb, bool fits)
    {
        var starter = new DeployLimitsDto { Access = "subscription", Plan = "starter", PlanName = "Starter", Limits = new DeployPlanLimitsDto { MaxMemoryMb = 512, MaxCpuCores = 0.25, MaxDiskMb = 1024 } };
        Assert.Equal(fits, PlanLimitCheck.Refusal(memoryMb, cpuCores, diskMb, starter) is null);
        Assert.Null(PlanLimitCheck.Refusal(memoryMb, cpuCores, diskMb, new DeployLimitsDto { Access = "subscription" }));   // limits unknown: the platform decides
    }
}
