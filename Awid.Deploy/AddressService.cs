using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

public sealed record AddressView(string Subdomain, string PublicUrl, string Domain, string? PreviousUrl, DateTimeOffset? PreviousUntil);

public sealed record AddressRequest(string? Subdomain);

public sealed record SubdomainAvailability(string Subdomain, bool Available, string? Reason);

/// <summary>
/// Changes the subdomain a deployment is served at. Routing only: the container, its image, environment and data are not touched, and nothing restarts. The new address is served as soon as
/// the change is answered; the old one keeps serving the same app for <see cref="DeployOptions.AddressTransition"/>. The row is written first (it is what decides who holds an address) and
/// put back when the Runtime Manager refuses; <see cref="SyncAsync"/>, run by the reconciliation, repeats the row's addresses until the Runtime Manager has them.
/// </summary>
public sealed class AddressService(
    IAddressStore addresses, IDeploymentRepository repo, IRuntimeClient runtime, DomainLocks locks, DeploymentHistory history, IOptions<DeployOptions> options, TimeProvider time, ILogger<AddressService> logger)
{
    private DeployOptions O => options.Value;

    public string UrlOf(string subdomain) => $"https://{subdomain}.{O.PublicDomain}";

    public AddressView View(Deployment d)
    {
        var previous = d.PreviousSubdomain is { } p && d.PreviousSubdomainUntil > time.GetUtcNow() ? p : null;
        return new(d.CurrentSubdomain, UrlOf(d.CurrentSubdomain), O.PublicDomain, previous is null ? null : UrlOf(previous), previous is null ? null : d.PreviousSubdomainUntil);
    }

    /// <summary>What is wrong with a subdomain (its form, or a reserved name); null when it may be asked for.</summary>
    public static string? Problem(string? subdomain) =>
        subdomain is { Length: > 0 and < 3 } ? "The subdomain must be 3-63 characters of a-z, 0-9 and '-', starting and ending with a letter or digit."
        : TenantNaming.DeploymentNameProblem(subdomain)?.Replace("Deployment name", "The subdomain", StringComparison.Ordinal).Replace("1-63", "3-63", StringComparison.Ordinal);

    public async Task<SubdomainAvailability> CheckAsync(string subdomain, string? deploymentId, CancellationToken ct)
    {
        if (Problem(subdomain) is { } problem) return new(subdomain, false, problem);
        return await addresses.HolderAsync(subdomain, deploymentId, ct) is null ? new(subdomain, true, null) : new(subdomain, false, $"{subdomain}.{O.PublicDomain} is already in use.");
    }

    public async Task<(AddressChangeOutcome Outcome, AddressView? View, string? Failure)> ChangeAsync(Deployment deployment, string subdomain, CancellationToken abandon)
    {
        var id = deployment.DeploymentId;
        using var held = await locks.LockAsync(id, abandon);   // what is pushed to the Runtime Manager is always the latest row

        var result = await addresses.ChangeAsync(id, deployment.UserId, subdomain, UrlOf(subdomain), time.GetUtcNow() + O.AddressTransition, CancellationToken.None);
        if (result.Outcome is AddressChangeOutcome.Unchanged) return (result.Outcome, View(result.Before!), null);
        if (result.Outcome is not AddressChangeOutcome.Changed) return (result.Outcome, null, null);

        var before = result.Before!;
        var now = (await repo.GetAsync(id, CancellationToken.None))!;
        try
        {
            // False: it does not run now (it is stopped). It is started with these addresses.
            await runtime.SetSubdomainsAsync(id, now.RoutedSubdomains(time.GetUtcNow())!, abandon);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The address of deployment {DeploymentId} could not be applied; the previous one is put back.", id);
            await addresses.RestoreAsync(before, subdomain, CancellationToken.None);
            // The Runtime Manager may have applied it although no answer came: say again what is of record.
            try { await runtime.SetSubdomainsAsync(id, before.RoutedSubdomains(time.GetUtcNow()) ?? [before.Name], abandon); }
            catch (Exception again) { logger.LogWarning(again, "The previous address of deployment {DeploymentId} could not be confirmed; the reconciliation repeats it.", id); }

            return (AddressChangeOutcome.Changed, null, ex is RuntimeException { StatusCode: System.Net.HttpStatusCode.Conflict }
                ? $"{subdomain}.{O.PublicDomain} could not be taken: it is still in use. Nothing was changed; choose another one or try again in a few minutes."
                : $"The address could not be changed right now. Your app is still at {before.PublicUrl}. Try again in a moment.");
        }

        logger.LogInformation("User {UserId} moved deployment {DeploymentId} ({Name}) from {Old} to {New}.", deployment.UserId, id, deployment.Name, before.CurrentSubdomain, subdomain);
        await history.RecordAsync(now, DeploymentEventTypes.AddressChanged, DeploymentActors.Owner,
            $"Moved from {before.CurrentSubdomain}.{O.PublicDomain} to {subdomain}.{O.PublicDomain}. The previous address keeps working until {now.PreviousSubdomainUntil:yyyy-MM-dd HH:mm} UTC.");
        return (AddressChangeOutcome.Changed, View(now), null);
    }

    /// <summary>Makes the Runtime Manager serve a running deployment where its row says, and gives up a previous address whose time is over. Cheap when nothing differs.</summary>
    public async Task SyncAsync(Deployment seen, bool running, CancellationToken ct)
    {
        if (seen.Subdomain is null) return;
        using var held = await locks.LockAsync(seen.DeploymentId, ct);
        if (await repo.GetAsync(seen.DeploymentId, ct) is not { StoppedAt: null, Subdomain: not null } row) return;

        var now = time.GetUtcNow();
        if (running) await runtime.SetSubdomainsAsync(row.DeploymentId, row.RoutedSubdomains(now)!, ct);
        if (row.PreviousSubdomain is { } previous && row.PreviousSubdomainUntil <= now) await addresses.ReleasePreviousAsync(row.DeploymentId, previous, ct);   // only after it is no longer served
    }
}

/// <summary><c>GET</c> and <c>PUT /api/deploy/deployments/{id}/address</c>, and <c>GET /api/deploy/subdomains/{name}</c> (is it free?).</summary>
public static class AddressEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/deployments/{id}/address", GetAsync);
        group.MapPut("/deployments/{id}/address", ChangeAsync);
        group.MapGet("/subdomains/{name}", CheckAsync);
    }

    private static async Task<IResult> CheckAsync(string name, string? deployment, HttpContext http, AddressService service, CancellationToken ct)
    {
        if (DeployEndpoints.IdentityOf(http) is null) return Results.Unauthorized();
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(await service.CheckAsync(name.Trim().ToLowerInvariant(), deployment, ct));
    }

    private static async Task<IResult> GetAsync(string id, HttpContext http, IDeploymentRepository repo, AddressService service, CancellationToken ct)
    {
        if (DeployEndpoints.IdentityOf(http) is not { } identity) return Results.Unauthorized();
        var deployment = await repo.GetAsync(id, ct);
        return deployment is null || deployment.UserId != identity.UserId || deployment.StoppedAt is not null ? Results.NotFound() : Results.Ok(service.View(deployment));
    }

    private static async Task<IResult> ChangeAsync(
        string id, AddressRequest body, HttpContext http, IDeploymentRepository repo, AddressService service, CoreApiClient coreApi, IRuntimeClient runtime,
        IHostApplicationLifetime lifetime, ILogger<AddressService> logger, CancellationToken ct)
    {
        if (DeployEndpoints.IdentityOf(http) is not { } identity) return Results.Unauthorized();
        if (!identity.EmailVerified)
            return Results.Json(new ProblemDetails { Title = "Email not verified", Detail = "Please verify your email address before changing a deployment.", Status = 403 }, statusCode: 403);

        var subdomain = body.Subdomain?.Trim().ToLowerInvariant() ?? "";
        if (AddressService.Problem(subdomain) is { } problem)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["subdomain"] = [problem] }, title: "Invalid subdomain", statusCode: 400);

        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId || deployment.StoppedAt is not null) return Results.NotFound();
        if (deployment.CreationCompletedAt is null)
            return Results.Problem("The deployment is still being created. Try again when it runs.", statusCode: 409, title: "Still being created");

        var (entitlements, refusal) = await DeployEndpoints.LookupEntitlementsAsync(coreApi, identity.UserId, "The address was not changed.", logger, ct);
        if (entitlements is null) return refusal!;
        if (!await runtime.IsAvailableAsync(ct))
            return Results.Problem("The deployment runtime is temporarily unavailable. Please try again. The address was not changed.", statusCode: 503, title: "Runtime Manager unavailable");

        ct.ThrowIfCancellationRequested();   // the last point at which the caller can still say no
        var (outcome, view, failure) = await service.ChangeAsync(deployment, subdomain, lifetime.ApplicationStopping);
        return outcome switch
        {
            AddressChangeOutcome.NotFound => Results.NotFound(),
            AddressChangeOutcome.InUse => Results.Problem("That address is already in use. Choose another one. Nothing was changed.", statusCode: 409, title: "Subdomain unavailable"),
            _ when failure is not null => Results.Problem(failure, statusCode: 502, title: "Address not changed"),
            _ => Results.Ok(view),
        };
    }
}
