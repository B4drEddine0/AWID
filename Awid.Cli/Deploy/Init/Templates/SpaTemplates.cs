using System.Text;
using Awid.Cli.Deploy.Init.Detection;

namespace Awid.Cli.Deploy.Init.Templates;

/// <summary>
/// Static websites and single-page apps (Vite, Create React App, Vue CLI, Angular, Blazor WebAssembly): built in a first stage, served by nginx that runs WITHOUT root and listens on
/// 8080, with single-page-app routing (an unknown path serves index.html) where the app needs it.
/// </summary>
public sealed class SpaTemplates : IDockerfileTemplate
{
    public IReadOnlyList<string> Technologies { get; } = [Tech.Static, Tech.Vite, Tech.CreateReactApp, Tech.VueCli, Tech.Angular, Tech.BlazorWasm];

    public GeneratedProject Generate(DetectionCandidate project, TemplateContext context)
    {
        var d = project.Details;
        var warnings = new List<string>(d.Warnings);

        if (project.Tech == Tech.Static)
            return Finish(project, context, StaticDockerfile(), DockerIgnoreTemplates.ForStatic(), 64, 0.1, [],
                ["A static website: nginx serves the files of this folder as they are (a non-root nginx on port " + context.Port + ")."], warnings);

        if (project.Tech == Tech.BlazorWasm) return BlazorWasm(project, context, warnings);

        var pm = PackageManager.From(d);
        var (node, nodeWarning) = BaseImages.Node(d.NodeMajor);
        if (nodeWarning is not null) warnings.Add(nodeWarning);
        var output = d.OutputDir ?? "dist";
        if (d.OutputDir is null) warnings.Add("The build output folder could not be determined; the image assumes 'dist'. Check your build tool's output folder.");

        var sb = new StringBuilder("");
        sb.Append($"FROM {BaseImages.NodeImage(node)} AS build\n");
        sb.Append("WORKDIR /app\n");
        sb.Append($"{pm.CopyManifests}\n");
        sb.Append($"RUN {pm.Install}\n");
        sb.Append("COPY . .\n");
        if (d.PublicBuildVariables.Count > 0)
        {
            sb.Append("# Build-time values compiled into the browser code (awid.toml [build.args]). Changing one needs a new push.\n");
            foreach (var name in d.PublicBuildVariables) sb.Append($"ARG {name}\n");
        }
        var buildCommand = d.BuildScript is not null ? pm.Run("build") : project.Tech switch
        {
            Tech.Vite => pm.Exec("vite build"),
            Tech.Angular => pm.Exec("ng build"),
            Tech.VueCli => pm.Exec("vue-cli-service build"),
            _ => pm.Exec("react-scripts build"),
        };
        sb.Append($"RUN {buildCommand}\n\n");
        sb.Append(NginxStage(spa: true, copyFrom: $"/app/{output.TrimStart('/')}"));

        var explanations = new List<string>
        {
            $"{d.FrameworkLabel}: built with {pm.Name} on Node {node}, then served by nginx (non-root, port {context.Port}) from {output}.",
            "A request for a path that is not a file serves index.html, so client-side routing works.",
        };
        if (d.PublicBuildVariables.Count > 0)
            explanations.Add("These variables are compiled into the site at BUILD time and are visible to every visitor. Set them under [build.args] in awid.toml; changing one needs 'awid deploy push'. Never put a secret in them.");

        return Finish(project, context, sb.ToString(), DockerIgnoreTemplates.ForNode(), 64, 0.1, d.PublicBuildVariables, explanations, warnings);
    }

    private static GeneratedProject BlazorWasm(DetectionCandidate project, TemplateContext context, List<string> warnings)
    {
        var d = project.Details;
        var major = d.RuntimeMajor ?? 8;
        var sb = new StringBuilder("");
        sb.Append($"FROM mcr.microsoft.com/dotnet/sdk:{major}.0 AS build\n");
        sb.Append("WORKDIR /src\n");
        sb.Append("COPY . .\n");
        sb.Append($"RUN dotnet publish \"{d.ProjectFile}\" -c Release -o /app/publish\n\n");
        sb.Append(NginxStage(spa: true, copyFrom: "/app/publish/wwwroot", wasm: true));

        var explanations = new List<string>
        {
            $"Blazor WebAssembly ({d.TargetFramework}): published in a first stage, then served as static files by nginx (non-root, port {context.Port}).",
            "A request for a path that is not a file serves index.html, so client-side routing works.",
        };
        return Finish(project, context, sb.ToString(), DockerIgnoreTemplates.ForDotNet(), 64, 0.1, [], explanations, warnings);
    }

    private static string StaticDockerfile()
    {
        var sb = new StringBuilder("");
        sb.Append(NginxBase(spa: false));
        sb.Append("COPY . /usr/share/nginx/html\n");
        sb.Append("EXPOSE 8080\n");
        return sb.ToString();
    }

    private static GeneratedProject Finish(DetectionCandidate project, TemplateContext context, string dockerfile, string ignore, int memory, double cpu,
        IReadOnlyList<string> publicVariables, IReadOnlyList<string> explanations, List<string> warnings)
    {
        // nginx-unprivileged listens on 8080; the port in awid.toml must match.
        if (context.Port != 8080) warnings.Add($"nginx serves on port 8080; port {context.Port} was requested and is ignored for this project type.");
        return new GeneratedProject(project.Tech, project.Tech, dockerfile, ignore, 8080, project.Details.HealthPath ?? "/", memory, cpu, publicVariables, explanations, warnings, []);
    }

    // ---- nginx -----------------------------------------------------------------------------------------------------------------------------------

    private static string NginxStage(bool spa, string copyFrom, bool wasm = false)
    {
        var sb = new StringBuilder(NginxBase(spa, wasm));
        sb.Append($"COPY --from=build {copyFrom} /usr/share/nginx/html\n");
        sb.Append("EXPOSE 8080\n");
        return sb.ToString();
    }

    /// <summary>
    /// The nginx stage up to the point where the site is copied in. The configuration is written with printf (one single-quoted argument per line) so that it works with every
    /// builder; nginx-unprivileged runs as uid 101, listens on 8080 and writes only to /tmp, which is what the Runtime's restrictions (no capabilities, no new privileges) allow.
    /// </summary>
    private static string NginxBase(bool spa, bool wasm = false)
    {
        var lines = new List<string>
        {
            "server {",
            "  listen 8080;",
            "  server_name _;",
            "  server_tokens off;",
            "  root /usr/share/nginx/html;",
            "  index index.html;",
            "  gzip on;",
            "  gzip_types text/css application/javascript application/json image/svg+xml application/wasm;",
            "  add_header X-Content-Type-Options nosniff always;",
        };
        if (wasm)
        {
            lines.Add("  location ~ \\.wasm$ { default_type application/wasm; }");
        }
        lines.Add("  location ~* \\.(?:js|css|woff2?|png|jpe?g|gif|svg|ico|webp)$ { expires 1h; add_header Cache-Control \"public\"; }");
        lines.Add(spa ? "  location / { try_files $uri $uri/ /index.html; }" : "  location / { try_files $uri $uri/ =404; }");
        lines.Add("}");

        var sb = new StringBuilder();
        sb.Append($"FROM {BaseImages.Nginx}\n");
        sb.Append("RUN printf '%s\\n' \\\n");
        for (var i = 0; i < lines.Count; i++)
            sb.Append($"  '{lines[i].Replace("'", "'\\''")}' {(i < lines.Count - 1 ? "\\\n" : "> /etc/nginx/conf.d/default.conf\n")}");
        return sb.ToString();
    }
}
