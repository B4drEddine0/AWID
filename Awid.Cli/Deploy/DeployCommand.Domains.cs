namespace Awid.Cli.Deploy;

/// <summary>
/// <c>awid deploy domains list | add | verify | remove</c>: a deployment's custom domains. The deployment keeps its own https://&lt;name&gt;.awid.tech address; a custom
/// domain is served too once its DNS proves ownership (a TXT record) and points to AWID, and HTTPS is ready once a trusted certificate is served. Every check runs on the
/// platform; the CLI only shows what it found.
/// </summary>
public sealed partial class DeployCommand
{
    private const string DomainsUsage = """
        Usage:
          awid deploy domains list   [<id>]                   Show the custom domains, their DNS records, status and HTTPS
          awid deploy domains add    [<id>] <domain>          Add a domain (for example app.example.com or example.com)
          awid deploy domains verify [<id>] <domain>          Check the domain's DNS now (the platform also checks every few minutes)
          awid deploy domains remove [<id>] <domain> [--yes]  Remove a domain; it stops being served at once
          awid deploy domains suspend [<id>] <domain>         Stop serving a domain but keep it (for example to keep another one after a downgrade)
          awid deploy domains resume  [<id>] <domain>         Serve a suspended domain again (if your plan has room)
        Without <id>, the deployment named in awid.toml in the current folder is used.
        """;

    private async Task<int> DomainsAsync(CommandLine command, CancellationToken ct)
    {
        try { return await DomainsCoreAsync(command, ct); }
        catch (DeployException ex)
        {
            // A definite refusal by the platform (an invalid name, the plan's limit, a name in use): its own words.
            error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    private async Task<int> DomainsCoreAsync(CommandLine command, CancellationToken ct)
    {
        var action = command.Positionals.FirstOrDefault();
        if (action is not ("list" or "add" or "verify" or "remove" or "suspend" or "resume")) return UsageWith(DomainsUsage);
        foreach (var option in command.Options.Keys)
            if (!new[] { "gateway", "token", "help", action == "remove" ? "yes" : "help" }.Contains(option))
                return UsageWith($"Unknown option '--{option}' for 'awid deploy domains {action}'.\n{DomainsUsage}");

        var positionals = command.Positionals.Skip(1).ToList();
        var client = BuildClient(command);
        if (client is null) return ExitCodes.Error;

        var target = await ResolveEnvTargetAsync(client, positionals, ct);
        if (target is null) return ExitCodes.Error;
        var (id, name) = target.Value;

        if (action == "list")
        {
            if (positionals.Count > 0) return UsageWith(DomainsUsage);
            var list = await client.GetDomainsAsync(id, ct);
            if (list is null || !list.Available)
            {
                output.WriteLine($"Custom domains are not available on this platform yet. '{name}' is served at https://{name}.awid.tech.");
                return ExitCodes.Success;
            }
            output.WriteLine($"Custom domains of '{name}' ({list.Used}{(list.Max is { } max ? $" of {max}" : "")} used on your plan):");
            if (list.Domains.Count == 0) output.WriteLine("  none. Add one with 'awid deploy domains add <domain>'.");
            foreach (var d in list.Domains) WriteDomain(d);
            return ExitCodes.Success;
        }

        if (positionals.Count != 1) return UsageWith(DomainsUsage);
        var hostname = positionals[0];

        if (action == "add")
        {
            var added = await client.AddDomainAsync(id, hostname, ct);
            output.WriteLine($"Added {added.Hostname} to '{name}'. Create these DNS records at your DNS provider:");
            WriteRecords(added);
            output.WriteLine($"Then run 'awid deploy domains verify {added.Hostname}' (or wait: the platform checks every few minutes).");
            return ExitCodes.Success;
        }

        var existing = await FindDomainAsync(client, id, name, hostname, ct);
        if (existing is null) return ExitCodes.Error;

        if (action is "suspend" or "resume")
        {
            var changed = await client.ChangeDomainAsync(id, existing.Id, action, ct);
            WriteDomain(changed);
            return ExitCodes.Success;
        }

        if (action == "verify")
        {
            var checkedNow = await client.VerifyDomainAsync(id, existing.Id, ct);
            WriteDomain(checkedNow);
            return checkedNow.Status == "active" ? ExitCodes.Success : ExitCodes.Error;
        }

        if (!command.Has("yes"))
        {
            if (!_interactive)
            {
                error.WriteLine("Not removed: there is no terminal to ask on. Add --yes to remove it without a question.");
                return ExitCodes.Usage;
            }
            output.Write($"Remove {existing.Hostname} from '{name}'? It stops being served now. [y/N] ");
            output.Flush();
            var answer = _input.ReadLine()?.Trim();
            if (!(string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase)))
            {
                output.WriteLine("Nothing was changed.");
                return ExitCodes.Error;
            }
        }
        await client.RemoveDomainAsync(id, existing.Id, ct);
        output.WriteLine($"Removed {existing.Hostname} from '{name}'. You can now delete its DNS records.");
        return ExitCodes.Success;
    }

    /// <summary>The deployment's domain with this name (as typed: case and a trailing dot do not matter). Null after saying why.</summary>
    private async Task<DomainDto?> FindDomainAsync(DeployApiClient client, string id, string name, string hostname, CancellationToken ct)
    {
        var list = await client.GetDomainsAsync(id, ct);
        var wanted = hostname.Trim().TrimEnd('.').ToLowerInvariant();
        var found = list?.Domains.FirstOrDefault(d => string.Equals(d.Hostname, wanted, StringComparison.OrdinalIgnoreCase));
        if (found is null) error.WriteLine($"'{name}' has no custom domain {wanted}. Run 'awid deploy domains list' to see its domains.");
        return found;
    }

    private void WriteDomain(DomainDto d)
    {
        var status = d.Status switch
        {
            "pending_verification" => "waiting for the TXT record",
            "verified" => "ownership verified; waiting for the routing record",
            "active" => "connected",
            "suspended" => "suspended (not served)",
            _ => d.Status,
        };
        output.WriteLine($"  {d.Hostname}: {status}");
        output.WriteLine($"    HTTPS: {(d.HttpsReady ? $"ready ({d.Url})" : d.Status == "active" ? d.CertificateDetail ?? "the certificate is being obtained" : d.Status == "suspended" ? "not served while suspended" : "not yet")}");
        if (d.SuspensionDetail is { Length: > 0 }) output.WriteLine($"    Suspended: {d.SuspensionDetail}");
        if (d.Problem is { Length: > 0 }) output.WriteLine($"    To fix: {d.Problem}");
        if (d.Status is not ("active" or "suspended")) WriteRecords(d);
    }

    private void WriteRecords(DomainDto d)
    {
        foreach (var r in d.Records)
        {
            output.WriteLine($"    {r.Type,-5} {r.Name}  ->  {r.Value}");
            if (r.Note is { Length: > 0 }) output.WriteLine($"          {r.Note}");
        }
    }
}
