using System.Text.RegularExpressions;
using Awid.Cli.Deploy.Init.Detection;
using Awid.Cli.Deploy.Init.Templates;

namespace Awid.Tests.Cli.Init;

public sealed class DockerfileTemplateTests
{
    private static string Pkg(string dependencies, string scripts = "", string extra = "") =>
        "{ \"name\": \"demo\"" + (scripts.Length > 0 ? ", \"scripts\": { " + scripts + " }" : "") + ", \"dependencies\": { " + dependencies + " }" + (extra.Length > 0 ? ", " + extra : "") + " }";

    private static string Dep(params string[] names) => string.Join(", ", names.Select(n => $"\"{n}\": \"1.0.0\""));

    private static GeneratedProject Generate(ProjectFixture p, string? tech = null, int port = 8080)
    {
        var outcome = p.Detect(tech);
        Assert.NotNull(outcome.Chosen);
        return DockerfileTemplates.Generate(outcome.Chosen!, new TemplateContext(port, p.Dir));
    }

    private static ProjectFixture Next(bool standalone = true, string manager = "npm", params (string, string)[] more)
    {
        var p = new ProjectFixture(("package.json", Pkg(Dep("next", "react"), "\"build\": \"next build\"")), (manager switch { "pnpm" => "pnpm-lock.yaml", "yarn" => "yarn.lock", _ => "package-lock.json" }, "{}"),
            ("next.config.js", standalone ? "module.exports = { output: 'standalone' }" : "module.exports = {}"), ("app/page.js", ""));
        foreach (var (path, content) in more) p.Write(path, content);
        return p;
    }

    private static IEnumerable<string> Lines(string dockerfile) => dockerfile.Split('\n').Select(l => l.TrimEnd());

    // ---- invariants every template must satisfy for the AWID Runtime ---------------------------------------------------------------------------

    public static IEnumerable<object[]> EveryProject()
    {
        yield return ["next-standalone", () => Next()];
        yield return ["next-plain", () => Next(false)];
        yield return ["next-pnpm", () => Next(true, "pnpm")];
        yield return ["express", () => new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node server.js\"")), ("package-lock.json", "{}"), ("server.js", "app.listen(process.env.PORT)"))];
        yield return ["nest", () => new ProjectFixture(("package.json", Pkg(Dep("@nestjs/core"), "\"build\": \"nest build\"")), ("package-lock.json", "{}"), ("nest-cli.json", "{}"))];
        yield return ["vite", () => new ProjectFixture(("package.json", Pkg(Dep("react"), "\"build\": \"vite build\"", "\"devDependencies\": { \"vite\": \"5\" }")), ("package-lock.json", "{}"))];
        yield return ["cra", () => new ProjectFixture(("package.json", Pkg(Dep("react-scripts"), "\"build\": \"react-scripts build\"")), ("package-lock.json", "{}"))];
        yield return ["angular", () => new ProjectFixture(("package.json", Pkg(Dep("@angular/core"), "\"build\": \"ng build\"")), ("package-lock.json", "{}"), ("angular.json", "{}"))];
        yield return ["static", () => new ProjectFixture(("index.html", "<html>"))];
        yield return ["aspnet", () => new ProjectFixture(("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"), ("Program.cs", "app.MapGet(\"/health\", () => 1);"))];
        yield return ["blazor-wasm", () => new ProjectFixture(("Client.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.BlazorWebAssembly\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>"))];
    }

    [Theory]
    [MemberData(nameof(EveryProject))]
    public void Every_generated_Dockerfile_runs_as_non_root_declares_no_volume_and_stays_inside_the_Runtime_limits(string name, Func<ProjectFixture> make)
    {
        _ = name;
        using var p = make();

        var generated = Generate(p);
        var lines = Lines(generated.Dockerfile).ToList();

        // The Runtime starts the container as the image says: the last USER must be a non-root user (or the image's own non-root default, for nginx-unprivileged).
        var users = lines.Where(l => l.StartsWith("USER ", StringComparison.Ordinal)).ToList();
        var final = lines.Skip(lines.FindLastIndex(l => l.StartsWith("FROM ", StringComparison.Ordinal))).ToList();
        var finalUser = final.LastOrDefault(l => l.StartsWith("USER ", StringComparison.Ordinal));
        var nginx = lines.Last(l => l.StartsWith("FROM ", StringComparison.Ordinal)).Contains("nginx-unprivileged");
        Assert.True(finalUser is not null || nginx, $"{name}: the final stage sets no non-root USER");
        if (finalUser is not null) Assert.DoesNotMatch(@"^USER\s+(root|0)(:|\s|$)", finalUser);
        Assert.DoesNotContain(users, u => Regex.IsMatch(u, @"^USER\s+(root|0)(:|\s|$)"));

        Assert.DoesNotContain(lines, l => l.StartsWith("VOLUME", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => Regex.IsMatch(l, @"\b(su-exec|gosu|setcap|chown\s+-R\s+root|sudo)\b"));
        Assert.DoesNotContain(lines, l => l.StartsWith("ADD ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("EXPOSE " + generated.Port, StringComparison.Ordinal));

        Assert.InRange(generated.MemoryMb, 32, 512);
        Assert.InRange(generated.CpuCores, 0.05, 1.0);
        Assert.StartsWith("/", generated.HealthPath);
        Assert.StartsWith("FROM ", generated.Dockerfile);   // no "# syntax" line: AWID's header comes first, and a parser directive after a comment is ignored
        Assert.EndsWith("\n", generated.Dockerfile);
        Assert.DoesNotContain("\r", generated.Dockerfile);
    }

    [Theory]
    [MemberData(nameof(EveryProject))]
    public void Every_dockerignore_keeps_credentials_and_repository_data_out_of_the_build_context(string name, Func<ProjectFixture> make)
    {
        _ = name;
        using var p = make();

        var ignore = Awid.Cli.Deploy.Init.DockerIgnore.Parse(Generate(p).DockerIgnore);

        foreach (var secret in new[] { ".env", ".env.production", "server.pem", "id_rsa", "deploy.key", "credentials.json", "service-account-prod.json", ".git/config", "keys/server.key", "apps/web/.env.local", "apps/web/node_modules/x/index.js", "deep/er/id_rsa.pub" })
            Assert.True(ignore.IsIgnored(secret), $"{name}: {secret} would enter the image");
        Assert.False(ignore.IsIgnored(".env.example"));
    }

    // ---- Next.js ---------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Next_standalone_copies_only_the_server_the_static_files_and_public()
    {
        using var p = Next();

        var g = Generate(p);

        Assert.Equal("nextjs-standalone", g.TemplateName);
        Assert.Contains("FROM node:22-bookworm-slim AS build", g.Dockerfile);
        Assert.Contains("RUN npm ci", g.Dockerfile);
        Assert.Contains("RUN npm run build", g.Dockerfile);
        Assert.Contains("COPY --from=build --chown=node:node /app/.next/standalone ./", g.Dockerfile);
        Assert.Contains("COPY --from=build --chown=node:node /app/.next/static ./.next/static", g.Dockerfile);
        Assert.Contains("ENV NODE_ENV=production NEXT_TELEMETRY_DISABLED=1 PORT=8080 HOSTNAME=0.0.0.0", g.Dockerfile);
        Assert.Contains("CMD [\"node\", \"server.js\"]", g.Dockerfile);
        Assert.DoesNotContain("node_modules", g.Dockerfile.Split("AS runtime")[1]);
    }

    [Fact]
    public void Next_without_standalone_starts_next_directly_and_never_through_a_package_manager()
    {
        using var p = Next(false);

        var g = Generate(p);

        Assert.Equal("nextjs", g.TemplateName);
        Assert.Contains("CMD [\"node_modules/.bin/next\", \"start\", \"-H\", \"0.0.0.0\", \"-p\", \"8080\"]", g.Dockerfile);
        Assert.Contains(g.Warnings, w => w.Contains("standalone"));
    }

    [Fact]
    public void Public_build_variables_become_ARGs_before_the_build_and_never_carry_a_value()
    {
        using var p = Next(true, "npm", (".env.example", "NEXT_PUBLIC_API_URL=https://secret-host.example\nNEXT_PUBLIC_SITE=x\n"));

        var g = Generate(p);

        var lines = Lines(g.Dockerfile).ToList();
        Assert.Contains("ARG NEXT_PUBLIC_API_URL", lines);
        Assert.Contains("ARG NEXT_PUBLIC_SITE", lines);
        Assert.True(lines.IndexOf("ARG NEXT_PUBLIC_API_URL") < lines.IndexOf("RUN npm run build"));
        Assert.DoesNotContain("secret-host", g.Dockerfile);
        Assert.Equal(["NEXT_PUBLIC_API_URL", "NEXT_PUBLIC_SITE"], g.PublicBuildVariables);
        Assert.Contains(g.Explanations, e => e.Contains("[build.args]") && e.Contains("Never put a secret"));
    }

    [Theory]
    [InlineData("pnpm", "corepack enable && pnpm install --frozen-lockfile", "corepack enable && pnpm run build")]
    [InlineData("yarn", "yarn install --frozen-lockfile", "yarn run build")]
    [InlineData("npm", "npm ci", "npm run build")]
    public void The_install_and_build_commands_follow_the_package_manager(string manager, string install, string build)
    {
        using var p = Next(true, manager);

        var g = Generate(p);

        Assert.Contains("RUN " + install, g.Dockerfile);
        Assert.Contains("RUN " + build, g.Dockerfile);
    }

    [Fact]
    public void A_project_without_a_lockfile_installs_without_pretending_to_be_reproducible()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("next"), "\"build\": \"next build\"")), ("next.config.js", "module.exports = { output: 'standalone' }"));

        var g = Generate(p);

        Assert.Contains("RUN npm install", g.Dockerfile);
        Assert.DoesNotContain("npm ci", g.Dockerfile);
    }

    [Fact]
    public void Yarn_berry_goes_through_corepack_and_immutable_install()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node a.js\"", "\"packageManager\": \"yarn@4.1.0\"")), ("yarn.lock", ""), (".yarnrc.yml", "nodeLinker: node-modules"), ("a.js", ""));

        var g = Generate(p);

        Assert.Contains("RUN corepack enable && yarn install --immutable", g.Dockerfile);
        Assert.Contains(g.Warnings, w => w.Contains("Yarn 2+"));
    }

    [Fact]
    public void A_bun_project_is_refused_with_an_explanation_never_a_broken_Dockerfile()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"bun a.js\"")), ("bun.lockb", ""), ("a.js", ""));

        var ex = Assert.Throws<TemplateException>(() => Generate(p));

        Assert.Contains("bun", ex.Message);
        Assert.Contains("own Dockerfile", ex.Message);
    }

    [Theory]
    [InlineData(null, 22, false)]
    [InlineData(20, 20, false)]
    [InlineData(24, 24, false)]
    [InlineData(16, 20, true)]
    [InlineData(18, 20, true)]
    [InlineData(26, 24, true)]
    public void The_Node_image_follows_the_project_version_within_what_AWID_builds_with(int? requested, int used, bool warns)
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node a.js\"")), ("package-lock.json", "{}"), ("a.js", "listen(process.env.PORT)"),
            (".nvmrc", requested?.ToString() ?? ""));

        var g = Generate(p);

        Assert.Contains($"FROM node:{used}-bookworm-slim AS build", g.Dockerfile);
        Assert.Equal(warns, g.Warnings.Any(w => w.Contains("Node " + requested)));
    }

    // ---- Node servers ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_Express_server_runs_its_start_file_with_production_dependencies_only()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node server.js\"")), ("package-lock.json", "{}"), ("server.js", "app.listen(process.env.PORT || 3000)"));

        var g = Generate(p, port: 8080);

        Assert.Equal("node-server", g.TemplateName);
        Assert.Contains("RUN npm prune --omit=dev", g.Dockerfile);
        Assert.Contains("CMD [\"node\", \"server.js\"]", g.Dockerfile);
        Assert.Contains("USER node", g.Dockerfile);
        Assert.Equal(8080, g.Port);
        Assert.DoesNotContain(g.Warnings, w => w.Contains("process.env.PORT"));
    }

    [Fact]
    public void A_server_with_a_fixed_port_that_ignores_PORT_gets_that_port_not_a_dead_container()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node server.js\"")), ("package-lock.json", "{}"), ("server.js", "require('express')().listen(3000, () => {})"));

        var g = Generate(p);

        Assert.Equal(3000, g.Port);
        Assert.Contains("ENV NODE_ENV=production PORT=3000", g.Dockerfile);
        Assert.Contains("EXPOSE 3000", g.Dockerfile);
        Assert.Contains(g.Explanations, e => e.Contains("fixed port (3000)"));
    }

    [Fact]
    public void A_server_that_may_ignore_PORT_without_a_literal_port_gets_a_warning()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node server.js\"")), ("package-lock.json", "{}"), ("server.js", "app.listen(config.port)"));

        var g = Generate(p);

        Assert.Equal(8080, g.Port);
        Assert.Contains(g.Warnings, w => w.Contains("process.env.PORT") && w.Contains("awid.toml"));
    }

    [Fact]
    public void A_TypeScript_server_is_built_in_the_first_stage_and_runs_compiled_output()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("fastify", "typescript"), "\"build\": \"tsc\"", "\"main\": \"dist/index.js\"")), ("package-lock.json", "{}"), ("tsconfig.json", "{}"));

        var g = Generate(p);

        Assert.Contains("RUN npm run build", g.Dockerfile);
        Assert.Contains("CMD [\"node\", \"dist/index.js\"]", g.Dockerfile);
    }

    [Fact]
    public void NestJS_builds_with_the_nest_cli_when_the_project_has_no_build_script()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("@nestjs/core"))), ("package-lock.json", "{}"), ("nest-cli.json", "{}"));

        var g = Generate(p);

        Assert.Equal("nestjs", g.TemplateName);
        Assert.Contains("RUN npx nest build", g.Dockerfile);
        Assert.Contains("CMD [\"node\", \"dist/main.js\"]", g.Dockerfile);
    }

    [Fact]
    public void A_server_without_a_known_start_file_falls_back_to_npm_start()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"nodemon --exec something\"")), ("package-lock.json", "{}"));

        var g = Generate(p);

        Assert.Contains("CMD [\"npm\", \"start\"]", g.Dockerfile);
    }

    // ---- static sites and SPAs -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_static_site_is_copied_into_non_root_nginx_on_8080_without_a_build_stage()
    {
        using var p = new ProjectFixture(("index.html", "<html>"), ("a.css", ""));

        var g = Generate(p);

        Assert.Equal(8080, g.Port);
        Assert.Contains("FROM nginxinc/nginx-unprivileged:1.27-alpine", g.Dockerfile);
        Assert.Contains("COPY . /usr/share/nginx/html", g.Dockerfile);
        Assert.Contains("listen 8080;", g.Dockerfile);
        Assert.Contains("try_files $uri $uri/ =404;", g.Dockerfile);
        Assert.DoesNotContain("AS build", g.Dockerfile);
        Assert.InRange(g.MemoryMb, 32, 128);
    }

    [Fact]
    public void A_single_page_app_serves_index_html_for_unknown_paths_and_copies_its_output_folder()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("react"), "\"build\": \"vite build\"", "\"devDependencies\": { \"vite\": \"5\" }")), ("package-lock.json", "{}"));

        var g = Generate(p);

        Assert.Contains("try_files $uri $uri/ /index.html;", g.Dockerfile);
        Assert.Contains("COPY --from=build /app/dist /usr/share/nginx/html", g.Dockerfile);
        Assert.Contains("RUN npm run build", g.Dockerfile);
    }

    [Theory]
    [InlineData("@angular-devkit/build-angular:application", "dist/shop/browser")]
    [InlineData("@angular-devkit/build-angular:browser", "dist/shop")]
    public void Angular_copies_the_folder_its_builder_writes(string builder, string folder)
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("@angular/core"), "\"build\": \"ng build\"")), ("package-lock.json", "{}"),
            ("angular.json", "{ \"projects\": { \"shop\": { \"architect\": { \"build\": { \"builder\": \"" + builder + "\", \"options\": { \"outputPath\": \"dist/shop\" } } } } } }"));

        var g = Generate(p);

        Assert.Contains($"COPY --from=build /app/{folder} /usr/share/nginx/html", g.Dockerfile);
    }

    [Fact]
    public void Vite_public_variables_are_build_args_too()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("react"), "\"build\": \"vite build\"", "\"devDependencies\": { \"vite\": \"5\" }")), ("package-lock.json", "{}"), ("src/main.js", "import.meta.env.VITE_API_URL"));

        var g = Generate(p);

        Assert.Contains("ARG VITE_API_URL", g.Dockerfile);
    }

    [Fact]
    public void A_SPA_without_a_build_script_runs_the_tools_own_build_command()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("react"), "", "\"devDependencies\": { \"vite\": \"5\" }")), ("package-lock.json", "{}"));

        var g = Generate(p);

        Assert.Contains("RUN npx vite build", g.Dockerfile);
    }

    [Fact]
    public void The_nginx_configuration_survives_shell_quoting()
    {
        using var p = new ProjectFixture(("index.html", "<html>"));

        var g = Generate(p);

        // Every configuration line is one single-quoted printf argument: a dollar sign or quote inside must not be expanded or break the quoting.
        var after = g.Dockerfile.Split("RUN printf '%s\\n' \\\n")[1].Split('\n');
        var block = string.Join('\n', after.Take(Array.FindIndex(after, l => l.Contains("default.conf")) + 1));
        foreach (var line in block.Split('\n').Where(l => l.Length > 0))
            Assert.Matches(@"^  '.*'( \\| > /etc/nginx/conf\.d/default\.conf)$", line.TrimEnd());
        Assert.Contains("add_header Cache-Control \"public\"", g.Dockerfile);
    }

    [Fact]
    public void Blazor_WebAssembly_is_published_then_served_with_the_wasm_media_type()
    {
        using var p = new ProjectFixture(("Client.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.BlazorWebAssembly\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>"));

        var g = Generate(p);

        Assert.Contains("FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build", g.Dockerfile);
        Assert.Contains("RUN dotnet publish \"Client.csproj\" -c Release -o /app/publish", g.Dockerfile);
        Assert.Contains("COPY --from=build /app/publish/wwwroot /usr/share/nginx/html", g.Dockerfile);
        Assert.Contains("application/wasm", g.Dockerfile);
    }

    // ---- ASP.NET Core ------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("net8.0", 8)]
    [InlineData("net9.0", 9)]
    [InlineData("net10.0", 10)]
    public void ASP_NET_images_match_the_target_framework_and_run_as_the_built_in_non_root_user(string tfm, int major)
    {
        using var p = new ProjectFixture(("Shop.sln", "Project(\"{X}\") = \"Web\", \"src\\Shop.Web\\Shop.Web.csproj\", \"{1}\"\n"), ("src/Shop.Web/Shop.Web.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup></Project>"),
            ("src/Shop.Web/Program.cs", "app.MapGet(\"/health\", () => 1);"));

        var g = Generate(p);

        Assert.Contains($"FROM mcr.microsoft.com/dotnet/sdk:{major}.0 AS build", g.Dockerfile);
        Assert.Contains($"FROM mcr.microsoft.com/dotnet/aspnet:{major}.0 AS runtime", g.Dockerfile);
        Assert.Contains("RUN dotnet publish \"src/Shop.Web/Shop.Web.csproj\" -c Release -o /app/publish --no-restore /p:UseAppHost=false", g.Dockerfile);
        Assert.Contains("ENV ASPNETCORE_URLS=http://+:8080", g.Dockerfile);
        Assert.Contains("USER $APP_UID", g.Dockerfile);
        Assert.Contains("ENTRYPOINT [\"dotnet\", \"Shop.Web.dll\"]", g.Dockerfile);
        Assert.Equal("/health", g.HealthPath);
    }

    [Fact]
    public void An_old_framework_is_built_but_the_lack_of_a_non_root_user_is_stated()
    {
        using var p = new ProjectFixture(("A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net6.0</TargetFramework></PropertyGroup></Project>"), ("Program.cs", "app.MapGet(\"/health\", () => 1);"));

        var g = Generate(p);

        Assert.DoesNotContain("USER $APP_UID", g.Dockerfile);
        Assert.Contains(g.Warnings, w => w.Contains("no built-in non-root user"));
    }

    [Fact]
    public void An_AssemblyName_override_decides_the_entry_point()
    {
        using var p = new ProjectFixture(("Web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework><AssemblyName>Contoso.Shop</AssemblyName></PropertyGroup></Project>"), ("Program.cs", ""));

        Assert.Contains("ENTRYPOINT [\"dotnet\", \"Contoso.Shop.dll\"]", Generate(p).Dockerfile);
    }

    [Fact]
    public void A_Web_API_without_a_health_route_carries_the_instruction_into_the_explanation()
    {
        using var p = new ProjectFixture(("Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"), ("Program.cs", "app.MapControllers();"));

        var g = Generate(p);

        Assert.Contains(g.Explanations, e => e.Contains("MapGet(\"/health\"") && e.Contains("rolls an update back"));
        Assert.Contains(g.Explanations, e => e.Contains("ConnectionStrings__Default"));
    }

    [Fact]
    public void The_dotnet_dockerignore_does_not_exclude_the_sources_it_needs()
    {
        using var p = new ProjectFixture(("Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"), ("Program.cs", ""));

        var ignore = Awid.Cli.Deploy.Init.DockerIgnore.Parse(Generate(p).DockerIgnore);

        foreach (var needed in new[] { "Api.csproj", "Program.cs", "appsettings.json", "wwwroot/site.css", "Controllers/HomeController.cs" })
            Assert.False(ignore.IsIgnored(needed), needed);
        Assert.True(ignore.IsIgnored("bin/Debug/net8.0/Api.dll"));
        Assert.True(ignore.IsIgnored("src/Lib/obj/project.assets.json"));
    }

    // ---- determinism and the registry of templates ----------------------------------------------------------------------------------------------

    [Fact]
    public void The_same_project_always_generates_the_same_files()
    {
        using var p = Next(true, "pnpm", (".env.example", "NEXT_PUBLIC_B=1\nNEXT_PUBLIC_A=2\n"));

        var first = Generate(p);
        var second = Generate(p);

        Assert.Equal(first.Dockerfile, second.Dockerfile);
        Assert.Equal(first.DockerIgnore, second.DockerIgnore);
    }

    [Fact]
    public void Every_supported_technology_has_a_template_and_no_unsupported_one_does()
    {
        var supported = new[] { Tech.NextJs, Tech.NestJs, Tech.NodeServer, Tech.NodeApp, Tech.Static, Tech.Vite, Tech.CreateReactApp, Tech.VueCli, Tech.Angular, Tech.AspNet, Tech.BlazorWasm, Tech.BlazorServer, Tech.FastApi, Tech.Flask, Tech.Django, Tech.Go, Tech.SpringBoot, Tech.Quarkus, Tech.Laravel, Tech.Symfony, Tech.Rails };
        var recognisedOnly = new[] { Tech.AngularSsr, Tech.Nuxt, Tech.Remix, Tech.SvelteKit, Tech.Astro, Tech.Java, Tech.Php, Tech.Python, "ruby" };

        foreach (var tech in supported) Assert.NotNull(DockerfileTemplates.For(tech));
        foreach (var tech in recognisedOnly) Assert.Null(DockerfileTemplates.For(tech));
    }

    [Fact]
    public void Asking_for_an_unsupported_technology_is_an_explained_error()
    {
        using var p = new ProjectFixture(("composer.json", "{ \"require\": {} }"));

        var chosen = p.Detect().Chosen!;

        var ex = Assert.Throws<TemplateException>(() => DockerfileTemplates.Generate(chosen));
        Assert.Contains("no Dockerfile generator", ex.Message);
    }
}
