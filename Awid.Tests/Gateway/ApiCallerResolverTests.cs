using System.Net;
using System.Security.Claims;
using Awid.Gateway.ControlPlane;
using Microsoft.AspNetCore.Http;

namespace Awid.Tests.Gateway;

/// <summary>
/// The shared caller resolver, below the HTTP layer and without a database: the paths that never reach the token store. The paths that do (a valid, expired,
/// revoked or disabled-user token, the cookie principal behind a real session) are pinned end to end by <see cref="DeployProxyBearerTests"/> and
/// <see cref="DeployProxyTests"/>, which now run through this class.
/// </summary>
public sealed class ApiCallerResolverTests
{
    private static DefaultHttpContext Context(string? authorization = null, ClaimsPrincipal? user = null, string client = "203.0.113.7")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(client);
        if (authorization is not null) context.Request.Headers.Authorization = authorization;
        if (user is not null) context.User = user;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static ClaimsPrincipal Session(Guid userId, string email, bool verified)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()), new(ClaimTypes.Email, email) };
        if (verified) claims.Add(new Claim(ControlPlaneSetup.EmailVerifiedClaim, "true"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    [Fact]
    public async Task No_authorization_header_and_no_session_is_401()
    {
        using var limiter = new BearerFailureLimiter();
        var context = Context();

        var caller = await new ApiCallerResolver(limiter).ResolveAsync(context);

        Assert.Null(caller);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.False(limiter.IsBlocked("203.0.113.7"));   // a missing credential is not a guess: nothing is charged
    }

    [Fact]
    public async Task A_cookie_session_yields_the_caller_from_the_server_side_claims()
    {
        using var limiter = new BearerFailureLimiter();
        var id = Guid.NewGuid();

        var verified = await new ApiCallerResolver(limiter).ResolveAsync(Context(user: Session(id, "a@example.test", verified: true)));
        var unverified = await new ApiCallerResolver(limiter).ResolveAsync(Context(user: Session(id, "a@example.test", verified: false)));

        Assert.Equal(new ApiCaller(id, "a@example.test", true), verified);
        Assert.Equal(new ApiCaller(id, "a@example.test", false), unverified);
    }

    [Theory]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Bearer")]
    [InlineData("Bearer    ")]
    [InlineData("Token abc")]
    public async Task A_header_that_is_not_one_bearer_credential_is_401_with_a_challenge(string header)
    {
        using var limiter = new BearerFailureLimiter();
        var context = Context(authorization: header);

        var caller = await new ApiCallerResolver(limiter).ResolveAsync(context);

        Assert.Null(caller);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Equal("Bearer", context.Response.Headers.WWWAuthenticate.ToString());
    }

    [Fact]
    public async Task Two_authorization_headers_are_never_accepted()
    {
        using var limiter = new BearerFailureLimiter();
        var context = Context();
        context.Request.Headers.Authorization = new Microsoft.Extensions.Primitives.StringValues(["Bearer one", "Bearer two"]);

        var caller = await new ApiCallerResolver(limiter).ResolveAsync(context);

        Assert.Null(caller);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task An_invalid_token_does_not_fall_back_to_a_valid_cookie_session()
    {
        // The header governs: a request never has two possible identities.
        using var limiter = new BearerFailureLimiter();
        var context = Context(authorization: "Basic nope", user: Session(Guid.NewGuid(), "a@example.test", verified: true));

        var caller = await new ApiCallerResolver(limiter).ResolveAsync(context);

        Assert.Null(caller);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task Failures_are_charged_per_client_and_an_exhausted_client_gets_429_before_any_token_lookup()
    {
        using var limiter = new BearerFailureLimiter();
        var resolver = new ApiCallerResolver(limiter);
        for (var i = 0; i < BearerFailureLimiter.PermitLimit; i++)
            Assert.Equal(StatusCodes.Status401Unauthorized, await StatusOf(resolver, Context(authorization: "Basic x")));

        var blocked = Context(authorization: "Bearer awid_would_have_been_looked_up");   // no service provider: a lookup would throw
        Assert.Null(await resolver.ResolveAsync(blocked));
        Assert.Equal(StatusCodes.Status429TooManyRequests, blocked.Response.StatusCode);
        Assert.Equal("60", blocked.Response.Headers.RetryAfter.ToString());

        // Another client is unaffected.
        Assert.Equal(StatusCodes.Status401Unauthorized, await StatusOf(resolver, Context(authorization: "Basic x", client: "198.51.100.9")));
    }

    private static async Task<int> StatusOf(ApiCallerResolver resolver, DefaultHttpContext context)
    {
        await resolver.ResolveAsync(context);
        return context.Response.StatusCode;
    }
}
