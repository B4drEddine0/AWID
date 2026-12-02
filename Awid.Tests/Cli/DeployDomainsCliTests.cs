using System.Text.Json;
using Awid.Cli;
using Awid.Cli.Configuration;
using Awid.Cli.Deploy;

namespace Awid.Tests.Cli;

/// <summary><c>awid deploy domains list | add | verify | remove</c> against a fake gateway that answers like the Deploy API's domain endpoints.</summary>
public sealed class DeployDomainsCliTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private const string Item = "/api/deploy/deployments/" + Id;
    private const string DomainsPath = Item + "/domains";
    private static readonly Guid DomainId = Guid.Parse("0193c2a4-0000-7000-8000-000000000001");

    private static string Dep() => JsonSerializer.Serialize(new { deploymentId = Id, name = "app", publicUrl = "https://app.awid.tech", status = "running", createdAt = DateTimeOffset.UtcNow });

    private static object Domain(string status = "pending_verification", string? problem = null, bool ready = false) => new
    {
        id = DomainId, deploymentId = Id, hostname = "shop.example.com", status, apex = false, problem, certificateStatus = ready ? "issued" : status == "active" ? "pending" : "none",
        certificateDetail = status == "active" && !ready ? "The certificate is being obtained; this usually takes under a minute." : null,
        httpsReady = ready, url = ready ? "https://shop.example.com" : null,
        records = new object[]
        {
            new { purpose = "ownership", type = "TXT", name = "_awid-challenge.shop.example.com", value = "awid-domain-verification=tok", note = "Proves the domain is yours." },
            new { purpose = "routing", type = "CNAME", name = "shop.example.com", value = "app.awid.tech", note = (string?)null },
        },
    };

    private static object Suspended(string suspension, string detail) => new
    {
        id = DomainId, deploymentId = Id, hostname = "shop.example.com", status = "suspended", apex = false, suspension, suspensionDetail = detail, problem = (string?)null,
        certificateStatus = "none", httpsReady = false, url = (string?)null, records = Array.Empty<object>(),
    };

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _work = Path.Combine(Path.GetTempPath(), "awid-domains-cli", Guid.NewGuid().ToString("N"));
        public FakeGateway Gateway { get; private set; } = null!;
        public StringWriter Out { get; } = new();
        public StringWriter Err { get; } = new();
        public string Everything => Out.ToString() + Err.ToString();
        public List<object> Domains { get; } = [];
        public Func<GatewayRequest, GatewayReply?>? Override { get; set; }
        public bool Available { get; set; } = true;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            Directory.CreateDirectory(Path.Combine(rig._work, "cfg"));
            File.WriteAllText(Path.Combine(rig._work, "awid.toml"), "name = \"app\"\nimage = \"registry.example.test/u/app\"\n");
            rig.Gateway = await FakeGateway.StartAsync(new Timeline());
            rig.Gateway.Deploy = r =>
            {
                if (rig.Override?.Invoke(r) is { } overridden) return overridden;
                if (r.Method == "GET" && r.Path == "/api/deploy/deployments") return new GatewayReply(200, "[" + Dep() + "]");
                if (r.Method == "GET" && r.Path == Item) return new GatewayReply(200, Dep());
                if (r.Method == "GET" && r.Path == DomainsPath)
                    return new GatewayReply(200, JsonSerializer.Serialize(new { available = rig.Available, used = rig.Domains.Count, max = 3, domains = rig.Domains }));
                if (r.Method == "POST" && r.Path == DomainsPath) { rig.Domains.Add(Domain()); return new GatewayReply(201, JsonSerializer.Serialize(Domain())); }
                if (r.Method == "POST" && r.Path == $"{DomainsPath}/{DomainId}/verify") return new GatewayReply(200, JsonSerializer.Serialize(Domain("active")));
                if (r.Method == "DELETE" && r.Path == $"{DomainsPath}/{DomainId}") { rig.Domains.Clear(); return new GatewayReply(204, ""); }
                if (r.Method == "POST" && r.Path == $"{DomainsPath}/{DomainId}/suspend")
                    return new GatewayReply(200, JsonSerializer.Serialize(Suspended("owner", "suspended by you. It is kept with all its settings; resume it to serve it again.")));
                if (r.Method == "POST" && r.Path == $"{DomainsPath}/{DomainId}/resume")
                    return new GatewayReply(409, JsonSerializer.Serialize(new { title = "Custom domain limit reached", detail = "Your plan includes up to 1 custom domain, and that many are in use. Suspend or remove another one first; this one stays suspended.", status = 409 }));
                return null;
            };
            return rig;
        }

        public Task<int> RunAsync(params string[] args)
        {
            var env = new Dictionary<string, string> { ["AWID_TOKEN"] = "test-token" };
            var settings = new CliSettings(Path.Combine(_work, "cfg"), name => env.GetValueOrDefault(name));
            var command = new DeployCommand(Out, Err, settings, _work, new FakeDocker(new Timeline()), _ => null, Path.Combine(_work, "tmp"),
                new PushTiming(TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(150)), null, false);
            return command.RunAsync(CommandLine.Parse(["domains", .. args, "--gateway", Gateway.BaseUri.ToString()]), CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            try { Directory.Delete(_work, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Add_prints_the_exact_dns_records_and_what_to_do_next()
    {
        await using var rig = await Rig.StartAsync();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("add", "shop.example.com"));
        var text = rig.Out.ToString();
        Assert.Contains("Added shop.example.com to 'app'", text);
        Assert.Contains("TXT   _awid-challenge.shop.example.com  ->  awid-domain-verification=tok", text);
        Assert.Contains("CNAME shop.example.com  ->  app.awid.tech", text);
        Assert.Contains("awid deploy domains verify shop.example.com", text);
        Assert.Equal("{\"hostname\":\"shop.example.com\"}", rig.Gateway.To("POST", DomainsPath).Single().Body);
    }

    [Fact]
    public async Task List_shows_status_https_and_what_to_fix_and_verify_reports_a_connected_domain()
    {
        await using var rig = await Rig.StartAsync();
        rig.Domains.Add(Domain("verified", "shop.example.com resolves to 203.0.113.9, which is not AWID."));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("list"));
        var text = rig.Out.ToString();
        Assert.Contains("1 of 3 used", text);
        Assert.Contains("shop.example.com: ownership verified; waiting for the routing record", text);
        Assert.Contains("To fix: shop.example.com resolves to 203.0.113.9", text);
        Assert.Contains("HTTPS: not yet", text);

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("verify", "SHOP.example.com."));   // as typed: case and the trailing dot do not matter
        Assert.Contains("shop.example.com: connected", rig.Out.ToString());
        Assert.Contains("being obtained", rig.Out.ToString());                                   // never "ready" before the certificate is
        Assert.Single(rig.Gateway.To("POST", $"{DomainsPath}/{DomainId}/verify"));
    }

    [Fact]
    public async Task Remove_asks_unless_yes_is_given_and_without_a_terminal_changes_nothing()
    {
        await using var rig = await Rig.StartAsync();
        rig.Domains.Add(Domain("active", ready: true));
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("remove", "shop.example.com"));
        Assert.Empty(rig.Gateway.To("DELETE", $"{DomainsPath}/{DomainId}"));

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("remove", "shop.example.com", "--yes"));
        Assert.Single(rig.Gateway.To("DELETE", $"{DomainsPath}/{DomainId}"));
        Assert.Contains("Removed shop.example.com", rig.Out.ToString());
    }

    [Fact]
    public async Task A_refusal_is_said_in_the_platforms_words_and_an_unknown_domain_is_named()
    {
        await using var rig = await Rig.StartAsync();
        rig.Override = r => r.Method == "POST" && r.Path == DomainsPath
            ? new GatewayReply(409, JsonSerializer.Serialize(new { title = "Custom domain limit reached", detail = "Your plan includes up to 1 custom domain, and you have reached it.", status = 409 }))
            : null;
        Assert.Equal(ExitCodes.Error, await rig.RunAsync("add", "www.example.com"));
        Assert.Contains("up to 1 custom domain", rig.Err.ToString());

        Assert.Equal(ExitCodes.Error, await rig.RunAsync("verify", "other.example.com"));
        Assert.Contains("has no custom domain other.example.com", rig.Err.ToString());
    }

    [Fact]
    public async Task Suspend_says_why_it_is_not_served_and_a_refused_resume_is_explained_in_the_platforms_words()
    {
        await using var rig = await Rig.StartAsync();
        rig.Domains.Add(Domain("active", ready: true));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("suspend", "shop.example.com"));
        Assert.Contains("shop.example.com: suspended (not served)", rig.Out.ToString());
        Assert.Contains("Suspended: suspended by you", rig.Out.ToString());
        Assert.Contains("HTTPS: not served while suspended", rig.Out.ToString());
        Assert.Single(rig.Gateway.To("POST", $"{DomainsPath}/{DomainId}/suspend"));

        Assert.Equal(ExitCodes.Error, await rig.RunAsync("resume", "shop.example.com"));
        Assert.Contains("Suspend or remove another one first", rig.Err.ToString());
    }

    [Fact]
    public async Task A_platform_without_custom_domains_says_so_and_bad_usage_is_explained()
    {
        await using var rig = await Rig.StartAsync();
        rig.Available = false;
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("list"));
        Assert.Contains("not available on this platform yet", rig.Out.ToString());

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("frobnicate"));
        Assert.Contains("awid deploy domains add", rig.Err.ToString());
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("add"));
    }
}
