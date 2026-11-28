using Awid.Cli.Deploy.Init.Detection;

namespace Awid.Tests.Cli.Init;

/// <summary>Real builds of the supported variants: .NET 8, 9 (10 is in the base smoke tests), the Node versions and the package managers. Same Runtime restrictions as the other smoke tests; AWID_DOCKER_SMOKE=1.</summary>
[Trait("Category", "DockerSmoke")]
public sealed class CompatibilitySmokeTests
{
    private static void Generate(ProjectFixture p, string image, string shell)
    {
        var result = DockerSmoke.Run("run", "--rm", "-v", p.Dir + ":/work", "-w", "/work", image, "sh", "-c", shell);
        Assert.True(result.Code == 0, "fixture generation failed:\n" + string.Join('\n', result.Output.Split('\n').TakeLast(20)));
    }

    private const string ExpressServer = "const app=require('express')();app.get('/health',(q,r)=>r.send('express-ok'));app.listen(process.env.PORT||3000,'0.0.0.0');";
    private const string ExpressPackage = "{ \"name\": \"demo\", \"version\": \"1.0.0\", \"scripts\": { \"start\": \"node server.js\" }, \"dependencies\": { \"express\": \"4.21.2\" } }";

    [DockerSmokeTheory]
    [InlineData("8.0")]
    [InlineData("9.0")]
    public void ASP_NET_Core_8_and_9_run_on_their_own_runtime_image_as_the_built_in_user(string tfm)
    {
        using var p = new ProjectFixture(
            ("Shop.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net{tfm}</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"),
            ("Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/health\", () => \"aspnet-ok\"); app.Run();"));

        GeneratedContainerSmokeTests.BuildRunAndCheck(p, Tech.AspNet, "aspnet-ok", buildSeconds: 1500);
    }

    [DockerSmokeTheory]
    [InlineData("20")]
    [InlineData("24")]
    public void Node_20_and_24_are_used_when_the_project_pins_them(string major)
    {
        using var p = new ProjectFixture(("package.json", ExpressPackage), ("server.js", ExpressServer), (".nvmrc", major + "\n"));
        Generate(p, $"node:{major}-bookworm-slim", "npm install --package-lock-only --no-audit --no-fund");

        GeneratedContainerSmokeTests.BuildRunAndCheck(p, Tech.NodeServer, "express-ok", "node");
    }

    [DockerSmokeFact]
    public void pnpm_projects_install_through_corepack_with_a_frozen_lockfile()
    {
        using var p = new ProjectFixture(("package.json", ExpressPackage.Replace("\"dependencies\"", "\"packageManager\": \"pnpm@9.12.0\", \"dependencies\"")), ("server.js", ExpressServer));
        Generate(p, "node:22-bookworm-slim", "corepack enable && pnpm install --lockfile-only");
        Assert.True(File.Exists(Path.Combine(p.Dir, "pnpm-lock.yaml")));

        GeneratedContainerSmokeTests.BuildRunAndCheck(p, Tech.NodeServer, "express-ok", "node");
    }

    [DockerSmokeFact]
    public void Yarn_classic_projects_install_with_a_frozen_lockfile()
    {
        using var p = new ProjectFixture(("package.json", ExpressPackage), ("server.js", ExpressServer));
        Generate(p, "node:22-bookworm-slim", "corepack enable && corepack prepare yarn@1.22.22 --activate && yarn install --ignore-scripts && rm -rf node_modules");
        Assert.True(File.Exists(Path.Combine(p.Dir, "yarn.lock")));

        GeneratedContainerSmokeTests.BuildRunAndCheck(p, Tech.NodeServer, "express-ok", "node");
    }

    [DockerSmokeFact]
    public void A_Vite_app_with_pnpm_builds_and_is_served_by_nginx()
    {
        using var p = new ProjectFixture(
            ("package.json", "{ \"name\": \"spa\", \"version\": \"1.0.0\", \"packageManager\": \"pnpm@9.12.0\", \"scripts\": { \"build\": \"vite build\" }, \"devDependencies\": { \"vite\": \"5.4.8\" } }"),
            ("index.html", "<!doctype html><html><body><div id=app>spa-shell</div><script type=module src=/main.js></script></body></html>"),
            ("main.js", "console.log(import.meta.env.VITE_TITLE)"));
        Generate(p, "node:22-bookworm-slim", "corepack enable && pnpm install --lockfile-only");

        GeneratedContainerSmokeTests.BuildRunAndCheck(p, Tech.Vite, "spa-shell", path: "/deep/client/route");
    }
}

/// <summary>The data-driven form of <see cref="DockerSmokeFactAttribute"/>.</summary>
public sealed class DockerSmokeTheoryAttribute : TheoryAttribute
{
    public DockerSmokeTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("AWID_DOCKER_SMOKE") != "1") { Skip = "Set AWID_DOCKER_SMOKE=1 to build and run the generated images under the Runtime's restrictions."; return; }
        if (DockerSmoke.Run("version", "--format", "{{.Server.Version}}").Code != 0) Skip = "No Docker daemon is reachable.";
    }
}
