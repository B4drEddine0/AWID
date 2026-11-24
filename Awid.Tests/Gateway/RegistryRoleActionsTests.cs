using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Awid.ControlPlane.Registry;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Pins the Azure role in docs/registry-operations.md to what <see cref="Awid.Gateway.Registry.AcrRegistryIssuer"/> really asks Azure Resource Manager to do. The issuer is driven through every
/// shape of long-running operation against the strict fake, each ARM request it sends is mapped to the RBAC action Azure checks for it, and the role must grant exactly those actions plus
/// the documented operation-status reads: a new kind of call fails the test until the role has been reviewed, and an action the issuer no longer needs cannot stay in the role.
/// </summary>
public sealed class RegistryRoleActionsTests
{
    private const string Registries = "Microsoft.ContainerRegistry/registries/";

    /// <summary>
    /// Action names as published on learn.microsoft.com (Azure permissions for Containers), copied exactly and checked on 2026-11-22. A typo in the role would make
    /// <c>az role definition create</c> fail, or silently grant nothing, so every role action must be one of these.
    /// </summary>
    private static readonly string[] PublishedActions =
    [
        Registries + "tokens/read", Registries + "tokens/write", Registries + "tokens/delete",
        Registries + "scopeMaps/read", Registries + "scopeMaps/write", Registries + "scopeMaps/delete",
        Registries + "generateCredentials/action",
        Registries + "operationStatuses/read", Registries + "tokens/operationStatuses/read", Registries + "scopeMaps/operationStatuses/read",
        "Microsoft.ContainerRegistry/locations/operationResults/read",
    ];

    /// <summary>Read-only reads of a long-running operation's status. Microsoft defines one per resource type and does not say which a status URL is checked against, so all are granted.</summary>
    private static readonly string[] StatusReads =
    [
        Registries + "operationStatuses/read", Registries + "tokens/operationStatuses/read", Registries + "scopeMaps/operationStatuses/read",
    ];

    private const string ResultRead = "Microsoft.ContainerRegistry/locations/operationResults/read";

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    private static string Runbook() => File.ReadAllText(RepoFile("docs/registry-operations.md")).Replace("\r\n", "\n");

    private static JsonElement Role()
    {
        var match = Regex.Match(Runbook(), "(?s)```json\\n(?<json>\\{ \"Name\": \"AWID Registry Token Issuer\".*?)\\n```");
        Assert.True(match.Success, "the runbook has no custom-role JSON block");
        return JsonDocument.Parse(match.Groups["json"].Value).RootElement.Clone();
    }

    private static List<string> RoleActions() => [.. Role().GetProperty("Actions").EnumerateArray().Select(a => a.GetString()!)];

    // ---- what the issuer asks ARM to do ----------------------------------------------------------------------------------------

    private enum Family { Resource, Status, Result }

    private static (Family Family, string? Action) Classify(FakeRequest r)
    {
        if (r.Path.StartsWith(FakeAzure.RegistryPath + "/", StringComparison.Ordinal))
        {
            var rest = r.Path[(FakeAzure.RegistryPath.Length)..];
            var named = Regex.Match(rest, @"^/(?<kind>tokens|scopeMaps)(/(?<name>[^/]+))?$");
            if (named.Success)
            {
                var verb = (r.Method, named.Groups["name"].Success) switch
                {
                    ("GET", _) => "read",
                    ("PUT", true) => "write",
                    ("DELETE", true) => "delete",
                    _ => null,
                };
                Assert.True(verb is not null, $"unclassified ARM call {r.Method} {r.Path}: review the role in docs/registry-operations.md");
                return (Family.Resource, $"{Registries}{named.Groups["kind"].Value}/{verb}");
            }

            if (rest == "/generateCredentials" && r.Method == "POST")
                return (Family.Resource, Registries + "generateCredentials/action");
        }
        else
        {
            var polled = Regex.Match(r.Path, @"^/subscriptions/" + FakeAzure.Subscription + @"/providers/Microsoft\.ContainerRegistry/locations/[a-z0-9]+/(?<kind>operationStatuses|operationResults)/[0-9a-f]{32}$");
            if (polled.Success && r.Method == "GET")
                return (polled.Groups["kind"].Value == "operationStatuses" ? Family.Status : Family.Result, null);
        }

        Assert.Fail($"unclassified ARM call {r.Method} {r.Path}: review the role in docs/registry-operations.md");
        return default;
    }

    /// <summary>Every ARM request the issuer makes for issue, delete and list, in every long-running shape Azure may answer with.</summary>
    private static async Task<List<FakeRequest>> EverythingTheIssuerSends()
    {
        var all = new List<FakeRequest>();
        foreach (var put in new[] { FakeLro.Sync, FakeLro.AsyncOperation, FakeLro.LocationOnly, FakeLro.ProvisioningState })
        {
            foreach (var generate in new[] { FakeLro.Sync, FakeLro.AsyncOperation, FakeLro.LocationOnly })
            {
                await using var h = await RegistryIssuerHarness.CreateAsync();
                h.Azure.PutMode = put;
                h.Azure.GenerateMode = generate;
                h.Azure.DeleteMode = put == FakeLro.ProvisioningState ? FakeLro.Sync : put;
                h.Azure.PollsBeforeDone = 2;
                h.Azure.PageSize = 1;                                                            // lists must follow nextLink
                foreach (var id in new[] { Guid.NewGuid(), Guid.NewGuid() })
                {
                    h.Azure.SeedToken(RegistryNaming.TokenName(id));
                    h.Azure.SeedScopeMap(RegistryNaming.ScopeMapName(id));
                }

                var request = h.NewRequest();
                await h.Issuer.IssueAsync(request, default);
                await h.Issuer.DeleteTokenAsync(request.TokenName, default);
                await h.Issuer.DeleteScopeMapAsync(request.ScopeMapName, default);
                await h.Issuer.ListTokenNamesAsync(default);
                await h.Issuer.ListScopeMapNamesAsync(default);
                all.AddRange(h.Azure.ArmRequests);
            }
        }

        return all;
    }

    // ---- the pins ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_role_grants_every_action_the_issuer_needs_and_nothing_else_the_issuer_does_not()
    {
        var calls = (await EverythingTheIssuerSends()).Select(Classify).ToList();
        var needed = calls.Where(c => c.Family == Family.Resource).Select(c => c.Action!).Distinct().Order().ToList();
        var role = RoleActions();

        Assert.Equal(
            [Registries + "generateCredentials/action", Registries + "scopeMaps/delete", Registries + "scopeMaps/read", Registries + "scopeMaps/write",
             Registries + "tokens/delete", Registries + "tokens/read", Registries + "tokens/write"],
            needed);                                                                             // the issuer's whole ARM surface, by action
        foreach (var action in needed)
            Assert.Contains(action, role);
        Assert.Equal(needed.Concat(StatusReads).Order(), role.Order());                          // least privilege: no action the issuer does not use
    }

    [Fact]
    public async Task The_status_documents_it_polls_are_covered_by_all_three_operation_status_reads()
    {
        var calls = (await EverythingTheIssuerSends()).Select(Classify).ToList();

        Assert.Contains(calls, c => c.Family == Family.Status);                                  // the issuer does poll status documents
        foreach (var read in StatusReads)
            Assert.Contains(read, RoleActions());
    }

    [Fact]
    public async Task The_result_read_is_a_documented_contingency_and_is_not_in_the_role()
    {
        var calls = (await EverythingTheIssuerSends()).Select(Classify).ToList();
        Assert.Contains(calls, c => c.Family == Family.Result);                                  // the issuer does read results from Location

        Assert.DoesNotContain(ResultRead, RoleActions());                                        // not granted automatically
        var doc = Runbook();
        Assert.Contains("**Contingency, not part of the role: `" + ResultRead + "`.**", doc);
        Assert.Contains("assign it to the same identity at subscription scope", doc);            // why a registry-scoped role may not be enough
        Assert.Contains("ask for approval before doing so", doc);
    }

    [Fact]
    public void The_role_is_data_plane_free_single_scope_wildcard_free_and_uses_only_published_action_names()
    {
        var role = Role();

        Assert.Equal("AWID Registry Token Issuer", role.GetProperty("Name").GetString());
        Assert.False(string.IsNullOrWhiteSpace(role.GetProperty("Description").GetString()));    // az role definition create expects one
        Assert.Empty(role.GetProperty("DataActions").EnumerateArray());                          // the Gateway never touches repository contents
        Assert.Equal(1, role.GetProperty("AssignableScopes").GetArrayLength());                  // the registry only
        Assert.False(role.TryGetProperty("NotActions", out _));
        foreach (var action in RoleActions())
        {
            Assert.Contains(action, PublishedActions);
            Assert.DoesNotContain('*', action);
        }

        Assert.Equal(RoleActions().Count, RoleActions().Distinct().Count());
    }

    [Fact]
    public void The_runbook_states_the_verified_cli_value_for_the_legacy_mode_and_uses_a_dedicated_group_for_the_drills()
    {
        var doc = Runbook();

        Assert.Contains("--role-assignment-mode rbac", doc);                                     // the CLI's name for LegacyRegistryPermissions
        Assert.DoesNotContain("--role-assignment-mode LegacyRegistryPermissions", doc);          // a value the CLI does not accept
        Assert.Contains("LegacyRegistryPermissions", doc);
        Assert.Contains("always pass it explicitly", doc);
        Assert.Contains("az group create -n awid-s9-drill-", doc);
        Assert.Contains("never against `awiddeploy`", doc);
    }
}
