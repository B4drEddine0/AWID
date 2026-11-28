using System.Text;
using System.Text.RegularExpressions;
using Awid.Cli.Deploy.Init.Detection;

namespace Awid.Cli.Deploy.Init.Templates;

/// <summary>Next.js, NestJS, Express-style servers and plain Node applications: a multi-stage build, a production start command, a non-root user, no development server.</summary>
public sealed class NodeTemplates : IDockerfileTemplate
{
    public IReadOnlyList<string> Technologies { get; } = [Tech.NextJs, Tech.NestJs, Tech.NodeServer, Tech.NodeApp];

    public GeneratedProject Generate(DetectionCandidate project, TemplateContext context) =>
        project.Tech == Tech.NextJs ? Next(project, context) : Server(project, context);

    private static string Header() => "";

    // ---- Next.js ---------------------------------------------------------------------------------------------------------------------------------

    private static GeneratedProject Next(DetectionCandidate project, TemplateContext context)
    {
        var d = project.Details;
        var pm = PackageManager.From(d);
        var (node, nodeWarning) = BaseImages.Node(d.NodeMajor);
        var standalone = d.NextStandalone == true;
        var warnings = new List<string>(d.Warnings);
        if (nodeWarning is not null) warnings.Add(nodeWarning);

        var sb = new StringBuilder(Header());
        sb.Append($"FROM {BaseImages.NodeImage(node)} AS build\n");
        sb.Append("WORKDIR /app\n");
        sb.Append("ENV NEXT_TELEMETRY_DISABLED=1\n");
        sb.Append($"{pm.CopyManifests}\n");
        sb.Append($"RUN {pm.Install}\n");
        sb.Append("COPY . .\n");
        if (d.PublicBuildVariables.Count > 0)
        {
            sb.Append("# Build-time values compiled into the browser code (awid.toml [build.args]). Changing one needs a new push.\n");
            foreach (var name in d.PublicBuildVariables) sb.Append($"ARG {name}\n");
        }
        sb.Append($"RUN {(d.BuildScript is null ? pm.Exec("next build") : pm.Run("build"))}\n");
        sb.Append("RUN mkdir -p public\n\n");

        sb.Append($"FROM {BaseImages.NodeImage(node)} AS runtime\n");
        sb.Append("WORKDIR /app\n");
        sb.Append($"ENV NODE_ENV=production NEXT_TELEMETRY_DISABLED=1 PORT={context.Port} HOSTNAME=0.0.0.0\n");
        if (standalone)
        {
            sb.Append("COPY --from=build --chown=node:node /app/.next/standalone ./\n");
            sb.Append("COPY --from=build --chown=node:node /app/.next/static ./.next/static\n");
            sb.Append("COPY --from=build --chown=node:node /app/public ./public\n");
            sb.Append("USER node\n");
            sb.Append($"EXPOSE {context.Port}\n");
            sb.Append("CMD [\"node\", \"server.js\"]\n");
        }
        else
        {
            sb.Append("COPY --from=build --chown=node:node /app ./\n");
            sb.Append("USER node\n");
            sb.Append($"EXPOSE {context.Port}\n");
            sb.Append($"CMD [\"node_modules/.bin/next\", \"start\", \"-H\", \"0.0.0.0\", \"-p\", \"{context.Port}\"]\n");
        }

        var explanations = new List<string>
        {
            standalone
                ? "Next.js standalone output: the image carries only what the server needs, as a non-root user."
                : "Next.js without standalone output: the image carries node_modules and is larger. Set output: 'standalone' in next.config for a small image.",
            $"Package manager: {pm.Name} ({d.PackageManagerSource}); Node {node}.",
            $"The server listens on port {context.Port} (the PORT variable the Dockerfile sets).",
        };
        if (d.PublicBuildVariables.Count > 0)
            explanations.Add("NEXT_PUBLIC_* values are compiled into the browser code at BUILD time and are visible to every visitor. Set them under [build.args] in awid.toml; changing one needs 'awid deploy push', not a restart. Never put a secret in a NEXT_PUBLIC_ variable.");

        return new GeneratedProject(Tech.NextJs, "nextjs" + (standalone ? "-standalone" : ""), sb.ToString(), DockerIgnoreTemplates.ForNode(), context.Port,
            d.HealthPath ?? "/", 384, 0.5, d.PublicBuildVariables, explanations, warnings, []);
    }

    // ---- servers (Express, Fastify, Koa, NestJS, plain Node) ------------------------------------------------------------------------------------

    private static readonly Regex EnvPort = new(@"process\.env\.PORT\b|process\.env\[['""]PORT['""]\]|env\.PORT\b", RegexOptions.Compiled);
    private static readonly Regex FixedListen = new(@"\.listen\(\s*(?<port>\d{2,5})\b", RegexOptions.Compiled);

    private static GeneratedProject Server(DetectionCandidate project, TemplateContext context)
    {
        var d = project.Details;
        var pm = PackageManager.From(d);
        var (node, nodeWarning) = BaseImages.Node(d.NodeMajor);
        var warnings = new List<string>(d.Warnings);
        if (nodeWarning is not null) warnings.Add(nodeWarning);

        var port = context.Port;
        var buildScript = d.BuildScript;
        var isNest = project.Tech == Tech.NestJs;
        var needsBuild = buildScript is not null || isNest;
        var prune = pm.PruneDevelopment;

        var sb = new StringBuilder(Header());
        sb.Append($"FROM {BaseImages.NodeImage(node)} AS build\n");
        sb.Append("WORKDIR /app\n");
        sb.Append($"{pm.CopyManifests}\n");
        sb.Append($"RUN {pm.Install}\n");
        sb.Append("COPY . .\n");
        if (needsBuild) sb.Append($"RUN {(buildScript is null ? pm.Exec("nest build") : pm.Run("build"))}\n");
        if (prune is not null) sb.Append($"RUN {prune}\n");
        sb.Append('\n');

        sb.Append($"FROM {BaseImages.NodeImage(node)} AS runtime\n");
        sb.Append("WORKDIR /app\n");
        sb.Append($"ENV NODE_ENV=production PORT={port}\n");
        sb.Append("COPY --from=build --chown=node:node /app ./\n");
        sb.Append("USER node\n");
        sb.Append($"EXPOSE {port}\n");
        sb.Append(d.StartFile is not null
            ? $"CMD [\"node\", \"{d.StartFile}\"]\n"
            : "CMD [\"npm\", \"start\"]\n");

        var explanations = new List<string>
        {
            $"{d.FrameworkLabel} on Node {node}, {pm.Name} ({d.PackageManagerSource}); built in a first stage, production dependencies only in the final image, run as the non-root 'node' user.",
            d.StartFile is not null ? $"Start command: node {d.StartFile} (from {(isNest ? "the NestJS convention" : "your start script or main")})." : "Start command: npm start (the file Node should run could not be determined).",
            $"The app must listen on port {port}: the Dockerfile sets PORT={port}. Read it with process.env.PORT.",
        };
        if (prune is null) warnings.Add("Development dependencies stay in the image (Yarn 2+ cannot be pruned safely here).");

        // The port: PORT is set in the image, so an app that reads it listens correctly. One that does NOT read it and listens on a literal port needs awid.toml to say which.
        var source = ReadServerSources(project, d, context);
        if (source is not null && !EnvPort.IsMatch(source) && FixedListen.Match(source) is { Success: true } m && int.TryParse(m.Groups["port"].Value, out var literal) && literal is > 0 and <= 65535)
        {
            port = literal;
            sb.Replace($"PORT={context.Port}", $"PORT={port}").Replace($"EXPOSE {context.Port}", $"EXPOSE {port}");
            explanations[2] = $"The app listens on a fixed port ({literal}) and does not read PORT, so AWID uses {literal}.";
        }
        else if (source is not null && !EnvPort.IsMatch(source) && !isNest)
        {
            warnings.Add($"No use of process.env.PORT was found. If the app listens on a fixed port, set 'port' in awid.toml to that port (AWID sets PORT={port} for apps that read it).");
        }

        return new GeneratedProject(project.Tech, isNest ? "nestjs" : "node-server", sb.ToString(), DockerIgnoreTemplates.ForNode(), port,
            d.HealthPath ?? "/", 256, 0.25, [], explanations, warnings, []);
    }

    private static string? ReadServerSources(DetectionCandidate project, ProjectDetails d, TemplateContext context)
    {
        // A bounded read of the files that start the server, only to find the port it listens on.
        if (context.ProjectRoot is null) return null;
        var facts = DirectoryFacts.Load(Path.Combine(context.ProjectRoot, project.ProjectDir));
        var text = new StringBuilder();
        foreach (var file in new[] { d.StartFile is { } sf && !sf.StartsWith("dist/", StringComparison.Ordinal) ? sf : null, "index.js", "server.js", "app.js", "main.js", "index.ts", "server.ts", "app.ts", "main.ts", "src/main.ts", "src/index.ts", "src/server.ts", "src/app.ts" })
            if (file is not null && facts.ReadText(file) is { } t) text.Append(t).Append('\n');
        return text.Length == 0 ? null : text.ToString();
    }
}
