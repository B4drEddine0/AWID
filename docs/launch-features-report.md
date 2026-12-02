# AWID Deploy launch features: implementation report and acceptance tests

> **Dated report (0.3.0 release candidate).** A snapshot of that stage: the pull request it mentions has since been merged, and the prices in the tables are those of the time (plans are now charged in US dollars, see [pricing-and-billing.md](pricing-and-billing.md)).

## Status and Git state (AWID 0.3.0 release candidate)

* **Branch `feat/launch-0.3.0`**, opened as a pull request against `main` (not merged). It holds all of this work: Stop/Start, activity history, pricing and plans,
  administration, billing readiness, capacity guard, CLI `awid deploy stop|start` and `awid update`, docs, and the Deploy package version **0.3.0**. The CLI stays at
  **0.2.0** (its own version line; never published, latest CLI tag `v0.1.4`).
* It is based on `main` = `a2fdf04` (the 0.2.2 bump). **PR #2** (merged 2026-11-28 as `06a5525`) contains none of this work: it held the init/env work and the CI fixes.
* Nothing is merged, released or deployed; Azure, the VMs and real tenants' deployments are untouched. Registry issuance and the free preview stay off by default; no payment provider is integrated.
* Five diagnostics-only files (local timeout diagnostics) were kept out of the branch.

## 1. What was implemented

| Area | What | Where |
|---|---|---|
| Stop / Start | Non-destructive Stop (container, route and network go; the deployment, configuration, encrypted environment, address, history and plan slot stay) and Start from the saved configuration; Restart and Delete unchanged. Row-locked against update/restart/env/delete; unconfirmed stops and interrupted starts recovered by the reconciliation; failed starts stay stopped with an actionable reason; an owner cannot start what an administrator stopped. | Runtime `DeploymentService.SuspendAsync`, `POST /deployments/{id}/stop`; Deploy `DeploymentLifecycle`, `LifecycleEndpoints`, `Data/Lifecycle.cs`; Gateway proxy (audit, start budget); dashboard `LifecycleCard`; CLI `awid deploy stop|start` |
| States | Running, Starting, Stopping, Stopped, Failed (+ Start failed, Crash looping, Updating, Deleting) | `deploy.ts`, CLI `status` |
| Activity history | Append-only `deployment_events`; timeline; notable-events feed for notifications | Deploy `DeploymentEvents.cs`; dashboard `Timeline`, `Notifications` |
| Pricing | Free 0 DH, Starter 49 DH, Pro 149 DH, Business 399 DH; enforced limits; honest policies; capacity-gated offering | `Plans.cs` + `dashboard/src/plans.json` (parity test); `site/Pricing.tsx`; `Admin/CapacityGuard.cs` |
| Entitlements | Plans drive limits; suspension; Free plan switch; pending payments grant nothing | `DeployEntitlementResolver` |
| Administration | `/admin`: overview, users (search, filters, details, deactivate/suspend/ban and reverse, set plan), deployments (all users, filters, health, stop/start/restart, typed-name delete), logs (accounts, deployments, admin actions), platform switches, capacity check; server-side role check; reasons required; append-only audit | Gateway `Admin/*`; Deploy `AdminEndpoints.cs`; dashboard `admin/*` |
| Payment readiness | Subscription states, invoices, payments, `IPaymentProvider` (none), coming-soon upgrades, scheduled downgrades, verified-payment-only activation, idempotent events, expiry | Gateway `Billing/*` |
| Onboarding and transparency | First-deployment guide, failure guidance, plan usage meter and quota, limit explanations, suspension and announcement banners, notifications | dashboard |

## 2. CLI (part of the unreleased CLI 0.2.0)

```
awid deploy stop  [<id>]   Stop WITHOUT deleting: it stops answering and uses no resources; configuration, environment variables, address and history are kept
awid deploy start [<id>]   Start a stopped deployment from its saved configuration
                           Without an id: the deployment named in awid.toml in the current directory
awid deploy status [<id>]  Now shows "Stopped since ... (by an administrator ...)" for a stopped deployment
```

```
awid update [--check | --version <version>]   Update the CLI itself from https://awid.dev/releases (see docs/distribution.md, "Updating the CLI")
```

`awid update` (no account needed) installs the newest stable release only after its SHA-256 and size match both the manifest and the published `.sha256` and the archive holds
exactly the executable; the swap is a rename in the install folder (also while running on Windows), the previous version stays as `awid.old` / `awid.exe.old` and is restored
when the new one does not report the right version. .NET tool installs, package-manager copies and development builds are told how to update instead. Verified for real against
https://awid.dev on Windows and Linux (a self-contained 0.2.0 build downgraded itself to the published 0.1.4 and kept 0.2.0 as the backup). CLIs older than 0.2.0 update once more
with the installer.

A stop that is recorded but not confirmed says so (202); a lost answer is never repeated (stop: "stopping again is safe"; start: "will NOT be sent again"); the platform's
refusals are shown in its own words (not stopped, still stopping, stopped by an administrator, account suspended, start failed and still stopped); an older platform without the
endpoints is said plainly and nothing is deleted. `push`, `restart` and `env` on a stopped deployment get "Deployment stopped: start it first".

## 3. Database migrations (additive; the previous binaries ignore them)

* **Deploy** `20261129144118_AddLifecycleAndEvents`: `deployments.stop_requested_at`, `start_requested_at`, `stopped_by`; table `deployment_events` + append-only trigger.
* **Gateway** `20261129145107_AddAdministrationAndBilling`: user suspension/ban columns; subscription `status` (existing rows `active`), `source` (`admin`), provider fields, `amount_minor`, `currency`, `scheduled_plan`, `created_at` (= `starts_at`), `updated_at`; tables `invoices`, `payments`, `admin_audit_events` (append-only trigger), `platform_settings`.

Generated by the EF tools; exercised by the PostgreSQL tests (including the triggers).

## 4. APIs and authorization

| API | Who | Notes |
|---|---|---|
| Runtime `POST /deployments/{id}/stop` | Deploy API (Unix socket) | non-destructive; never the DELETE; diagnostics now also report the configured capacity |
| Deploy `POST /api/deploy/deployments/{id}/stop`, `/start` | owner via the Gateway proxy | start checks the entitlement (suspended refused) and applies the plan's current limits |
| Deploy `GET .../{id}/events`, `GET /api/deploy/events` | owner | history; notifications |
| Deploy `/api/operator/admin/*` | Gateway admin endpoints only | service token AND `X-Awid-Operator: admin`; unreachable through the user proxy |
| Gateway `/api/admin/*` | administrators (`ADMIN_USER_IDS`) | cookie session only (no tokens), role check FIRST (404 for everyone else, even without CSRF), CSRF on changes, sensitive rate limit, reason required, audited |
| Gateway `GET /api/plans` (public), `GET /api/billing`, `POST /api/billing/plan`, `POST /api/billing/webhooks/{provider}` (404 without a provider) | | no payment details anywhere |

Never returned: environment values (administrators see a count), decrypted credentials, stored configuration blobs, password hashes, token secrets.

## 5. Plans, limits and capacity

| Plan | Price | Deployments | Per deployment | Offered by default |
|---|---:|---:|---|---|
| Free | 0 DH | 2 | 256 MB, 0.5 vCPU, 512 MB disk | listed; given only when the Free plan is opened (off) or granted |
| Starter | 49 DH | 3 | 512 MB, 0.5 vCPU, 1 GB disk | no ("coming soon") |
| Pro | 149 DH | 6 | 512 MB, 1 vCPU, 2 GB disk | no |
| Business | 399 DH | 15 | 512 MB, 1 vCPU, 2 GB disk | no |

**Capacity review.** Resources are reserved, never oversubscribed. One account at its limit needs Free 1 vCPU / 512 MB, Starter 1.5 vCPU / 1.5 GB, Pro 6 vCPU / 3 GB,
Business 15 vCPU / 7.5 GB. The Deploy VM is 2 vCPU / 7.7 GB, and the documented tenant-capacity proposal is 1 vCPU / 4 GB / 4 deployments: **only Free fits**. Therefore:

* paid plans are not offered by default ("Coming soon" on the pricing page);
* a plan can be offered (and the Free plan opened) only when the Runtime's configured capacity holds one account at its limits; fail closed; audited;
* plan grants by administrators carry a capacity warning when they do not fit;
* **offering Pro or Business needs a larger Runtime host first** (the Runtime is a single host), or a deliberate change of those plans' CPU per deployment. Nothing advertises Business as available today.

Beta users keep exactly their limits; existing Starter/Pro subscriptions only gain; nothing running is stopped or deleted because of a plan.

## 6. Security review (findings and what was done)

| Finding | Resolution |
|---|---|
| A non-administrator sending an admin POST without CSRF got 403 (revealed the endpoint) | Role check now runs first: 404 for everyone who is not an administrator. Test added. |
| Lifting a suspension, ban or deactivation did not require a reason (the docs said every change does) | Every account change now requires a reason. |
| `GET /api/plans` (anonymous) read one setting per plan | One read of the settings table per request. |
| Business/Pro could be advertised beyond the host's capacity | Capacity guard; paid plans off by default. |
| Unbanning leaves the deployments the ban stopped stopped (owner cannot start them) | By design (an administrator decides); documented in the UI and docs. |
| Admin reads (viewing a user or deployment) are not audited | By design: changes are audited; documented. |
| `deployment_events` grows without a retention policy | Small rows; noted as an operations follow-up. |
| Suspension affects Deploy only (tunnels keep working); deactivation/ban block everything | Documented in `docs/admin-dashboard.md`. |

Unchanged guarantees: tokens never administer; the Deploy admin routes are not reachable through the user proxy; administrators never see secret values; both audit trails are append-only at the database level.

## 7. Tests

Release-candidate runs on 2026-11-30 against the final tree (PostgreSQL 18 in a disposable container for the integration tests).

| Suite | Result |
|---|---|
| .NET, Windows, full solution | **3425 passed, 0 failed, 153 skipped** (Linux-only, opt-in Docker smoke, real Caddy/jq/netns) |
| .NET, Linux (SDK 10 container, 2 CPUs, 6 GB), full solution | **3572 passed, 0 failed, 64 skipped** |
| Dashboard (vitest) | **350 passed** (15 files); `tsc -b` clean; `npm run build` succeeds |
| EF model vs migrations (`dotnet ef migrations has-pending-model-changes`, both contexts) | no pending changes; the two new migrations are the latest |
| `git diff --check` | clean |

New tests: Runtime `SuspendTests` (6); Deploy `DeployLifecycleTests` (20), `DeployLifecyclePostgresTests` (4), `LaunchMigrationsPostgresTests` (2: up with existing rows,
down, up again, for both migrations); Gateway `AdminApiTests` (9, incl. the capacity guard), `BillingTests` (4); CLI `DeployLifecycleCliTests` (10), `UpdateCommandTests` and
`UpdateReplacementTests` (about 50); dashboard `lifecycle.test.tsx` and `billing-admin.test.tsx` (16).

Found and fixed during the release review:

* **Migration bug (Gateway):** the backfill of `subscriptions.created_at` matched the literal minimum date, but Npgsql writes the column default as `-infinity`, so existing
  subscriptions would have kept `-infinity`. The backfill now sets every existing row (they all hold the default at that point), and the operator's subscription grant sets
  `CreatedAt`. Caught by the new up/down/up migration test.
* **Linux `ImdsTokenSourceTests` timing failure:** not a product defect. The test harness gave each IMDS request 3 s; on a loaded 2-CPU run one loopback answer took longer, the
  client correctly treated it as a timeout and retried, and the fake had already recorded that request (4 requests instead of the asserted 3). The harness's per-request
  timeouts are now 30 s (the two tests ABOUT timeouts set their own 100-150 ms), assertions unchanged, and a new test pins the mechanism (a late answer is retried and still counted).
* A wording bug ("can be updateed", since fixed in `DeployEndpoints.OutcomeResultAsync`) in the new "Deployment stopped" refusal.

Changed expectations, none weakened: `DeployApiNetworkTests` pins the package version `0.3.0`; three Gateway test files expect the larger Starter/Pro limits; two billing tests
offer the paid plan explicitly (paid plans are off by default); one routes test waits 4 s (instead of 1 s) for the lazy landing chunk; the docs test's list of real CLI commands
includes `update` and `--check`.

Not reproduced: one Windows full run had a registration answer HTTP 500 in `DeployUpdateThroughGatewayTests` (test setup); it passed in three isolated runs of that class and in
the next full run; the server log of that moment was not captured. Earlier full runs also showed one-off load-dependent failures in existing tests (a `logs` timeout test, the IMDS
test above). A wording issue that was left out of this release and has since been fixed: `OutcomeResultAsync` built "being updateed" in one message.

## 8. Remaining rollout steps (NOT executed; each needs your approval)

Prerequisites:

* **Versions:** the Deploy package is **0.3.0** (`deploy-vm/package/VERSION`, notes in `docs/deploy-packaging.md`). The CLI is **0.2.0**, unreleased (latest tag `v0.1.4`); `awid deploy stop|start` and `awid update` are in its changelog.
* **Capacity:** decide and set `Runtime__Capacity__*` on the Deploy VM (proposal in `docs/deploy-operations.md`). Before offering Pro or Business, resize the Runtime host.

Steps:

1. Review the PR (`feat/launch-0.3.0`) and its CI (Linux, Windows, Dashboard, Docker images, Docker smoke).
2. **With your approval:** merge; build the 0.3.0 package from `main` (`deploy-vm/package/build-in-docker.sh`; `manifest.json` must show a clean tree and the merge commit).
3. Back up both databases (the Deploy backup unit; the Gateway's `pg_dump` per `docs/deployment.md`).
4. Deploy VM: stage the package, apply the **Deploy migration**, then activate the **Deploy API and Runtime together**. Until the Runtime has the stop endpoint, a Stop stays "stopping" and is retried.
5. Gateway host: build the images, run the **Gateway migration** (`migrate` image) before the Gateway, then the **Gateway image** (admin, billing, plans, proxy, dashboard, landing page).
6. Set `ADMIN_USER_IDS` in `deploy/.env` (your user id); `$C up -d gateway`. Keep `DEPLOY_FREE_PREVIEW_ENABLED=false` and `REGISTRY_ENABLED=false`.
7. Release CLI 0.2.0 (tag on `main`; publish), then confirm `awid deploy stop|start` against the platform, and `awid update --check` from a 0.2.0 install (users on 0.1.x run the installer once).
8. Run the manual acceptance below with a test account. Only then consider opening the Free plan or offering a paid plan; the capacity guard decides whether the host allows it.

## 9. Acceptance testing

### Automated (local)

```
docker run -d --name awid-accept-pg -e POSTGRES_PASSWORD=accept -p 127.0.0.1:55440:5432 postgres:18
$env:AWID_TEST_POSTGRES = "Host=127.0.0.1;Port=55440;Username=postgres;Password=accept;Database=postgres"
dotnet build Awid.slnx -c Release
dotnet test Awid.slnx -c Release --no-build
docker rm -f awid-accept-pg
cd dashboard; npx tsc -b; npx vitest run; npm run build
```

### Manual (your environment; a test account and a test deployment only, never a real tenant's deployment)

1. **Landing page**: "Pricing" scrolls to four plans at 0/49/149/399 DH with their limits; the paid ones say "Coming soon". At phone width: one column, no horizontal scroll.
2. **Administrator**: with your id in `ADMIN_USER_IDS`, the sidebar shows **Administration**. A non-admin account sees "Not available" at `/admin`, and `GET /api/admin/overview` answers 404; a CLI token (`Authorization: Bearer`) on it answers 404.
3. **Capacity check**: Administration > Platform settings shows the Runtime's configured capacity and each plan's need. Turning on "Pro plan offered" on the current VM is refused with the shortfall (and the refusal appears in Logs > Administrative actions).
4. **Plan grant**: Users > the test account > Set plan `starter`, 1 month, with a reason; the answer warns if the host cannot hold the account at Starter's limits. The test account's Deploy page shows "Starter" and "x of 3 used".
5. **CLI stop/start**: `awid deploy stop <id>` -> "stopped ... configuration, environment variables and address are kept"; the URL stops answering; `awid deploy status <id>` shows "Stopped since"; `awid deploy push` says "Deployment stopped". `awid deploy start <id>` -> starting; the URL answers again with the same environment variables.
6. **Dashboard stop/start**: the same from the deployment's page; the Activity shows "Stop requested", "Stopped", "Start requested", "Started"; Update/Restart/Environment say "start it first" while stopped; the deployment still counts in "x of 3".
7. **Failed start**: with a throwaway deployment whose image you can remove from your namespace: stop it, remove the image, Start -> "Start failed" with what to do; it stays stopped.
8. **Concurrency**: Stop and, in a second tab, Restart at the same time: one wins, the other says another change is in progress.
9. **Admin actions**: Deployments > filter by owner email > Stop with a reason: the owner cannot start it (dashboard and CLI say an administrator stopped it); the administrator can. Delete permanently requires the exact name. Logs > Administrative actions lists each step with your email and reason.
10. **Suspension**: suspend the test account with a reason: Deploy page shows it; create/update/start refused; unsuspend (with a reason) restores it.
11. **Ban**: ban the test account: signed out, cannot sign in, deployments stopped (not deleted); unban restores sign-in; its deployments stay stopped until an administrator starts them.
12. **Switches**: turn "New registrations" off -> registering says it is paused; back on. Set an announcement -> every dashboard shows it.
13. **Billing**: Plans and billing shows the plan; paid plans are "coming soon"; no card form anywhere.
14. **Notifications**: the test account's Notifications show the stop/start/update events with an unread count that clears when opened.
15. **Unchanged**: Restart still replaces the container; Delete still removes the deployment for good.
