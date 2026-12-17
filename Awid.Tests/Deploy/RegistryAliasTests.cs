using System.Text;
using Awid.Cli.Deploy.Init;
using Awid.Deploy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Deploy;

public class RegistryAliasTests
{
    private const string Real = "accountname.azurecr.io";
    private const string Public = "registry.awid.test";

    private static RegistryAlias Alias(string? publicHost = Public) => new(Options.Create(new DeployOptions { AcrHostname = Real, PublicRegistryHost = publicHost ?? "" }));

    private static async Task<(string Body, long? Length)> ThroughAsync(RegistryAlias alias, string path, string body)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        var sent = new MemoryStream();
        http.Response.Body = sent;
        await alias.InvokeAsync(http, async c => { c.Response.ContentLength = body.Length; await c.Response.WriteAsync(body); });
        return (Encoding.UTF8.GetString(sent.ToArray()), http.Response.ContentLength);
    }

    [Fact]
    public async Task No_answer_names_the_real_registry_whatever_wrote_it()
    {
        foreach (var body in new[] { $"{{\"imageRef\":\"{Real}/u/app@sha256:1\"}}", $"{{\"detail\":\"Images may only come from the registry '{Real.ToUpperInvariant()}'.\"}}" })
        {
            var (said, length) = await ThroughAsync(Alias(), "/api/deploy/deployments", body);
            Assert.DoesNotContain("accountname", said, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(Public, said, StringComparison.Ordinal);
            Assert.Equal(said.Length, length);
        }
        // What an app itself writes to its log is the app's: passed on as it is.
        Assert.Contains(Real, (await ThroughAsync(Alias(), "/api/deploy/deployments/x/logs", Real)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Either_name_is_accepted_and_the_real_one_is_stored()
    {
        Assert.Equal($"{Real}/u/app@sha256:1", Alias().ToInternal($"{Public}/u/app@sha256:1"));
        Assert.Equal($"{Real}/u/app@sha256:1", Alias().ToInternal($"{Real}/u/app@sha256:1"));
        Assert.Equal($"{Public}.evil.test/u/app", Alias().ToInternal($"{Public}.evil.test/u/app"));
        Assert.Equal($"{Public}/u/app", Alias(publicHost: null).ToInternal($"{Public}/u/app"));
    }

    [Theory]
    [InlineData("NPM_TOKEN")] [InlineData("db_password")] [InlineData("STRIPE_API_KEY")] [InlineData("VITE_TITLE")] [InlineData("NODE_ENV")] [InlineData("NEXT_PUBLIC_API_KEY")] [InlineData("CLIENT_SECRET")]
    [InlineData("MAKE_PUBLIC_X")] [InlineData("PUBLIC_URL")] [InlineData("AWS_ACCESS_KEY_ID")] [InlineData("APP_CREDENTIALS")] [InlineData("gatsby_x")] [InlineData("KEY")]
    public void The_platform_and_the_cli_agree_on_which_build_variables_are_credentials(string name)
    {
        Assert.Equal(SecretNames.IsCredentialBuildArg(name), BuildNames.IsCredential(name));
        Assert.Equal(SecretNames.IsPublicBuildPrefix(name), BuildNames.IsPublic(name));
    }
}
