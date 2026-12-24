using System.Diagnostics;
using System.Net.Http;
using Awid.Cli.Deploy.Init.Detection;
using Awid.Cli.Deploy.Init.Templates;

namespace Awid.Tests.Cli.Init;

/// <summary>Runs only when AWID_DOCKER_SMOKE=1 and a Docker daemon answers: these tests build real images, which pulls base images and takes minutes.</summary>
public sealed class DockerSmokeFactAttribute : FactAttribute
{
    public DockerSmokeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AWID_DOCKER_SMOKE") != "1") { Skip = "Set AWID_DOCKER_SMOKE=1 to build and run the generated images under the Runtime's restrictions."; return; }
        if (DockerSmoke.Run("version", "--format", "{{.Server.Version}}").Code != 0) Skip = "No Docker daemon is reachable.";
    }
}

internal static class DockerSmoke
{
    public static (int Code, string Output) Run(params string[] args) => RunIn(null, 600, args);

    public static (int Code, string Output) RunIn(string? directory, int seconds, params string[] args)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = directory ?? Environment.CurrentDirectory };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(seconds * 1000)) { try { process.Kill(true); } catch (InvalidOperationException) { } return (-1, "timed out"); }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }
}

/// <summary>
/// The generated images, built and started the way the AWID Runtime starts a deployment: every Linux capability dropped, no-new-privileges, 512 MB, one CPU, 128 processes, the
/// root filesystem writable but the user not root. An image that only works on an ordinary Docker Desktop fails here.
/// </summary>
[Trait("Category", "DockerSmoke")]
public sealed class GeneratedContainerSmokeTests
{
    private static string Pkg(string dependencies, string scripts = "", string extra = "") =>
        "{ \"name\": \"demo\", \"version\": \"1.0.0\"" + (scripts.Length > 0 ? ", \"scripts\": { " + scripts + " }" : "") + ", \"dependencies\": { " + dependencies + " }" + (extra.Length > 0 ? ", " + extra : "") + " }";

    internal static void BuildRunAndCheck(ProjectFixture project, string tech, string expectedBody, string? expectedUser = null, bool expectNonRoot = true, string? path = null, Dictionary<string, string>? env = null, int startSeconds = 90, int buildSeconds = 900)
    {
        var outcome = project.Detect();
        Assert.True(outcome.Chosen is not null, string.Join("\n", DetectionOrchestrator.Describe(outcome)));
        Assert.Equal(tech, outcome.Chosen!.Tech);
        var generated = DockerfileTemplates.Generate(outcome.Chosen, new TemplateContext(8080, project.Dir));
        File.WriteAllText(Path.Combine(project.Dir, "Dockerfile"), generated.Dockerfile);
        File.WriteAllText(Path.Combine(project.Dir, ".dockerignore"), generated.DockerIgnore);

        var tag = "awid-smoke-" + tech + "-" + Guid.NewGuid().ToString("N")[..8];
        var container = tag + "-c";
        try
        {
            var build = DockerSmoke.RunIn(project.Dir, buildSeconds, "build", "-t", tag, "-f", "Dockerfile", ".");
            Assert.True(build.Code == 0, "docker build failed:\n" + string.Join('\n', build.Output.Split('\n').TakeLast(40)));

            // Images declaring VOLUME are refused by the Runtime.
            Assert.Equal("map[]", DockerSmoke.Run("image", "inspect", tag, "--format", "{{.Config.Volumes}}").Output.Trim());
            var user = DockerSmoke.Run("image", "inspect", tag, "--format", "{{.Config.User}}").Output.Trim();
            if (expectNonRoot) Assert.False(user is "" or "root" or "0" || user.StartsWith("0:", StringComparison.Ordinal), $"image runs as '{user}'");
            if (expectedUser is not null) Assert.Equal(expectedUser, user);

            // The limits the generated awid.toml asks for (at most 512 MB and 0.25 CPU, which every paid plan allows): a stack that needs more than it declares must fail here, not in production.
            var memory = Math.Min(generated.MemoryMb, 512) + "m";
            var runArgs = new List<string> { "run", "-d", "--name", container, "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--memory", memory, "--memory-swap", memory,
                "--cpus", generated.CpuCores.ToString(System.Globalization.CultureInfo.InvariantCulture), "--pids-limit", "128", "-p", "127.0.0.1::" + generated.Port };
            foreach (var (key, value) in env ?? []) { runArgs.Add("-e"); runArgs.Add(key + "=" + value); }
            runArgs.Add(tag);
            var run = DockerSmoke.Run([.. runArgs]);
            Assert.True(run.Code == 0, run.Output);

            var mapped = DockerSmoke.Run("port", container, generated.Port + "/tcp").Output.Trim().Split('\n')[0];
            var url = "http://" + mapped.Replace("0.0.0.0", "127.0.0.1") + (path ?? generated.HealthPath);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string? body = null;
            var status = 0;
            var deadline = DateTime.UtcNow.AddSeconds(startSeconds);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var response = http.GetAsync(url).GetAwaiter().GetResult();
                    status = (int)response.StatusCode;
                    body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (status is >= 200 and < 300) break;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
                if (DockerSmoke.Run("inspect", container, "--format", "{{.State.Running}}").Output.Trim() != "true") break;
                Thread.Sleep(1000);
            }

            var logs = DockerSmoke.Run("logs", "--tail", "40", container).Output;
            Assert.True(status is >= 200 and < 300, $"{url} answered {status} (the Runtime would roll an update back).\n--- container log ---\n{logs}");
            Assert.Contains(expectedBody, body);

            // Still running as non-root with the capabilities gone.
            var uid = DockerSmoke.Run("exec", container, "id", "-u");
            if (uid.Code == 0 && expectNonRoot) Assert.NotEqual("0", uid.Output.Trim());
        }
        finally
        {
            DockerSmoke.Run("rm", "-f", container);
            DockerSmoke.Run("rmi", "-f", tag);
        }
    }

    [DockerSmokeFact]
    public void A_static_site_serves_under_the_Runtime_restrictions()
    {
        using var p = new ProjectFixture(("index.html", "<html><body>hello-static</body></html>"), ("app.css", "body{}"));

        BuildRunAndCheck(p, Tech.Static, "hello-static");
    }

    [DockerSmokeFact]
    public void A_single_page_app_serves_its_build_and_falls_back_to_index_html()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg("", "\"build\": \"node build.js\"", "\"devDependencies\": { \"vite\": \"5.4.0\" }")),
            ("build.js", "const fs=require('fs');fs.mkdirSync('dist',{recursive:true});fs.writeFileSync('dist/index.html','<html>spa-shell</html>')"),
            ("index.html", "<div id=root></div>"));
        // Vite makes detection say "Vite"; its build script is replaced by a plain node script so that no dependency has to be downloaded to prove the image.
        BuildRunAndCheck(p, Tech.Vite, "spa-shell", path: "/some/client/route");
    }

    [DockerSmokeFact]
    public void An_Express_server_listens_on_PORT_as_the_node_user()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg("\"express\": \"4.21.2\"", "\"start\": \"node server.js\"")),
            ("server.js", "const app=require('express')();app.get('/health',(q,r)=>r.send('express-ok'));app.listen(process.env.PORT||3000,'0.0.0.0');"));

        BuildRunAndCheck(p, Tech.NodeServer, "express-ok", "node");
    }

    [DockerSmokeFact]
    public void A_standalone_Next_app_serves_from_the_small_image()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg("\"next\": \"14.2.30\", \"react\": \"18.3.1\", \"react-dom\": \"18.3.1\"", "\"build\": \"next build\"")),
            ("next.config.js", "module.exports = { output: 'standalone' };"),
            ("app/layout.js", "export default function L({children}){return <html><body>{children}</body></html>}"),
            ("app/page.js", "export default function P(){return <p>next-ok</p>}"),
            ("app/api/health/route.js", "export async function GET(){return Response.json({status:'next-health'})}"),
            (".env.example", "NEXT_PUBLIC_SITE=demo\n"));

        BuildRunAndCheck(p, Tech.NextJs, "next-health", "node");
    }

    [DockerSmokeFact]
    public void An_ASP_NET_Core_app_serves_as_the_image_non_root_user()
    {
        using var p = new ProjectFixture(
            ("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"),
            ("Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/health\", () => \"aspnet-ok\"); app.Run();"));

        BuildRunAndCheck(p, Tech.AspNet, "aspnet-ok");
    }
}
