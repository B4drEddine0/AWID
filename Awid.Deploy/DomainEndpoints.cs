using Awid.Deploy.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>The body of <c>POST /api/deploy/deployments/{id}/domains</c>.</summary>
public sealed record AddDomainRequest(string? Hostname);

/// <summary>
/// Custom domains of a deployment, for its owner (behind the Gateway's proxy, like everything under <c>/api/deploy</c>):
/// <list type="bullet">
/// <item><c>GET /deployments/{id}/domains</c>: the deployment's domains with their DNS records, status and certificate, and the account's allowance.</item>
/// <item><c>POST /deployments/{id}/domains</c> <c>{"hostname": "app.example.com"}</c>: claim a name (201).</item>
/// <item><c>GET /deployments/{id}/domains/{domainId}</c>: one domain.</item>
/// <item><c>POST /deployments/{id}/domains/{domainId}/verify</c>: check its DNS now (the monitor also does, every few minutes).</item>
/// <item><c>DELETE /deployments/{id}/domains/{domainId}</c>: remove it (204); it leaves the route at once.</item>
/// <item><c>POST /deployments/{id}/domains/{domainId}/suspend</c>: stop serving it, keeping everything (for example to keep another one after a downgrade).</item>
/// <item><c>POST /deployments/{id}/domains/{domainId}/resume</c>: serve it again, if the plan has room (409 otherwise).</item>
/// </list>
/// Another user's deployment or domain is answered 404, as if it did not exist.
/// </summary>
public static class DomainEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/deployments/{id}/domains", ListAsync);
        group.MapPost("/deployments/{id}/domains", AddAsync);
        group.MapGet("/deployments/{id}/domains/{domainId:guid}", GetAsync);
        group.MapPost("/deployments/{id}/domains/{domainId:guid}/verify", VerifyAsync);
        group.MapDelete("/deployments/{id}/domains/{domainId:guid}", RemoveAsync);
        group.MapPost("/deployments/{id}/domains/{domainId:guid}/suspend", SuspendAsync);
        group.MapPost("/deployments/{id}/domains/{domainId:guid}/resume", ResumeAsync);
    }

    private static IResult Unavailable() =>
        Results.Problem("Custom domains are not available on this platform yet.", statusCode: 503, title: "Custom domains unavailable");

    /// <summary>The caller's own, not deleted deployment, or the answer to give instead.</summary>
    private static async Task<(Deployment? Deployment, IResult? Refusal)> OwnDeploymentAsync(string id, HttpContext http, IDeploymentRepository repo, CancellationToken ct)
    {
        var identity = DeployEndpoints.IdentityOf(http);
        if (identity is null) return (null, Results.Unauthorized());
        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId || deployment.StoppedAt is not null) return (null, Results.NotFound());
        return (deployment, null);
    }

    private static async Task<IResult> ListAsync(string id, HttpContext http, IDeploymentRepository repo, IDomainRepository domains, DomainService service,
        CoreApiClient coreApi, IOptions<DeployOptions> options, ILogger<DomainService> logger, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnDeploymentAsync(id, http, repo, ct);
        if (deployment is null) return refusal!;
        var views = new List<DomainView>();
        foreach (var d in await domains.ListForDeploymentAsync(id, ct)) views.Add(await service.ViewAsync(d, deployment, ct));

        int? max = null;
        try { max = (await coreApi.GetEntitlementsAsync(deployment.UserId, ct))?.CustomDomainLimit ?? 0; }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "The custom-domain allowance could not be read"); }

        return Results.Ok(new
        {
            available = options.Value.CustomDomains.Available,
            used = await domains.CountOpenForUserAsync(deployment.UserId, ct),
            max,
            domains = views,
        });
    }

    private static async Task<IResult> AddAsync(string id, AddDomainRequest body, HttpContext http, IDeploymentRepository repo, DomainService service,
        CoreApiClient coreApi, IOptions<DeployOptions> options, ILogger<DomainService> logger, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnDeploymentAsync(id, http, repo, ct);
        if (deployment is null) return refusal!;
        if (!DeployEndpoints.IdentityOf(http)!.EmailVerified)
            return Results.Problem("Please verify your email address before adding a domain.", statusCode: 403, title: "Email not verified");
        if (!options.Value.CustomDomains.Available) return Unavailable();

        var (hostname, problem) = service.Normalize(body.Hostname);
        if (hostname is null) return Results.Problem(problem, statusCode: 400, title: "Invalid domain name");

        var (entitlements, noAccess) = await DeployEndpoints.LookupEntitlementsAsync(coreApi, deployment.UserId, "Nothing was added.", logger, ct);
        if (entitlements is null) return noAccess!;
        var max = entitlements.CustomDomainLimit;
        if (max == 0)
            return Results.Problem("Your plan does not include custom domains. Move to a plan that does to add one.", statusCode: 403, title: "Custom domains not included");

        var (outcome, domain) = await service.AddAsync(deployment, hostname, max, ct);
        return outcome switch
        {
            DomainClaimOutcome.Claimed => Results.Created($"/api/deploy/deployments/{id}/domains/{domain!.Id}", await service.ViewAsync(domain, deployment, ct)),
            DomainClaimOutcome.LimitReached => Results.Problem(
                $"Your plan includes up to {DeployEndpoints.Plural(max, "custom domain")}, and you have reached it. Remove a domain you no longer need, or move to a larger plan. Nothing was added.",
                statusCode: 409, title: "Custom domain limit reached"),
            DomainClaimOutcome.AlreadyClaimedByYou => Results.Problem($"You have already added {hostname}.", statusCode: 409, title: "Domain already added"),
            _ => Results.Problem($"{hostname} is already connected to an AWID deployment. If it is yours, remove it there first; otherwise contact support.",
                statusCode: 409, title: "Domain already in use"),
        };
    }

    /// <summary>The caller's domain of the caller's deployment, or the answer to give instead.</summary>
    private static async Task<(Deployment? Deployment, CustomDomain? Domain, IResult? Refusal)> OwnDomainAsync(
        string id, Guid domainId, HttpContext http, IDeploymentRepository repo, IDomainRepository domains, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnDeploymentAsync(id, http, repo, ct);
        if (deployment is null) return (null, null, refusal);
        var domain = await domains.GetAsync(domainId, ct);
        if (domain is null || domain.DeploymentId != id || domain.UserId != deployment.UserId || domain.RemovedAt is not null) return (null, null, Results.NotFound());
        return (deployment, domain, null);
    }

    private static async Task<IResult> GetAsync(string id, Guid domainId, HttpContext http, IDeploymentRepository repo, IDomainRepository domains, DomainService service, CancellationToken ct)
    {
        var (deployment, domain, refusal) = await OwnDomainAsync(id, domainId, http, repo, domains, ct);
        if (domain is null) return refusal!;
        return Results.Ok(await service.ViewAsync(domain, deployment!, ct));
    }

    private static async Task<IResult> VerifyAsync(string id, Guid domainId, HttpContext http, IDeploymentRepository repo, IDomainRepository domains, DomainService service,
        IOptions<DeployOptions> options, CancellationToken ct)
    {
        var (deployment, domain, refusal) = await OwnDomainAsync(id, domainId, http, repo, domains, ct);
        if (domain is null) return refusal!;
        if (!options.Value.CustomDomains.Available) return Unavailable();

        // The plan first: a domain beyond it (or of an account without a plan) must not be connected by a check. Unreadable plan: nothing is activated.
        if (await service.EnforcePlanAsync(deployment!.UserId, ct) == PlanCheck.Unknown) return PlanUnknown();
        var now = await service.CheckAsync(domain.Id, deployment, DeploymentActors.Owner, mayActivate: true, ct);
        if (now is null) return Results.NotFound();
        if (now.Status == CustomDomainStatuses.Active) await service.RefreshCertificateAsync(now.Id, now.DeploymentId, ct);
        var current = await domains.GetAsync(now.Id, ct);
        return current is null || current.RemovedAt is not null ? Results.NotFound() : Results.Ok(await service.ViewAsync(current, deployment, ct));
    }

    private static IResult PlanUnknown() => Results.Problem(
        "The platform could not check your plan right now, so nothing was connected. This is a problem of the platform, not of your account: try again later.",
        statusCode: 503, title: "Plan could not be checked");

    private static async Task<IResult> SuspendAsync(string id, Guid domainId, HttpContext http, IDeploymentRepository repo, IDomainRepository domains, DomainService service, CancellationToken ct)
    {
        var (deployment, domain, refusal) = await OwnDomainAsync(id, domainId, http, repo, domains, ct);
        if (domain is null) return refusal!;
        // Suspending only ever reduces what is served: allowed without a plan check, like a stop.
        var now = await service.SuspendAsync(domain.Id, deployment!, ct);
        return now is null ? Results.NotFound() : Results.Ok(await service.ViewAsync(now, deployment!, ct));
    }

    private static async Task<IResult> ResumeAsync(string id, Guid domainId, HttpContext http, IDeploymentRepository repo, IDomainRepository domains, DomainService service,
        CoreApiClient coreApi, IOptions<DeployOptions> options, ILogger<DomainService> logger, CancellationToken ct)
    {
        var (deployment, domain, refusal) = await OwnDomainAsync(id, domainId, http, repo, domains, ct);
        if (domain is null) return refusal!;
        if (!DeployEndpoints.IdentityOf(http)!.EmailVerified)
            return Results.Problem("Please verify your email address before resuming a domain.", statusCode: 403, title: "Email not verified");
        if (!options.Value.CustomDomains.Available) return Unavailable();

        var (entitlements, noAccess) = await DeployEndpoints.LookupEntitlementsAsync(coreApi, deployment!.UserId, "Nothing was resumed.", logger, ct);
        if (entitlements is null) return noAccess!;
        var max = entitlements.CustomDomainLimit;
        var (outcome, now) = await service.ResumeAsync(domain.Id, deployment, max, ct);
        return outcome switch
        {
            ResumeOutcome.NotFound => Results.NotFound(),
            ResumeOutcome.LimitReached => Results.Problem(
                max == 0
                    ? "Your plan does not include custom domains, so this one stays suspended. It is kept with all its settings; move to a plan that includes custom domains to serve it again."
                    : $"Your plan includes up to {DeployEndpoints.Plural(max, "custom domain")}, and that many are in use. Suspend or remove another one first; this one stays suspended.",
                statusCode: 409, title: "Custom domain limit reached"),
            _ => Results.Ok(await service.ViewAsync(now!, deployment, ct)),
        };
    }

    private static async Task<IResult> RemoveAsync(string id, Guid domainId, HttpContext http, IDeploymentRepository repo, IDomainRepository domains, DomainService service, CancellationToken ct)
    {
        var (deployment, domain, refusal) = await OwnDomainAsync(id, domainId, http, repo, domains, ct);
        if (domain is null) return refusal!;
        if (!DeployEndpoints.IdentityOf(http)!.EmailVerified)
            return Results.Problem("Please verify your email address before removing a domain.", statusCode: 403, title: "Email not verified");
        await service.RemoveAsync(domain.Id, deployment!, DeploymentActors.Owner, ct);
        return Results.NoContent();
    }
}
