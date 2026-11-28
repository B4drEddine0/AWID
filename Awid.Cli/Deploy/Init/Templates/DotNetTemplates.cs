using System.Text;
using Awid.Cli.Deploy.Init.Detection;

namespace Awid.Cli.Deploy.Init.Templates;

/// <summary>ASP.NET Core (MVC, Razor Pages, minimal APIs, Web API) and Blazor Web Apps: <c>dotnet publish</c> in the SDK image, the published output in the ASP.NET runtime image, as the image's non-root user.</summary>
public sealed class DotNetTemplates : IDockerfileTemplate
{
    public IReadOnlyList<string> Technologies { get; } = [Tech.AspNet, Tech.BlazorServer];

    public GeneratedProject Generate(DetectionCandidate project, TemplateContext context)
    {
        var d = project.Details;
        var warnings = new List<string>(d.Warnings);
        if (d.ProjectFile is null) throw new TemplateException("The project file to publish could not be determined.");

        // The runtime image must match the major version the app targets: an app built for net8.0 does not run on the .NET 9 runtime.
        var major = d.RuntimeMajor;
        if (major is null) { major = 8; warnings.Add("The target framework could not be read; the image uses .NET 8."); }
        else if (major > 10) warnings.Add($".NET {major} images are assumed to exist as mcr.microsoft.com/dotnet/aspnet:{major}.0; if the build cannot pull them, provide your own Dockerfile.");
        var assembly = d.AssemblyName ?? Path.GetFileNameWithoutExtension(d.ProjectFile);
        var port = context.Port;

        var sb = new StringBuilder("");
        sb.Append($"FROM mcr.microsoft.com/dotnet/sdk:{major}.0 AS build\n");
        sb.Append("WORKDIR /src\n");
        sb.Append("COPY . .\n");
        sb.Append($"RUN dotnet restore \"{d.ProjectFile}\"\n");
        sb.Append($"RUN dotnet publish \"{d.ProjectFile}\" -c Release -o /app/publish --no-restore /p:UseAppHost=false\n\n");

        sb.Append($"FROM mcr.microsoft.com/dotnet/aspnet:{major}.0 AS runtime\n");
        sb.Append("WORKDIR /app\n");
        sb.Append($"ENV ASPNETCORE_URLS=http://+:{port} DOTNET_RUNNING_IN_CONTAINER=true DOTNET_EnableDiagnostics=0\n");
        sb.Append("COPY --from=build /app/publish .\n");
        // The official ASP.NET images (8.0 and later) define a non-root user and expose its id as APP_UID.
        if (major >= 8) sb.Append("USER $APP_UID\n");
        else warnings.Add($".NET {major} images have no built-in non-root user; the container runs as root inside its restrictions (no capabilities, no new privileges). Upgrade to .NET 8 or later to run as a non-root user.");
        sb.Append($"EXPOSE {port}\n");
        sb.Append($"ENTRYPOINT [\"dotnet\", \"{assembly}.dll\"]\n");

        var explanations = new List<string>
        {
            $"{d.FrameworkLabel} ({d.TargetFramework}): {d.ProjectFile} is published in the SDK image and run in the ASP.NET {major}.0 runtime image.",
            $"The app listens on port {port} through ASPNETCORE_URLS (set in the image), so appsettings and launchSettings ports do not matter.",
            "Configuration (connection strings and other settings) goes in runtime variables ('awid deploy env set'); use the double-underscore form for nested keys, for example ConnectionStrings__Default.",
        };
        if (d.NeedsHealthEndpoint)
            explanations.Add("Your app has no health endpoint yet: add app.MapGet(\"/health\", () => \"ok\"); AWID checks " + (d.HealthPath ?? "/health") + " and rolls an update back when it does not answer with a 2xx.");

        return new GeneratedProject(project.Tech, "aspnet", sb.ToString(), DockerIgnoreTemplates.ForDotNet(), port, d.HealthPath ?? "/", 256, 0.25, [], explanations, warnings,
            project.Tech == Tech.BlazorServer ? [] : []);
    }
}
