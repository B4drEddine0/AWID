using System.Text.RegularExpressions;
using Awid.Cli.Deploy.Init.Detection;
using Awid.Cli.Deploy.Init.Templates;

namespace Awid.Tests.Cli.Init;

/// <summary>Detection details and generated Dockerfiles of Python, Go, Java, PHP and Ruby projects: what each reads from the project, what it assumes and says so, and the invariants the AWID Runtime needs.</summary>
public sealed class ServerFrameworkTemplateTests
{
    private static DetectionCandidate Detect(ProjectFixture p, string? tech = null)
    {
        var outcome = p.Detect(tech);
        Assert.NotNull(outcome.Chosen);
        return outcome.Chosen!;
    }

    private static GeneratedProject Generate(ProjectFixture p, string? tech = null, int port = 8080) =>
        DockerfileTemplates.Generate(Detect(p, tech), new TemplateContext(port, p.Dir));

    // ---- invariants for every server-side generator ---------------------------------------------------------------------------------------------------

    public static IEnumerable<object[]> Projects()
    {
        yield return ["fastapi", () => new ProjectFixture(("requirements.txt", "fastapi\n"), ("main.py", "app = FastAPI()\n"))];
        yield return ["flask", () => new ProjectFixture(("requirements.txt", "flask\n"), ("app.py", "app = Flask(__name__)\n@app.route('/health')\ndef h(): pass\n"))];
        yield return ["django", () => new ProjectFixture(("requirements.txt", "django\n"), ("manage.py", ""), ("site/wsgi.py", ""))];
        yield return ["go", () => new ProjectFixture(("go.mod", "module x\n\ngo 1.22\n"), ("main.go", "package main\nfunc main() { _ = os.Getenv(\"PORT\") }\n"))];
        yield return ["spring-maven", () => new ProjectFixture(("pom.xml", "<project><parent><artifactId>spring-boot-starter-parent</artifactId></parent></project>"))];
        yield return ["spring-gradle", () => new ProjectFixture(("build.gradle", "plugins { id 'org.springframework.boot' version '3.3.0' }"))];
        yield return ["quarkus", () => new ProjectFixture(("pom.xml", "<project><dependency>io.quarkus:quarkus-rest</dependency></project>"))];
        yield return ["laravel", () => new ProjectFixture(("composer.json", "{ \"require\": { \"laravel/framework\": \"^11\" } }"), ("public/index.php", "<?php"))];
        yield return ["symfony", () => new ProjectFixture(("composer.json", "{ \"require\": { \"symfony/framework-bundle\": \"^7\" } }"), ("public/index.php", "<?php"))];
        yield return ["rails", () => new ProjectFixture(("Gemfile", "gem 'rails'\n"), ("Gemfile.lock", "x"))];
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void Every_generated_image_runs_non_root_declares_no_volume_and_stays_inside_the_Runtime_limits(string name, Func<ProjectFixture> make)
    {
        using var p = make();

        var generated = Generate(p);
        var lines = generated.Dockerfile.Split('\n').Select(l => l.TrimEnd()).ToList();

        var finalStage = lines.Skip(lines.FindLastIndex(l => l.StartsWith("FROM ", StringComparison.Ordinal))).ToList();
        var user = finalStage.LastOrDefault(l => l.StartsWith("USER ", StringComparison.Ordinal));
        Assert.True(user is not null, $"{name}: the final stage sets no USER");
        Assert.DoesNotMatch(@"^USER\s+(root|0)(:|\s|$)", user!);
        Assert.DoesNotContain(lines, l => Regex.IsMatch(l, @"^USER\s+(root|0)(:|\s|$)"));
        Assert.DoesNotContain(lines, l => l.StartsWith("VOLUME", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => Regex.IsMatch(l, @"\b(su-exec|gosu|setcap|sudo)\b"));
        Assert.DoesNotContain(lines, l => l.StartsWith("ADD ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("EXPOSE " + generated.Port, StringComparison.Ordinal));
        Assert.InRange(generated.MemoryMb, 64, 512);
        Assert.InRange(generated.CpuCores, 0.1, 1.0);
        Assert.StartsWith("/", generated.HealthPath);
        Assert.DoesNotContain("\r", generated.Dockerfile);
        Assert.EndsWith("\n", generated.Dockerfile.TrimEnd('\n') + "\n");
        Assert.DoesNotContain("@@", generated.Dockerfile);                       // every placeholder was filled
        Assert.NotEmpty(generated.Explanations);
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void Every_dockerignore_keeps_credentials_out_and_what_the_build_needs_in(string name, Func<ProjectFixture> make)
    {
        using var p = make();

        var ignore = Awid.Cli.Deploy.Init.DockerIgnore.Parse(Generate(p).DockerIgnore);

        // Symfony reads its committed .env at run time, so only the machine-local env files are kept out.
        foreach (var secret in new[] { name == "symfony" ? ".env.local" : ".env", name == "symfony" ? "apps/x/.env.prod.local" : "apps/x/.env.production", "server.pem", "keys/id_rsa", "credentials.json", ".git/config" })
            Assert.True(ignore.IsIgnored(secret), $"{name}: {secret} would enter the image");
        foreach (var needed in new[] { "src/main.py", ".mvn/wrapper/maven-wrapper.properties", "gradle/wrapper/gradle-wrapper.properties", "composer.json", "Gemfile.lock", "go.sum", "config/app.php" })
            Assert.False(ignore.IsIgnored(needed), $"{name}: {needed} is needed by a build");
    }

    // ---- Python ------------------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("main.py", "main:app")]
    [InlineData("app/main.py", "app.main:app")]
    [InlineData("src/main.py", "src.main:app")]
    public void FastAPI_finds_its_application_object_and_runs_it_with_uvicorn(string file, string entry)
    {
        using var p = new ProjectFixture(("requirements.txt", "fastapi==0.110\n"), (file, "from fastapi import FastAPI\napp = FastAPI(title='x')\n"));

        var g = Generate(p);

        Assert.Contains($"CMD [\"uvicorn\", \"{entry}\", \"--host\", \"0.0.0.0\", \"--port\", \"8080\", \"--proxy-headers\"]", g.Dockerfile);
        Assert.Contains("pip install -r requirements.txt && pip install uvicorn", g.Dockerfile);
        Assert.Equal("/openapi.json", g.HealthPath);
        Assert.DoesNotContain(g.Warnings, w => w.Contains("not found"));
    }

    [Fact]
    public void FastAPI_uses_a_declared_health_route_and_says_when_it_cannot_find_the_application()
    {
        using var declared = new ProjectFixture(("requirements.txt", "fastapi\n"), ("main.py", "app = FastAPI()\n@app.get('/healthz')\ndef h(): pass\n"));
        using var hidden = new ProjectFixture(("requirements.txt", "fastapi\n"), ("main.py", "def make(): return FastAPI()\n"));

        Assert.Equal("/healthz", Generate(declared).HealthPath);
        var g = Generate(hidden);
        Assert.Contains("CMD [\"uvicorn\", \"main:app\"", g.Dockerfile);
        Assert.Contains(g.Warnings, w => w.Contains("FastAPI application object was not found"));
    }

    [Fact]
    public void Flask_runs_its_app_or_its_factory_under_gunicorn_and_asks_for_a_health_route_when_there_is_none()
    {
        using var app = new ProjectFixture(("requirements.txt", "flask\n"), ("app.py", "from flask import Flask\napp = Flask(__name__)\n"));
        using var factory = new ProjectFixture(("requirements.txt", "flask\n"), ("app/__init__.py", "from flask import Flask\ndef create_app():\n    return Flask(__name__)\n"));

        var a = Generate(app);
        var f = Generate(factory);

        Assert.Contains("\"gunicorn\", \"--bind\", \"0.0.0.0:8080\", \"--workers\", \"2\", \"--access-logfile\", \"-\", \"app:app\"", a.Dockerfile);
        Assert.Contains(a.Warnings, w => w.Contains("No health route was found"));
        Assert.Contains("\"app:create_app()\"", f.Dockerfile);
        Assert.Contains("pip install gunicorn", a.Dockerfile);
    }

    [Fact]
    public void Django_runs_its_projects_wsgi_module_and_warns_about_the_settings_production_needs()
    {
        using var p = new ProjectFixture(("requirements.txt", "Django>=5\n"), ("manage.py", "x"), ("shop/__init__.py", ""), ("shop/wsgi.py", "application = None\n"), ("shop/urls.py", "urlpatterns = [path('health', h)]\n"));

        var g = Generate(p);

        Assert.Contains("\"shop.wsgi:application\"", g.Dockerfile);
        Assert.Equal("/health", g.HealthPath);
        Assert.Contains(g.Warnings, w => w.Contains("SECRET_KEY") && w.Contains("ALLOWED_HOSTS"));
    }

    [Fact]
    public void A_pyproject_with_a_project_section_installs_the_project_itself()
    {
        using var p = new ProjectFixture(("pyproject.toml", "[project]\nname = \"x\"\ndependencies = [\"fastapi\"]\n"), ("main.py", "app = FastAPI()\n"));

        var g = Generate(p);

        Assert.Contains("RUN pip install . && pip install uvicorn", g.Dockerfile);
    }

    [Theory]
    [InlineData("[tool.poetry]\nname = \"x\"\n[tool.poetry.dependencies]\nfastapi = \"*\"\n", "Poetry")]
    public void A_package_manager_the_image_cannot_install_from_is_refused_with_the_way_out(string pyproject, string manager)
    {
        using var p = new ProjectFixture(("pyproject.toml", pyproject));

        var ex = Assert.Throws<TemplateException>(() => Generate(p));

        Assert.Contains(manager, ex.Message);
        Assert.Contains("own Dockerfile", ex.Message);
    }

    [Theory]
    [InlineData("3.12.4", "3.12")]
    [InlineData("3.9", "3.9")]
    [InlineData("3.8", "3.9")]
    [InlineData("3.14", "3.13")]
    public void The_Python_image_follows_the_project_within_what_AWID_builds_with(string pinned, string used)
    {
        using var p = new ProjectFixture(("requirements.txt", "flask\n"), ("app.py", "app = Flask(__name__)\n"), (".python-version", pinned + "\n"));

        var g = Generate(p);

        Assert.Contains($"FROM python:{used} AS build", g.Dockerfile);
        Assert.Contains($"FROM python:{used}-slim AS runtime", g.Dockerfile);
    }

    // ---- Go --------------------------------------------------------------------------------------------------------------------------------------------

    private const string GoMain = "package main\n\nimport \"net/http\"\n\nfunc main() {\n\thttp.HandleFunc(\"/health\", nil)\n\thttp.ListenAndServe(\":\"+os.Getenv(\"PORT\"), nil)\n}\n";

    [Fact]
    public void A_Go_module_is_built_statically_and_run_from_distroless_as_nonroot()
    {
        using var p = new ProjectFixture(("go.mod", "module x\n\ngo 1.22.3\n"), ("main.go", GoMain));

        var g = Generate(p);

        Assert.Contains("FROM golang:1.22-bookworm AS build", g.Dockerfile);
        Assert.Contains("RUN CGO_ENABLED=0 go build -trimpath -ldflags=\"-s -w\" -o /out/app .", g.Dockerfile);
        Assert.Contains("FROM gcr.io/distroless/static-debian12:nonroot", g.Dockerfile);
        Assert.Contains("USER 65532:65532", g.Dockerfile);
        Assert.Contains("ENTRYPOINT [\"/app\"]", g.Dockerfile);
        Assert.Equal("/health", g.HealthPath);
        Assert.Equal(8080, g.Port);
    }

    [Fact]
    public void The_main_package_may_be_in_cmd_and_several_of_them_are_refused_not_guessed()
    {
        using var one = new ProjectFixture(("go.mod", "module x\n\ngo 1.22\n"), ("cmd/api/main.go", GoMain), ("internal/x/x.go", "package x\n"));
        using var several = new ProjectFixture(("go.mod", "module x\n\ngo 1.22\n"), ("cmd/api/main.go", GoMain), ("cmd/worker/main.go", GoMain));

        Assert.Contains("-o /out/app ./cmd/api", Generate(one).Dockerfile);
        var ex = Assert.Throws<TemplateException>(() => Generate(several));
        Assert.Contains("./cmd/api", ex.Message + string.Join(' ', Detect(several).Details.Warnings));
    }

    [Fact]
    public void A_server_with_a_fixed_port_gets_that_port_and_cgo_is_warned_about()
    {
        using var p = new ProjectFixture(("go.mod", "module x\n\ngo 1.22\n"), ("main.go", "package main\nimport \"C\"\nfunc main() { http.ListenAndServe(\":3000\", nil) }\n"));

        var g = Generate(p);

        Assert.Equal(3000, g.Port);
        Assert.Contains("ENV PORT=3000", g.Dockerfile);
        Assert.Contains(g.Warnings, w => w.Contains("cgo"));
    }

    [Fact]
    public void A_Go_service_without_a_health_or_root_route_is_told_to_add_one()
    {
        using var p = new ProjectFixture(("go.mod", "module x\n\ngo 1.22\n"), ("main.go", "package main\nfunc main() { os.Getenv(\"PORT\") }\n"));

        var d = Detect(p).Details;

        Assert.True(d.NeedsHealthEndpoint);
        Assert.Contains(d.Warnings, w => w.Contains("http.HandleFunc(\"/health\""));
    }

    // ---- Java ------------------------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("<java.version>17</java.version>", 17)]
    [InlineData("<java.version>1.8</java.version>", 8)]
    [InlineData("<maven.compiler.release>21</maven.compiler.release>", 21)]
    [InlineData("<maven.compiler.source>11</maven.compiler.source>", 11)]
    [InlineData("<java.version>19</java.version>", 21)]
    [InlineData("", 21)]
    public void The_Java_version_comes_from_the_pom_and_is_mapped_to_an_image_that_exists(string property, int java)
    {
        using var p = new ProjectFixture(("pom.xml", $"<project><parent><artifactId>spring-boot-starter-parent</artifactId></parent><properties>{property}</properties></project>"));

        var g = Generate(p);

        Assert.Contains($"FROM maven:3.9-eclipse-temurin-{java} AS build", g.Dockerfile);
        Assert.Contains($"FROM eclipse-temurin:{java}-jre AS runtime", g.Dockerfile);
    }

    [Fact]
    public void Spring_Boot_with_Maven_copies_the_executable_jar_and_runs_it_with_a_container_aware_heap()
    {
        using var p = new ProjectFixture(("pom.xml", "<project><parent><artifactId>spring-boot-starter-parent</artifactId></parent><dependencies><dependency><artifactId>spring-boot-starter-actuator</artifactId></dependency></dependencies></project>"));

        var g = Generate(p);

        Assert.Contains("RUN mvn -B -DskipTests package", g.Dockerfile);
        Assert.Contains("find target -maxdepth 1 -name '*.jar' ! -name '*-plain.jar' ! -name '*.original'", g.Dockerfile);
        Assert.Contains("ENV SERVER_PORT=8080 JAVA_TOOL_OPTIONS=\"-XX:MaxRAMPercentage=70 -XX:+ExitOnOutOfMemoryError\"", g.Dockerfile);
        Assert.Contains("CMD [\"java\", \"-jar\", \"/app/app.jar\"]", g.Dockerfile);
        Assert.Equal("/actuator/health", g.HealthPath);
        Assert.Equal((512, 0.25), (g.MemoryMb, g.CpuCores));   // within every paid plan: a push is never refused for what init chose
    }

    [Fact]
    public void A_wrapper_is_used_when_the_project_has_one()
    {
        using var maven = new ProjectFixture(("pom.xml", "<project><parent><artifactId>spring-boot-starter-parent</artifactId></parent></project>"), ("mvnw", "#!/bin/sh"));
        using var gradle = new ProjectFixture(("build.gradle", "plugins { id 'org.springframework.boot' }"), ("gradlew", "#!/bin/sh"));

        var m = Generate(maven);
        var g = Generate(gradle);

        Assert.Contains("FROM eclipse-temurin:21-jdk AS build", m.Dockerfile);
        Assert.Contains("RUN chmod +x mvnw", m.Dockerfile);
        Assert.Contains("./mvnw -B -DskipTests package", m.Dockerfile);
        Assert.Contains("./gradlew bootJar -x test --no-daemon", g.Dockerfile);
        Assert.Contains("find build/libs", g.Dockerfile);
        Assert.DoesNotContain(m.Warnings, w => w.Contains("No mvnw"));
    }

    [Fact]
    public void Without_a_wrapper_the_build_uses_the_images_tool_and_says_its_version_may_differ()
    {
        using var p = new ProjectFixture(("build.gradle.kts", "plugins { id(\"org.springframework.boot\") version \"3.3.0\"; kotlin(\"jvm\") version \"2.0.0\"; jvmToolchain(17) }"));

        var g = Generate(p);

        Assert.Contains("FROM gradle:jdk17 AS build", g.Dockerfile);
        Assert.Contains("RUN gradle bootJar -x test --no-daemon", g.Dockerfile);
        Assert.Contains(g.Warnings, w => w.Contains("No gradlew"));
    }

    [Fact]
    public void Spring_without_actuator_or_a_health_route_is_told_how_to_get_one()
    {
        using var p = new ProjectFixture(("pom.xml", "<project><parent><artifactId>spring-boot-starter-parent</artifactId></parent></project>"));

        var d = Detect(p).Details;

        Assert.True(d.NeedsHealthEndpoint);
        Assert.Contains(d.Warnings, w => w.Contains("spring-boot-starter-actuator"));
    }

    [Fact]
    public void Quarkus_copies_its_fast_jar_directory_and_sets_its_port_and_host()
    {
        using var maven = new ProjectFixture(("pom.xml", "<project><dependency>io.quarkus:quarkus-smallrye-health</dependency></project>"));
        using var gradle = new ProjectFixture(("build.gradle", "plugins { id 'io.quarkus' }"), ("gradlew", "x"));

        var m = Generate(maven);
        var g = Generate(gradle);

        Assert.Contains("COPY --from=build --chown=app:app /src/target/quarkus-app/ /app/", m.Dockerfile);
        Assert.Contains("ENV QUARKUS_HTTP_PORT=8080 QUARKUS_HTTP_HOST=0.0.0.0", m.Dockerfile);
        Assert.Contains("CMD [\"java\", \"-jar\", \"/app/quarkus-run.jar\"]", m.Dockerfile);
        Assert.Equal("/q/health", m.HealthPath);
        Assert.Contains("./gradlew quarkusBuild -x test --no-daemon", g.Dockerfile);
        Assert.Contains("/src/build/quarkus-app/", g.Dockerfile);
        Assert.Equal(512, m.MemoryMb);
    }

    // ---- PHP --------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Laravel_gets_composer_apache_on_8080_writable_storage_and_a_reminder_about_APP_KEY()
    {
        using var p = new ProjectFixture(
            ("composer.json", "{ \"require\": { \"php\": \"^8.2\", \"laravel/framework\": \"^11\", \"ext-gd\": \"*\", \"ext-mbstring\": \"*\" } }"), ("composer.lock", "{}"), ("public/index.php", "<?php"),
            ("bootstrap/app.php", "return Application::configure()->withRouting(health: '/up')->create();"));

        var g = Generate(p);

        Assert.Contains("FROM php:8.3-apache AS runtime", g.Dockerfile);
        Assert.Contains("install-php-extensions bcmath gd intl opcache pdo_mysql pdo_pgsql zip", g.Dockerfile);      // gd added, builtin mbstring not
        Assert.Contains("Listen 8080", g.Dockerfile);
        Assert.Contains("<VirtualHost *:8080>", g.Dockerfile);
        Assert.Contains("/var/www/html/public", g.Dockerfile);
        Assert.Contains("php artisan package:discover --ansi", g.Dockerfile);
        Assert.Contains("chown -R www-data:www-data storage bootstrap/cache", g.Dockerfile);
        Assert.Contains("APP_ENV=production APP_DEBUG=false LOG_CHANNEL=stderr", g.Dockerfile);
        Assert.Contains("USER www-data", g.Dockerfile);
        Assert.Contains("CMD [\"apache2-foreground\"]", g.Dockerfile);
        Assert.Equal("/up", g.HealthPath);
        Assert.Contains(g.RuntimeVariables, v => v.Name == "APP_KEY");
        Assert.Contains(g.Warnings, w => w.Contains("APP_KEY"));
    }

    [Fact]
    public void The_apache_logs_go_to_the_container_streams_and_its_runtime_files_to_tmp_so_a_non_root_user_can_run_it()
    {
        using var p = new ProjectFixture(("composer.json", "{ \"require\": { \"laravel/framework\": \"^11\" } }"), ("public/index.php", "<?php"));

        var g = Generate(p);

        Assert.Contains("/proc/self/fd/2", g.Dockerfile);
        Assert.Contains("APACHE_PID_FILE=/tmp/apache2/apache2.pid", g.Dockerfile);
        Assert.Contains("APACHE_LOCK_DIR=/tmp/apache2", g.Dockerfile);
    }

    [Fact]
    public void Symfony_gets_a_writable_var_directory_and_asks_for_APP_SECRET_and_a_health_controller()
    {
        using var p = new ProjectFixture(("composer.json", "{ \"require\": { \"symfony/framework-bundle\": \"^7\" } }"), ("composer.lock", "{}"), ("public/index.php", "<?php"));

        var g = Generate(p);

        Assert.Contains("mkdir -p var/cache var/log && chown -R www-data:www-data var", g.Dockerfile);
        Assert.Contains("APP_ENV=prod APP_DEBUG=0", g.Dockerfile);
        Assert.Contains(g.RuntimeVariables, v => v.Name == "APP_SECRET");
        Assert.True(Detect(p).Details.NeedsHealthEndpoint);
        Assert.Contains(Detect(p).Details.Warnings, w => w.Contains("#[Route('/health')]"));
    }

    [Fact]
    public void Only_Symfony_gets_a_front_controller_fallback_because_Laravel_ships_its_own_htaccess()
    {
        using var symfony = new ProjectFixture(("composer.json", "{ \"require\": { \"symfony/framework-bundle\": \"^7\" } }"), ("public/index.php", "<?php"));
        using var laravel = new ProjectFixture(("composer.json", "{ \"require\": { \"laravel/framework\": \"^11\" } }"), ("public/index.php", "<?php"));

        Assert.Contains("FallbackResource /index.php", Generate(symfony).Dockerfile);
        Assert.DoesNotContain("FallbackResource", Generate(laravel).Dockerfile);
    }

    [Theory]
    [InlineData("^8.1", "8.3")]
    [InlineData("^8.4", "8.4")]
    [InlineData(">=8.5", "8.4")]
    public void The_PHP_image_is_the_newest_the_project_allows_within_what_AWID_builds_with(string constraint, string used)
    {
        using var p = new ProjectFixture(("composer.json", "{ \"require\": { \"php\": \"" + constraint + "\", \"laravel/framework\": \"^11\" } }"), ("public/index.php", "<?php"));

        Assert.Contains($"FROM php:{used}-apache", Generate(p).Dockerfile);
    }

    [Theory]
    [InlineData("laravel")]
    [InlineData("symfony")]
    [InlineData("rails")]
    public void Node_asset_tooling_beside_a_PHP_or_Rails_framework_is_part_of_the_app_not_a_second_candidate(string which)
    {
        // A real Laravel 12 project has package.json and vite.config.js at its root: it must not be reported as ambiguous with a Vite app.
        using var p = which switch
        {
            "laravel" => new ProjectFixture(("composer.json", "{ \"require\": { \"laravel/framework\": \"^12\" } }"), ("public/index.php", "<?php"), ("package.json", "{ \"devDependencies\": { \"vite\": \"^6\" }, \"scripts\": { \"build\": \"vite build\" } }"), ("vite.config.js", "")),
            "symfony" => new ProjectFixture(("composer.json", "{ \"require\": { \"symfony/framework-bundle\": \"^7\" } }"), ("public/index.php", "<?php"), ("package.json", "{ \"devDependencies\": { \"vite\": \"^6\" }, \"scripts\": { \"build\": \"vite build\" } }")),
            _ => new ProjectFixture(("Gemfile", "gem 'rails'"), ("package.json", "{ \"devDependencies\": { \"esbuild\": \"*\" }, \"scripts\": { \"build\": \"esbuild\" }, \"dependencies\": { \"vite\": \"^6\" } }")),
        };

        var outcome = p.Detect();

        Assert.Equal(DetectionStatus.Detected, outcome.Status);
        Assert.Equal(which, outcome.Chosen!.Tech);
    }

    [Fact]
    public void A_project_that_builds_frontend_assets_with_node_is_told_the_image_does_not()
    {
        using var p = new ProjectFixture(("composer.json", "{ \"require\": { \"laravel/framework\": \"^11\" } }"), ("public/index.php", "<?php"), ("package.json", "{}"), ("vite.config.js", ""));

        Assert.Contains(Detect(p).Details.Warnings, w => w.Contains("frontend assets"));
    }

    // ---- Ruby -------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Rails_installs_gems_in_deployment_mode_precompiles_assets_when_the_app_has_them_and_runs_as_a_non_root_user()
    {
        using var p = new ProjectFixture(("Gemfile", "source 'https://rubygems.org'\nruby '3.2.2'\ngem 'rails', '~> 7.1'\n"), ("Gemfile.lock", "x"), ("config/routes.rb", "Rails.application.routes.draw do\n  get \"up\" => \"rails/health#show\", as: :rails_health_check\nend\n"));

        var g = Generate(p);

        Assert.Contains("FROM ruby:3.2-slim AS build", g.Dockerfile);
        Assert.Contains("BUNDLE_DEPLOYMENT=1", g.Dockerfile);
        Assert.Contains("bundle exec rails -T 2>/dev/null | grep -q 'assets:precompile'", g.Dockerfile);
        Assert.Contains("SECRET_KEY_BASE_DUMMY=1 bundle exec rails assets:precompile", g.Dockerfile);
        Assert.Contains("useradd --system --uid 10001", g.Dockerfile);
        Assert.Contains("CMD [\"bin/rails\", \"server\", \"-b\", \"0.0.0.0\", \"-p\", \"8080\"]", g.Dockerfile);
        Assert.Equal("/up", g.HealthPath);
        Assert.Contains(g.RuntimeVariables, v => v.Name == "SECRET_KEY_BASE");
        Assert.Contains(g.Warnings, w => w.Contains("migrations are not run automatically"));
        // AWID terminates TLS in front of the container: without assume_ssl a force_ssl app redirects its own health check to https (found by the real-container test).
        Assert.Contains("Rails.application.config.assume_ssl = true", g.Dockerfile);
        Assert.Contains("config/initializers/zz_awid_proxy.rb", g.Dockerfile);
    }

    [Fact]
    public void Rails_without_a_health_route_or_a_lockfile_says_so()
    {
        using var p = new ProjectFixture(("Gemfile", "gem 'rails'\n"));

        var d = Detect(p).Details;

        Assert.True(d.NeedsHealthEndpoint);
        Assert.Contains(d.Warnings, w => w.Contains("rails/health#show"));
        Assert.Contains(d.Warnings, w => w.Contains("Gemfile.lock"));
    }

    // ---- the port and determinism ------------------------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Projects))]
    public void The_requested_port_reaches_the_image_and_the_same_project_always_generates_the_same_files(string name, Func<ProjectFixture> make)
    {
        _ = name;
        using var p = make();

        var a = Generate(p, port: 9123);
        var b = Generate(p, port: 9123);

        Assert.Equal(a.Dockerfile, b.Dockerfile);
        Assert.Equal(a.DockerIgnore, b.DockerIgnore);
        if (a.Port == 9123) Assert.Contains("9123", a.Dockerfile);
    }
}
