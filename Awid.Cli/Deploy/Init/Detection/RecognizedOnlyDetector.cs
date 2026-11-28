using System.Text.RegularExpressions;

namespace Awid.Cli.Deploy.Init.Detection;

/// <summary>
/// Java, PHP, Python and Ruby projects that are NOT one of the supported frameworks (so there is no way to know what to run): recognised from their manifests so that AWID can say what it
/// found, but not generated. A developer can always bring a Dockerfile (AWID uses an existing one as it is).
/// </summary>
public sealed class RecognizedOnlyDetector : IProjectDetector
{
    private const string Reason = "AWID recognises this project but cannot tell what to run, so it has no Dockerfile generator for it. Provide your own Dockerfile and AWID will use it.";

    public IEnumerable<DetectionCandidate> Detect(DirectoryFacts facts)
    {
        var build = string.Join('\n', new[] { "pom.xml", "build.gradle", "build.gradle.kts" }.Select(f => facts.ReadText(f, 1024 * 1024)).Where(t => t is not null));
        if (build.Length > 0 && !build.Contains("quarkus", StringComparison.OrdinalIgnoreCase) && !build.Contains("spring-boot", StringComparison.OrdinalIgnoreCase)
            && !build.Contains("org.springframework.boot", StringComparison.Ordinal))
            yield return Make(Tech.Java, "Java application", TechFamily.Java, 50, facts.Has("pom.xml") ? "pom.xml" : "build.gradle");

        if (facts.ReadText("composer.json", 1024 * 1024) is { } composer)
        {
            if (!composer.Contains("laravel/framework", StringComparison.Ordinal) && !composer.Contains("symfony/framework-bundle", StringComparison.Ordinal))
                yield return Make(Tech.Php, "PHP application", TechFamily.Php, 50, "composer.json");
        }
        else if (facts.Has("index.php"))
        {
            yield return Make(Tech.Php, "PHP application", TechFamily.Php, 50, "index.php");
        }

        var manifests = new[] { "requirements.txt", "pyproject.toml", "Pipfile", "setup.py" };
        var python = string.Join('\n', manifests.Select(f => facts.ReadText(f, 1024 * 1024)).Where(t => t is not null)).ToLowerInvariant();
        if ((python.Length > 0 || facts.Has("manage.py")) && !facts.Has("manage.py") && !Regex.IsMatch(python, @"(^|[\s""'\[,])(fastapi|django|flask)\b"))
            yield return Make(Tech.Python, "Python application", TechFamily.Python, 45, manifests.First(facts.Has));

        if (facts.ReadText("Gemfile", 1024 * 1024) is { } gemfile && !Regex.IsMatch(gemfile, @"gem\s+['""]rails['""]"))
            yield return Make("ruby", "Ruby application", TechFamily.Ruby, 45, "Gemfile");
    }

    private static DetectionCandidate Make(string tech, string name, TechFamily family, int score, string file) =>
        new(tech, name, family, score, false, "", [file], new ProjectDetails { FrameworkLabel = name }, Reason);
}
