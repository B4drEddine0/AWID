using Awid.Cli.Deploy.Init.Detection;

namespace Awid.Tests.Cli.Init;

/// <summary>
/// The generated images of the server-side frameworks, built and started under the AWID Runtime's restrictions (all capabilities dropped, no-new-privileges, the memory and CPU the generated
/// awid.toml declares, 128 processes, non-root, no VOLUME), each answering its health path with a 2xx. Runs only with AWID_DOCKER_SMOKE=1 (it pulls base images and builds real projects).
/// Some fixtures are created by the framework's own generator inside a throw-away container (composer create-project, rails new).
/// </summary>
[Trait("Category", "DockerSmoke")]
public sealed class ServerFrameworkSmokeTests
{
    private static void Check(ProjectFixture p, string tech, string body, string? user = null, Dictionary<string, string>? env = null, int start = 120, string? path = null) =>
        GeneratedContainerSmokeTests.BuildRunAndCheck(p, tech, body, user, true, path, env, start, 1500);

    /// <summary>Runs a command in a throw-away container with the project folder mounted at /work (used to let a framework generate its own skeleton).</summary>
    private static void Generate(ProjectFixture p, string image, string shell)
    {
        // Generated on the container's own filesystem (composer and bundler dislike a Windows bind mount), then copied out WITHOUT the installed dependencies: the image installs them itself.
        var script = "owner=\"$(stat -c %u:%g /work)\" && mkdir -p /tmp/app && cd /tmp/app && (" + shell + ") && ( [ ! -f composer.json ] || rm -rf vendor ) && rm -rf node_modules && cp -a /tmp/app/. /work/"
            // On a Linux host the container runs as root, so what it copied into the bind mount is root-owned and the test (a normal user) could not edit or delete it: hand it back to the mount's owner (read BEFORE the copy: cp -a also copies the root ownership of /tmp/app onto /work).
            + " && chown -R \"$owner\" /work";
        var result = DockerSmoke.Run("run", "--rm", "-v", p.Dir + ":/work", image, "sh", "-c", script);
        Assert.True(result.Code == 0, "fixture generation failed:\n" + string.Join('\n', result.Output.Split('\n').TakeLast(30)));
    }

    [DockerSmokeFact]
    public void FastAPI_runs_under_uvicorn_as_a_non_root_user()
    {
        using var p = new ProjectFixture(
            ("requirements.txt", "fastapi==0.115.0\n"),
            ("main.py", "from fastapi import FastAPI\napp = FastAPI()\n\n@app.get('/health')\ndef health():\n    return {'status': 'fastapi-ok'}\n"));

        Check(p, Tech.FastApi, "fastapi-ok");
    }

    [DockerSmokeFact]
    public void Flask_runs_under_gunicorn_as_a_non_root_user()
    {
        using var p = new ProjectFixture(
            ("requirements.txt", "flask==3.0.3\n"),
            ("app.py", "from flask import Flask\napp = Flask(__name__)\n\n@app.route('/health')\ndef health():\n    return 'flask-ok'\n"));

        Check(p, Tech.Flask, "flask-ok");
    }

    [DockerSmokeFact]
    public void Django_runs_under_gunicorn_through_its_wsgi_module()
    {
        using var p = new ProjectFixture(
            ("requirements.txt", "Django==5.1.1\n"),
            ("manage.py", "import os, sys\nif __name__ == '__main__':\n    os.environ.setdefault('DJANGO_SETTINGS_MODULE', 'config.settings')\n    from django.core.management import execute_from_command_line\n    execute_from_command_line(sys.argv)\n"),
            ("config/__init__.py", ""),
            ("config/settings.py", "SECRET_KEY = 'smoke-test-only'\nDEBUG = False\nALLOWED_HOSTS = ['*']\nROOT_URLCONF = 'config.urls'\nINSTALLED_APPS = []\nMIDDLEWARE = []\nUSE_TZ = True\n"),
            ("config/urls.py", "from django.http import HttpResponse\nfrom django.urls import path\nurlpatterns = [path('health', lambda request: HttpResponse('django-ok'))]\n"),
            ("config/wsgi.py", "import os\nfrom django.core.wsgi import get_wsgi_application\nos.environ.setdefault('DJANGO_SETTINGS_MODULE', 'config.settings')\napplication = get_wsgi_application()\n"));

        Check(p, Tech.Django, "django-ok");
    }

    [DockerSmokeFact]
    public void A_Go_service_runs_from_distroless_as_the_nonroot_user()
    {
        using var p = new ProjectFixture(
            ("go.mod", "module example.com/app\n\ngo 1.22\n"),
            ("main.go", "package main\n\nimport (\n\t\"fmt\"\n\t\"net/http\"\n\t\"os\"\n)\n\nfunc main() {\n\tport := os.Getenv(\"PORT\")\n\tif port == \"\" {\n\t\tport = \"8080\"\n\t}\n\thttp.HandleFunc(\"/health\", func(w http.ResponseWriter, r *http.Request) { fmt.Fprint(w, \"go-ok\") })\n\thttp.ListenAndServe(\":\"+port, nil)\n}\n"));

        Check(p, Tech.Go, "go-ok", "65532:65532", start: 60);
    }

    [DockerSmokeFact]
    public void Spring_Boot_with_Maven_runs_on_a_JRE_inside_the_declared_512_MB()
    {
        using var p = new ProjectFixture(
            ("pom.xml", """
                <project xmlns="http://maven.apache.org/POM/4.0.0">
                  <modelVersion>4.0.0</modelVersion>
                  <parent><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-parent</artifactId><version>3.3.4</version></parent>
                  <groupId>demo</groupId><artifactId>demo</artifactId><version>0.0.1</version>
                  <properties><java.version>21</java.version></properties>
                  <dependencies>
                    <dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency>
                    <dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-actuator</artifactId></dependency>
                  </dependencies>
                  <build><plugins><plugin><groupId>org.springframework.boot</groupId><artifactId>spring-boot-maven-plugin</artifactId></plugin></plugins></build>
                </project>
                """),
            ("src/main/java/demo/DemoApplication.java", "package demo;\nimport org.springframework.boot.SpringApplication;\nimport org.springframework.boot.autoconfigure.SpringBootApplication;\n@SpringBootApplication\npublic class DemoApplication { public static void main(String[] a) { SpringApplication.run(DemoApplication.class, a); } }\n"));

        Check(p, Tech.SpringBoot, "\"UP\"", start: 150);
    }

    [DockerSmokeFact]
    public void Quarkus_with_Maven_runs_its_fast_jar_on_a_JRE()
    {
        using var p = new ProjectFixture(
            ("pom.xml", """
                <project xmlns="http://maven.apache.org/POM/4.0.0">
                  <modelVersion>4.0.0</modelVersion>
                  <groupId>demo</groupId><artifactId>demo</artifactId><version>1.0</version>
                  <properties>
                    <maven.compiler.release>21</maven.compiler.release><project.build.sourceEncoding>UTF-8</project.build.sourceEncoding>
                    <quarkus.platform.version>3.15.1</quarkus.platform.version>
                  </properties>
                  <dependencyManagement><dependencies><dependency><groupId>io.quarkus.platform</groupId><artifactId>quarkus-bom</artifactId><version>${quarkus.platform.version}</version><type>pom</type><scope>import</scope></dependency></dependencies></dependencyManagement>
                  <dependencies>
                    <dependency><groupId>io.quarkus</groupId><artifactId>quarkus-rest</artifactId></dependency>
                    <dependency><groupId>io.quarkus</groupId><artifactId>quarkus-smallrye-health</artifactId></dependency>
                  </dependencies>
                  <build><plugins><plugin><groupId>io.quarkus.platform</groupId><artifactId>quarkus-maven-plugin</artifactId><version>${quarkus.platform.version}</version><extensions>true</extensions>
                    <executions><execution><goals><goal>build</goal></goals></execution></executions></plugin></plugins></build>
                </project>
                """),
            ("src/main/java/demo/Hello.java", "package demo;\nimport jakarta.ws.rs.GET;\nimport jakarta.ws.rs.Path;\n@Path(\"/hello\")\npublic class Hello { @GET public String hi() { return \"quarkus-ok\"; } }\n"));

        Check(p, Tech.Quarkus, "\"UP\"", start: 150);
    }

    [DockerSmokeFact]
    public void Laravel_runs_on_Apache_as_www_data_on_port_8080()
    {
        using var p = new ProjectFixture();
        Generate(p, "composer:2", "composer create-project laravel/laravel:^12 . --no-interaction --prefer-dist");
        File.WriteAllText(Path.Combine(p.Dir, "routes", "web.php"), File.ReadAllText(Path.Combine(p.Dir, "routes", "web.php")) + "\nRoute::get('/health', fn () => 'laravel-ok');\n");

        Check(p, Tech.Laravel, "laravel-ok", "www-data", new() { ["APP_KEY"] = "base64:" + Convert.ToBase64String(new byte[32]) }, 150, path: "/health");
    }

    [DockerSmokeFact]
    public void Symfony_runs_on_Apache_as_www_data_on_port_8080()
    {
        using var p = new ProjectFixture();
        Generate(p, "composer:2", "composer create-project symfony/skeleton:^7.1 . --no-interaction --prefer-dist");
        p.Write("src/Controller/HealthController.php", "<?php\nnamespace App\\Controller;\nuse Symfony\\Component\\HttpFoundation\\Response;\nuse Symfony\\Component\\Routing\\Attribute\\Route;\nclass HealthController { #[Route('/health')] public function __invoke(): Response { return new Response('symfony-ok'); } }\n");

        Check(p, Tech.Symfony, "symfony-ok", "www-data", new() { ["APP_SECRET"] = "smoke-test-only-secret" }, 150);
    }

    [DockerSmokeFact]
    public void Rails_runs_its_server_as_a_non_root_user_with_precompiled_assets()
    {
        using var p = new ProjectFixture();
        Generate(p, "ruby:3.3", "gem install rails -v '~> 7.2' --no-document && rails new . --force --skip-git --skip-docker --skip-test --skip-bootsnap && bundle lock --add-platform x86_64-linux");

        Check(p, Tech.Rails, "background-color", "10001", new() { ["SECRET_KEY_BASE"] = new string('a', 64), ["RAILS_ENV"] = "production" }, 150);
    }
}
