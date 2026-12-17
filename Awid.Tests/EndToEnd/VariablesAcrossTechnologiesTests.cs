using System.Net;
using System.Text.Json;
using Awid.Cli.Deploy.Init.Detection;
using Awid.Cli.Deploy;
using Awid.Cli.Deploy.Init.Templates;
using Awid.Deploy;
using Awid.Tests.Cli.Init;
using Awid.Tests.Deploy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Awid.Tests.EndToEnd;

/// <summary>
/// Variables set in the dashboard, as each technology's own app sees them, through the real Deploy API, Runtime Manager and containers (see <see cref="RealPlatform"/>).
/// One at a time: they build images and run a JVM.
/// </summary>
[Trait("Category", "DockerSmoke")]
public sealed class VariablesAcrossTechnologiesTests
{
    // What a shell, a .env parser or a badly quoted command line would change: none of it may.
    private const string First = "héllo \"quoted\" 'single' $HOME ${X} `tick` \\n %d #1 = a;b|c";
    private const string Second = "changed in the dashboard";
    private const string Secret = "S3CRET-value-never-shown-9f27";

    /// <param name="Tech">The technology whose generated Dockerfile is used; null: the project has its own.</param>
    public sealed record Sample(string? Tech, string Greeting, string Empty, params (string Path, string Content)[] Files);

    public static TheoryData<string> Technologies() => [.. Samples.Keys];

    private static readonly Dictionary<string, Sample> Samples = new()
    {
        // Node.js behind a shell entrypoint script.
        ["node-entrypoint"] = new(null, "GREETING", "EMPTY",
            ("Dockerfile", "FROM node:24-alpine\nWORKDIR /app\nCOPY . .\nUSER node\nENV GREETING=from-the-image\nENTRYPOINT [\"/bin/sh\", \"./start.sh\"]\nCMD [\"node\", \"server.js\"]\n"),
            ("start.sh", "#!/bin/sh\nset -e\necho starting\nexec \"$@\"\n"),
            ("server.js", "const e = process.env;\nrequire('http').createServer((q, s) => { s.setHeader('content-type', 'text/plain; charset=utf-8'); s.end(q.url === '/health' ? 'ok' : e.GREETING + '|' + (e.EMPTY === '' ? 'empty' : 'missing')); }).listen(8080);\n")),

        // ASP.NET Core configuration: the variable replaces appsettings.json.
        ["aspnet"] = new(Tech.AspNet, "App__Greeting", "EMPTY",
            ("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"),
            ("appsettings.json", "{ \"App\": { \"Greeting\": \"from-the-file\" } }"),
            ("Program.cs", "var app = WebApplication.CreateBuilder(args).Build();\napp.MapGet(\"/health\", () => \"ok\");\napp.MapGet(\"/value\", (IConfiguration c) => c[\"App:Greeting\"] + \"|\" + (Environment.GetEnvironmentVariable(\"EMPTY\") == \"\" ? \"empty\" : \"missing\"));\napp.Run();\n")),

        // Spring Boot properties: the variable replaces application.properties, inside a JVM.
        ["spring-boot"] = new(Tech.SpringBoot, "APP_GREETING", "APP_EMPTY",
            ("pom.xml", """
                <project xmlns="http://maven.apache.org/POM/4.0.0">
                  <modelVersion>4.0.0</modelVersion>
                  <parent><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-parent</artifactId><version>3.3.4</version></parent>
                  <groupId>demo</groupId><artifactId>demo</artifactId><version>0.0.1</version>
                  <properties><java.version>21</java.version></properties>
                  <dependencies><dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency></dependencies>
                  <build><plugins><plugin><groupId>org.springframework.boot</groupId><artifactId>spring-boot-maven-plugin</artifactId></plugin></plugins></build>
                </project>
                """),
            ("src/main/resources/application.properties", "app.greeting=from-the-file\n"),
            ("src/main/java/demo/DemoApplication.java", """
                package demo;
                import org.springframework.boot.SpringApplication;
                import org.springframework.boot.autoconfigure.SpringBootApplication;
                import org.springframework.core.env.Environment;
                import org.springframework.web.bind.annotation.*;
                @SpringBootApplication
                @RestController
                public class DemoApplication {
                    private final Environment env;
                    public DemoApplication(Environment env) { this.env = env; }
                    public static void main(String[] args) { SpringApplication.run(DemoApplication.class, args); }
                    @GetMapping("/health") public String health() { return "ok"; }
                    @GetMapping("/value") public String value() { return env.getProperty("app.greeting") + "|" + ("".equals(System.getenv("APP_EMPTY")) ? "empty" : "missing"); }
                }
                """)),

        ["fastapi"] = new(Tech.FastApi, "GREETING", "EMPTY",
            ("requirements.txt", "fastapi==0.115.0\n"),
            ("main.py", "import os\nfrom fastapi import FastAPI\nfrom fastapi.responses import PlainTextResponse\napp = FastAPI()\n\n@app.get('/health')\ndef health():\n    return 'ok'\n\n@app.get('/value', response_class=PlainTextResponse)\ndef value():\n    return os.environ.get('GREETING', '') + '|' + ('empty' if os.environ.get('EMPTY') == '' else 'missing')\n")),

        ["go"] = new(Tech.Go, "GREETING", "EMPTY",
            ("go.mod", "module example.com/app\n\ngo 1.22\n"),
            ("main.go", "package main\n\nimport (\n\t\"fmt\"\n\t\"net/http\"\n\t\"os\"\n)\n\nfunc main() {\n\thttp.HandleFunc(\"/health\", func(w http.ResponseWriter, r *http.Request) { fmt.Fprint(w, \"ok\") })\n\thttp.HandleFunc(\"/value\", func(w http.ResponseWriter, r *http.Request) {\n\t\tempty := \"missing\"\n\t\tif v, ok := os.LookupEnv(\"EMPTY\"); ok && v == \"\" {\n\t\t\tempty = \"empty\"\n\t\t}\n\t\tfmt.Fprint(w, os.Getenv(\"GREETING\")+\"|\"+empty)\n\t})\n\thttp.ListenAndServe(\":8080\", nil)\n}\n")),

        ["php-apache"] = new(null, "GREETING", "EMPTY",
            ("Dockerfile", "FROM php:8.4-apache\nRUN sed -i 's/Listen 80$/Listen 8080/' /etc/apache2/ports.conf && a2enmod rewrite && printf 'RewriteEngine On\\nRewriteRule ^ index.php [L]\\n' > /var/www/html/.htaccess && sed -i 's/AllowOverride None/AllowOverride All/' /etc/apache2/apache2.conf\nCOPY index.php /var/www/html/\nUSER www-data\n"),
            ("index.php", "<?php header('Content-Type: text/plain; charset=utf-8'); echo $_SERVER['REQUEST_URI'] === '/health' ? 'ok' : getenv('GREETING') . '|' . (getenv('EMPTY') === '' ? 'empty' : 'missing');\n")),

        ["ruby"] = new(null, "GREETING", "EMPTY",
            ("Dockerfile", "FROM ruby:3.4-slim\nWORKDIR /app\nCOPY app.rb .\nUSER nobody\nCMD ruby app.rb\n"),
            ("app.rb", "require 'socket'\n$stdout.sync = true\nserver = TCPServer.new('0.0.0.0', 8080)\nloop do\n  Thread.start(server.accept) do |c|\n    path = c.gets.to_s.split[1]\n    while (l = c.gets) && l != \"\\r\\n\"; end\n    body = path == '/health' ? 'ok' : ENV['GREETING'] + '|' + (ENV['EMPTY'] == '' ? 'empty' : 'missing')\n    c.write \"HTTP/1.0 200 OK\\r\\nContent-Type: text/plain\\r\\nContent-Length: #{body.bytesize}\\r\\n\\r\\n\"\n    c.write body\n    c.close\n  end\nend\n")),
    };

    [RealPlatformTheory]
    [MemberData(nameof(Technologies))]
    public async Task A_runtime_variable_reaches_the_app_and_a_change_restarts_it_without_a_new_image(string technology)
    {
        var sample = Samples[technology];
        using var project = new ProjectFixture(sample.Files);
        if (sample.Tech is not null)
        {
            var outcome = project.Detect();
            Assert.Equal(sample.Tech, outcome.Chosen?.Tech);
            var generated = DockerfileTemplates.Generate(outcome.Chosen!, new TemplateContext(8080, project.Dir));
            project.Write("Dockerfile", generated.Dockerfile).Write(".dockerignore", generated.DockerIgnore);
        }

        await using var platform = await RealPlatform.StartAsync();
        var image = platform.Push(project.Dir, "app");
        var id = await platform.DeployAsync("app-" + technology, image);
        Assert.Equal("ok", (await platform.GetAsync(id, "/health")).Trim('"'));

        // Spring replaces ${X} in its own properties (and fails when there is no X); the process still has the value as it was written. Documented on the site, "By technology".
        var first = sample.Tech == Tech.SpringBoot ? First.Replace("${X} ", "", StringComparison.Ordinal) : First;
        await platform.SetEnvAsync(id, (sample.Greeting, first, false), (sample.Empty, "", false), ("API_TOKEN", Secret, true));
        Assert.Equal(first + "|empty", await platform.GetAsync(id, "/value"));
        var (container, built) = (RealPlatform.Container(id), RealPlatform.RunningImage(id));

        await platform.SetEnvAsync(id, (sample.Greeting, Second, false));
        Assert.Equal(Second + "|empty", await platform.GetAsync(id, "/value"));   // and the other variables are still there
        Assert.NotEqual(container, RealPlatform.Container(id));                    // it was restarted
        Assert.Equal(built, RealPlatform.RunningImage(id));                        // with the image it had

        // The secret reached the process, and nothing else.
        Assert.Contains("API_TOKEN=" + Secret, RealPlatform.Must(RealPlatform.Run("inspect", RealPlatform.Container(id), "--format", "{{range .Config.Env}}{{println .}}{{end}}")), StringComparison.Ordinal);
        await platform.SendAsync(HttpMethod.Get, $"/deployments/{id}");
        var view = await platform.SendAsync(HttpMethod.Get, $"/deployments/{id}/env");
        Assert.True(view.GetProperty("variables").EnumerateArray().Single(v => v.GetProperty("name").GetString() == "API_TOKEN").GetProperty("secret").GetBoolean());
        Assert.DoesNotContain(Secret, platform.Answers.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, RealPlatform.Logs(id), StringComparison.Ordinal);
        Assert.False(RealPlatform.ImageContains(image, Secret));
    }

    [RealPlatformFact]
    public async Task A_build_variable_reaches_the_build_and_a_change_builds_and_deploys_a_new_image_without_leaking_the_secret()
    {
        const string token = "npm_BUILD-ONLY-secret-71c4";
        RealPlatform.Must(RealPlatform.Run("pull", RealPlatform.BuilderImage));
        using var project = new ProjectFixture(
            ("Dockerfile", """
                FROM node:24-alpine AS build
                WORKDIR /src
                ARG VITE_TITLE=from-the-dockerfile
                ARG FROM_PUSH
                COPY . .
                RUN --mount=type=secret,id=NPM_TOKEN test "$(cat /run/secrets/NPM_TOKEN)" = "npm_BUILD-ONLY-secret-71c4" && echo "token: $(cat /run/secrets/NPM_TOKEN)" && chown -R node:node /src
                RUN node build.js

                FROM node:24-alpine
                WORKDIR /app
                COPY --from=build /src/dist ./dist
                COPY server.js .
                USER node
                CMD ["node", "server.js"]
                """),
            (".dockerignore", "ignored.txt\n"), ("ignored.txt", "IGNORED-FILE-CONTENT"),
            ("build.js", "const fs = require('fs'); fs.mkdirSync('dist'); fs.writeFileSync('dist/bundle.js', `title=${process.env.VITE_TITLE} push=${process.env.FROM_PUSH} ignored=${fs.existsSync('ignored.txt')}`);\n"),
            ("server.js", "const bundle = require('fs').readFileSync('dist/bundle.js');\nrequire('http').createServer((q, s) => s.end(q.url === '/health' ? 'ok' : q.url === '/env' ? Object.keys(process.env).join() : bundle)).listen(8080);\n"));

        await using var platform = await RealPlatform.StartAsync();
        Environment.SetEnvironmentVariable("NPM_TOKEN", token);
        string image;
        try { image = platform.Push(project.Dir, "web", "--build-arg", "VITE_TITLE=Old", "--build-arg", "FROM_PUSH=kept", "--secret", "id=NPM_TOKEN,env=NPM_TOKEN"); }
        finally { Environment.SetEnvironmentVariable("NPM_TOKEN", null); }
        var id = await platform.DeployAsync("web-app", image);
        Assert.Equal("title=Old push=kept ignored=false", await platform.GetAsync(id, "/bundle"));

        // The CLI's own snapshot of the source, uploaded as 'awid deploy push --save-source' does.
        var (archive, problem) = await new SourceSnapshot(new ProcessDockerRunner(), project.Dir).CreateAsync(null, image, new Dictionary<string, string> { ["VITE_TITLE"] = "Old", ["FROM_PUSH"] = "kept" }, ["NPM_TOKEN"], default);
        Assert.Null(problem);
        Assert.Equal(HttpStatusCode.OK, (await SourceArchives.PutAsync(platform.App, id, await File.ReadAllBytesAsync(archive!))).StatusCode);
        File.Delete(archive!);

        var before = RealPlatform.Container(id);
        var change = await platform.SendAsync(HttpMethod.Post, $"/deployments/{id}/build-variables",
            new { set = new object[] { new { name = "VITE_TITLE", value = "New \"title\" $1", secret = false }, new { name = "NPM_TOKEN", value = token, secret = true } } });
        var buildId = change.GetProperty("buildId").GetString();
        Assert.NotNull(buildId);
        Assert.Equal(before, RealPlatform.Container(id));   // not a restart: the running version serves until the new image is ready

        var services = platform.App.App.Services;
        var worker = new BuildWorker(services.GetRequiredService<IServiceScopeFactory>(), new BuildSignal(), TimeProvider.System, NullLogger<BuildWorker>.Instance) { PollInterval = TimeSpan.FromSeconds(1) };
        await using (var scope = services.CreateAsyncScope()) Assert.True(await worker.RunNextAsync(scope.ServiceProvider, default));

        var build = await platform.SendAsync(HttpMethod.Get, $"/deployments/{id}/builds/{buildId}");
        Assert.True(build.GetProperty("build").GetProperty("status").GetString() == "succeeded", build.ToString());
        Assert.Equal("title=New \"title\" $1 push=kept ignored=false", await platform.GetAsync(id, "/bundle"));
        Assert.DoesNotContain("VITE_TITLE", await platform.GetAsync(id, "/env"), StringComparison.Ordinal);
        Assert.DoesNotContain("NPM_TOKEN", await platform.GetAsync(id, "/env"), StringComparison.Ordinal);

        var log = build.GetProperty("log").GetString()!;
        Assert.Contains("token: ***", log, StringComparison.Ordinal);   // the step printed it: the log does not
        Assert.DoesNotContain(token, platform.Answers.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(platform.Registry, log, StringComparison.Ordinal);
        var now = RealPlatform.Must(RealPlatform.Run("inspect", RealPlatform.Container(id), "--format", "{{.Config.Image}}"));
        Assert.NotEqual(image, now);
        Assert.False(RealPlatform.ImageContains(platform.Pull(now), token));
        Assert.DoesNotContain(token, RealPlatform.Must(RealPlatform.Run("history", "--no-trunc", now)), StringComparison.Ordinal);
    }

}
