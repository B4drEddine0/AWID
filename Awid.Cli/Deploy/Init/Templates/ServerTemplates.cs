using System.Text;
using Awid.Cli.Deploy.Init.Detection;

namespace Awid.Cli.Deploy.Init.Templates;

/// <summary>Replaces <c>@@NAME@@</c> tokens: the Dockerfile bodies below are raw text (shell, <c>$</c> and braces everywhere), so nothing in them is string-interpolated.</summary>
internal static class Body
{
    public static string Fill(string template, params (string Key, string Value)[] values)
    {
        var text = template.Replace("\r\n", "\n");
        foreach (var (key, value) in values) text = text.Replace($"@@{key}@@", value);
        return text.TrimStart('\n');
    }
}

/// <summary>FastAPI (uvicorn), Flask and Django (gunicorn): a build stage that installs into a virtual environment, a slim runtime image, a non-root user.</summary>
public sealed class PythonTemplates : IDockerfileTemplate
{
    public IReadOnlyList<string> Technologies { get; } = [Tech.FastApi, Tech.Flask, Tech.Django];

    public GeneratedProject Generate(DetectionCandidate project, TemplateContext context)
    {
        var d = project.Details;
        var warnings = new List<string>(d.Warnings);
        if (d.DependencyFile is null) throw new TemplateException(d.Warnings.FirstOrDefault(w => w.Contains("requirements.txt")) ?? "Dependencies could not be found: provide a requirements.txt or your own Dockerfile.");

        var version = d.RuntimeVersion ?? "3.12";
        var parts = version.Split('.');
        if (parts.Length == 2 && int.TryParse(parts[1], out var minor) && parts[0] == "3")
        {
            if (minor < 9) { warnings.Add($"The project asks for Python {version}, which is out of support; the image uses Python 3.9."); version = "3.9"; }
            else if (minor > 13) { warnings.Add($"The project asks for Python {version}; the image uses Python 3.13 (the newest AWID builds with)."); version = "3.13"; }
        }
        else version = "3.12";

        var isFast = project.Tech == Tech.FastApi;
        var server = isFast ? "uvicorn" : "gunicorn";
        var entry = d.Entry ?? (project.Tech == Tech.Django ? "config.wsgi:application" : isFast ? "main:app" : "app:app");
        var port = context.Port;
        var install = d.DependencyFile == "requirements.txt"
            ? "COPY requirements.txt ./\nRUN pip install -r requirements.txt && pip install " + server
            : "COPY . .\nRUN pip install . && pip install " + server;
        var command = isFast
            ? $"[\"uvicorn\", \"{entry}\", \"--host\", \"0.0.0.0\", \"--port\", \"{port}\", \"--proxy-headers\"]"
            : $"[\"gunicorn\", \"--bind\", \"0.0.0.0:{port}\", \"--workers\", \"2\", \"--access-logfile\", \"-\", \"{entry}\"]";

        var dockerfile = Body.Fill("""
            FROM python:@@VERSION@@ AS build
            ENV PIP_NO_CACHE_DIR=1 PIP_DISABLE_PIP_VERSION_CHECK=1
            RUN python -m venv /opt/venv
            ENV PATH="/opt/venv/bin:$PATH"
            WORKDIR /app
            @@INSTALL@@

            FROM python:@@VERSION@@-slim AS runtime
            RUN useradd --system --uid 10001 --no-create-home --shell /usr/sbin/nologin app
            COPY --from=build /opt/venv /opt/venv
            ENV PATH="/opt/venv/bin:$PATH" PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 PORT=@@PORT@@
            WORKDIR /app
            COPY --chown=app:app . .
            USER 10001
            EXPOSE @@PORT@@
            CMD @@COMMAND@@
            """, ("VERSION", version), ("INSTALL", install), ("PORT", port.ToString()), ("COMMAND", command));

        var explanations = new List<string>
        {
            $"{d.FrameworkLabel} on Python {version}: dependencies are installed from {d.DependencyFile} into a virtual environment in a build stage; the final image is python:{version}-slim, run as a non-root user.",
            $"Start command: {server} {entry} on port {port}{(d.Entry is null ? " (assumed: see the warning)" : "")}.",
            "The image installs " + server + " itself (it does nothing when your requirements already list it).",
        };
        return new GeneratedProject(project.Tech, project.Tech, dockerfile, DockerIgnoreTemplates.ForPython(), port, d.HealthPath ?? "/", 256, 0.25, [], explanations, warnings, []);
    }
}

/// <summary>A Go module: built statically in a Go image, run from distroless static as the nonroot user.</summary>
public sealed class GoTemplates : IDockerfileTemplate
{
    public IReadOnlyList<string> Technologies { get; } = [Tech.Go];

    public GeneratedProject Generate(DetectionCandidate project, TemplateContext context)
    {
        var d = project.Details;
        var warnings = new List<string>(d.Warnings);
        if (d.Entry is null) throw new TemplateException(d.Warnings.FirstOrDefault(w => w.Contains("main package")) ?? "No main package was found: provide your own Dockerfile.");

        var port = d.FixedPort ?? context.Port;
        var version = d.RuntimeVersion ?? "1.23";
        var dockerfile = Body.Fill("""
            FROM golang:@@VERSION@@-bookworm AS build
            WORKDIR /src
            COPY go.mod go.sum* ./
            RUN go mod download
            COPY . .
            RUN CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o /out/app @@PACKAGE@@

            FROM gcr.io/distroless/static-debian12:nonroot
            COPY --from=build /out/app /app
            ENV PORT=@@PORT@@
            USER 65532:65532
            EXPOSE @@PORT@@
            ENTRYPOINT ["/app"]
            """, ("VERSION", version), ("PACKAGE", d.Entry), ("PORT", port.ToString()));

        var explanations = new List<string>
        {
            $"Go {version}: {d.Entry} is built as a static binary (CGO disabled) and run from distroless/static as the nonroot user: the image holds nothing but the binary.",
            d.FixedPort is not null ? $"The app listens on a fixed port ({port}) and does not read PORT, so AWID uses {port}." : $"The app must listen on port {port}: the image sets PORT={port}. Read it with os.Getenv(\"PORT\").",
        };
        return new GeneratedProject(Tech.Go, "go", dockerfile, DockerIgnoreTemplates.ForGo(), port, d.HealthPath ?? "/", 128, 0.25, [], explanations, warnings, []);
    }
}

/// <summary>Spring Boot and Quarkus with Maven or Gradle: built with a JDK, run on a JRE as a non-root user with memory settings that respect the container's limit.</summary>
public sealed class JavaTemplates : IDockerfileTemplate
{
    public IReadOnlyList<string> Technologies { get; } = [Tech.SpringBoot, Tech.Quarkus];

    public GeneratedProject Generate(DetectionCandidate project, TemplateContext context)
    {
        var d = project.Details;
        var warnings = new List<string>(d.Warnings);
        var java = d.RuntimeVersion ?? "21";
        var maven = d.BuildTool == "maven";
        var quarkus = project.Tech == Tech.Quarkus;
        var port = context.Port;

        var buildImage = maven
            ? (d.HasWrapper ? $"eclipse-temurin:{java}-jdk" : $"maven:3.9-eclipse-temurin-{java}")
            : (d.HasWrapper ? $"eclipse-temurin:{java}-jdk" : $"gradle:jdk{java}");
        var tool = maven ? (d.HasWrapper ? "./mvnw" : "mvn") : (d.HasWrapper ? "./gradlew" : "gradle");
        var prepare = d.HasWrapper ? $"RUN chmod +x {(maven ? "mvnw" : "gradlew")}\n" : "";
        var build = maven
            ? $"{tool} -B -DskipTests package"
            : $"{tool} {(quarkus ? "quarkusBuild" : "bootJar")} -x test --no-daemon";

        string copyArtifact, runtimeCopy, command, env;
        if (quarkus)
        {
            var dir = maven ? "target" : "build";
            copyArtifact = $"RUN test -f {dir}/quarkus-app/quarkus-run.jar";
            runtimeCopy = $"COPY --from=build --chown=app:app /src/{dir}/quarkus-app/ /app/";
            command = "[\"java\", \"-jar\", \"/app/quarkus-run.jar\"]";
            env = $"QUARKUS_HTTP_PORT={port} QUARKUS_HTTP_HOST=0.0.0.0";
        }
        else
        {
            var dir = maven ? "target" : "build/libs";
            copyArtifact = $"RUN set -e; jar=$(find {dir} -maxdepth 1 -name '*.jar' ! -name '*-plain.jar' ! -name '*.original' | head -n 1); test -n \"$jar\"; cp \"$jar\" /app.jar";
            runtimeCopy = "COPY --from=build --chown=app:app /app.jar /app/app.jar";
            command = "[\"java\", \"-jar\", \"/app/app.jar\"]";
            env = $"SERVER_PORT={port}";
        }

        var dockerfile = Body.Fill("""
            FROM @@BUILD_IMAGE@@ AS build
            WORKDIR /src
            COPY . .
            @@PREPARE@@RUN @@BUILD@@
            @@ARTIFACT@@

            FROM eclipse-temurin:@@JAVA@@-jre AS runtime
            RUN useradd --system --uid 10001 --no-create-home --shell /usr/sbin/nologin app
            WORKDIR /app
            @@RUNTIME_COPY@@
            ENV @@ENV@@ JAVA_TOOL_OPTIONS="-XX:MaxRAMPercentage=70 -XX:+ExitOnOutOfMemoryError"
            USER 10001
            EXPOSE @@PORT@@
            CMD @@COMMAND@@
            """, ("BUILD_IMAGE", buildImage), ("PREPARE", prepare), ("BUILD", build), ("ARTIFACT", copyArtifact), ("JAVA", java), ("RUNTIME_COPY", runtimeCopy), ("ENV", env), ("PORT", port.ToString()), ("COMMAND", command));

        var explanations = new List<string>
        {
            $"{d.FrameworkLabel} with {(maven ? "Maven" : "Gradle")}{(d.HasWrapper ? " (your wrapper)" : "")} on Java {java}: built with a JDK, run on a JRE as a non-root user. The JVM sizes its heap from the container's memory limit.",
            $"The app listens on port {port} ({env.Split(' ')[0]}).",
            "Java needs more memory than most stacks: the generated awid.toml asks for 512 MB and 0.25 CPU, which every paid plan allows (run 'awid deploy limits' to see yours).",
        };
        return new GeneratedProject(project.Tech, project.Tech, dockerfile, DockerIgnoreTemplates.ForJava(), port, d.HealthPath ?? "/", 512, 0.25, [], explanations, warnings, []);
    }
}

/// <summary>Laravel and Symfony: composer in a build stage, the official php:apache image configured to run as www-data on port 8080 with its document root at public/.</summary>
public sealed class PhpTemplates : IDockerfileTemplate
{
    public IReadOnlyList<string> Technologies { get; } = [Tech.Laravel, Tech.Symfony];

    private static readonly HashSet<string> Builtin = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "mbstring", "ctype", "tokenizer", "xml", "dom", "curl", "fileinfo", "openssl", "pdo", "pcre", "session", "hash", "filter", "iconv", "simplexml", "xmlwriter", "xmlreader",
        "phar", "posix", "libxml", "spl", "standard", "date", "reflection", "sodium", "zlib", "readline", "random", "ftp",
    };

    public GeneratedProject Generate(DetectionCandidate project, TemplateContext context)
    {
        var d = project.Details;
        var warnings = new List<string>(d.Warnings);
        var port = context.Port;
        var laravel = project.Tech == Tech.Laravel;

        var php = "8.3";
        if (d.RuntimeVersion is { } requested && Version.TryParse(requested, out var wanted))
        {
            if (wanted > new Version(8, 4)) { warnings.Add($"The project asks for PHP {requested}; the image uses PHP 8.4 (the newest AWID builds with)."); php = "8.4"; }
            else if (wanted > new Version(8, 3)) php = "8.4";
        }

        var extensions = new SortedSet<string>(["bcmath", "intl", "opcache", "pdo_mysql", "pdo_pgsql", "zip"], StringComparer.Ordinal);
        foreach (var e in d.PhpExtensions.Where(e => !Builtin.Contains(e))) extensions.Add(e);

        var prepare = laravel
            ? "RUN mkdir -p storage/framework/cache storage/framework/sessions storage/framework/views storage/logs bootstrap/cache \\\n && php artisan package:discover --ansi \\\n && chown -R www-data:www-data storage bootstrap/cache"
            : "RUN mkdir -p var/cache var/log && chown -R www-data:www-data var";
        var env = laravel ? "APP_ENV=production APP_DEBUG=false LOG_CHANNEL=stderr" : "APP_ENV=prod APP_DEBUG=0";

        var dockerfile = Body.Fill("""
            FROM composer:2 AS vendor
            WORKDIR /app
            COPY composer.json composer.lock* ./
            RUN composer install --no-dev --no-scripts --no-autoloader --prefer-dist --no-interaction --ignore-platform-reqs
            COPY . .
            RUN composer dump-autoload --no-dev --optimize --classmap-authoritative --no-scripts --ignore-platform-reqs

            FROM php:@@PHP@@-apache AS runtime
            COPY --from=mlocati/php-extension-installer:2 /usr/bin/install-php-extensions /usr/local/bin/
            RUN install-php-extensions @@EXTENSIONS@@
            RUN sed -ri -e 's!/var/www/html!/var/www/html/public!g' /etc/apache2/sites-available/*.conf \
             && sed -ri -e 's!/var/www/!/var/www/html/public/!g' /etc/apache2/apache2.conf /etc/apache2/conf-available/*.conf \
             && sed -ri -e 's/Listen 80$/Listen @@PORT@@/' /etc/apache2/ports.conf \
             && sed -ri -e 's/<VirtualHost \*:80>/<VirtualHost *:@@PORT@@>/' /etc/apache2/sites-available/000-default.conf \
             && sed -ri -e 's!\$\{APACHE_LOG_DIR\}/error\.log!/proc/self/fd/2!; s!\$\{APACHE_LOG_DIR\}/(other_vhosts_)?access\.log!/proc/self/fd/1!' /etc/apache2/sites-available/*.conf /etc/apache2/apache2.conf /etc/apache2/conf-available/*.conf \
             && a2enmod rewrite headers \
             && printf '%s\n' 'ServerName localhost' 'ServerTokens Prod' 'ServerSignature Off' '<Directory /var/www/html/public>' '    AllowOverride All' '    Require all granted'@@FALLBACK@@ '</Directory>' > /etc/apache2/conf-available/awid.conf \
             && a2enconf awid \
             && mkdir -p /tmp/apache2 && chown www-data:www-data /tmp/apache2
            ENV APACHE_RUN_USER=www-data APACHE_RUN_GROUP=www-data APACHE_PID_FILE=/tmp/apache2/apache2.pid APACHE_RUN_DIR=/tmp/apache2 APACHE_LOCK_DIR=/tmp/apache2 @@ENV@@
            WORKDIR /var/www/html
            COPY --from=vendor --chown=www-data:www-data /app ./
            @@PREPARE@@
            USER www-data
            EXPOSE @@PORT@@
            CMD ["apache2-foreground"]
            """, ("PHP", php), ("EXTENSIONS", string.Join(' ', extensions)), ("PORT", port.ToString()), ("ENV", env), ("PREPARE", prepare), ("FALLBACK", laravel ? "" : " '    FallbackResource /index.php'"));

        var explanations = new List<string>
        {
            $"{d.FrameworkLabel} on PHP {php}: composer installs production dependencies in a build stage; Apache (php:{php}-apache) runs as www-data on port {port} with its document root at public/.",
            $"PHP extensions installed: {string.Join(", ", extensions)}.",
            laravel ? "APP_KEY is required at run time (see the warning); APP_ENV=production and logging to stderr are set." : "APP_SECRET is required at run time (see the warning); APP_ENV=prod is set. Symfony reads its committed .env at run time, so it stays in the image (it must hold no secrets: use 'awid deploy env'); .env.local* files are kept out.",
        };
        return new GeneratedProject(project.Tech, project.Tech, dockerfile, laravel ? DockerIgnoreTemplates.ForPhp() : DockerIgnoreTemplates.ForSymfony(), port, d.HealthPath ?? "/", 256, 0.5, [], explanations, warnings,
            [new RequiredVariable(laravel ? "APP_KEY" : "APP_SECRET", laravel ? "Laravel's encryption key" : "Symfony's secret")]);
    }
}

/// <summary>Ruby on Rails: gems installed in deployment mode in a build stage, assets precompiled when the app has them, run with the Rails server as a non-root user.</summary>
public sealed class RubyTemplates : IDockerfileTemplate
{
    public IReadOnlyList<string> Technologies { get; } = [Tech.Rails];

    public GeneratedProject Generate(DetectionCandidate project, TemplateContext context)
    {
        var d = project.Details;
        var warnings = new List<string>(d.Warnings);
        var port = context.Port;
        var version = d.RuntimeVersion ?? "3.3";
        if (Version.TryParse(version, out var v))
        {
            if (v < new Version(3, 1)) { warnings.Add($"The project asks for Ruby {version}, which is out of support; the image uses Ruby 3.1."); version = "3.1"; }
            else if (v > new Version(3, 4)) { warnings.Add($"The project asks for Ruby {version}; the image uses Ruby 3.4 (the newest AWID builds with)."); version = "3.4"; }
        }

        var dockerfile = Body.Fill("""
            FROM ruby:@@VERSION@@-slim AS build
            RUN apt-get update -qq && apt-get install -y --no-install-recommends build-essential git libpq-dev libyaml-dev libsqlite3-dev pkg-config && rm -rf /var/lib/apt/lists/*
            WORKDIR /rails
            ENV RAILS_ENV=production BUNDLE_DEPLOYMENT=1 BUNDLE_PATH=/usr/local/bundle BUNDLE_WITHOUT="development:test"
            COPY Gemfile Gemfile.lock ./
            RUN bundle install && rm -rf ~/.bundle "${BUNDLE_PATH}"/ruby/*/cache "${BUNDLE_PATH}"/ruby/*/bundler/gems/*/.git
            COPY . .
            # AWID terminates TLS in front of the container and talks plain HTTP to it. Without this, a Rails app with force_ssl redirects every request (health checks included) to https.
            RUN printf '%s\n' '# Written by AWID (awid deploy init): requests reach this app over plain HTTP from the TLS-terminating proxy.' 'Rails.application.config.assume_ssl = true' > config/initializers/zz_awid_proxy.rb
            RUN if bundle exec rails -T 2>/dev/null | grep -q 'assets:precompile'; then SECRET_KEY_BASE_DUMMY=1 bundle exec rails assets:precompile; fi

            FROM ruby:@@VERSION@@-slim AS runtime
            RUN apt-get update -qq && apt-get install -y --no-install-recommends libpq5 libsqlite3-0 libyaml-0-2 && rm -rf /var/lib/apt/lists/* \
             && useradd --system --uid 10001 --create-home --shell /usr/sbin/nologin rails
            WORKDIR /rails
            ENV RAILS_ENV=production RAILS_LOG_TO_STDOUT=1 RAILS_SERVE_STATIC_FILES=1 BUNDLE_DEPLOYMENT=1 BUNDLE_PATH=/usr/local/bundle BUNDLE_WITHOUT="development:test" PORT=@@PORT@@
            COPY --from=build --chown=rails:rails /usr/local/bundle /usr/local/bundle
            COPY --from=build --chown=rails:rails /rails /rails
            RUN mkdir -p tmp log storage && chown -R rails:rails tmp log storage
            USER 10001
            EXPOSE @@PORT@@
            CMD ["bin/rails", "server", "-b", "0.0.0.0", "-p", "@@PORT@@"]
            """, ("VERSION", version), ("PORT", port.ToString()));

        var explanations = new List<string>
        {
            $"Ruby on Rails on Ruby {version}: gems are installed in deployment mode in a build stage (assets are precompiled when the app has them); the final image runs the Rails server as a non-root user on port {port}.",
            "The image adds config/initializers/zz_awid_proxy.rb (assume_ssl = true) because AWID terminates TLS in front of the container: without it a Rails app with force_ssl redirects every request, health checks included, to https.",
            "SECRET_KEY_BASE is required at run time (see the warning). Database migrations are not run automatically: run them as you do today, or add them to your own entrypoint.",
        };
        return new GeneratedProject(Tech.Rails, "rails", dockerfile, DockerIgnoreTemplates.ForRuby(), port, d.HealthPath ?? "/up", 512, 0.5, [], explanations, warnings,
            [new RequiredVariable("SECRET_KEY_BASE", "Rails' secret (bin/rails secret)")]);
    }
}
