using System.Net.Http.Json;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Email;
using Awid.Gateway.ControlPlane;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Awid.Tests.Infrastructure;

/// <summary>
/// Runs only when AWID_TEST_POSTGRES (or the older MYTUNNEL_TEST_POSTGRES) holds an admin connection string
/// (for example "Host=127.0.0.1;Port=5432;Username=postgres;Password=..."). Otherwise the test is reported as skipped.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(PostgresTestDatabase.AdminConnectionString))
        {
            Skip = "Set AWID_TEST_POSTGRES to run PostgreSQL integration tests.";
        }
    }
}

/// <summary>The data-driven form of <see cref="PostgresFactAttribute"/>: skipped (not passed) without AWID_TEST_POSTGRES.</summary>
public sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute()
    {
        if (string.IsNullOrEmpty(PostgresTestDatabase.AdminConnectionString))
        {
            Skip = "Set AWID_TEST_POSTGRES to run PostgreSQL integration tests.";
        }
    }
}

/// <summary>A uniquely named, throwaway database per test.</summary>
public sealed class PostgresTestDatabase : IAsyncDisposable
{
    private PostgresTestDatabase(string name, string connectionString)
    {
        Name = name;
        ConnectionString = connectionString;
    }

    public static string? AdminConnectionString =>
        Environment.GetEnvironmentVariable("AWID_TEST_POSTGRES") is { Length: > 0 } current ? current : Environment.GetEnvironmentVariable("MYTUNNEL_TEST_POSTGRES");

    public string Name { get; }

    public string ConnectionString { get; }

    public static async Task<PostgresTestDatabase> CreateAsync()
    {
        var name = $"awid_test_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = name };
        return new PostgresTestDatabase(name, builder.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(AdminConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }
}

/// <summary>Gateway with the control plane enabled on a fresh database.</summary>
public sealed class ControlPlaneHost : IAsyncDisposable
{
    private ControlPlaneHost(PostgresTestDatabase database, GatewayHost gateway)
    {
        Database = database;
        Gateway = gateway;
    }

    public PostgresTestDatabase Database { get; }

    public GatewayHost Gateway { get; }

    public static async Task<ControlPlaneHost> StartAsync(
        IDictionary<string, string?>? overrides = null,
        string connectionStringName = ControlPlaneSetup.ConnectionStringName,
        IEmailSender? emailSender = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var database = await PostgresTestDatabase.CreateAsync();
        var settings = TestTokens.GatewaySettings(overrides);
        settings[$"ConnectionStrings:{connectionStringName}"] = database.ConnectionString;
        settings["Database:MigrateOnStartup"] = "true";
        settings.TryAdd("Gateway:AuthRequestsPerMinutePerIp", "1000");
        var emailRegistration = emailSender is null ? null : (Action<IServiceCollection>)(services => services.AddSingleton(emailSender));
        Action<IServiceCollection>? combined = emailRegistration is null && configureServices is null
            ? null
            : services => { emailRegistration?.Invoke(services); configureServices?.Invoke(services); };
        return new ControlPlaneHost(database, await GatewayHost.StartAsync(settings, 0, combined));
    }

    /// <summary>A browser-like API client: keeps cookies and sends the CSRF header.</summary>
    public ApiClient CreateClient() => new(Gateway.BaseUri);

    /// <summary>
    /// Registers and signs in a new user.
    /// By default the email is verified immediately via a direct database stamp so that tests focused on
    /// other features are not disrupted by the email-verification gate.  Pass <c>verifyEmail: false</c>
    /// when the test specifically exercises the unverified-user path.
    /// </summary>
    public async Task<ApiClient> CreateUserAsync(string email, string password = "correct horse battery", bool verifyEmail = true)
    {
        var client = CreateClient();
        using var response = await client.Http.PostAsJsonAsync("/api/auth/register", new { email, password });
        response.EnsureSuccessStatusCode();
        if (verifyEmail)
        {
            await VerifyEmailAsync(email);
        }
        return client;
    }

    /// <summary>Stamps <c>EmailVerifiedAt</c> directly in the database — bypasses the token email flow, for test setup only.</summary>
    public async Task VerifyEmailAsync(string email)
    {
        await using var scope = Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        await db.Users
            .Where(u => u.Email == email.ToLowerInvariant())
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailVerifiedAt, DateTimeOffset.UtcNow));
    }

    public async ValueTask DisposeAsync()
    {
        await Gateway.DisposeAsync();
        await Database.DisposeAsync();
    }
}

public sealed class ApiClient : IDisposable
{
    public ApiClient(Uri baseUri)
    {
        Cookies = new System.Net.CookieContainer();
        Http = new HttpClient(new HttpClientHandler { CookieContainer = Cookies, UseCookies = true })
        {
            BaseAddress = baseUri,
            Timeout = TimeSpan.FromSeconds(30),
        };
        Http.DefaultRequestHeaders.Add(ApiEndpoints.CsrfHeader, "1");
    }

    public HttpClient Http { get; }

    public System.Net.CookieContainer Cookies { get; }

    public void Dispose() => Http.Dispose();
}
