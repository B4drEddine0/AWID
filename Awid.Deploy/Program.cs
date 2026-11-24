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
builder.Services.AddHostedService<ReconciliationService>();
builder.Services.AddHostedService<DeletionRetryService>();
builder.Services.AddHostedService<UsageReporter>();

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
builder.Services.AddDeploymentUpdates();   // updates in place (PUT /deployments/{id}) and the recovery of interrupted ones
builder.Services.AddScoped<IRuntimeClient>(sp => sp.GetRequiredService<RuntimeClient>());

// ---- App -----------------------------------------------------------------------------

var app = builder.Build();

// Apply pending migrations on startup.
await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<DeployDbContext>().Database.MigrateAsync();
}

app.MapDeployApi();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Run();
