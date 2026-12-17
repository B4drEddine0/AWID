using System.Net.Sockets;
using Awid.Deploy;
using Awid.Deploy.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Secrets arrive as systemd credentials (LoadCredential= in awid-deploy-api.service), never as environment variables; added last so they win. See SystemdCredentials.
builder.Configuration.AddSystemdCredentials(Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY"));

// ---- Configuration validation --------------------------------------------------------

builder.Services.Configure<DeployOptions>(
    builder.Configuration.GetSection(DeployOptions.SectionName));

builder.Services.AddOptions<DeployOptions>()
    .ValidateOnStart()
    .Validate(o => !string.IsNullOrEmpty(o.CoreUrl), "Deploy:CoreUrl is required")
    .Validate(o => !string.IsNullOrEmpty(o.DeployCoreServiceSecret), "Deploy:DeployCoreServiceSecret is required")
    .Validate(o => o.GatewayDeployServiceTokenSha256Problem() is null, "Deploy:GatewayDeployServiceTokenSha256 is required and must be a SHA-256 digest in hex (exactly 64 characters)")
    .Validate(o => o.PublicRegistryHostProblem() is null, "Deploy:PublicRegistryHost must be a lower-case host name without a scheme or a path, or empty")
    .Validate(o => o.AcrHostnameProblem() is null, "Deploy:AcrHostname is required and must be the registry host (the same as Runtime:AcrHostname)");

// ---- Database ------------------------------------------------------------------------

var connectionString = builder.Configuration.GetConnectionString(DeployOptions.ConnectionStringName)
    ?? throw new InvalidOperationException(
        $"ConnectionStrings:{DeployOptions.ConnectionStringName} is required. " +
        "Set it in appsettings.json or as CONNECTIONSTRINGS__AWIDEPLOY environment variable.");

builder.Services.AddDbContext<DeployDbContext>(db => db
    .UseNpgsql(connectionString)
    .UseSnakeCaseNamingConvention());

builder.Services.AddScoped<DeploymentRepository>();
builder.Services.AddScoped<IDeploymentRepository>(sp => sp.GetRequiredService<DeploymentRepository>());
builder.Services.AddScoped<IDeploymentEventStore, DeploymentEventStore>();
// Custom domains (off unless Deploy:CustomDomains:Enabled and the VM's public addresses are configured).
builder.Services.AddScoped<DomainRepository>();
builder.Services.AddScoped<IDomainRepository>(sp => sp.GetRequiredService<DomainRepository>());
builder.Services.AddHttpClient(DohDnsLookup.ClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<IDnsLookup, DohDnsLookup>();
builder.Services.AddScoped<DomainChecks>();
builder.Services.AddScoped<DomainService>();
builder.Services.AddSingleton<DomainLocks>();   // one lock per deployment for every change of its custom domains (DomainService)
builder.Services.AddHostedService<DomainMonitor>();
builder.Services.AddHostedService<ReconciliationService>();
builder.Services.AddHostedService<DeletionRetryService>();
builder.Services.AddHostedService<UsageReporter>();
// AWID Deploy requires an active paid plan: running deployments of an account without one are stopped (never deleted) after Deploy:Eligibility:GracePeriod.
builder.Services.AddSingleton<EligibilityEnforcer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EligibilityEnforcer>());

// ---- HTTP clients --------------------------------------------------------------------

builder.Services.AddCoreApiHttpClient();   // 30-second request timeout, no automatic redirects (see CoreApiHttpClient)

builder.Services.AddHttpClient("runtime-socket")
    .ConfigurePrimaryHttpMessageHandler(sp =>
    {
        var opts = sp.GetRequiredService<IOptions<DeployOptions>>().Value;
        return RuntimeClient.CreateSocketHandler(opts.RuntimeSocketPath);
    })
    .ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan);   // every request has its own timeout (RuntimeClient)

// ---- Services ------------------------------------------------------------------------

builder.Services.AddScoped<GatewayTokenAuthFilter>();
builder.Services.AddScoped<CoreApiClient>();
builder.Services.AddScoped<RuntimeClient>();
builder.Services.AddScoped<DeletionConfirmer>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddDeploymentUpdates();   // updates in place (PUT /deployments/{id}), restarts, and the recovery of interrupted ones
builder.Services.AddDeployEnvironmentProtection();   // tenants' environment variables are protected with a key ring in Deploy:KeyDirectory (see EnvironmentProtection.cs)
builder.Services.AddScoped<IRuntimeClient>(sp => sp.GetRequiredService<RuntimeClient>());
builder.Services.AddSingleton<RegistryAlias>();   // users see the registry's public name only
builder.Services.AddScoped<IAddressStore, AddressStore>();
builder.Services.AddScoped<AddressService>();     // the subdomain a deployment is served at
// Build variables and automatic image builds (off unless the Runtime Manager has a builder image).
builder.Services.AddScoped<IBuildStore, BuildStore>();
builder.Services.AddScoped<IImageBuildClient>(sp => sp.GetRequiredService<RuntimeClient>());
builder.Services.AddScoped<IPushCredentials>(sp => sp.GetRequiredService<CoreApiClient>());
builder.Services.AddSingleton<SourceArchive>();
builder.Services.AddSingleton<BuildSignal>();
builder.Services.AddScoped<BuildService>();
builder.Services.AddHostedService<BuildWorker>();

// ---- App -----------------------------------------------------------------------------

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    // Fail closed, before anything else: an API that cannot protect the tenants' secrets (no key ring, a directory it cannot write) does not run. Throws and ends the process.
    var protector = scope.ServiceProvider.GetRequiredService<IEnvironmentProtector>();
    protector.SelfTest();

    // Apply pending migrations on startup.
    var db = scope.ServiceProvider.GetRequiredService<DeployDbContext>();
    await db.Database.MigrateAsync();

    // Environments saved in the clear (before they were protected) are rewritten in the protected form. Idempotent; see EnvironmentEncryptionMigration.
    await EnvironmentEncryptionMigration.RunAsync(db, protector, app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EnvironmentEncryptionMigration"), app.Lifetime.ApplicationStopping);
}

app.Use((http, next) => app.Services.GetRequiredService<RegistryAlias>().InvokeAsync(http, next));
app.MapDeployApi();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Run();
