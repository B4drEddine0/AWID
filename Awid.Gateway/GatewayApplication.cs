using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Awid.ControlPlane.Data;
using Awid.Contracts;
using Awid.Gateway.ControlPlane;
using Awid.Gateway.Tunnels;

namespace Awid.Gateway;

public static class GatewayApplication
{
    public const string AuthPolicy = "auth";
    public const string SensitivePolicy = "sensitive";
    /// <summary>Payment provider webhooks: bursts from a few provider addresses (a simulator run, a backlog of retries); each is verified and processed once.</summary>
    public const string WebhookPolicy = "provider-webhook";
    public const string DevicePollPolicy = "device-poll";
    public const string DeployCreatePolicy = "deploy-create";
    private const string TunnelConnectPolicy = "tunnel-connect";

    /// <summary>The dashboard page that opens Paddle's checkout (the only page whose policy allows Paddle's hosts).</summary>
    public const string CheckoutPagePath = "/dashboard/checkout";

    /// <summary>The Content-Security-Policy of <see cref="CheckoutPagePath"/> when the Paddle SANDBOX provider is configured.</summary>
    public const string PaddleCheckoutCsp =
        "default-src 'self'; script-src 'self' https://cdn.paddle.com; style-src 'self' 'unsafe-inline' https://sandbox-cdn.paddle.com; " +
        "img-src 'self' data: https://sandbox-cdn.paddle.com; connect-src 'self' https://sandbox-api.paddle.com; " +
        "frame-src https://sandbox-buy.paddle.com https://sandbox-cdn.paddle.com; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";

    /// <summary>
    /// The same policy for the LIVE provider: exactly the hosts paddle.js v2 uses in production (its script, styles and images from cdn.paddle.com, its price previews from
    /// api.paddle.com, the checkout frame from buy.paddle.com), and none of the sandbox's.
    /// </summary>
    public const string PaddleLiveCheckoutCsp =
        "default-src 'self'; script-src 'self' https://cdn.paddle.com; style-src 'self' 'unsafe-inline' https://cdn.paddle.com; " +
        "img-src 'self' data: https://cdn.paddle.com; connect-src 'self' https://api.paddle.com; " +
        "frame-src https://buy.paddle.com https://cdn.paddle.com; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";

    public static WebApplication Create(string[] args, Action<WebApplicationBuilder>? configure = null, Action<IServiceCollection>? postConfigure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);

        builder.Services.AddOptions<GatewayOptions>()
            .Bind(builder.Configuration.GetSection(GatewayOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.PublicDomain), "Gateway:PublicDomain is required.")
            .Validate(o => o.PublicScheme is "http" or "https", "Gateway:PublicScheme must be http or https.")
            .Validate(o => o.MaxConcurrentRequestsPerTunnel > 0 && o.MaxTunnelsPerUser > 0, "Gateway limits must be positive.")
            .Validate(o => o.AnonymousTunnels is { MaxTunnelsPerIp: > 0, MaxTunnels: > 0, CreationsPerHourPerIp: > 0, RequestsPerMinutePerTunnel: > 0, MaxConcurrentRequestsPerTunnel: > 0 }
                && o.AnonymousTunnels.MaxDuration > TimeSpan.Zero && o.AnonymousTunnels.SubdomainQuarantine >= TimeSpan.Zero,
                "Gateway:AnonymousTunnels limits must be positive.")
            // The expiry timer cannot be longer than about 49 days; temporary tunnels should be far shorter anyway.
            .Validate(o => o.AnonymousTunnels.MaxDuration <= TimeSpan.FromDays(7),
                "Gateway:AnonymousTunnels:MaxDuration must not exceed 7 days.")
            .Validate(o => o.AnonymousTunnels.BlockedNetworks.All(n => System.Net.IPNetwork.TryParse(n, out _)),
                "Gateway:AnonymousTunnels:BlockedNetworks must contain CIDR ranges such as 198.51.100.0/24.")
            .Validate(o => string.IsNullOrEmpty(o.OperatorTokenSha256) || OperatorEndpoints.IsValidDigest(o.OperatorTokenSha256),
                "Gateway:OperatorTokenSha256 must be a SHA-256 digest in hex (64 characters).")
            .Validate(o => string.IsNullOrEmpty(o.DeployServiceTokenSha256) || OperatorEndpoints.IsValidDigest(o.DeployServiceTokenSha256),
                "Gateway:DeployServiceTokenSha256 must be a SHA-256 digest in hex (64 characters).")
            .Validate(o => string.IsNullOrEmpty(o.GatewayDeployServiceTokenSha256) || OperatorEndpoints.IsValidDigest(o.GatewayDeployServiceTokenSha256),
                "Gateway:GatewayDeployServiceTokenSha256 must be a SHA-256 digest in hex (64 characters).")
            .Validate(o =>
                // Gateway -> Deploy integration (enabled by its token digest) needs the raw token to present...
                string.IsNullOrEmpty(o.GatewayDeployServiceTokenSha256) || !string.IsNullOrEmpty(o.GatewayDeployServiceSecret),
                "Gateway:GatewayDeployServiceSecret (the raw token) is required when Gateway:GatewayDeployServiceTokenSha256 is set.")
            .Validate(o =>
                // ...which must be the pre-image of the digest (the Deploy API checks the digest, so a mismatch would 401 every request). Digest-format errors are reported by the check above.
                string.IsNullOrEmpty(o.GatewayDeployServiceTokenSha256) || string.IsNullOrEmpty(o.GatewayDeployServiceSecret)
                || !OperatorEndpoints.IsValidDigest(o.GatewayDeployServiceTokenSha256)
                || SecretMatchesDigest(o.GatewayDeployServiceSecret, o.GatewayDeployServiceTokenSha256),
                "Gateway:GatewayDeployServiceSecret does not match Gateway:GatewayDeployServiceTokenSha256 (the digest must be the SHA-256 of the secret).")
            .Validate(o =>
                // ...and an https URL to present it to (plain http only for a loopback host, which never leaves the machine).
                string.IsNullOrEmpty(o.GatewayDeployServiceTokenSha256) || IsDeployApiUrl(o.DeployApiUrl),
                "Gateway:DeployApiUrl must be an absolute https:// URL when Gateway:GatewayDeployServiceTokenSha256 is set.")
            .Validate(o => o.DeployUpdateTimeout >= TimeSpan.FromSeconds(1) && o.DeployUpdateTimeout <= TimeSpan.FromMinutes(10),
                "Gateway:DeployUpdateTimeout must be between 1 second and 10 minutes.")
            .Validate(o => o.DeployCreateTimeout >= TimeSpan.FromSeconds(1) && o.DeployCreateTimeout <= TimeSpan.FromMinutes(10),
                "Gateway:DeployCreateTimeout must be between 1 second and 10 minutes.")
            .Validate(o =>
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var publicNorm = o.PublicDomain.Trim().TrimEnd('.').ToLowerInvariant();
                foreach (var d in o.AltDomains)
                {
                    if (!IsValidAltDomainEntry(d, out var n)) return false;
                    if (!seen.Add(n!)) return false;
                    if (n!.Equals(publicNorm, StringComparison.OrdinalIgnoreCase)) return false;
                }
                return true;
            },
            "Gateway:AltDomains entries must be distinct, valid plain hostnames (no scheme, path, port, or wildcard), and must not duplicate Gateway:PublicDomain.")
            .ValidateOnStart();

        // Gateway:Registry has many interdependent bounds: one validator that names the exact setting that is wrong.
        builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<GatewayOptions>, Registry.RegistryOptionsValidator>();
        Registry.RegistryIssuerServiceCollectionExtensions.AddRegistryIssuer(builder.Services);

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<AnonymousTunnelPolicy>();
        builder.Services.AddScoped<ControlPlane.ServiceTokenAuthFilter>();
        builder.Services.AddTransient<ControlPlane.DeployProxy>();
        builder.Services.AddSingleton<ControlPlane.DeployRateLimiter>();
        builder.Services.AddSingleton<ControlPlane.BearerFailureLimiter>();
        builder.Services.AddTransient<ControlPlane.ApiCallerResolver>();
        builder.Services.AddHttpClient("deploy-proxy")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })   // the service token must never follow a redirect
            .SetHandlerLifetime(TimeSpan.FromMinutes(10))
            .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
        builder.Services.AddSingleton<TunnelRegistry>();
        builder.Services.AddSingleton<GatewayMetrics>();
        builder.Services.AddSingleton<TunnelConnectionHandler>();
        builder.Services.AddSingleton<ITunnelAuthenticator, StaticTokenAuthenticator>();
        builder.Services.AddSingleton<ISubdomainClaimPolicy, OpenSubdomainClaimPolicy>();
        builder.Services.AddSingleton<IUsageSink, NullUsageSink>();

        var gatewaySettings = builder.Configuration.GetSection(GatewayOptions.SectionName).Get<GatewayOptions>() ?? new GatewayOptions();
        var controlPlaneEnabled = builder.AddGatewayControlPlane(gatewaySettings);
        postConfigure?.Invoke(builder.Services);

        builder.Services.AddRateLimiter(limiter =>
        {
            // Return 429 and a Retry-After hint on every rejected request.
            limiter.OnRejected = static async (ctx, ct) =>
            {
                ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    ctx.HttpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                }

                ctx.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.HttpContext.Response.WriteAsync("Rate limit exceeded. Try again later.", ct);
            };

            limiter.AddPolicy(TunnelConnectPolicy, context => PerIp(context, gatewaySettings.TunnelConnectionsPerMinutePerIp));
            limiter.AddPolicy(AuthPolicy, context => PerIp(context, gatewaySettings.AuthRequestsPerMinutePerIp));
            limiter.AddPolicy(SensitivePolicy, context => PerIp(context, 20));
            limiter.AddPolicy(WebhookPolicy, context => PerIp(context, 300));
            limiter.AddPolicy(DevicePollPolicy, context => PerIp(context, 60));
            // Deploy: 5 container creates per minute per IP; prevents resource exhaustion during beta.
            limiter.AddPolicy(DeployCreatePolicy, context => PerIp(context, 5));
        });

        builder.Services.Configure<ForwardedHeadersOptions>(forwarded =>
        {
            // Only honour X-Forwarded-* from proxies the operator lists explicitly.
            forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            forwarded.KnownProxies.Clear();
            forwarded.KnownIPNetworks.Clear();
            foreach (var proxy in gatewaySettings.TrustedProxies)
            {
                forwarded.KnownProxies.Add(IPAddress.Parse(proxy));
            }

            foreach (var network in gatewaySettings.TrustedNetworks)
            {
                forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
            }
        });

        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(15));

        var app = builder.Build();
        var settings = app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value;

        // Build CSP at startup. Turnstile widget loads from challenges.cloudflare.com; include it only when
        // both keys are configured. Missing either key means no widget loads, so no Cloudflare requests are needed.
        var turnstileConfigured = !string.IsNullOrWhiteSpace(app.Configuration["ControlPlane:TurnstileSiteKey"])
            && !string.IsNullOrWhiteSpace(app.Configuration["ControlPlane:TurnstileSecretKey"]);
        var csp = turnstileConfigured
            ? "default-src 'self'; img-src 'self' data:; style-src 'self'; " +
              "script-src 'self' https://challenges.cloudflare.com; " +
              "connect-src 'self'; " +
              "frame-src https://challenges.cloudflare.com; " +
              "frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'"
            : "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; " +
              "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";
        // The dashboard's checkout page, and only it, may load Paddle's checkout (when the Paddle provider is configured): the hosts are exactly those paddle.js v2 uses in the
        // configured environment (its script from cdn.paddle.com; in the sandbox its styles, images and error page from sandbox-cdn, its price previews from sandbox-api and the checkout
        // frame from sandbox-buy; live: cdn, api and buy.paddle.com). Never both sets. Paddle.js injects <style> elements and style attributes, hence 'unsafe-inline' for STYLES on this page only; scripts stay restricted.
        var paddleCheckout = app.Services.GetService<Billing.IPaymentProvider>() is Billing.Paddle.PaddlePaymentProvider;
        var paddleLive = paddleCheckout && app.Services.GetService<Microsoft.Extensions.Options.IOptions<Billing.PaddleCatalogOptions>>()?.Value.IsLive == true;
        if (settings.DeployFreePreview.Enabled)
            app.Logger.LogWarning("Gateway:DeployFreePreview:Enabled is true but is ignored: AWID Deploy requires an active Starter, Pro or Business subscription. Remove DEPLOY_FREE_PREVIEW_ENABLED.");
        if (paddleLive) app.Logger.LogWarning("Paddle LIVE payments are enabled: real customers can be charged (Billing:Paddle:Environment is production).");
        else if (paddleCheckout) app.Logger.LogInformation("The Paddle SANDBOX provider is enabled: test payments only.");
        if (settings.AllowAnonymousTunnels && !(app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing")))
        {
            throw new InvalidOperationException("Gateway:AllowAnonymousTunnels may only be enabled in the Development environment.");
        }

        if (app.Environment.IsProduction() && settings.PublicScheme != "https")
        {
            // Session cookies and tokens must never be issued for plain-HTTP public URLs.
            throw new InvalidOperationException("In Production, Gateway:PublicScheme must be https (terminate TLS at the reverse proxy).");
        }

        if (settings.TrustedProxies.Length > 0 || settings.TrustedNetworks.Length > 0)
        {
            app.UseForwardedHeaders();
        }

        // Host validation: reject requests for unknown authorities with 421. Active only when HTTPS
        // (production/staging) since development and tests use HTTP with IP-based hosts.
        if (settings.PublicScheme == "https")
        {
            app.UseMiddleware<HostValidationMiddleware>();
        }

        app.UseWebSockets();
        app.UseRateLimiter();
        // The managed registry's own host name (Gateway:Registry:PublicHost); every other host passes through.
        if (settings.Registry is { Enabled: true, PublicHost.Length: > 0 }) app.UseMiddleware<Registry.RegistryProxyMiddleware>();
        // Before authentication: tunnel hosts are served entirely by the developer's application.
        app.UseMiddleware<TunnelRoutingMiddleware>();

        // Gateway-host responses only (tunnel responses belong to the developer's app and were already sent).
        app.Use((context, next) =>
        {
            var headers = context.Response.Headers;
            var checkout = paddleCheckout && context.Request.Path.Equals(CheckoutPagePath, StringComparison.OrdinalIgnoreCase);
            headers.XContentTypeOptions = "nosniff";
            // The checkout sends Paddle's frame this site's origin (never a path or query).
            headers["Referrer-Policy"] = checkout ? "strict-origin-when-cross-origin" : "same-origin";
            headers.XFrameOptions = "DENY";
            headers.ContentSecurityPolicy = checkout ? (paddleLive ? PaddleLiveCheckoutCsp : PaddleCheckoutCsp) : csp;
            // Prevent cross-origin openers from accessing this window (e.g. via opener.document). The checkout lets Paddle's payment popups (PayPal, 3-D Secure) report back.
            headers["Cross-Origin-Opener-Policy"] = checkout ? "same-origin-allow-popups" : "same-origin";
            // Prevent cross-origin loads of gateway resources (dashboard, API responses) from other origins.
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            // Restrict browser features the AWID dashboard does not use (the checkout's payment frame may use the Payment Request API: wallets).
            headers["Permissions-Policy"] = checkout
                ? "accelerometer=(), ambient-light-sensor=(), camera=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(self \"https://sandbox-buy.paddle.com\"), usb=()"
                : "accelerometer=(), ambient-light-sensor=(), camera=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()";
            if (settings.PublicScheme == "https")
            {
                headers.StrictTransportSecurity = "max-age=31536000";
            }

            return next(context);
        });

        var dashboard = DashboardFiles(app, settings);
        if (dashboard is not null)
        {
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = dashboard });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = dashboard });
        }

        if (controlPlaneEnabled)
        {
            app.UseAuthentication();
            app.UseAuthorization();
            // Deploy proxy: authenticates the session, strips injected headers, forwards /api/deploy/* to the Deploy API.
            // Must be after UseAuthentication so context.User is populated.
            app.UseMiddleware<ControlPlane.DeployProxy>();
            app.MapControlPlaneApi();
            app.MapInternalApi();
            app.MapOperatorBetaApi();
            app.MapOperatorDeployApi();   // operator token; 404 until the Deploy integration is configured
            Admin.AdminEndpoints.MapAdminApi(app);   // /api/admin: administrators only (Gateway:Admin:UserIds), dashboard session, CSRF, audited; 404 for everybody else
            Billing.BillingEndpoints.MapBillingApi(app);   // /api/plans (public), /api/billing (signed in); no payment provider integrated yet
            Registry.RegistryEndpoints.MapRegistryApi(app);   // answers 404 until Gateway:Registry:Enabled
            Registry.RegistryOperatorEndpoints.MapOperatorRegistryApi(app);   // operator token; 404 until the registry is enabled
        }

        // Public configuration for the browser dashboard. Served regardless of whether the control plane
        // is enabled. Only explicitly approved public fields are returned; secrets never appear here.
        app.MapGet("/api/config", (IConfiguration config, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var siteKey = config["ControlPlane:TurnstileSiteKey"];
            // Turnstile is active end-to-end only when both keys are present. The site key is public;
            // the secret key is checked only for presence here — its value is never sent to the browser.
            var enabled = !string.IsNullOrWhiteSpace(siteKey)
                && !string.IsNullOrWhiteSpace(config["ControlPlane:TurnstileSecretKey"]);
            return Results.Json(new
            {
                turnstileEnabled = enabled,
                turnstileSiteKey = enabled ? siteKey : "",
            });
        });

        app.MapGet("/health", () => Results.Ok(new
        {
            status = "Healthy",
            service = "Awid.Gateway"
        }));

        app.MapGet("/ready", async (IHostApplicationLifetime lifetime, IServiceProvider services, CancellationToken ct) =>
        {
            if (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                return Results.Json(new { status = "ShuttingDown" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (controlPlaneEnabled)
            {
                await using var scope = services.CreateAsyncScope();
                if (!await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Database.CanConnectAsync(ct))
                {
                    return Results.Json(new { status = "DatabaseUnavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            }

            return Results.Ok(new { status = "Ready" });
        });

        // RFC 9116 security contact — served before the SPA fallback so it always returns the real file.
        app.MapGet("/.well-known/security.txt", (IOptions<GatewayOptions> opts, TimeProvider clock) =>
        {
            var o = opts.Value;
            var baseUrl = $"{o.PublicScheme}://{o.PublicDomain}";
            // RFC 9116 §2.5.5: the Expires date SHOULD be less than a year into the future.
            var expires = clock.GetUtcNow().AddYears(1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var content = $"""
                Contact: {baseUrl}/security
                Canonical: {baseUrl}/.well-known/security.txt
                Expires: {expires}
                Preferred-Languages: en
                Policy: {baseUrl}/security

                """;
            return Results.Text(content, "text/plain; charset=utf-8");
        });

        app.Map(TunnelProtocol.TunnelPath, (HttpContext context, TunnelConnectionHandler handler) => handler.HandleAsync(context))
            .RequireRateLimiting(TunnelConnectPolicy);

        app.MapDelete("/api/operator/tunnels/{subdomain}", OperatorEndpoints.StopTunnelAsync)
            .RequireRateLimiting(SensitivePolicy);

        if (dashboard is null)
        {
            app.MapGet("/", () => "AWID Gateway is running!");
        }
        else
        {
            // Client-side routes (/tokens, /activate, ...) load the SPA; unknown API paths stay 404. So do the CLI
            // distribution paths, which Caddy serves from the release storage: if one ever reaches the gateway,
            // 'irm https://awid.dev/install.ps1 | iex' must fail cleanly, not try to run the dashboard's HTML.
            // /.well-known/* paths must not fall through to the SPA either — security.txt and future well-known
            // resources have dedicated endpoints and return 404 when not found, not a stale SPA shell.
            // /health/* and /ready/* are infrastructure probe paths; sub-paths like /health/ready must return
            // 404, not the SPA, so probes (Caddy, Docker, monitoring) never get an HTML response by mistake.
            app.MapFallback(async context =>
            {
                if (context.Request.Path.StartsWithSegments("/api")
                    || context.Request.Path.Equals("/install.ps1", StringComparison.OrdinalIgnoreCase)
                    || context.Request.Path.Equals("/install.sh", StringComparison.OrdinalIgnoreCase)
                    || context.Request.Path.StartsWithSegments("/releases")
                    || context.Request.Path.StartsWithSegments("/.well-known")
                    || context.Request.Path.StartsWithSegments("/health")
                    || context.Request.Path.StartsWithSegments("/ready")
                    || !HttpMethods.IsGet(context.Request.Method))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.Headers.CacheControl = "no-cache";
                await context.Response.SendFileAsync(PrerenderedPage(dashboard, context.Request.Path) ?? dashboard.GetFileInfo("index.html"));
            });
        }

        return app;
    }

    /// <summary>
    /// The HTML the dashboard build wrote for a public page (pages/docs/installation.html for /docs/installation), with that
    /// page's own title, description and canonical address, so search engines read them before any JavaScript runs. Null
    /// for every other path, which gets index.html. Only lowercase letters, digits, hyphens and single slashes are looked up.
    /// </summary>
    internal static Microsoft.Extensions.FileProviders.IFileInfo? PrerenderedPage(Microsoft.Extensions.FileProviders.IFileProvider dashboard, PathString path)
    {
        var value = path.Value?.TrimEnd('/') ?? "";
        if (value.Length is 0 or > 100 || !System.Text.RegularExpressions.Regex.IsMatch(value, "^(/[a-z0-9]+(-[a-z0-9]+)*)+$"))
        {
            return null;
        }

        var file = dashboard.GetFileInfo($"pages{value}.html");
        return file.Exists && !file.IsDirectory ? file : null;
    }

    /// <summary>The built dashboard: <c>Gateway:DashboardPath</c>, else wwwroot, if it contains index.html.</summary>
    private static Microsoft.Extensions.FileProviders.IFileProvider? DashboardFiles(WebApplication app, GatewayOptions settings)
    {
        var path = settings.DashboardPath ?? app.Environment.WebRootPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(Path.Combine(path, "index.html")))
        {
            return null;
        }

        return new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.GetFullPath(path));
    }

    /// <summary>
    /// Applies pending EF Core migrations when <c>Database:MigrateOnStartup</c> is true (the Development default).
    /// Production deployments run migrations as an explicit release step instead; see docs/deployment.md.
    /// </summary>
    public static async Task MigrateIfConfiguredAsync(WebApplication app)
    {
        if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup")
            && !string.IsNullOrWhiteSpace(app.Configuration.GetControlPlaneConnectionString()))
        {
            await app.MigrateControlPlaneDatabaseAsync();
        }
    }

    /// <summary>True when <paramref name="digestHex"/> (64 hex digits, any case) is the SHA-256 of the UTF-8 <paramref name="secret"/>; compared in constant time.</summary>
    private static bool SecretMatchesDigest(string secret, string digestHex) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret)),
            Convert.FromHexString(digestHex));

    /// <summary>An absolute https URL; plain http only when the host is loopback (never leaves the machine: local tests).</summary>
    private static bool IsDeployApiUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    /// <summary>
    /// Validates a single <c>Gateway:AltDomains</c> entry and, on success, writes the normalized
    /// (lowercased, trailing-dot-stripped) hostname to <paramref name="normalized"/>.
    /// </summary>
    private static bool IsValidAltDomainEntry(string? entry, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(entry)) return false;
        var h = entry.Trim().TrimEnd('.');
        if (h.Length == 0) return false;
        if (h.Contains("://", StringComparison.Ordinal)) return false; // scheme
        if (h.Contains('/')) return false;                             // path
        if (h.Contains('*')) return false;                             // wildcard
        if (h.Contains(':')) return false;                             // port or IPv6 literal
        if (h.StartsWith('.') || h.EndsWith('.')) return false;        // empty label
        foreach (var label in h.Split('.'))
        {
            if (label.Length == 0 || label.Length > 63) return false;
            foreach (var c in label)
                if (!char.IsAsciiLetterOrDigit(c) && c != '-') return false;
            if (label[0] == '-' || label[^1] == '-') return false;
        }
        // Reject IP addresses — handled by the IP-bypass in HostValidationMiddleware, not via AltDomains.
        if (IPAddress.TryParse(h, out _)) return false;
        normalized = h.ToLowerInvariant();
        return true;
    }

    /// <summary>
    /// Rate-limit partition keyed on the client IP, with IPv6 /64 bucketing (one host typically controls a /64).
    /// Uses a sliding window to prevent burst attacks at minute boundaries.
    /// </summary>
    private static RateLimitPartition<string> PerIp(HttpContext context, int permitsPerMinute)
    {
        var ip = context.Connection.RemoteIpAddress;
        string key;
        if (ip is null)
        {
            key = "unknown";
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // Group the entire /64 prefix; a single host usually controls a /64 block.
            var bytes = ip.GetAddressBytes(); // 16 bytes
            for (var i = 8; i < 16; i++) bytes[i] = 0;
            key = $"v6:64/{new IPAddress(bytes)}";
        }
        else
        {
            key = ip.ToString();
        }

        return RateLimitPartition.GetSlidingWindowLimiter(key,
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = permitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6, // 10-second segments; smoother than a pure fixed window
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
            });
    }
}
