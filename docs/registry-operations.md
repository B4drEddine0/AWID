# Registry credentials: operations runbook

How AWID Deploy users get permission to push images, and how the operator runs it. **The feature is off by default** (`REGISTRY_ENABLED` unset or `false`): until it is switched on, `/api/registry/*` and `/api/operator/registry/*` answer 404, the janitor does nothing, and `awid deploy push` keeps pushing with the user's own `docker login`.

Nothing in this document is done by the repository's code or tests: every Azure step below is an operator action, each needing its own approval.

## 1. What it is

The Gateway (on the Tunnel VM) issues each push a **short-lived Azure Container Registry token**, confined to the user's own namespace, and deletes it when the push is done.

```
awid deploy push ──► Gateway ──► Azure Resource Manager ──► ACR (token + scope map)
   │  (CLI token)      │  managed identity "awid-registry-issuer" (custom role, scoped to the registry)
   └─ docker push ──────────────────────────────────────────────► ACR (temporary DOCKER_CONFIG)
```

- **One credential per push.** For each issuance the Gateway creates one *scope map* (`repositories/<user id>/*/content/read` and `.../write`, nothing else), one *token* bound to it and one password (`password1`) with an expiry. Names are `awid-s-<32 hex>` and `awid-t-<32 hex>`, derived from a database row id, never from client input.
- **One open credential per user** (database-enforced). A second request gets 409 and is never allowed to replace the first. A credential lasts 30 minutes (`REGISTRY_CREDENTIAL_LIFETIME`); a user may start at most 6 per rolling hour; at most 60 exist at once.
- **The password exists in exactly one place:** the body of one `201` response, in memory in the CLI, and in a temporary Docker configuration directory that holds nothing else and is deleted when the push ends. It is never stored, logged, audited or shown (the dashboard cannot show or issue it).
- **The database is the source of truth.** A row per issuance (`registry_credentials`: `pending` → `active` → `revoking` → `closed`) names the Azure resources, so any failure (a crash, a timeout, a disconnect, an operator revoke) ends with the resources deleted by the janitor.
- **Separate from the pull credential.** The Runtime Manager on the Deploy VM pulls with its own pull-only service principal (`AcrPull`, `/etc/awid/acr-credential`). The Deploy VM has no registry-management identity or permission, and nothing here changes that.

## 2. Prerequisites (operator actions, nothing is created by the repository)

| # | Action | Notes |
|---|---|---|
| A1 | The registry `awiddeploy.azurecr.io` (Basic) exists | Check `az acr show -n awiddeploy --query "{mode:roleAssignmentMode,sku:sku.name}"`; it must report `LegacyRegistryPermissions`. **Keep the legacy role-assignment mode** (the Azure CLI calls it `rbac`; `rbac-abac` is the other value, and `az acr create` defaults to `rbac` today but Microsoft says that default will change, so always pass it explicitly): in an `rbac-abac` registry `AcrPull` (the pull service principal's role) is not honored and switching modes invalidates issued credentials. Whether tokens and scope maps work in `rbac-abac` mode is not documented by Microsoft and was not tested; do not switch the live registry. |
| A2 | Create the user-assigned managed identity `awid-registry-issuer` | |
| A3 | Create the custom role below | No data actions. |
| A4 | Assign the role to that identity **at the registry scope only** | |
| A5 | Attach the identity to the **Tunnel VM only** | Verify the Deploy VM has no registry-management identity: `az vm show -g <rg> -n <deploy vm> --query identity`. |
| A6 | Apply the IMDS firewall rule on the Tunnel VM **before** attaching the identity | `deploy/imds-isolation/` (proposed rules, units, tests, README). Without it, every container on the Tunnel VM's `edge` network can obtain the identity's token. `deploy/docker-compose.yml` already sets `cap_drop: [NET_RAW]` for Caddy (the README explains why a source-address rule alone is not enough); it takes effect on the VM when that compose file is applied, which **recreates the Caddy container** (certificates are kept in the `caddy_data` volume). |
| A7 | Set the non-secret `REGISTRY_*` values in `deploy/.env` | Leave `REGISTRY_ENABLED` off until A8 to A10 are done. |
| A8 | Run the database migration | `$C --profile tools run --rm migrate` (adds `registry_credentials` and `registry_settings`). Migrations are an explicit step here, as always. |
| A9 | Create the Azure Monitor alerts and the budget (section 8) | |
| A10 | Run the staging drills (section 9) | |

**Status of the prerequisites on 2026-11-25 (read-only Azure queries, nothing changed; subscription "Azure for Students"):**

| # | State |
|---|---|
| A1 | **Verified: `awiddeploy` (Basic, `spaincentral`, resource group `<deploy-resource-group>`) reports `LegacyRegistryPermissions`.** Admin user off, anonymous pull off, public network access enabled, no data endpoint. It has **no tokens** and only the five system scope maps. The open question "do tokens and scope maps work in this mode" does not arise: this is the standard mode they were designed for. (The disposable drill registry `awids9777db2` is also `LegacyRegistryPermissions`.) |
| A2 | The identity `awid-registry-issuer` exists, but in the **drill** resource group `<drill-resource-group>` (principal `<registry-operations-principal-id>`). Using it for production is a choice (move/recreate it in `<deploy-resource-group>`, or keep it and assign it). |
| A3 | The custom role `AWID Registry Token Issuer` exists with exactly the actions above, but its **assignable scope is only the drill registry** `awids9777db2`: it cannot be assigned on `awiddeploy` until its `assignableScopes` gain the production registry. |
| A4 | **Not done for production.** On `awiddeploy` the assignments are: the Deploy VM's system identity (`676c217e-…`) `AcrPull`; a second service principal (`b148142b-…`, not identified here) `AcrPull`; the operator user `AcrPush` (since 2026-11-20, how images are published by hand today). Nobody holds the issuer role there. |
| A5 | **Not done.** The Tunnel VM `mytunnel-staging-vm` (resource group `<staging-resource-group>`) has **no managed identity**. The Deploy VM has a system-assigned identity with `AcrPull` only, as required. |
| A6 | **Not applied** (proposal in `deploy/imds-isolation/`). Attaching the identity before it would let every container on the Tunnel VM's `edge` network obtain its token. |
| A7-A10 | Not done. The production Gateway does not have the registry code yet (its `/api/registry/...` answers 404), A8 is the `AddRegistryCredentials` migration, and none of the section 9 drills has been run. |

Custom role (assignable scope: the registry's resource id). Every action is one the Gateway's issuer actually uses, and `Awid.Tests/Gateway/RegistryRoleActionsTests` fails if the issuer starts making a call this role does not cover, or if the role gains an action the issuer does not need:

```json
{ "Name": "AWID Registry Token Issuer",
  "Description": "Issue and delete short-lived ACR push tokens for the AWID Gateway. No data-plane access.",
  "Actions": [
    "Microsoft.ContainerRegistry/registries/tokens/read",
    "Microsoft.ContainerRegistry/registries/tokens/write",
    "Microsoft.ContainerRegistry/registries/tokens/delete",
    "Microsoft.ContainerRegistry/registries/scopeMaps/read",
    "Microsoft.ContainerRegistry/registries/scopeMaps/write",
    "Microsoft.ContainerRegistry/registries/scopeMaps/delete",
    "Microsoft.ContainerRegistry/registries/generateCredentials/action",
    "Microsoft.ContainerRegistry/registries/operationStatuses/read",
    "Microsoft.ContainerRegistry/registries/tokens/operationStatuses/read",
    "Microsoft.ContainerRegistry/registries/scopeMaps/operationStatuses/read" ],
  "DataActions": [],
  "AssignableScopes": ["<registry resource id>"] }
```

The three `operationStatuses/read` actions let the issuer follow the status document of a long-running token, scope-map or credential operation. Microsoft defines one per resource type and does not say which one a given operation's status URL is checked against, so all three are granted (read-only).

**Contingency, not part of the role: `Microsoft.ContainerRegistry/locations/operationResults/read`.** After a long-running `generateCredentials` the issuer reads the result from the `Location` URL ARM returns. That URL may sit at subscription level (`/subscriptions/<id>/providers/Microsoft.ContainerRegistry/locations/<region>/operationResults/<id>`), outside the registry, so a role assigned at registry scope may not be able to grant it. Whether Azure needs it is unknown until the first real issuance (drill S-2). If issuance then fails with a 403 on that read, do **not** widen this role or its scope: create a second, separate custom role that contains only this one action, assign it to the same identity at subscription scope, record it as an accepted exposure (it only reads async operation results), and ask for approval before doing so.

### Disposable staging registry (S9 drills)

The drills run against a **disposable** registry in a **dedicated resource group**, never against `awiddeploy`. Names are examples; the registry name must be globally unique, 5 to 50 lower-case letters and digits. The flag values come from the Azure CLI reference for `az acr create` (`--role-assignment-mode` accepts `rbac` or `rbac-abac`; `rbac` is the legacy mode that this feature needs).

```bash
az group create -n awid-s9-drill-<suffix>-rg -l <region> --tags purpose=awid-s9-drill disposable=true
az acr create -n awids9<suffix> -g awid-s9-drill-<suffix>-rg -l <region> --sku Basic \
  --role-assignment-mode rbac --admin-enabled false --tags purpose=awid-s9-drill disposable=true
az rest --method get --url "https://management.azure.com<registry resource id>?api-version=2025-04-01" --query "properties.roleAssignmentMode" -o tsv   # LegacyRegistryPermissions
```

Clean up by deleting the registry, or the whole group once `az group show` shows the `purpose=awid-s9-drill` tag. The identity, the role assignment and the alerts of the drills are created in or scoped to that group; a custom role definition is subscription-level and is deleted separately.

## 3. Configuration

All values are passed through `deploy/docker-compose.yml` from `deploy/.env` (see `deploy/.env.example`). None is a secret.

| Variable | Default | Meaning |
|---|---|---|
| `REGISTRY_ENABLED` | `false` | The master switch. |
| `REGISTRY_SUBSCRIPTION_ID`, `REGISTRY_RESOURCE_GROUP`, `REGISTRY_NAME` | empty | Where the registry is. Required when enabled; the Gateway refuses to start on a malformed value and names it. |
| `REGISTRY_LOGIN_SERVER` | empty | e.g. `awiddeploy.azurecr.io`, lower-case. Must equal the Deploy API's `Deploy__AcrHostname`, or users would push where nothing pulls. |
| `REGISTRY_PUBLIC_HOST` | empty | The name users see instead of the login server, e.g. `registry.awid.dev`. See "The public registry name". Empty: users see the login server. |
| `REGISTRY_MANAGED_IDENTITY_CLIENT_ID` | empty | The identity's client id. Always sent explicitly, so a second identity on the VM can never be picked by accident. |
| `REGISTRY_CREDENTIAL_LIFETIME` | `00:30:00` | 5 minutes to 2 hours. |
| `REGISTRY_ISSUANCES_PER_USER_PER_HOUR` | `6` | 1 to 60. A failed attempt counts; a 409 does not. |
| `REGISTRY_MAX_LIVE_CREDENTIALS` | `60` | 1 to 90. Every row not yet `closed` counts, including revoking ones. |
| `REGISTRY_REMOVE_UNKNOWN_RESOURCES` | `false` | See "Reconciliation". |

Not configurable on purpose: the Azure and IMDS addresses (they are code, so no setting can repoint where the identity's token is sent), the pending timeout (2 min), the expiry grace (2 min), the janitor interval (30 s), the reconcile interval (15 min) and the per-issuance deadline (45 s).

### The public registry name

The login server names a cloud account. With `REGISTRY_PUBLIC_HOST` set, no user ever sees it: the Gateway serves a registry under that name and forwards to the real one.

- The name must be a host under `PUBLIC_DOMAIN` that reaches this Gateway **directly** (a proxy such as Cloudflare's limits request bodies to 100 MB, and image layers are larger). `registry` is a reserved subdomain, so no tunnel can have it; check before switching on that nobody reserved it earlier.
- It adds no way in. Every credential is still checked by the real registry, with the scope of the credential. Requests without a token that this Gateway handed out are answered by the Gateway. Deleting is not possible.
- The real registry's tokens, redirects, errors and links name it, so clients get replacements: an encrypted token, layers read through the Gateway, rewritten addresses.
- **Order:** first `Deploy__PublicRegistryHost` on the Deploy VM (the Deploy API then accepts both names and shows the public one), then `REGISTRY_PUBLIC_HOST` on the Tunnel VM. To go back, the other way round.
- The Deploy VM keeps pulling from the real registry. The real host stays in the databases, in `/etc/awid` and in this Gateway's environment.
- Limits: 2 GB per layer, 64 transfers at once, 120 sign-ins per minute and address.

Check it: `curl -si https://registry.awid.dev/v2/` answers 401 with `realm="https://registry.awid.dev/oauth2/token"`, and nothing in the answer names the real registry.

## 4. Turning it on

1. Do A1 to A6 and A8. Deploy the Gateway with `REGISTRY_ENABLED` unset: `/api/registry` answers 404.
2. Set `REGISTRY_*` (A7) and `REGISTRY_ENABLED=true`, then `$C up -d gateway`. The Gateway refuses to start on an invalid value. It does not contact Azure at start.
3. Check the operator status (section 5): `counts` all zero, `paused` false.
4. Try it with **one allowlisted user** (an existing beta entitlement): `awid deploy registry status`, then `awid deploy push`. Expected: the credential appears as active in the status while the push runs, is revoked right after the digest is read, the Azure token and scope map are deleted within seconds (`az acr token list -r awiddeploy` / `az acr scope-map list -r awiddeploy` show no `awid-t-*`/`awid-s-*`), and the operator status ends with `revoking: 0`.
5. Only then widen access through the normal entitlement process.

## 5. Operator controls

All use the operator token (`Gateway__OperatorTokenSha256`; the raw token stays in your shell, never in a file in the repository). They answer 404 when no operator token is configured or the registry is off, and 401 for anything but the operator token (a user's session or CLI token is refused).

```bash
H="Authorization: Bearer $OPERATOR_TOKEN"; G=https://<PUBLIC_DOMAIN>
curl -s -H "$H" $G/api/operator/registry                         # status
curl -s -X POST -H "$H" -H 'Content-Type: application/json' -d '{"note":"why"}' $G/api/operator/registry/pause
curl -s -X POST -H "$H" $G/api/operator/registry/resume
curl -s -X POST -H "$H" $G/api/operator/registry/revoke-all
```

- **Status** reports `paused` (with `pausedAt` and `note`), `counts` (`pending`, `active`, `revoking`, `closed`, `live` = everything except closed), `oldestRevokingSeconds` (how long the longest-waiting revocation has waited; growing means the janitor is not keeping up), `maxLiveCredentials` and the janitor's last pass and reconcile.
- **Pause** stops **new** issuance within the next request, on every Gateway instance (it is a database row, so it survives a restart). Users get `503 REGISTRY_PAUSED`. It does **not** touch credentials already issued, which keep working until they expire or are revoked, and users can still revoke their own.
- **Resume** lifts it. Both are idempotent.
- **Revoke-all** is the kill switch for what exists: every `pending` and `active` credential becomes `revoking(operator)` and the janitor is woken, so the passwords stop working as their Azure tokens are deleted (seconds, plus however long Azure takes to stop honoring an already-issued bearer token, which the staging drill measures: section 9). An issuance in flight loses the race and returns no password. **Pause first** if new issuance must not follow.
- Every action is audited (`registry.paused`, `registry.resumed`, `registry.revoke_all`, with the caller's address and, for revoke-all, `revoked=<n>`; never the note or any secret). Users' own actions are `registry.credential_issued` and `registry.credential_revoked` with the credential id.

## 6. The janitor

A background service in the Gateway (every 30 s, and immediately when a revoke or a failed issuance wakes it).

- It **only ever deletes what the database says is `revoking`**. An active credential is never touched; it is retired only after its expiry plus a 2-minute grace, and a `pending` one only when the request that created it has plainly died (2 minutes, longer than the 45-second issuance deadline).
- **Order, crash-safe:** delete the token, record it; delete the scope map, record it; mark `closed`. After a crash it resumes at the unfinished step. A 404 from Azure counts as done. Everything is idempotent, so two Gateway instances (or a lapsed lease) cannot do harm: rows are claimed with `FOR UPDATE SKIP LOCKED` and a 2-minute lease.
- **Failure:** a failed step backs off 5 s, 10 s, 20 s ... up to 15 minutes, keeps a sanitized error (`last_error`, never a response body, token or password) and releases its lease. A pass takes at most 20 rows and **stops after three consecutive failures** (Azure down, or the identity lost its role) instead of timing out row by row. A row waiting more than an hour is logged at **error** level with its id.
- **It runs only while `REGISTRY_ENABLED=true`.** See section 7 for what that means when you switch the feature off.
- **Reconciliation** (every 15 minutes) lists the registry's tokens and scope maps and compares them with the table. It deletes a resource of ours only if its row is already `closed`. A resource with our exact name pattern and **no row at all** is logged at **critical** level and **left alone** (unless `REGISTRY_REMOVE_UNKNOWN_RESOURCES=true`). Anything else (other tokens, Azure's own `_repositories_*` scope maps) and the resources of live rows are never touched.
- **Retention:** closed rows are kept for 30 days (who held which namespace, and when), then purged.

## 7. Recovery, shutdown and disabling

**Stopping or restarting the Gateway** (`$C stop gateway`, `up -d gateway`, a host reboot) is safe at any time. An issuance in flight is lost: its row stays `pending`, the janitor abandons it two minutes after the Gateway is back and deletes whatever it had created in Azure, and the user's push fails and can be repeated. Nothing is lost that the database does not hold. Stop the Gateway before maintaining PostgreSQL.

**Switching the feature off safely** (the janitor stops with it, so do it in this order):

1. `pause`, so nothing new starts.
2. `revoke-all`, then wait until the status shows `counts.live == 0` (every row `closed`; `revoking` drains in seconds unless Azure is failing: see below).
3. Only then set `REGISTRY_ENABLED=false` and `$C up -d gateway`.

If it was switched off earlier, rows are stuck in `revoking` and their Azure resources remain. Switch it back on and let the janitor finish, or delete the `awid-t-*` tokens and `awid-s-*` scope maps listed for those rows by hand (`az acr token delete`, `az acr scope-map delete`).

| Situation | What you see | What to do |
|---|---|---|
| Azure is down or throttling | Users get `503 REGISTRY_UNAVAILABLE` (with `Retry-After`); `oldestRevokingSeconds` grows; warnings in the log | Nothing: the janitor backs off and recovers. Pause if you want to stop new attempts. |
| The identity lost its role, or is not attached | Users get `502 REGISTRY_ERROR`; the janitor stops its passes early; errors in the log naming HTTP 401/403 or "identity not found" | Fix the role assignment or the attachment (A3 to A5). Then nothing else: queued revocations resume. |
| A row waits over an hour | `error` log with the credential id; `last_error` on the row | Look at `last_error`. If the resources are already gone in Azure the next pass closes it; otherwise fix the cause above. |
| The registry-wide cap is reached | `503 REGISTRY_CAPACITY` | Look for rows stuck in `revoking` (they still count). If none, raise `REGISTRY_MAX_LIVE_CREDENTIALS` (at most 90). |
| A user is blocked by an old credential | `409 REGISTRY_CREDENTIAL_ACTIVE` | The user runs `awid deploy registry revoke`, or waits up to 30 minutes. You can `revoke-all`. |
| A user is rate limited | `429 REGISTRY_RATE_LIMITED` with `Retry-After` | Wait. The limit is per user per rolling hour; failed attempts count. |
| `critical` log: "Azure holds ..., which has no registry credential row" | A resource with our name and no database row | Inspect it in Azure (`az acr token show`/`scope-map show`). If it is a leftover, delete it, or set `REGISTRY_REMOVE_UNKNOWN_RESOURCES=true` for one reconcile cycle (15 minutes) and set it back. Never leave it on by habit: it makes a bad restore delete things. |
| The database was restored from a backup | Credentials issued after the backup have no rows: their resources show up as unknown (`critical` log) | They expire within 30 minutes anyway; use the row above to clear them. |
| A clock problem on the VM | Credentials expire early or late | Fix time sync; passwords stop at their Azure expiry regardless of the Gateway. |

Account deletion is not a feature yet. When it is added it must revoke the user's registry credentials first: the table's foreign key to users is `RESTRICT` on purpose, so a user with rows cannot be deleted from under the janitor.

## 8. Monitoring and storage-abuse safeguards

There is no metrics exporter in the Gateway. Read the instruments with `dotnet-counters monitor Awid.Gateway` (or any OpenTelemetry collector you attach), the operator status endpoint, the structured logs and the audit table; Azure alerts come from ACR metrics and a budget.

| Instrument (meter `Awid.Gateway`) | Tag | Watch for |
|---|---|---|
| `awid.registry.issuance` | `outcome` = issued, conflict, rate_limited, capacity, paused, access_required, email_not_verified, unavailable, error, client_gone | Bursts of `conflict`/`rate_limited` (a stuck client, or abuse); any `error`; `capacity`. |
| `awid.registry.revocations` | `reason` = revoked_by_user, expired, operator, failed, abandoned | Many `failed`/`abandoned` means issuance is unhealthy. |
| `awid.registry.cleanups` | `result` = closed, failed | `failed` rising. |
| `awid.registry.reconcile` | `finding` = leaked_deleted, unknown | Any `unknown`: read the critical log. |
| `awid.registry.credentials` (gauge) | `state` | `live` (all but closed) near the cap. |
| `awid.registry.revoking.oldest_age` (gauge, s) | | Rising: the janitor is not keeping up or Azure is failing. |
| `awid.registry.paused` (gauge) | | 1 while paused. |

No tag ever carries a user id, a credential id or a name.

**Azure side (A9):** `StorageUsed` alerts at 60 % (6,442,450,944 bytes) and 90 % (9,663,676,416 bytes) of the 10 GiB a Basic registry includes, to an action group with e-mail and SMS, each test-fired; a monthly Azure Budget with notifications at 50 %, 80 % and 100 % actual and 100 % forecast (budgets only notify, and cost data lags).

**Accepted exposure.** There is no per-user byte cap while users push directly. Per credential the worst case is about bandwidth × 30 minutes (about 22 GB at 100 Mbps); concurrency is capped at 60 live credentials and 6 per user per hour; overage costs $0.10 per GB-month (1 TB is about $100 a month). Detection latency depends on how fresh `StorageUsed` is (measured in the staging drills).

**Manual cleanup of abused storage:** find the user from the audit events (`registry.credential_issued`, detail = credential id; the namespace is the user's id), `pause` and `revoke-all` if needed, list the repositories under `<user id>/` with operator credentials, delete them (`az acr repository delete`), and verify `StorageUsed` falls.

## 9. Staging drills and open verifications

These need a disposable registry or the staging environment and an operator; none has been run.

- **Kill switch:** after `revoke-all`, an active token can no longer log in, within the measured delay (how long Azure honors an already-issued bearer token after the token is deleted).
- **Pause drill:** pause blocks issuance at once, resume restores it.
- **Alerts:** both `StorageUsed` alerts and the budget fire.
- **Azure behavior not documented by Microsoft, to be measured:** the credential's exact expiry enforcement; whether a scope map can be deleted while a token still references it (the janitor always deletes the token first); concurrency and 409 behavior; that the custom role above is sufficient (and whether the `locations/operationResults/read` contingency above is needed); whether system scope maps count toward the 100-scope-map limit; `StorageUsed` freshness.
- **CLI platform matrix:** one push each on Windows (Docker Desktop), macOS (Docker Desktop) and Linux (Engine, and rootless). The isolated-configuration mechanism was verified against a real authenticating registry on Docker Desktop for Windows by `Awid.Tests.Cli.RealDockerPushTests`; run that test on the other platforms too.

## 10. Before ordinary accounts can push

The free preview of AWID Deploy that this section used to gate no longer exists: Deploy needs an active Starter, Pro or Business plan
([pricing-and-billing.md](pricing-and-billing.md#who-may-use-awid-deploy)), and push credentials are issued only to such accounts. Turning the managed registry on for them still
waits until: the kill-switch drill passed, both alerts and the budget were test-fired, this runbook was rehearsed, `StorageUsed` freshness was measured, and the accepted worst
case in section 8 was recorded as accepted.

## 11. Accepted risks

- A compromised Gateway can mint registry credentials for any namespace (it holds the issuer identity). The IMDS rules and `cap_drop: [NET_RAW]` keep Caddy and the other containers from reaching that identity; they do not protect against the Gateway itself.
- A compromised Deploy VM exposes all tenant images through its pull credential (unchanged).
- No per-user byte cap while users push directly (section 8).
- How long an already-issued bearer token keeps working after its Azure token is deleted is not documented by Microsoft (section 9).
- ARM throttling or a slow ARM operation can make issuance fail with 503 (a deliberate contingency, not a silent fallback).
