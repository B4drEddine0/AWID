using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Security.Claims;
using AcsEmail = Azure.Communication.Email;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Awid.ControlPlane;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Email;
using Awid.ControlPlane.Services;
using Awid.Gateway.Tunnels;

namespace Awid.Gateway.ControlPlane;

public static class ControlPlaneSetup
{
    // The cookie, its scheme and the session claim keep the names from before the AWID rename: they are part of
    // every issued dashboard cookie, and renaming them would sign every user out.
    public const string CookieScheme = "mytunnel";
    public const string SessionClaim = "mytunnel:session";

    /// <summary>Request-scoped claim ("true" when the user's email is verified); derived per request, never stored in the cookie.</summary>
    public const string EmailVerifiedClaim = "email_verified";
    public const string ConnectionStringName = "Awid";

    /// <summary>Read when <c>ConnectionStrings:Awid</c> is not set, for configurations from before the rename.</summary>
    public const string LegacyConnectionStringName = "MyTunnel";

    /// <summary><c>ConnectionStrings:Awid</c>, or the older <c>ConnectionStrings:MyTunnel</c>.</summary>
    public static string? GetControlPlaneConnectionString(this IConfiguration configuration) =>
        configuration.GetConnectionString(ConnectionStringName) is { } current && !string.IsNullOrWhiteSpace(current)
            ? current
            : configuration.GetConnectionString(LegacyConnectionStringName);

    /// <summary>
    /// Enables accounts, tokens and the API when <c>ConnectionStrings:Awid</c> is configured.
    /// Without it the gateway runs in standalone development mode (static tokens, no dashboard API).
    /// </summary>
    public static bool AddGatewayControlPlane(this WebApplicationBuilder builder, GatewayOptions gateway)
    {
        var connectionString = builder.Configuration.GetControlPlaneConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        var services = builder.Services;
        var isDev = builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing");
        services.AddControlPlane(connectionString);
        services.AddOptions<ControlPlaneOptions>()
            .Bind(builder.Configuration.GetSection(ControlPlaneOptions.SectionName))
            .PostConfigure<IOptions<GatewayOptions>>((controlPlane, gatewayOptions) =>
                controlPlane.ReservedSubdomains = gatewayOptions.Value.ReservedSubdomains)
            .Validate(
                o => string.IsNullOrWhiteSpace(o.TurnstileSecretKey) == string.IsNullOrWhiteSpace(o.TurnstileSiteKey),
                "ControlPlane:TurnstileSecretKey and ControlPlane:TurnstileSiteKey must both be set or both be empty.")
            .Validate(
                o => isDev || !string.IsNullOrWhiteSpace(o.DashboardUrl),
                "ControlPlane:DashboardUrl is required in non-Development environments. " +
                "Password-reset and email-verification links will be malformed without it. " +
                "Set DASHBOARD_URL in deploy/.env (see docs/deployment.md).")
            .ValidateOnStart();

        // Later registrations win: these replace the standalone defaults.
        services.AddSingleton<StaticTokenAuthenticator>();
        services.AddSingleton<ITunnelAuthenticator, DbTunnelAuthenticator>();
        services.AddSingleton<ISubdomainClaimPolicy, DbSubdomainClaimPolicy>();
        services.AddSingleton<UsageAggregator>();
        services.AddScoped<DeployEntitlementResolver>();   // the one decision behind /api/me/deploy and /api/internal/users/{id}/entitlements
        services.AddScoped<Admin.PlatformSettings>();      // the administrators' runtime switches (registrations, new deployments, the Free plan, plan availability)
        services.AddScoped<Admin.AdminAudit>();            // the append-only administrators' audit trail
        services.AddScoped<Admin.ManualSubscriptions>();   // administrators' subscriptions; never the payment provider's
        services.AddScoped<Admin.DeployAdminClient>();     // the Deploy API's administrator routes
        // The Paddle provider when its three credentials are set (environment variables or user secrets, never a file) and the section is valid: the sandbox outside Production, live ONLY
        // in Production with live credentials (PaddleCatalogOptions.Problem decides). Otherwise no provider: checkouts are "coming soon".
        var paddle = builder.Configuration.GetSection(Billing.PaddleCatalogOptions.SectionName).Get<Billing.PaddleCatalogOptions>() ?? new Billing.PaddleCatalogOptions();
        var paddleDomain = builder.Configuration["Gateway:PublicDomain"];
        if (paddle.HasCredentials && paddle.Problem(builder.Environment.IsProduction(), paddleDomain) is null)
        {
            services.AddHttpClient(Billing.Paddle.PaddleApi.HttpClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(20);
                c.MaxResponseContentBufferSize = Billing.Paddle.PaddleApi.MaxAnswerBytes;
            });
            services.AddSingleton<Billing.Paddle.PaddleApi>();
            services.AddSingleton<Billing.IPaymentProvider, Billing.Paddle.PaddlePaymentProvider>();
            services.AddHostedService<Billing.BillingReconciler>();
        }
        services.TryAddSingleton<Billing.IPaymentProvider, Billing.NoPaymentProvider>();
        services.AddScoped<Billing.BillingService>();
        // The approximate dirham amounts on the pricing page (plans are charged in USD). Read on the server, cached; a fixed, labelled approximation when no rate is known.
        services.AddOptions<Billing.DisplayCurrencyOptions>().Bind(builder.Configuration.GetSection(Billing.DisplayCurrencyOptions.SectionName))
            .Validate(Billing.DisplayCurrencyOptions.IsValid, $"{Billing.DisplayCurrencyOptions.SectionName} is invalid: Source must be exchangerate-api or fixed, Url https, the hours positive (MaxAgeHours >= RefreshHours) and FallbackMadPerUsd between 1 and 100.")
            .ValidateOnStart();
        services.AddHttpClient(Billing.ExchangeRateService.HttpClientName)
            .ConfigureHttpClient(c => c.MaxResponseContentBufferSize = Billing.ExchangeRateService.MaxAnswerBytes)
            .SetHandlerLifetime(TimeSpan.FromHours(1));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<Billing.ExchangeRateService>();
        // The Paddle settings. An invalid or mismatched section (a sandbox credential in Production, a live one anywhere else, a half-configured live section, a wrong prefix) stops the Gateway at startup.
        var isProduction = builder.Environment.IsProduction();
        services.AddOptions<Billing.PaddleCatalogOptions>().Bind(builder.Configuration.GetSection(Billing.PaddleCatalogOptions.SectionName))
            .Validate(o => o.Problem(isProduction, paddleDomain) is null,
                $"{Billing.PaddleCatalogOptions.SectionName} is invalid: the sandbox is accepted outside Production and live only in Production, each with its own credentials, a product id and one price id per paid plan (see docs/paddle-live.md).")
            .ValidateOnStart();
        services.AddSingleton<IUsageSink>(sp => sp.GetRequiredService<UsageAggregator>());
        services.AddHostedService(sp => sp.GetRequiredService<UsageAggregator>());
        services.AddHostedService<RetentionWorker>();
        // Registry credential janitor: deletes Azure tokens/scope maps of revoked credentials. Does nothing unless Gateway:Registry:Enabled.
        services.TryAddSingleton(new Registry.RegistryJanitorOptions());
        services.TryAddSingleton<Registry.RegistryJanitorState>();
        services.AddSingleton<Registry.RegistryCredentialJanitor>();
        services.AddHostedService(sp => sp.GetRequiredService<Registry.RegistryCredentialJanitor>());

        // Email sender: ACS in production, DevEmailSender in development, DisabledEmailSender when opted out.
        var emailSection = builder.Configuration.GetSection(EmailOptions.SectionName);
        var emailConfig = emailSection.Get<EmailOptions>() ?? new EmailOptions();

        services.AddOptions<EmailOptions>().Bind(emailSection);

        if (!emailConfig.Enabled)
        {
            services.AddSingleton<IEmailSender, DisabledEmailSender>();
        }
        else if (!string.IsNullOrWhiteSpace(emailConfig.ConnectionString)
            && !string.IsNullOrWhiteSpace(emailConfig.SenderAddress))
        {
            var acsClient = new AcsEmail.EmailClient(emailConfig.ConnectionString);
            services.AddSingleton(acsClient);
            services.AddSingleton<IEmailSender, AcsEmailSender>();
        }
        else if (isDev)
        {
            services.AddSingleton<IEmailSender, DevEmailSender>();
        }
        else
        {
            // Non-development with no ACS config: register a placeholder and fail at startup.
            services.AddSingleton<IEmailSender, DisabledEmailSender>();
            services.AddOptions<EmailOptions>()
                .Validate(_ => false,
                    "Email:ConnectionString and Email:SenderAddress are required in non-Development environments " +
                    "when Email:Enabled is true. Set Email:Enabled=false to disable email delivery.")
                .ValidateOnStart();
        }

        services.AddHttpClient("turnstile")
            .SetHandlerLifetime(TimeSpan.FromMinutes(5));
        services.AddSingleton<TurnstileService>();

        services.AddDataProtection()
            // Unchanged by the AWID rename: the name isolates the keys protecting cookies, and changing it invalidates them.
            .SetApplicationName("MyTunnel")
            .PersistKeysToDbContext<AwidDbContext>();

        var https = gateway.PublicScheme == "https";
        services.AddAuthentication(CookieScheme).AddCookie(CookieScheme, cookie =>
        {
            // __Host- cookies are host-only, Secure and Path=/, so tunnel subdomains can never read or overwrite them.
            cookie.Cookie.Name = https ? "__Host-mytunnel" : "mytunnel";
            cookie.Cookie.HttpOnly = true;
            cookie.Cookie.SameSite = SameSiteMode.Strict;
            cookie.Cookie.SecurePolicy = https ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            cookie.Cookie.Path = "/";
            cookie.SlidingExpiration = false;
            cookie.Events = new CookieAuthenticationEvents
            {
                OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                },
                OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                },
                // The cookie only names a server-side session; every request checks it is still live.
                OnValidatePrincipal = async context =>
                {
                    var sessionId = context.Principal?.FindFirstValue(SessionClaim);
                    var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountService>();
                    var user = Guid.TryParse(sessionId, out var id)
                        ? await accounts.ValidateSessionAsync(id, context.HttpContext.RequestAborted)
                        : null;
                    if (user is null)
                    {
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(CookieScheme);
                        return;
                    }

                    // Expose the CURRENT email and email-verification state for this request only. Both are derived
                    // from the account record on every request (not baked into the cookie at sign-in), so a verified
                    // email or a changed address takes effect immediately without re-login. Any email claims already on
                    // the principal are dropped first, so only the values from the trusted account record can exist.
                    // ReplacePrincipal without ShouldRenew does not rewrite the cookie, which is also encrypted, so a
                    // client can never supply these claims itself.
                    if (context.Principal is not null)
                    {
                        context.ReplacePrincipal(WithAccountClaims(context.Principal, user));
                    }
                },
            };
        });
        services.AddAuthorization();
        return true;
    }

    /// <summary>
    /// Returns a copy of <paramref name="principal"/> carrying the user's email (<see cref="ClaimTypes.Email"/>) and, when
    /// verified, <see cref="EmailVerifiedClaim"/>, both taken from the trusted <paramref name="user"/> record. Existing
    /// claims of those types are discarded.
    /// </summary>
    public static ClaimsPrincipal WithAccountClaims(ClaimsPrincipal principal, User user)
    {
        var identity = new ClaimsIdentity(
            principal.Claims.Where(c => c.Type != ClaimTypes.Email && c.Type != EmailVerifiedClaim),
            CookieScheme);
        identity.AddClaim(new Claim(ClaimTypes.Email, user.Email));
        if (user.EmailVerifiedAt is not null)
        {
            identity.AddClaim(new Claim(EmailVerifiedClaim, "true"));
        }

        return new ClaimsPrincipal(identity);
    }

    public static async Task MigrateControlPlaneDatabaseAsync(this WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Database.MigrateAsync();
    }

    public static Guid GetUserId(this ClaimsPrincipal principal) => Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public static Guid GetSessionId(this ClaimsPrincipal principal) => Guid.Parse(principal.FindFirstValue(SessionClaim)!);
}
