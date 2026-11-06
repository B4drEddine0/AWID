using Awid.Release;

// awid-release publish --tag v0.1.1 --dist <dir> --installer install.ps1
//                      --container-url https://<account>.blob.core.windows.net/releases [--public-url https://awid.dev/releases]
// The access token comes from AWID_STORAGE_TOKEN (the workflow gets it after its OIDC login); it is never printed.

if (args.Length == 0 || args[0] != "publish")
{
    Console.Error.WriteLine("usage: awid-release publish --tag <vX.Y.Z> --dist <dir> --installer <install.ps1> [--installer-sh <install.sh>] --container-url <url> [--public-url <url>]");
    return 2;
}

var options = new Dictionary<string, string>();
for (var i = 1; i < args.Length; i += 2)
{
    if (!args[i].StartsWith("--") || i + 1 >= args.Length) { Console.Error.WriteLine($"Unexpected argument '{args[i]}'."); return 2; }
    options[args[i][2..]] = args[i + 1];
}

string Require(string name) => options.TryGetValue(name, out var v) && v.Length > 0 ? v : throw new ReleaseException($"--{name} is required.");

try
{
    var tag = Require("tag");
    if (!tag.StartsWith('v')) throw new ReleaseException($"Tag '{tag}' must start with 'v'.");
    var containerUrl = new Uri(Require("container-url"));
    if (containerUrl.Scheme != Uri.UriSchemeHttps || containerUrl.Query.Length > 0) throw new ReleaseException("--container-url must be an https URL without a query string.");
    Uri? publicUrl = options.TryGetValue("public-url", out var p) && p.Length > 0 ? new Uri(p) : null;
    string? posixInstallerPath = options.TryGetValue("installer-sh", out var pish) && pish.Length > 0 ? pish : null;
    var token = Environment.GetEnvironmentVariable("AWID_STORAGE_TOKEN");
    if (string.IsNullOrWhiteSpace(token)) throw new ReleaseException("AWID_STORAGE_TOKEN is not set.");

    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    var publisher = new Publisher(new BlobContainer(http, containerUrl, token), Console.WriteLine);
    var result = await publisher.PublishAsync(new PublishRequest(tag[1..], tag, Require("dist"), Require("installer"), posixInstallerPath, publicUrl));
    Console.WriteLine($"Published {result.Version}: {result.Created.Count} new, {result.AlreadyPresent.Count} already present, latest.json: {result.Latest}.");
    return 0;
}
catch (ReleaseException e)
{
    Console.Error.WriteLine($"::error::{e.Message}");
    return 1;
}
