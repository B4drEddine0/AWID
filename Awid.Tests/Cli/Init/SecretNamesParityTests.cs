using System.Text.Json;
using Awid.Cli.Deploy.Init;

namespace Awid.Tests.Cli.Init;

/// <summary>The CLI's rule and the dashboard's (dashboard/src/envNames.ts) are tested against one table; this is the CLI's half.</summary>
public sealed class SecretNamesParityTests
{
    private static string TablePath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Awid.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine(directory!.FullName, "dashboard", "src", "secret-names-cases.json");
    }

    [Fact]
    public void Every_name_in_the_shared_table_is_classified_as_the_table_says()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(TablePath()));
        var cases = document.RootElement.GetProperty("cases").EnumerateObject().ToList();

        Assert.True(cases.Count >= 70);
        var wrong = cases.Where(c => SecretNames.Classify(c.Name).Secret != c.Value.GetBoolean()).Select(c => c.Name).ToList();
        Assert.Empty(wrong);
    }

    [Fact]
    public void The_table_covers_both_answers_and_the_unsure_default()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(TablePath()));
        var values = document.RootElement.GetProperty("cases").EnumerateObject().Select(c => c.Value.GetBoolean()).ToList();

        Assert.Contains(true, values);
        Assert.Contains(false, values);
    }
}
