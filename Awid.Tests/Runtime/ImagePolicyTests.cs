using Awid.Runtime;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace Awid.Tests.Runtime;

/// <summary>
/// N4: the server-side image policy. Only the configured ACR, only by digest, only inside the owner's namespace; the image is always pulled with the
/// registry login; a failed pull never falls back to a cached image; the pulled digest and the created container's image are verified.
/// </summary>
public sealed class ImagePolicyTests
{
    private static string Ref(string? host = null, string? repo = null, string? digest = null) =>
        $"{host ?? Rig.Acr}/{repo ?? Rig.Owner + "/app"}@{digest ?? Rig.Digest}";

    private static readonly string OtherDigest = "sha256:" + new string('f', 64);

    // ---- the reference parser -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("registry.example.com/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("REGISTRY.example.com/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000")]   // host case is irrelevant
    [InlineData("registry.example.com/11111111-1111-1111-1111-111111111111/team/app.v2_x@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    public void A_digest_pinned_image_in_the_owners_namespace_of_the_configured_registry_is_accepted(string imageRef)
    {
        var (reference, problems) = ImageReference.Parse(imageRef, Rig.Acr, Rig.Owner);
        Assert.Empty(problems);
        Assert.StartsWith("registry.example.com/11111111-1111-1111-1111-111111111111/", reference!.Canonical);   // canonical: lower-case configured host
    }

    public static TheoryData<string, string> Rejected => new()
    {
        { "nginx", "name only (the Engine API would pull every tag)" },
        { "nginx@sha256:" + "0000000000000000000000000000000000000000000000000000000000000000", "docker.io shorthand" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/app", "name only" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/app:latest", "mutable tag" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/app:1.0@sha256:0000000000000000000000000000000000000000000000000000000000000000", "tag together with digest" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/app@sha256:abc", "short digest" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000x", "long digest" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/app@sha256:ZZZZ000000000000000000000000000000000000000000000000000000000000", "non-hex digest" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/app@sha512:0000000000000000000000000000000000000000000000000000000000000000", "other algorithm" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000@sha256:0000000000000000000000000000000000000000000000000000000000000000", "two digests" },
        { "sha256:0000000000000000000000000000000000000000000000000000000000000000", "a bare image ID names an image already on the host" },
        { "other.azurecr.io/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "another registry" },
        { "docker.io/library/nginx@sha256:0000000000000000000000000000000000000000000000000000000000000000", "docker hub" },
        { "127.0.0.1:5000/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "loopback registry (insecure by default)" },
        { "localhost/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "localhost" },
        { "registry.example.com.evil.net/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "host that merely starts with the ACR name" },
        { "registry.example.com:5000/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "another port of the same name" },
        { "user:pw@registry.example.com/11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "user info" },
        { "registry.example.com/22222222-2222-2222-2222-222222222222/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "another user's namespace" },
        { "registry.example.com/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "no namespace at all" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/App@sha256:0000000000000000000000000000000000000000000000000000000000000000", "upper-case repository" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/../22222222-2222-2222-2222-222222222222/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "path traversal into another namespace" },
        { "registry.example.com//11111111-1111-1111-1111-111111111111/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "empty path component" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/app @sha256:0000000000000000000000000000000000000000000000000000000000000000", "whitespace" },
        { "registry.example.com/11111111-1111-1111-1111-111111111111/ap\np@sha256:0000000000000000000000000000000000000000000000000000000000000000", "control character" },
        { "", "empty" },
    };

    [Theory]
    [MemberData(nameof(Rejected))]
    public void Every_other_form_is_rejected(string imageRef, string why)
    {
        var (reference, problems) = ImageReference.Parse(imageRef, Rig.Acr, Rig.Owner);
        Assert.True(reference is null && problems.Count > 0, $"accepted: {why}");
    }

    [Fact]
    public void The_namespace_is_the_server_side_owner_and_an_empty_owner_matches_nothing()
    {
        Assert.NotEmpty(ImageReference.Parse(Ref(repo: "someone-else/app"), Rig.Acr, Rig.Owner).Problems);
        Assert.NotEmpty(ImageReference.Parse(Ref(), Rig.Acr, "").Problems);
        Assert.NotEmpty(ImageReference.Parse(Ref(), Rig.Acr, null).Problems);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5:5000")]
    [InlineData("noDots")]
    [InlineData("UPPER.azurecr.io")]
    [InlineData("a b.azurecr.io")]
    public void An_unusable_registry_hostname_is_a_configuration_problem(string host)
    {
        Assert.NotNull(ImageReference.HostnameProblem(host));
        Assert.NotNull(new RuntimeOptions { AcrHostname = host }.ImagePolicyProblem());
    }

    [Fact]
    public void A_valid_registry_hostname_is_accepted()
    {
        Assert.Null(ImageReference.HostnameProblem("myregistry.azurecr.io"));
        Assert.Null(new RuntimeOptions { AcrHostname = "myregistry.azurecr.io" }.ImagePolicyProblem());
    }

    // ---- the policy is enforced before Docker is touched --------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Rejected))]
    public async Task A_request_that_breaks_the_policy_never_reaches_Docker(string imageRef, string why)
    {
        if (imageRef.Length == 0) return;   // an empty reference is the validator's "required" case, covered by RequestValidatorTests
        var rig = new Rig();
        var request = Rig.Request(Rig.A, tweak: b => b.ImageRef = imageRef);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => rig.Containers.StartAsync(request, default));
        await Assert.ThrowsAsync<InvalidStartRequestException>(() => rig.Deployments.StartAsync(request, default));

        Assert.True(rig.Docker.Calls.Count == 0, $"Docker was called for: {why}");
        Assert.Empty(rig.Docker.PullAuths);
    }

    [Fact]
    public async Task A_request_whose_owner_is_not_the_namespace_of_the_image_is_refused()
    {
        var rig = new Rig();
        var request = Rig.Request(Rig.A, tweak: b => b.OwnerId = "22222222-2222-2222-2222-222222222222");   // the image is in the 1111... namespace
        await Assert.ThrowsAsync<InvalidStartRequestException>(() => rig.Deployments.StartAsync(request, default));
        Assert.Empty(rig.Docker.Calls);
    }

    // ---- pulling ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_image_is_pulled_by_repository_and_digest_with_the_registry_login()
    {
        var rig = new Rig();
        rig.Credentials.Login = new AuthConfig { Username = "robot", Password = "s3cret-value" };
        rig.Docker.RegistryLogin = ("robot", "s3cret-value");

        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);

        var auth = Assert.Single(rig.Docker.PullAuths);
        Assert.Equal(("robot", "s3cret-value", Rig.Acr), (auth!.Username, auth.Password, auth.ServerAddress));
        Assert.Equal(Ref(host: Rig.Acr), rig.Docker.Containers[Tenant(Rig.A)].Parameters!.Image);   // the container is created from the digest reference
    }

    [Fact]
    public async Task An_unauthorised_pull_reported_inside_the_stream_fails_the_start_and_creates_nothing()
    {
        var rig = new Rig();
        rig.Docker.RegistryLogin = ("robot", "s3cret-value");   // the Runtime Manager has no / a wrong login
        rig.Credentials.Login = new AuthConfig { Username = "robot", Password = "wrong" };

        var ex = await Assert.ThrowsAsync<ImagePullException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("unauthorized", ex.Message);
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Create"));
        Assert.DoesNotContain("wrong", ex.Message);
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Networks.Keys);   // the network created for this start is removed again
    }

    [Fact]
    public async Task An_anonymous_pull_goes_out_without_credentials_when_none_are_configured()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);
        Assert.Null(Assert.Single(rig.Docker.PullAuths));
    }

    [Fact]
    public async Task An_unusable_credential_file_fails_closed_before_any_pull()
    {
        var rig = new Rig();
        rig.Credentials.Failure = new RegistryCredentialException("The registry credential file /x cannot be read (IOException).");

        await Assert.ThrowsAsync<RegistryCredentialException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Empty(rig.Docker.PullAuths);
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Create"));
    }

    [Theory]
    [InlineData(FakeDocker.PullFailure.InProgressStream)]
    [InlineData(FakeDocker.PullFailure.HttpError)]
    public async Task A_failed_pull_never_falls_back_to_a_cached_image(FakeDocker.PullFailure mode)
    {
        // The image is ALREADY on the host (cached: another tenant pulled it, or an earlier attempt did), but the registry no longer serves it to us.
        var rig = new Rig();
        rig.Docker.AutoRegistry = false;
        rig.Docker.PullFailureMode = mode;
        rig.Docker.AddLocalImage(Ref());   // cached
        // ... and it is not in the registry, so the pull fails ("manifest unknown")

        var ex = await Assert.ThrowsAsync<ImagePullException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("manifest unknown", ex.Message);
        Assert.Single(rig.Docker.PullAuths);                                                     // the pull WAS attempted (a cached copy does not skip it)
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Create"));         // and no container was created from the cached copy
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task A_cached_image_is_pulled_again_so_the_registry_authorises_every_start()
    {
        var rig = new Rig();
        rig.Docker.AddLocalImage(Ref());
        rig.Docker.AddRegistryImage(Ref());

        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);

        Assert.Single(rig.Docker.PullAuths);
    }

    [Fact]
    public async Task A_failed_pull_through_the_deployment_service_leaves_no_registry_entry_network_route_or_reservation()
    {
        var rig = new Rig();
        rig.Docker.AutoRegistry = false;

        await Assert.ThrowsAsync<ImagePullException>(() => rig.Deployments.StartAsync(Rig.Request(Rig.A), default));

        Assert.Null(rig.Registry.Get(Rig.A));
        Assert.Null(rig.CaddyAdmin.Route(Rig.A));
        Assert.DoesNotContain(rig.Docker.Networks.Keys, k => k.StartsWith("deploy-"));
    }

    // ---- verifying what was pulled and created ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_pulled_image_that_does_not_carry_the_requested_digest_is_refused()
    {
        var rig = new Rig();
        rig.Docker.AutoRegistry = false;
        rig.Docker.AddRegistryImage(Ref()).RepoDigests = [Ref(digest: OtherDigest)];   // the engine records a different digest for what it pulled

        var ex = await Assert.ThrowsAsync<ImagePolicyException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains("digest", ex.Message);
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Create"));
    }

    [Fact]
    public async Task A_container_that_was_created_from_another_image_than_the_verified_one_is_removed_and_never_started()
    {
        var rig = new Rig();
        rig.Docker.OnCreate = c => c.ImageId = FakeDocker.ImageIdOf("something-else");

        var ex = await Assert.ThrowsAsync<AppliedConfigurationException>(() => rig.Containers.StartAsync(Rig.Request(Rig.A), default));

        Assert.Contains(ex.Problems, p => p.Contains("verified image"));
        Assert.DoesNotContain(rig.Docker.Calls, c => c.StartsWith("Containers.Start"));
        Assert.DoesNotContain(Tenant(Rig.A), rig.Docker.Containers.Keys);
    }

    [Fact]
    public async Task The_verified_image_id_is_what_the_container_runs()
    {
        var rig = new Rig();
        await rig.Containers.StartAsync(Rig.Request(Rig.A), default);
        Assert.Equal(FakeDocker.ImageIdOf(Ref()), rig.Docker.Containers[Tenant(Rig.A)].ImageId);
    }

    // ---- the start endpoint maps the refusals -------------------------------------------------------------------------------------

    private static string Tenant(string id) => ContainerManager.ContainerName(id);

    [LinuxFact]
    public async Task A_pull_failure_through_a_running_service_is_a_502_a_policy_refusal_a_422()
    {
        await using var host = await RuntimeApiHost.StartAsync(new Rig());
        host.Rig.Docker.AutoRegistry = false;

        var pull = await host.PostAsync(Rig.Request(Rig.A));
        Assert.Equal(System.Net.HttpStatusCode.BadGateway, pull.StatusCode);

        host.Rig.Docker.AddRegistryImage(Ref(), "/data");
        var volume = await host.PostAsync(Rig.Request(Rig.B, "other-app"));
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, volume.StatusCode);
        Assert.Contains("VOLUME", await volume.Content.ReadAsStringAsync());
    }
}
