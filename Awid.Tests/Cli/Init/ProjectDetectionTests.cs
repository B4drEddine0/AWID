using Awid.Cli.Deploy.Init.Detection;

namespace Awid.Tests.Cli.Init;

/// <summary>A throw-away project folder built from a list of files.</summary>
public sealed class ProjectFixture : IDisposable
{
    public string Dir { get; } = Directory.CreateTempSubdirectory("awid-detect-").FullName;

    public ProjectFixture(params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files) Write(path, content);
    }

    public ProjectFixture Write(string relative, string content = "")
    {
        var full = Path.Combine(Dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return this;
    }

    public DetectionOutcome Detect(string? tech = null) => DetectionOrchestrator.Detect(Dir, forceTech: tech);

    public void Dispose() { try { Directory.Delete(Dir, true); } catch (IOException) { } }
}

public sealed class ProjectDetectionTests
{
    // ---- manifests used throughout -------------------------------------------------------------------------------------------------------------

    private static string Pkg(string dependencies, string scripts = "", string extra = "") =>
        "{ \"name\": \"demo\"" + (scripts.Length > 0 ? ", \"scripts\": { " + scripts + " }" : "") + ", \"dependencies\": { " + dependencies + " }" + (extra.Length > 0 ? ", " + extra : "") + " }";

    private static string Dep(params string[] names) => string.Join(", ", names.Select(n => $"\"{n}\": \"1.0.0\""));

    private static string WebCsproj(string sdk = "Microsoft.NET.Sdk.Web", string tfm = "net8.0", string extra = "") =>
        $"<Project Sdk=\"{sdk}\"><PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup>{extra}</Project>";

    private static DetectionCandidate Only(DetectionOutcome outcome)
    {
        Assert.NotNull(outcome.Chosen);
        return outcome.Chosen!;
    }

    // ---- Next.js ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_Next_app_is_detected_from_its_manifests_and_explained()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("next", "react", "react-dom"), "\"build\": \"next build\", \"start\": \"next start\"")),
            ("pnpm-lock.yaml", "lockfileVersion: 9"),
            ("next.config.mjs", "export default { output: 'standalone' };"),
            ("app/page.tsx", "export default function Page() { return null; }"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        var next = Only(outcome);
        Assert.Equal(Tech.NextJs, next.Tech);
        Assert.True(next.Supported);
        Assert.Equal("pnpm", next.Details.PackageManager);
        Assert.True(next.Details.NextStandalone);
        Assert.Equal("/", next.Details.HealthPath);
        Assert.Contains("next.config.mjs", next.Evidence);
        Assert.Contains("App Router", next.Evidence);
        Assert.Empty(next.Details.Warnings.Where(w => w.Contains("standalone")));
    }

    [Fact]
    public void A_Next_app_without_standalone_output_gets_a_warning_and_AWID_does_not_edit_the_config()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("next", "react"))), ("package-lock.json", "{}"), ("next.config.js", "module.exports = {};"), ("pages/index.js", ""));

        var next = Only(p.Detect());

        Assert.False(next.Details.NextStandalone);
        Assert.Contains(next.Details.Warnings, w => w.Contains("standalone") && w.Contains("never edits"));
        Assert.Equal("module.exports = {};", File.ReadAllText(Path.Combine(p.Dir, "next.config.js")));
        Assert.Contains("Pages Router", next.Evidence);
    }

    [Theory]
    [InlineData("app/api/health/route.ts", "/api/health")]
    [InlineData("src/app/api/health/route.js", "/api/health")]
    [InlineData("pages/api/health.ts", "/api/health")]
    [InlineData("app/api/healthz/route.ts", "/api/healthz")]
    [InlineData("app/health/route.ts", "/health")]
    public void A_Next_health_route_is_found_by_its_file(string file, string expected)
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("next"))), ("package-lock.json", "{}"), (file, "export async function GET() {}"));

        var details = Only(p.Detect()).Details;

        Assert.Equal(expected, details.HealthPath);
        Assert.StartsWith("found:", details.HealthPathSource);
    }

    [Fact]
    public void Public_build_variable_NAMES_are_found_and_no_value_or_secret_ever_appears_in_the_result()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("next"))), ("package-lock.json", "{}"),
            (".env.example", "NEXT_PUBLIC_API_URL=https://api.example.com\nDATABASE_URL=postgres://user:hunter2@db/app\nNEXT_PUBLIC_SENTRY=abc\n"),
            (".env", "NEXT_PUBLIC_REAL=value-1234\nSTRIPE_SECRET_KEY=sk_live_SUPERSECRET\n"),
            ("src/app/layout.tsx", "const id = process.env.NEXT_PUBLIC_ANALYTICS_ID; const k = process.env.STRIPE_SECRET_KEY;"));

        var outcome = p.Detect();
        var next = Only(outcome);

        Assert.Equal(["NEXT_PUBLIC_ANALYTICS_ID", "NEXT_PUBLIC_API_URL", "NEXT_PUBLIC_REAL", "NEXT_PUBLIC_SENTRY"], next.Details.PublicBuildVariables);
        var everything = string.Join("\n", DetectionOrchestrator.Describe(outcome).Concat(next.Evidence).Concat(next.Details.Warnings).Append(next.Details.HealthPathSource ?? ""));
        foreach (var leaked in new[] { "hunter2", "SUPERSECRET", "sk_live", "value-1234", "api.example.com", "STRIPE_SECRET_KEY", "DATABASE_URL" })
            Assert.DoesNotContain(leaked, everything);
    }

    [Fact]
    public void An_express_server_inside_a_Next_project_does_not_make_it_ambiguous()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("next", "express"), "\"start\": \"node server.js\"")), ("package-lock.json", "{}"), ("server.js", ""));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        Assert.Equal(Tech.NextJs, Only(outcome).Tech);
        Assert.DoesNotContain(outcome.Candidates, c => c.Tech == Tech.NodeServer);
    }

    // ---- Node servers ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_Express_server_is_detected_with_its_start_file_and_health_route()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("express"), "\"start\": \"node server.js\"")), ("package-lock.json", "{}"),
            ("server.js", "const app = require('express')(); app.get('/healthz', (q, r) => r.send('ok')); app.listen(process.env.PORT);"));

        var server = Only(p.Detect());

        Assert.Equal(Tech.NodeServer, server.Tech);
        Assert.Equal("server.js", server.Details.StartFile);
        Assert.Equal("/healthz", server.Details.HealthPath);
        Assert.False(server.Details.NeedsHealthEndpoint);
        Assert.Equal("npm", server.Details.PackageManager);
    }

    [Fact]
    public void An_Express_server_without_a_health_route_is_told_to_add_one()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node index.js\"")), ("yarn.lock", ""), ("index.js", "require('express')().listen(3000)"));

        var server = Only(p.Detect());

        Assert.True(server.Details.NeedsHealthEndpoint);
        Assert.Equal("/", server.Details.HealthPath);
        Assert.Contains("assumed", server.Details.HealthPathSource);
        Assert.Equal("yarn", server.Details.PackageManager);
    }

    [Fact]
    public void A_TypeScript_server_takes_its_start_file_from_main()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("fastify", "typescript"), "\"build\": \"tsc\"", "\"main\": \"dist/index.js\"")), ("package-lock.json", "{}"), ("tsconfig.json", "{}"));

        var server = Only(p.Detect());

        Assert.True(server.Details.TypeScript);
        Assert.Equal("dist/index.js", server.Details.StartFile);
        Assert.Equal("tsc", server.Details.BuildScript);
    }

    [Fact]
    public void A_plain_Node_application_is_the_weakest_detection_and_says_so()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("lodash"), "\"start\": \"node main.js\"")), ("package-lock.json", "{}"), ("main.js", ""));

        var app = Only(p.Detect());

        Assert.Equal(Tech.NodeApp, app.Tech);
        Assert.Contains(app.Details.Warnings, w => w.Contains("could not tell whether"));
        Assert.Equal("main.js", app.Details.StartFile);
    }

    [Fact]
    public void A_library_without_a_start_script_or_main_is_not_an_application()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("lodash"))));

        Assert.Equal(DetectionStatus.NotFound, p.Detect().Status);
    }

    [Fact]
    public void NestJS_is_detected_and_includes_the_express_it_runs_on()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("@nestjs/core", "@nestjs/platform-express", "express"), "\"build\": \"nest build\", \"start:prod\": \"node dist/main\"")),
            ("package-lock.json", "{}"), ("nest-cli.json", "{ \"sourceRoot\": \"src\" }"),
            ("src/health.controller.ts", "@Controller('health') export class HealthController {}"));

        var outcome = p.Detect();
        var nest = Only(outcome);

        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        Assert.Equal(Tech.NestJs, nest.Tech);
        Assert.Equal("dist/main.js", nest.Details.StartFile);
        Assert.Equal("/health", nest.Details.HealthPath);
        Assert.False(nest.Details.NeedsHealthEndpoint);
    }

    [Fact]
    public void A_NestJS_entry_file_from_nest_cli_json_is_honoured()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("@nestjs/core"))), ("package-lock.json", "{}"), ("nest-cli.json", "{ \"entryFile\": \"server\" }"));

        Assert.Equal("dist/server.js", Only(p.Detect()).Details.StartFile);
    }

    // ---- single-page apps ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_Vite_React_app_is_a_static_build_with_its_output_folder()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("react", "react-dom"), "\"build\": \"vite build\"", "\"devDependencies\": { \"vite\": \"5\" }")), ("package-lock.json", "{}"), ("vite.config.ts", "export default {}"),
            ("src/main.tsx", "const u = import.meta.env.VITE_API_URL;"), (".env.example", "VITE_APP_TITLE=Shop\nSECRET=x\n"));

        var vite = Only(p.Detect());

        Assert.Equal(Tech.Vite, vite.Tech);
        Assert.Equal("Vite (React)", vite.DisplayName);
        Assert.Equal("dist", vite.Details.OutputDir);
        Assert.Equal("/", vite.Details.HealthPath);
        Assert.Equal(["VITE_API_URL", "VITE_APP_TITLE"], vite.Details.PublicBuildVariables);
    }

    [Fact]
    public void A_custom_Vite_outDir_is_read_from_the_config()
    {
        using var p = new ProjectFixture(("package.json", Pkg("", "\"build\": \"vite build\"", "\"devDependencies\": { \"vite\": \"5\", \"vue\": \"3\" }")),
            ("package-lock.json", "{}"), ("vite.config.js", "export default { build: { outDir: 'public/app' } }"));

        var vite = Only(p.Detect());

        Assert.Equal("public/app", vite.Details.OutputDir);
        Assert.Equal("Vite (Vue)", vite.DisplayName);
    }

    [Fact]
    public void A_Vite_project_with_server_side_rendering_indicators_is_warned()
    {
        using var p = new ProjectFixture(("package.json", Pkg("", "\"build\": \"vite build && vite build --ssr\"", "\"devDependencies\": { \"vite\": \"5\" }")), ("package-lock.json", "{}"));

        Assert.Contains(Only(p.Detect()).Details.Warnings, w => w.Contains("Server-side rendering"));
    }

    [Theory]
    [InlineData("react-scripts", Tech.CreateReactApp, "build")]
    [InlineData("@vue/cli-service", Tech.VueCli, "dist")]
    public void Create_React_App_and_Vue_CLI_have_their_conventional_output_folders(string dependency, string tech, string output)
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep(dependency), "\"build\": \"x build\"")), ("package-lock.json", "{}"));

        var spa = Only(p.Detect());

        Assert.Equal((tech, output), (spa.Tech, spa.Details.OutputDir));
    }

    [Theory]
    [InlineData("@angular-devkit/build-angular:application", "\"dist/shop\"", "dist/shop/browser")]
    [InlineData("@angular-devkit/build-angular:browser", "\"dist/shop\"", "dist/shop")]
    [InlineData("@angular/build:application", "{ \"base\": \"dist/shop\", \"browser\": \"\" }", "dist/shop")]
    [InlineData("@angular/build:application", "{ \"base\": \"dist/shop\" }", "dist/shop/browser")]
    public void The_Angular_output_folder_follows_the_builder(string builder, string outputPath, string expected)
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("@angular/core"), "\"build\": \"ng build\"")), ("package-lock.json", "{}"),
            ("angular.json", "{ \"projects\": { \"shop\": { \"architect\": { \"build\": { \"builder\": \"" + builder + "\", \"options\": { \"outputPath\": " + outputPath + " } } } } } }"));

        var angular = Only(p.Detect());

        Assert.Equal(Tech.Angular, angular.Tech);
        Assert.Equal(expected, angular.Details.OutputDir);
    }

    [Fact]
    public void Angular_with_server_side_rendering_is_recognised_but_not_generated()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("@angular/core", "@angular/ssr", "express"))), ("package-lock.json", "{}"), ("angular.json", "{}"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.RecognizedUnsupported, outcome.Status);
        Assert.Equal(Tech.AngularSsr, Only(outcome).Tech);
        Assert.Contains("own Dockerfile", Only(outcome).UnsupportedReason);
    }

    [Theory]
    [InlineData("nuxt", Tech.Nuxt)]
    [InlineData("@sveltejs/kit", Tech.SvelteKit)]
    [InlineData("astro", Tech.Astro)]
    [InlineData("@remix-run/node", Tech.Remix)]
    public void Meta_frameworks_that_need_a_server_are_recognised_and_not_mistaken_for_their_parts(string dependency, string tech)
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep(dependency, "vite", "express"), "\"start\": \"node server.js\"")), ("package-lock.json", "{}"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.RecognizedUnsupported, outcome.Status);
        Assert.Equal(tech, Only(outcome).Tech);
    }

    // ---- static sites -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_folder_with_an_index_page_and_nothing_else_is_a_static_site()
    {
        using var p = new ProjectFixture(("index.html", "<html></html>"), ("style.css", ""), ("app.js", ""));

        var site = Only(p.Detect());

        Assert.Equal(Tech.Static, site.Tech);
        Assert.Equal("/", site.Details.HealthPath);
        Assert.Contains("2 CSS/JavaScript file(s)", site.Evidence);
    }

    [Fact]
    public void An_index_page_beside_a_real_project_is_not_a_second_candidate()
    {
        using var p = new ProjectFixture(("index.html", "<div id=root>"), ("package.json", Pkg("", "\"build\": \"vite build\"", "\"devDependencies\": { \"vite\": \"5\" }")), ("package-lock.json", "{}"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        Assert.DoesNotContain(outcome.Candidates, c => c.Tech == Tech.Static);
    }

    // ---- package managers and Node versions ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("pnpm-lock.yaml", "pnpm")]
    [InlineData("yarn.lock", "yarn")]
    [InlineData("package-lock.json", "npm")]
    [InlineData("npm-shrinkwrap.json", "npm")]
    [InlineData("bun.lockb", "bun")]
    [InlineData("bun.lock", "bun")]
    public void The_package_manager_comes_from_the_lockfile(string lockfile, string manager)
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node a.js\"")), (lockfile, ""), ("a.js", ""));

        var details = Only(p.Detect()).Details;

        Assert.Equal(manager, details.PackageManager);
        Assert.DoesNotContain(details.Warnings, w => w.Contains("lockfile"));
    }

    [Fact]
    public void The_packageManager_field_wins_and_a_conflicting_lockfile_is_a_warning()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node a.js\"", "\"packageManager\": \"pnpm@9.1.0\"")), ("yarn.lock", ""), ("a.js", ""));

        var details = Only(p.Detect()).Details;

        Assert.Equal("pnpm", details.PackageManager);
        Assert.Contains(details.Warnings, w => w.Contains("declares pnpm") && w.Contains("yarn"));
    }

    [Fact]
    public void Several_lockfiles_are_a_warning_and_the_choice_is_explained()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node a.js\"")), ("yarn.lock", ""), ("package-lock.json", "{}"), ("a.js", ""));

        var details = Only(p.Detect()).Details;

        Assert.Equal("yarn", details.PackageManager);
        Assert.Contains(details.Warnings, w => w.Contains("More than one lockfile"));
    }

    [Fact]
    public void No_lockfile_means_npm_and_a_reproducibility_warning()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node a.js\"")), ("a.js", ""));

        var details = Only(p.Detect()).Details;

        Assert.Equal("npm", details.PackageManager);
        Assert.Contains(details.Warnings, w => w.Contains("No lockfile"));
    }

    [Theory]
    [InlineData(".nvmrc", "v20.11.1\n", 20)]
    [InlineData(".nvmrc", "22", 22)]
    [InlineData(".nvmrc", "lts/*", null)]
    [InlineData(".node-version", "24.1.0", 24)]
    public void The_Node_version_comes_from_nvmrc_or_node_version(string file, string content, int? expected)
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node a.js\"")), ("package-lock.json", "{}"), ("a.js", ""), (file, content));

        Assert.Equal(expected, Only(p.Detect()).Details.NodeMajor);
    }

    [Theory]
    [InlineData(">=18.17.0", 18)]
    [InlineData("^22.1.0", 22)]
    [InlineData("20.x", 20)]
    [InlineData("lts", null)]
    public void The_Node_version_falls_back_to_the_engines_field(string engines, int? expected)
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("express"), "\"start\": \"node a.js\"", "\"engines\": { \"node\": \"" + engines + "\" }")), ("package-lock.json", "{}"), ("a.js", ""));

        Assert.Equal(expected, Only(p.Detect()).Details.NodeMajor);
    }

    // ---- ambiguity and explicit choice ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_client_and_a_server_in_one_package_is_ambiguous_and_never_guessed()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("express", "react"), "\"build\": \"vite build\", \"start\": \"node server.js\"", "\"devDependencies\": { \"vite\": \"5\" }")), ("package-lock.json", "{}"), ("server.js", ""));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Ambiguous, outcome.Status);
        Assert.Null(outcome.Chosen);
        Assert.Contains(outcome.Candidates, c => c.Tech == Tech.Vite);
        Assert.Contains(outcome.Candidates, c => c.Tech == Tech.NodeServer);
        var text = string.Join("\n", DetectionOrchestrator.Describe(outcome));
        Assert.Contains("--tech vite", text);
        Assert.Contains("--tech node-server", text);
        Assert.Contains("will not guess", text);
    }

    [Fact]
    public void An_explicit_tech_resolves_the_ambiguity_and_an_unknown_one_is_reported()
    {
        using var p = new ProjectFixture(
            ("package.json", Pkg(Dep("express", "react"), "\"build\": \"vite build\", \"start\": \"node server.js\"", "\"devDependencies\": { \"vite\": \"5\" }")), ("package-lock.json", "{}"), ("server.js", ""));

        var resolved = p.Detect("node-server");
        var unknown = p.Detect("rails");

        Assert.Equal(DetectionStatus.Detected, resolved.Status);
        Assert.Equal(Tech.NodeServer, Only(resolved).Tech);
        Assert.Equal(DetectionStatus.NotFound, unknown.Status);
        Assert.Contains(unknown.Notes, n => n.Contains("--tech rails"));
    }

    [Fact]
    public void A_clearly_stronger_candidate_is_chosen_and_the_other_is_mentioned()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("next"))), ("package-lock.json", "{}"), ("go.mod", "module x\ngo 1.22\n"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        Assert.Equal(Tech.NextJs, Only(outcome).Tech);
        Assert.Contains(outcome.Notes, n => n.Contains("Also found") && n.Contains("Go"));
    }

    // ---- nothing, nested, monorepo, broken ---------------------------------------------------------------------------------------------------

    [Fact]
    public void An_empty_folder_is_not_recognised_and_the_message_says_what_would_be()
    {
        using var p = new ProjectFixture();

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.NotFound, outcome.Status);
        var text = string.Join("\n", DetectionOrchestrator.Describe(outcome));
        Assert.Contains("package.json", text);
        Assert.Contains("--name <name> --image <image>", text);
    }

    [Fact]
    public void Unrelated_files_are_reported_as_found_not_silently_ignored()
    {
        using var p = new ProjectFixture(("notes.txt", "x"), ("Makefile", ""), ("requirements.txt", "# nothing"));

        var outcome = p.Detect();

        Assert.Contains("requirements.txt", outcome.FilesFound);
    }

    [Fact]
    public void Projects_only_in_subfolders_are_listed_and_never_picked()
    {
        using var p = new ProjectFixture(
            ("web/package.json", Pkg(Dep("next"))), ("web/package-lock.json", "{}"),
            ("services/api/package.json", Pkg(Dep("@nestjs/core"))), ("services/api/package-lock.json", "{}"),
            ("node_modules/pkg/package.json", Pkg(Dep("next"))));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.NestedProjects, outcome.Status);
        Assert.Null(outcome.Chosen);
        Assert.Equal(["services/api", "web"], outcome.Nested.Select(n => n.ProjectDir).Order());
        var text = string.Join("\n", DetectionOrchestrator.Describe(outcome));
        Assert.Contains("run 'awid deploy init' there", text);
    }

    [Fact]
    public void A_workspace_root_is_reported_as_a_monorepo_with_its_apps()
    {
        using var p = new ProjectFixture(
            ("package.json", "{ \"name\": \"mono\", \"private\": true, \"workspaces\": [\"apps/*\"] }"), ("pnpm-lock.yaml", ""),
            ("apps/web/package.json", Pkg(Dep("next"))), ("apps/web/package-lock.json", "{}"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Monorepo, outcome.Status);
        Assert.Equal(["apps/web"], outcome.Nested.Select(n => n.ProjectDir));
        Assert.Contains("workspace root", string.Join("\n", DetectionOrchestrator.Describe(outcome)));
    }

    [Theory]
    [InlineData("pnpm-workspace.yaml")]
    [InlineData("turbo.json")]
    [InlineData("nx.json")]
    [InlineData("lerna.json")]
    public void Workspace_tool_files_mark_a_monorepo_too(string marker)
    {
        using var p = new ProjectFixture((marker, "{}"), ("apps/web/package.json", Pkg(Dep("next"))), ("apps/web/package-lock.json", "{}"));

        Assert.Equal(DetectionStatus.Monorepo, p.Detect().Status);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[1,2,3]")]
    [InlineData("")]
    [InlineData("\"just a string\"")]
    public void A_broken_package_json_is_a_note_not_a_crash(string content)
    {
        using var p = new ProjectFixture(("package.json", content));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.NotFound, outcome.Status);
        Assert.Contains(outcome.Notes, n => n.Contains("package.json"));
    }

    [Fact]
    public void A_package_json_with_comments_and_trailing_commas_is_still_read()
    {
        using var p = new ProjectFixture(("package.json", "{ // c\n \"dependencies\": { \"next\": \"14\", }, }"), ("package-lock.json", "{}"));

        Assert.Equal(Tech.NextJs, Only(p.Detect()).Tech);
    }

    [Fact]
    public void An_existing_Dockerfile_is_reported_whatever_the_case_and_is_never_a_reason_to_skip_detection()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("next"))), ("package-lock.json", "{}"), ("dockerfile", "FROM node\n"));

        var outcome = p.Detect();

        Assert.Equal("dockerfile", outcome.ExistingDockerfile);
        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        Assert.Contains("never overwrite", string.Join("\n", DetectionOrchestrator.Describe(outcome)));
    }

    [Fact]
    public void A_Containerfile_counts_as_an_existing_Dockerfile()
    {
        using var p = new ProjectFixture(("Containerfile", "FROM node\n"));

        Assert.Equal("Containerfile", p.Detect().ExistingDockerfile);
    }

    // ---- .NET ------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_minimal_API_is_detected_with_its_framework_assembly_and_health_route()
    {
        using var p = new ProjectFixture(
            ("Shop.csproj", WebCsproj(tfm: "net9.0")),
            ("Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/health\", () => \"ok\"); app.MapGet(\"/\", () => \"hi\"); app.Run();"));

        var api = Only(p.Detect());

        Assert.Equal(Tech.AspNet, api.Tech);
        Assert.Equal("ASP.NET Core (minimal API)", api.DisplayName);
        Assert.Equal(("Shop.csproj", "net9.0", 9, "Shop"), (api.Details.ProjectFile, api.Details.TargetFramework, api.Details.RuntimeMajor, api.Details.AssemblyName));
        Assert.Equal("/health", api.Details.HealthPath);
        Assert.False(api.Details.NeedsHealthEndpoint);
    }

    [Fact]
    public void A_Web_API_without_a_health_route_is_told_to_add_one_and_gets_a_snippet_in_the_warning()
    {
        using var p = new ProjectFixture(("Api.csproj", WebCsproj()), ("Program.cs", "builder.Services.AddControllers(); app.MapControllers();"));

        var api = Only(p.Detect());

        Assert.Equal("ASP.NET Core Web API", api.DisplayName);
        Assert.True(api.Details.NeedsHealthEndpoint);
        Assert.Equal("/health", api.Details.HealthPath);
        Assert.Contains(api.Details.Warnings, w => w.Contains("MapGet(\"/health\""));
    }

    [Theory]
    [InlineData("builder.Services.AddControllersWithViews();")]
    [InlineData("builder.Services.AddRazorPages();")]
    public void An_MVC_or_Razor_Pages_app_has_a_home_page_to_check(string registration)
    {
        using var p = new ProjectFixture(("Web.csproj", WebCsproj()), ("Program.cs", registration));

        var app = Only(p.Detect());

        Assert.Equal("/", app.Details.HealthPath);
        Assert.False(app.Details.NeedsHealthEndpoint);
        Assert.Equal("ASP.NET Core (MVC / Razor Pages)", app.DisplayName);
    }

    [Theory]
    [InlineData("MapHealthChecks(\"/healthz\")", "/healthz")]
    [InlineData("MapHealthChecks(\"status/live\")", "/status/live")]
    [InlineData("MapGet(\"/api/health\", () => 1)", "/api/health")]
    public void A_declared_health_route_is_found(string call, string expected)
    {
        using var p = new ProjectFixture(("Api.csproj", WebCsproj()), ("Program.cs", $"app.{call};"));

        Assert.Equal(expected, Only(p.Detect()).Details.HealthPath);
    }

    [Fact]
    public void A_Blazor_Web_App_is_detected_as_blazor_server()
    {
        using var p = new ProjectFixture(("App.csproj", WebCsproj()), ("Program.cs", "builder.Services.AddRazorComponents().AddInteractiveServerComponents(); app.MapRazorComponents<App>();"));

        var app = Only(p.Detect());

        Assert.Equal(Tech.BlazorServer, app.Tech);
        Assert.Equal("/", app.Details.HealthPath);
    }

    [Fact]
    public void A_standalone_Blazor_WebAssembly_app_is_static_files()
    {
        using var p = new ProjectFixture(("Client.csproj", WebCsproj("Microsoft.NET.Sdk.BlazorWebAssembly")));

        var app = Only(p.Detect());

        Assert.Equal(Tech.BlazorWasm, app.Tech);
        Assert.Equal("wwwroot", app.Details.OutputDir);
    }

    [Fact]
    public void A_hosted_Blazor_solution_is_deployed_through_its_server_project_only()
    {
        using var p = new ProjectFixture(
            ("Hosted.sln", "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Server\", \"src\\Server\\Server.csproj\", \"{1}\"\nProject(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Client\", \"src\\Client\\Client.csproj\", \"{2}\"\n"),
            ("src/Server/Server.csproj", WebCsproj(extra: "<ItemGroup><ProjectReference Include=\"..\\Client\\Client.csproj\" /></ItemGroup>")),
            ("src/Server/Program.cs", "app.UseBlazorFrameworkFiles(); app.MapFallbackToFile(\"index.html\");"),
            ("src/Client/Client.csproj", WebCsproj("Microsoft.NET.Sdk.BlazorWebAssembly")));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        var server = Only(outcome);
        Assert.Equal(Tech.AspNet, server.Tech);
        Assert.Equal("src/Server/Server.csproj", server.Details.ProjectFile);
        Assert.Equal("src/Server", server.ProjectDir);
        Assert.DoesNotContain(outcome.Candidates, c => c.Tech == Tech.BlazorWasm);
    }

    [Fact]
    public void Two_independent_web_projects_in_a_solution_are_ambiguous()
    {
        using var p = new ProjectFixture(
            ("Suite.sln", "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Api\", \"Api\\Api.csproj\", \"{1}\"\nProject(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Admin\", \"Admin\\Admin.csproj\", \"{2}\"\n"),
            ("Api/Api.csproj", WebCsproj()), ("Api/Program.cs", "app.MapControllers();"),
            ("Admin/Admin.csproj", WebCsproj()), ("Admin/Program.cs", "builder.Services.AddRazorPages();"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Ambiguous, outcome.Status);
        Assert.Equal(["Admin", "Api"], outcome.Candidates.Select(c => c.ProjectDir).Order());
    }

    [Fact]
    public void A_class_library_next_to_a_web_project_is_not_a_candidate()
    {
        using var p = new ProjectFixture(
            ("Suite.sln", "Project(\"{X}\") = \"Lib\", \"Lib\\Lib.csproj\", \"{1}\"\nProject(\"{X}\") = \"Web\", \"Web\\Web.csproj\", \"{2}\"\n"),
            ("Lib/Lib.csproj", WebCsproj("Microsoft.NET.Sdk")), ("Web/Web.csproj", WebCsproj()), ("Web/Program.cs", "app.MapGet(\"/health\", () => 1);"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        Assert.Equal("Web", Only(outcome).ProjectDir);
    }

    [Theory]
    [InlineData("net8.0", 8, false)]
    [InlineData("net10.0", 10, false)]
    [InlineData("net6.0", 6, true)]
    [InlineData("netcoreapp3.1", 3, true)]
    [InlineData("net8.0;net9.0", 9, false)]
    public void The_runtime_version_is_the_highest_target_and_old_ones_are_warned(string tfm, int major, bool outOfSupport)
    {
        using var p = new ProjectFixture(("A.csproj", tfm.Contains(';') ? WebCsproj().Replace("<TargetFramework>", "<TargetFrameworks>").Replace("</TargetFramework>", "</TargetFrameworks>").Replace("net8.0", tfm) : WebCsproj(tfm: tfm)),
            ("Program.cs", "app.MapGet(\"/health\", () => 1);"));

        var details = Only(p.Detect()).Details;

        Assert.Equal(major, details.RuntimeMajor);
        Assert.Equal(outOfSupport, details.Warnings.Any(w => w.Contains("out of support")));
    }

    [Fact]
    public void A_windows_only_target_is_not_usable_in_a_linux_container()
    {
        using var p = new ProjectFixture(("A.csproj", WebCsproj(tfm: "net8.0-windows")), ("Program.cs", ""));

        var details = Only(p.Detect()).Details;

        Assert.Null(details.RuntimeMajor);
        Assert.Contains(details.Warnings, w => w.Contains("Windows-specific"));
    }

    [Fact]
    public void A_hostile_project_file_with_a_DTD_is_a_note_never_read_never_a_crash()
    {
        using var p = new ProjectFixture(("Evil.csproj", "<?xml version=\"1.0\"?><!DOCTYPE p [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><AssemblyName>&x;</AssemblyName></PropertyGroup></Project>"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.NotFound, outcome.Status);
        Assert.Contains(outcome.Notes, n => n.Contains("Evil.csproj") && n.Contains("could not be read"));
    }

    [Fact]
    public void A_solution_cannot_point_outside_the_project_folder()
    {
        using var p = new ProjectFixture(("Evil.sln", "Project(\"{X}\") = \"Outside\", \"..\\..\\elsewhere\\Outside.csproj\", \"{1}\"\n"));
        var outside = Path.GetFullPath(Path.Combine(p.Dir, "..", "..", "elsewhere"));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.NotFound, outcome.Status);
        Assert.False(Directory.Exists(outside));
    }

    // ---- recognised, not yet generated ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("pom.xml", "<project><artifactId>plain</artifactId></project>", Tech.Java)]
    [InlineData("composer.json", "{ \"require\": { \"monolog/monolog\": \"^3\" } }", Tech.Php)]
    [InlineData("index.php", "<?php echo 1;", Tech.Php)]
    [InlineData("requirements.txt", "requests\n", Tech.Python)]
    [InlineData("Gemfile", "source 'https://rubygems.org'\ngem 'sinatra'\n", "ruby")]
    public void Projects_without_a_known_framework_are_recognised_and_say_they_are_not_generated(string file, string content, string tech)
    {
        using var p = new ProjectFixture((file, content));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.RecognizedUnsupported, outcome.Status);
        Assert.Equal(tech, Only(outcome).Tech);
        Assert.False(Only(outcome).Supported);
        Assert.Contains("Dockerfile", Only(outcome).UnsupportedReason);
    }

    [Theory]
    [InlineData("pom.xml", "<project><parent><artifactId>spring-boot-starter-parent</artifactId></parent></project>", Tech.SpringBoot)]
    [InlineData("pom.xml", "<project><dependency>io.quarkus:quarkus-resteasy</dependency></project>", Tech.Quarkus)]
    [InlineData("build.gradle", "plugins { id 'org.springframework.boot' version '3.3.0' }", Tech.SpringBoot)]
    [InlineData("build.gradle.kts", "plugins { id(\"io.quarkus\") }", Tech.Quarkus)]
    [InlineData("composer.json", "{ \"require\": { \"laravel/framework\": \"^11\" } }", Tech.Laravel)]
    [InlineData("composer.json", "{ \"require\": { \"symfony/framework-bundle\": \"^7\" } }", Tech.Symfony)]
    [InlineData("requirements.txt", "fastapi==0.110\nuvicorn\n", Tech.FastApi)]
    [InlineData("requirements.txt", "Django>=5.0\n", Tech.Django)]
    [InlineData("requirements.txt", "flask\ngunicorn\n", Tech.Flask)]
    [InlineData("pyproject.toml", "[project]\ndependencies = [\"fastapi>=0.100\"]\n", Tech.FastApi)]
    [InlineData("Gemfile", "source 'https://rubygems.org'\ngem 'rails', '~> 7.1'\n", Tech.Rails)]
    [InlineData("go.mod", "module example.com/app\n\ngo 1.22\n", Tech.Go)]
    public void Supported_frameworks_are_detected_from_their_manifests(string file, string content, string tech)
    {
        using var p = new ProjectFixture((file, content));

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        Assert.Equal(tech, Only(outcome).Tech);
        Assert.True(Only(outcome).Supported);
    }

    [Fact]
    public void Django_is_recognised_from_manage_py_even_without_a_requirements_file()
    {
        using var p = new ProjectFixture(("manage.py", "import django"));

        Assert.Equal(Tech.Django, Only(p.Detect()).Tech);
    }

    [Fact]
    public void Two_Python_frameworks_of_equal_weight_are_ambiguous()
    {
        using var p = new ProjectFixture(("requirements.txt", "fastapi\ndjango\n"));

        Assert.Equal(DetectionStatus.Ambiguous, p.Detect().Status);
    }

    // ---- the Dockerfile a developer already has -----------------------------------------------------------------------------------------------

    [Fact]
    public void A_Dockerfiles_port_volume_user_and_base_images_are_read()
    {
        var facts = DockerfileFacts.Parse("""
            FROM --platform=linux/amd64 node:22-alpine AS build
            RUN npm ci
            FROM node:22-alpine
            EXPOSE 3000 8080/tcp 9000/udp
            VOLUME /data
            USER node
            CMD ["node", "server.js"]
            """);

        Assert.Equal([3000, 8080, 9000], facts.ExposedPorts);
        Assert.True(facts.DeclaresVolume);
        Assert.True(facts.SetsUser);
        Assert.Equal(["node:22-alpine", "node:22-alpine"], facts.FromImages);
    }

    [Theory]
    [InlineData("FROM x\nUSER root\n", false)]
    [InlineData("FROM x\nUSER 0\n", false)]
    [InlineData("FROM x\nUSER 1000\n", true)]
    [InlineData("FROM x\n", false)]
    public void Only_a_non_root_USER_counts(string text, bool expected)
    {
        Assert.Equal(expected, DockerfileFacts.Parse(text).SetsUser);
    }

    [Fact]
    public void A_Dockerfile_without_EXPOSE_or_VOLUME_says_so()
    {
        var facts = DockerfileFacts.Parse("FROM scratch\nCOPY app /app\n");

        Assert.Empty(facts.ExposedPorts);
        Assert.False(facts.DeclaresVolume);
    }

    // ---- the explanation is always about what was found --------------------------------------------------------------------------------------

    [Fact]
    public void A_detection_is_explained_with_its_evidence()
    {
        using var p = new ProjectFixture(("package.json", Pkg(Dep("next"))), ("package-lock.json", "{}"), ("next.config.js", "module.exports = {}"), ("app/page.js", ""));

        var lines = DetectionOrchestrator.Describe(p.Detect());

        Assert.Equal("Detected: Next.js", lines[0]);
        Assert.Contains("  - \"next\" in package.json", lines);
    }
}
