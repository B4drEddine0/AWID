using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Runtime;

/// <summary>Runs only against the isolated ACME environment of .github/scripts/start-acme-test-env.sh (Pebble + a DNS stub + the repository's Caddyfile).</summary>
public sealed class AcmeFactAttribute : FactAttribute
{
    public static string? Admin => Get("AWID_TEST_ACME_CADDY_ADMIN");
    public static string? Https => Get("AWID_TEST_ACME_CADDY_HTTPS");
    public static string? RootPem => Get("AWID_TEST_ACME_ROOT_PEM");
    public static string? Dns => Get("AWID_TEST_ACME_DNS");

    private static string? Get(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    public AcmeFactAttribute()
    {
        if (Admin is null || Https is null || RootPem is null || Dns is null)
            Skip = "run .github/scripts/start-acme-test-env.sh (Docker) and set the AWID_TEST_ACME_* variables it prints to run these.";
    }
}

/// <summary>
/// INTEGRATION, isolated: custom-domain certificates obtained over a REAL ACME exchange. Pebble (Let's Encrypt's test CA) validates each name over HTTP-01 or
/// TLS-ALPN-01 against the repository's Caddyfile, exactly as Let's Encrypt would against the Deploy VM, and issues 150-second certificates so a renewal happens
/// within the test. The names resolve, in Pebble's DNS stub only, to the test Caddy; nothing reaches a public CA or public DNS. The routes are written with the
/// Runtime Manager's own <see cref="CaddyClient"/>.
/// <para>What the other Caddy tests (internal CA, <c>local_certs</c>) cannot show: a certificate is requested only for a name on a route, the challenge really
/// passes through the Caddyfile's listeners, a failed challenge leaves no certificate and no fallback, and the certificate is renewed before it ends.</para>
/// <para>In the Docker smoke workflow (<c>Category=DockerSmoke</c>), which starts the environment before its tests, so the main CI and release jobs, which allow no
/// skipped test, never need it.</para>
/// </summary>
[Trait("Category", "DockerSmoke")]
public sealed class CaddyAcmeIntegrationTests
{
    private static readonly TimeSpan IssueWithin = TimeSpan.FromSeconds(90);

    private static CaddyClient NewClient()
    {
        var parts = AcmeFactAttribute.Admin!.Split(':');
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(parts[0], int.Parse(parts[1]), ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        return new CaddyClient(new HandlerFactory(handler), new FakeGate(), Options.Create(new RuntimeOptions()), new KeyedLocks(), NullLogger<CaddyClient>.Instance);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
    private static string Host(string label) => $"{label}-{Guid.NewGuid().ToString("N")[..8]}.customer-test.net";

    /// <summary>What a client trusting ONLY the test CA's root sees for <paramref name="host"/>: the leaf, or null when no certificate is served (handshake refused).</summary>
    private static async Task<(X509Certificate2 Leaf, bool Trusted)?> HandshakeAsync(string host)
    {
        var root = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(AcmeFactAttribute.RootPem!));
        var parts = AcmeFactAttribute.Https!.Split(':');
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(parts[0], int.Parse(parts[1]));
        using var ssl = new SslStream(tcp.GetStream());
        var trusted = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                {
                    if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) return true;
                    using var custom = new X509Chain();
                    custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    custom.ChainPolicy.CustomTrustStore.Add(root);
                    custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    if (chain is not null) foreach (var element in chain.ChainElements) custom.ChainPolicy.ExtraStore.Add(element.Certificate);
                    trusted = custom.Build(new X509Certificate2(certificate));
                    return true;
                },
            }, timeout.Token);
        }
        catch (Exception ex) when (ex is System.Security.Authentication.AuthenticationException or IOException or OperationCanceledException)
        {
            return null;
        }
        return ssl.RemoteCertificate is { } remote ? (new X509Certificate2(remote), trusted) : null;
    }

    private static async Task<X509Certificate2> UntilTrustedAsync(string host, TimeSpan within, Func<X509Certificate2, bool>? also = null)
    {
        var until = DateTimeOffset.UtcNow + within;
        (X509Certificate2 Leaf, bool Trusted)? last = null;
        while (DateTimeOffset.UtcNow < until)
        {
            last = await HandshakeAsync(host);
            if (last is { Trusted: true } ok && (also is null || also(ok.Leaf))) return ok.Leaf;
            await Task.Delay(1000);
        }
        throw new Xunit.Sdk.XunitException($"no trusted certificate for {host} within {within}: last handshake {(last is null ? "refused" : $"served {last.Value.Leaf.Subject} trusted={last.Value.Trusted}")}");
    }

    private static async Task PointAsync(string host, string? ipv4)
    {
        using var http = new HttpClient { BaseAddress = new Uri(AcmeFactAttribute.Dns!) };
        var response = ipv4 is null
            ? await http.PostAsJsonAsync("/clear-a", new { host = host + "." })
            : await http.PostAsJsonAsync("/add-a", new { host = host + ".", addresses = new[] { ipv4 } });
        response.EnsureSuccessStatusCode();
    }

    [AcmeFact]
    public async Task A_custom_name_on_a_route_gets_a_certificate_from_the_acme_ca_through_the_repositorys_caddyfile()
    {
        var client = NewClient();
        var id = NewId();
        var custom = Host("shop");
        try
        {
            client.SetCustomHostnames(id, [custom]);
            await client.UpsertRouteAsync(id, "acme-shop", "172.31.9.5", 8080, default);

            var leaf = await UntilTrustedAsync(custom, IssueWithin);

            Assert.Contains(custom, leaf.GetNameInfo(X509NameType.DnsName, forIssuer: false), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Pebble", leaf.Issuer, StringComparison.OrdinalIgnoreCase);       // from the ACME CA, not Caddy's internal one
            // The Deploy API's probe uses the PUBLIC trust store: a test CA is never "issued" there. With Let's Encrypt the same chain is publicly trusted.
            var probe = await CertificateProbe.ProbeAsync(custom, AcmeFactAttribute.Https!, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10), default);
            Assert.Equal("invalid", probe.Status);
        }
        finally { await client.RemoveRouteAsync(id, default); }
    }

    [AcmeFact]
    public async Task A_name_that_points_at_the_server_but_is_on_no_route_never_gets_a_certificate()
    {
        var stranger = Host("stranger");   // resolves to the test Caddy, like a name someone points at the Deploy VM without a verified claim

        await Task.Delay(TimeSpan.FromSeconds(15));                                              // ample time for an on-demand issuance, if there were one
        for (var i = 0; i < 3; i++)
        {
            Assert.Null(await HandshakeAsync(stranger));                                          // refused at the handshake: nothing is requested or served
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
    }

    [AcmeFact]
    public async Task A_failed_challenge_leaves_no_certificate_and_no_fallback_and_a_fixed_record_is_issued_on_the_retry()
    {
        var client = NewClient();
        var id = NewId();
        var custom = Host("misdirected");
        await PointAsync(custom, "10.30.50.99");                                                  // the name points somewhere else: every challenge fails
        try
        {
            client.SetCustomHostnames(id, [custom]);
            await client.UpsertRouteAsync(id, "acme-misdirected", "172.31.9.6", 8080, default);

            await Task.Delay(TimeSpan.FromSeconds(20));
            var during = await HandshakeAsync(custom);
            Assert.True(during is null || !during.Value.Trusted, "a name whose challenge failed must not be served with a trusted certificate");
            Assert.True(during is null || !during.Value.Leaf.Issuer.Contains("Pebble", StringComparison.OrdinalIgnoreCase), "no ACME certificate may exist for it");

            await PointAsync(custom, null);                                                       // fixed: it resolves to the Deploy VM (the test Caddy) again
            await UntilTrustedAsync(custom, TimeSpan.FromMinutes(5));                             // Caddy retries with its own back-off; nobody has to act
        }
        finally
        {
            await client.RemoveRouteAsync(id, default);
            await PointAsync(custom, null);
        }
    }

    [AcmeFact]
    public async Task A_certificate_is_renewed_before_it_ends_and_the_name_is_served_without_a_gap()
    {
        var client = NewClient();
        var id = NewId();
        var custom = Host("renew");
        try
        {
            client.SetCustomHostnames(id, [custom]);
            await client.UpsertRouteAsync(id, "acme-renew", "172.31.9.7", 8080, default);
            var first = await UntilTrustedAsync(custom, IssueWithin);

            // 150-second certificates: Caddy must replace it while the first one is still valid, and every handshake in between must be served and trusted.
            var until = first.NotAfter.ToUniversalTime();
            X509Certificate2? renewed = null;
            while (DateTime.UtcNow < until && renewed is null)
            {
                var now = await HandshakeAsync(custom);
                Assert.True(now is { Trusted: true }, $"the name was not served with a trusted certificate at {DateTime.UtcNow:O} (first ends {until:O})");
                if (now!.Value.Leaf.SerialNumber != first.SerialNumber) renewed = now.Value.Leaf;
                else await Task.Delay(2000);
            }

            Assert.True(renewed is not null, $"the certificate ending {until:O} was not renewed before it ended");
            Assert.True(renewed!.NotAfter > first.NotAfter);
        }
        finally { await client.RemoveRouteAsync(id, default); }
    }
}
