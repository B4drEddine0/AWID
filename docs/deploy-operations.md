# AWID Deploy VM — Operations Runbook (install, upgrade, rollback, backup, disaster recovery, monitoring)

**Status: written in the repository during M1 Stage 1.5. Nothing in this document has been executed on a host.** Every procedure marked
**[LIVE]** is a validation gate that must be performed on the Deploy VM (and only the Deploy VM, `<deploy-vm-ip>`; never the Tunnel VM) under a
separate infrastructure approval before any tenant is admitted. A procedure that has only been exercised against stubs or fakes says so.

This runbook complements `docs/deploy-vm-setup.md` (one-time provisioning) and `docs/deploy-architecture.md` (design and decision log).

---

## 1. What is where (authority and state)

| Thing | Authority / location | Survives a Runtime restart | Survives a VM rebuild |
|---|---|---|---|
| What deployments are *wanted* (`StoppedAt`), what deletions are *confirmed* (`DeleteConfirmedAt`), env vars, limits | Deploy API PostgreSQL (`pgdata` volume) | yes | only via backup |
| What is *running* | Docker (containers/networks, labels `awid.*`) | yes (Docker is the source of truth) | no |
| Runtime registry (health state, 30-min delete memory, capacity reservations) | Runtime Manager memory | **no** — rebuilt from Docker labels (adoption) | no |
| Caddy routes | Caddy admin API (re-pushed by the Runtime reconciler) | yes | rebuilt |
| TLS certificates (`*.awid.tech`) | Caddy `caddy_data` volume (ACME DNS-01 via Cloudflare) | yes | reissued (rate limits!) |
| Registry credential | `/etc/awid/acr-credential`, root-only, loaded with systemd `LoadCredential=` | yes | **operator re-supplies**; never in the repo or in backups |
| Data Protection keys / certificate (Deploy API) | `awid-deploy-api`-owned directories | yes | **lost unless backed up** (sessions/antiforgery only) |
| Tenant image layers | Docker image store (outside every container quota) | yes | re-pulled |

**Consequence for backups:** the database backup holds each deployment's environment variables **in plain text** (`EnvVarsJson`). A backup is as sensitive
as every tenant's secrets. It is written `0600` in a `0700` directory and must never leave the host unencrypted. Encrypting env vars at rest is an open
decision (see the production-readiness report, risk R-ENV).

---

## 2. Installation order (Stage 2 — requires separate approval) **[LIVE]**

Do not skip a step or reorder; each step has a verification that must pass before the next. The binaries, units and configuration examples of the Runtime Manager and the Deploy API come from the package described in `docs/deploy-packaging.md` (build, `install-package.sh stage|check|activate`); its `check` command is read-only and must pass before a service is started.

1. **Preflight (read-only).** `deploy-vm/m0-preflight-readonly.sh` — confirms the M0 firewall state and records the drifts listed in the M0 memory/notes.
2. **Overlap assessment for `bip`.** Before installing `docker-daemon.json` (`"bip": "172.17.0.1/16"`): list host routes, Azure VNet/peering ranges and the VPN/tunnel ranges and
   prove none overlaps `172.17.0.0/16` and the tenant pool `172.31.0.0/16`. **The `bip` change is not applied without this assessment and separate approval.**
3. **Docker 29 behaviour.** Verify on the real engine (not assumed): `containerd-snapshotter=false` is honoured, `overlay2` + `pquota` XFS project quota is enforced for the writable layer,
   memory/CPU/pids limits are applied (the Runtime inspects them after create and refuses to continue otherwise), `RepoDigests` is populated after a pull by digest.
4. **Install M0 + M1 host files**: DOCKER-USER rules (byte-identical to `deploy-vm/firewall/docker-user.v4.rules`/`v6.rules`), host-input policy, `awid-firewall-verify.{service,timer}`.
   Verify with `deploy-vm/m0-install-rules.sh` idempotence, the verifier status file (`age < 90 s`), and a boot-order check (preload < docker < firewall unit).
5. **Registry credential.** Operator creates `/etc/awid/acr-credential` (two lines: username, password/token; root-owned `0600`). **Claude/automation never reads or prints it.**
   `awid-runtime.service` loads it with `LoadCredential=`; verify a pull of a digest-pinned image *through the Runtime Manager* works and that the credential does not appear in `docker inspect`, `ps`, the journal or the process environment.
6. **Capacity configuration** in `/etc/awid/runtime.env` from `deploy-vm/runtime.env.example`. `Runtime__CapacityMode=Enforced` (default) refuses admission until **all six** limits are set:
   `MaxTenants`, `MaxTotalMemoryMb`, `MaxTotalCpuCores`, `MaxTotalDiskMb`, `MaxImageSizeMb`, `MaxTotalImageStorageMb`. Values come from measured VM capacity (section 8) — none are provided by the repository.
7. **BusyBox digest** (quota self-test image): operator pre-pulls an official digest-pinned BusyBox and sets it in `runtime.env`; there is no default.
8. **Start order:** Docker → firewall units → Postgres + Caddy (`docker compose up -d`) → `awid-runtime.service` → Deploy API → Gateway route. Check `GET /diagnostics` (section 6) is all green.
9. **Backups and alerts** (section 4 and 6) installed and one backup **restored into a scratch database** before admission.
10. **Tenant admission stays disabled** until every gate in section 9 has a recorded pass.

---

## 3. Upgrades and rollback

### Runtime Manager / Deploy API binaries
* The Runtime Manager keeps **no durable state**; restarting it is safe at any time. On start it recovers from Docker labels: running containers are **adopted**, an interrupted stop/delete is finished by the reconciler
  (stop first, so a half-deleted container is never re-exposed), and routes are re-pushed only while the firewall gate is healthy.
* Procedure: build, stage and activate the new package with `deploy-vm/package/*` (`docs/deploy-packaging.md` sections 3 and 7: releases are immutable under `/opt/awid/releases/<version>`, `/usr/local/bin/awid-runtime` is a link into `/opt/awid/current`), then `systemctl restart awid-runtime`, wait for `GET /diagnostics` (reconcile finished, `FirewallOk`), then check a sample tenant URL.
* **Rollback:** repoint the symlink and restart. Safe because labels written by the new version are additive (`awid.owner`, `awid.health-path`). A downgrade to a version that predates a label simply does not adopt those containers; they keep running and the Deploy API's recovery restarts anything reported stopped.
* The Deploy API applies EF migrations at start (see below); the schema only moves forward.

### Database migrations
* Deploy API migrations (`Awid.Deploy/Data/Migrations/`, applied by the Deploy API at start via `MigrateAsync`) and control-plane migrations (`Awid.ControlPlane/Data/Migrations/`: `AddDeploySupport`, `AddSubscriptions`) are **forward-only and additive in M1**; the latest Deploy one is `AddDeploymentUpdates` (adds `revision` NOT NULL default 0, `creation_completed_at` backfilled from `created_at`, `updated_at`, `update_started_at`, `previous_config_json` and the partial index `ix_deployments_update_in_progress`; nothing is dropped or rewritten, no existing column changes). A model/migration mismatch is a test failure (`HasPendingModelChanges` against real PostgreSQL).
* **Always take and verify a backup immediately before an upgrade that carries a migration** (`systemctl start awid-db-backup.service`; check the `OK:` line and the `.sha256`).
* **Rollback of a migration is a restore** (section 5), not a down-migration: stop the Deploy API, restore the pre-upgrade dump into a fresh database, repoint, start the previous binary. Deployments created *after* the upgrade are not in that dump — see the resurrection warning in section 5.
* **Rolling back only the binaries needs no restore for `AddDeploymentUpdates`.** Rehearsed on PostgreSQL 18 against a scratch database (2026-11-24, not on the VM): the previous release's inserts and reads keep working on the migrated schema, because every new column is nullable or has a default. Before switching back, make sure no update is in flight: `docker exec awid-deploy-postgres-1 psql -U awid_deploy -d <database> -Atc "SELECT count(*) FROM deployments WHERE update_started_at IS NOT NULL"` must print `0`. A row with a value there is an update the Deploy API is still finishing or recovering (it gives up on its own after at most about 20 minutes); the previous release does not know that marker and would leave the tenant on whatever the Runtime Manager holds. The migration's `Down` also works (rehearsed: the original columns come back byte-identical), but it throws away the update state and is not the supported path.

### Caddy
* Pin the image digest in `caddy.Dockerfile`. The Runtime re-pushes every route at start and every reconcile, so a Caddy restart/upgrade is self-healing within one reconcile interval; during it tenant URLs answer 502/connection refused (no cross-tenant routing is possible: routes are per-host, exact-match).

---

## 4. Database backup (repository artifacts, **not installed**)

* `deploy-vm/awid-db-backup.sh` — `pg_dump --format=custom` from the Postgres container, **read back with `pg_restore --list`**, atomic rename, `0600`/`0700`, `.sha256`, prune only after a new verified backup exists.
* `deploy-vm/awid-db-backup.{service,timer}` + `awid-db-backup-failed.service` — daily 03:30 (+≤10 min jitter), `Persistent=true`, failure writes a **CRITICAL** journal entry tagged `awid-db-backup-ALERT`.
* Install **[LIVE]**: copy the script to `/usr/local/sbin/awid-db-backup.sh` (root, `0755`), units to `/etc/systemd/system/`, `systemctl enable --now awid-db-backup.timer`. Defaults: directory `/var/backups/awid-deploy`, keep 14.
* **A backup is as sensitive as every tenant's secrets.** The `deployments` table stores each tenant's environment variables in plain text (`env_vars_json`), and, while an update is running, a copy of the previous ones (`previous_config_json`). The on-VM copy is protected only by file permissions (`0600`, directory `0700`, root). **Encryption is therefore a requirement for every copy that leaves the VM** (storage account, laptop, another host, a ticket, an e-mail): encrypt it with a key that is **not** stored on the VM or next to the backup (public-key encryption to a recipient whose private key is kept elsewhere, or storage-side encryption with a customer-managed key plus a container that is not public), and never commit one to Git. Delete a restored scratch database (`DROP DATABASE awid_restore_check`) as soon as it has been checked. The off-host copy and its key management are not provided by the repository and remain an operator decision; until they exist, a lost VM or disk loses the database.
* **Install order matters for a release:** the script and units are installed by hand (above), the release package does not carry them, and the timer must exist and a first backup must have been **verified (below) before** the release that carries a migration is staged. `systemctl start awid-db-backup.service` in the release procedure fails if it was never installed.
* **Verify a backup is usable (do this once after installing, and for the pre-release backup):**
  1. `journalctl -u awid-db-backup.service -n 5 --no-pager` shows the `OK:` line; `ls -l /var/backups/awid-deploy` shows a `.dump` of plausible size and its `.sha256`, mode `0600`.
  2. `cd /var/backups/awid-deploy && sha256sum -c <stamp>.dump.sha256` prints `OK`.
  3. Restore into a scratch database (section 5, step 3) and compare it with the live database using the same query on both: `SELECT count(*), max(created_at), md5(string_agg(deployment_id || ':' || name || ':' || status || ':' || coalesce(env_vars_json, ''), ',' ORDER BY deployment_id)) FROM deployments;` The three values must be equal (the md5 reveals nothing about the values; equality is the point). Rows created or deleted since the dump will make the count differ: take the live figure immediately after the backup, with the Deploy API quiet.
  4. For a release that carries a migration, apply the new release's migration to that scratch database before touching production, and confirm the same query still returns the same count: the Deploy API applies it at start, so the first time it runs against real data must not be production.
* **Tested:** script behaviour against a stub `docker` (atomicity, verification failure, permissions, pruning, input validation, units); and, on 2026-11-24 against a throw-away PostgreSQL 18 container on a developer machine, the real script producing a dump and checksum, the restore into a scratch database with identical rows, and the new migration applied to the restored copy (both directions). **Not tested:** anything on the Deploy VM itself (systemd timer firing, the production container and role names, free disk), an off-host copy, and encrypted copies — gate G8 stays open until the first verified backup exists on the VM.

---

## 5. Restore and disaster recovery

### Restore the database **[LIVE, rehearse before admission]**
1. Stop the Deploy API (so nothing writes) and, for a *full* disaster, the Runtime Manager.
2. Verify the file: `cd /var/backups/awid-deploy && sha256sum -c awid_deploy-<stamp>.dump.sha256`.
3. Restore into a **scratch** database first and run the row-count / latest-row checks: `docker exec awid-deploy-postgres-1 createdb -U awid_deploy awid_restore_check`,
   `docker exec -i awid-deploy-postgres-1 pg_restore -U awid_deploy -d awid_restore_check --no-owner < <dump>`; compare `SELECT count(*), max(created_at) FROM deployments` on the scratch database and the source (the columns are snake_case: `created_at`, not `"CreatedAt"`; the verification query in section 4 also compares a content fingerprint).
4. Only then replace the real database (rename the old one, do not drop it until the new one is verified).
5. Start the Deploy API; watch its reconciliation log lines (`orphan`, `restarting stopped deployment`, `recovery`).

### ⚠ Restoring an old backup can resurrect deployments (design consequence, not a bug)
The database is the authority for what is *wanted*. A backup older than a tenant's delete still says "wanted". After the restore the Deploy API will see the container gone (or stopped) and its recovery **restarts it from the stored start parameters**.
* Before step 5, compare against evidence of deletes made after the backup: Gateway audit entries `deploy.deleted` / `deploy.delete_pending` (control-plane DB, a different database that is not restored by this procedure), and `GET /deployments` on the Runtime socket.
* Mark those deployments deleted (`StoppedAt`, `DeleteConfirmedAt`) in the restored database before starting the Deploy API. A helper for this is **not** written (decision needed on whether to automate it).
* The reverse also holds: deployments created after the backup exist in Docker but not in the database. The orphan sweep **logs** them and does not remove them (`Deploy:RemoveUnknownDeployments=false` by default) — an operator decides.

### Lost Deploy VM
1. New VM from `docs/deploy-vm-setup.md` + sections 2.1–2.7 above (firewall, Docker, credential, capacity, BusyBox). Static IP/DNS cut-over per the Azure runbook.
2. Restore the latest backup (above). Tenant containers do not exist; the Deploy API recovery restarts every wanted deployment, **bounded** (`RecoveryMaxAttempts`, default 5) and admission-controlled (capacity, firewall gate): expect a thundering herd of image pulls. Check the image-store limits first (a pull of every tenant image must fit `MaxTotalImageStorageMb`; otherwise refused starts show as 503 "image store is full").
3. The wildcard certificate is re-issued by Caddy on first start (Let's Encrypt rate limits apply: do not rebuild repeatedly; keep a copy of `caddy_data` in the same encrypted off-host location as backups, or use the staging ACME CA while rehearsing).
4. The Data Protection key ring is not in the database: after rebuild, Deploy API sessions/antiforgery tokens are invalid (users sign in again). Back up the key directory with the same care as the database if that is not acceptable.

---

## 6. Monitoring, alerting and diagnostics

### Signals that exist in the repository
| Signal | Where | Meaning / alert |
|---|---|---|
| `GET /diagnostics` (Runtime Unix socket) | `curl --unix-socket /run/awid-runtime/awid-runtime.sock http://localhost/diagnostics` (member of `awid-deploy`) | firewall verdict, capacity mode/problem, deployment counts by status, **reserved memory/CPU/disk**, tenant image bytes, stopping list, last reconcile time + problems. 503 = Docker unreadable. No env, config or credentials in it (tested). |
| `GET /health` (Runtime socket) | existing | firewall gate and liveness |
| Firewall verifier | `awid-firewall-verify.service` status file + `awid-firewall-verify-failed.service` (journal tag) | alert when the status file is older than 90 s or the unit fails — tenants are then unreachable by design |
| DB backup failure | journal tag `awid-db-backup-ALERT` (priority crit) | page: no recent backup |
| Reconcile problems | Runtime journal: `Reconciliation: …`, `running but not adopted: …` | alert on repeated `not adopted` or `problems > 0` |
| Deploy recovery | Deploy log: `stopped again after N recoveries; marking it crashlooping` | per-tenant alert |
| Orphan / unknown deployment | Deploy log: `orphan:` | investigate; unknown ones are never auto-removed |
| Capacity refusals | Runtime log `Refusing to start deployment … capacity` / `image store` | scale/limits decision |
| Gateway audit | `deploy.created`, `deploy.deleted`, `deploy.delete_pending` | pending deletes older than the backoff window = Runtime unreachable |

### Not provided (needs a decision/infrastructure)
No metrics endpoint (Prometheus/OTel), no log shipping, no external uptime probe, no Azure Monitor alert rules, no disk-usage alert. **Minimum before admission:** an external alert on journald priority ≤ 3 for the units above, a disk-usage alert on `/var/lib/docker` and `/var/backups` (≥ 80 %), and an external HTTPS probe of one canary tenant URL (also covers certificate expiry).

---

## 7. Caddy routing and certificate lifecycle (review notes)

* Routes are per deployment, exact host match `<name>.<DeployDomain>`, upstream = the tenant's own IP:port on its own network. The Runtime owns the admin socket (`root:awid-runtime 2750`); no other container mounts it.
* **Exposure gate:** `CaddyClient.UpsertRouteAsync` and `NetworkManager.AttachCaddyAsync` refuse while the firewall verdict is unhealthy. Teardown (remove route, detach, delete) is never gated.
* Routes are re-pushed from container labels on every reconcile; a Caddy restart loses nothing durable.
* Certificate: one wildcard via DNS-01 (Cloudflare token, from `.env`, **not** in the repository). Caddy renews automatically at ~⅔ lifetime; failures appear in the Caddy container log. **[LIVE]** verify the token has only `Zone:DNS:Edit` for the one zone, and test issuance against the staging CA first. Back up `caddy_data` (contains the ACME account key).
* Known limitation: while a route push fails, only the affected tenant is unreachable; there is no fail-closed catch-all other than Caddy's default empty response.

---

## 8. Capacity and image storage (numbers come from the operator)

* Container limits (memory, CPU, pids, writable-layer disk via XFS project quota) are applied and **read back** after create; a mismatch or a Docker warning fails the start and removes the container.
* **Image layers are outside every container quota.** Two limits bound them: `MaxImageSizeMb` (one image) and `MaxTotalImageStorageMb` (all tenant images, i.e. images with a repo digest under `AcrHostname`; infrastructure and the BusyBox test image are never counted or removed).
  Before a pull the store is brought under the limit by removing **unused** tenant images; after a pull the image is checked and removed again if it violates a limit. The size is only known after the pull, so a start can transiently use up to one image size beyond the budget (bounded by `MaxTenants` concurrency) — leave that headroom on the disk.
* **Garbage collection:** every `ImageCollectionInterval` (default 15 min) an image is removed only if (a) tenant image, (b) used by no container — stopped ones count as users, (c) unused for `ImageRetention` (default 24 h, in memory: a restart restarts the clock), (d) not pulled in the last 10 min, and (e) the engine accepts a non-forced delete.
* **Sizing procedure [LIVE]:** measure free space on `/var/lib/docker`; reserve (a) the sum of `MaxTotalDiskMb` quotas, (b) `MaxTotalImageStorageMb`, (c) headroom ≥ 1 × `MaxImageSizeMb` × concurrent starts, (d) Docker/containerd/log overhead (json-file logs are rotated by `docker-daemon.json`), (e) 20 % free-space margin. Memory/CPU totals must leave room for Postgres, Caddy, Runtime, Deploy API and the OS.

---

### Proposed capacity for the Deploy VM (measured 2026-11-17; NOT configured, admission stays disabled)

Measured: 2 vCPU, 7881 MB RAM (no swap), 128 GB XFS data disk (about 125,700 MiB available, project quota on), 29 GB root. Proposal (MB means MiB, matching the fields): `Runtime__Capacity__MaxTotalMemoryMb=4096`, `MaxTotalCpuCores=1`,
`MaxTotalDiskMb=61440`, `MaxTotalImageStorageMb=20480`, **`MaxImageSizeMb=2048` and `MaxTenants=4` (my derivations, to be approved)**. Nothing in the repository sets them; `CapacityProposalTests` shows what they admit and refuse.

| Field | Proposed | What it bounds | Interaction |
|---|---|---|---|
| `MaxTenants` | 4 | number of deployments | A safety net: at the default size (256 MB, 0.25 CPU, 512 MB) CPU allows exactly 4, so the count and CPU stop the fifth together. |
| `MaxTotalMemoryMb` | 4096 | SUM of per-container memory limits | Leaves 3.7 GB of the 7.7 GB for the OS, PostgreSQL, Caddy, the Runtime Manager and the Deploy API. Never binds first: starter/beta tenants are at most 256 MB each, Pro 512. |
| `MaxTotalCpuCores` | 1 | SUM of per-container CPU limits | **The binding limit.** One of the two vCPUs stays with the host services; nothing is oversubscribed. 4 default tenants, or 2 at the starter maximum (0.5), or ONE Pro tenant (1.0 CPU) fills it. |
| `MaxTotalDiskMb` | 61440 | SUM of per-container writable-layer quotas (XFS project quota) | Starter 512 MB each, Pro 2048: 120 starter tenants would fit, so it never binds before CPU. It does NOT include image layers. |
| `MaxImageSizeMb` | 2048 | ONE image, as the engine reports it after the pull | Image layers are outside every quota. Equal to the largest per-tenant disk limit (Pro 2048). |
| `MaxTotalImageStorageMb` | 20480 | ALL tenant images together | Must hold each tenant's current image AND the previous one while an update waits for garbage collection: 4 tenants x 2048 x 2 = 16384 <= 20480. A pull can transiently exceed it by one image per concurrent start. |

Disk, all on the 128 GB volume: limits 60 GiB + images 20 GiB + one transient pull 2 GiB = 82 GiB, 65 % of the 125,700 MiB available, leaving about 43 GiB for container logs (10 MB x 3 per container), PostgreSQL, the build cache (1.7 GB now,
mostly reclaimable) and a free-space margin. The limits are ceilings, not allocations: real usage is usually far lower. **The binding constraint is CPU**: with 1 CPU the VM serves about 4 small tenants. Raising `MaxTotalCpuCores` to 2 would
put tenants and the host services on the same two vCPUs; that is a conscious later choice, not part of this proposal.

## 9. Mandatory live gates before tenant admission (all **[LIVE]**, all on the Deploy VM only)

| Gate | Evidence required | Repository evidence so far |
|---|---|---|
| G1 Docker 29 behaviour | version, snapshotter off, overlay2, limits enforced (OOM kill at memory limit, pids fork-bomb contained, CPU throttling) | fake Docker + inspect read-back |
| G2 Image storage & GC | pull a largest-allowed image, fill to the budget, observe refusal, GC removal, disk accounting matches `/diagnostics` | fakes only |
| G3 ACR auth via systemd credentials | pull by digest through the Runtime; credential absent from env/ps/journal/inspect; bad credential → fatal start | fakes + systemd unit text checks |
| G4 XFS quota | writable-layer write beyond `DiskMb` fails with ENOSPC for that tenant only | quota self-test logic, no real XFS |
| G5 Firewall/tenant isolation | M0 rules intact; tenant→tenant, tenant→host, tenant→IMDS/private ranges/SMTP blocked; verifier fails closed; boot order | netns tests in an isolated container |
| G6 Crash recovery | kill -9 Runtime with N tenants → all adopted, none duplicated, routes back; kill Deploy API mid-create/mid-delete → converges; Docker restart; VM reboot | in-memory + real-socket tests |
| G7 Caddy & TLS | route per tenant, cross-host isolation, wildcard issuance/renewal (staging CA first), Caddy restart recovery | real Caddy 2.11.7 in a container |
| G8 DB backup/restore | scheduled backup produced, **restored into scratch DB and compared**, migration applied on a restored copy | stubbed script tests + PostgreSQL migration tests |
| G9 Capacity numbers | six limits set from measured capacity; refusal at each limit observed | fakes |
| G10 Monitoring & rollback | each alert in section 6 fired once deliberately; a binary rollback rehearsed | none (no monitoring stack exists) |
| G11 Deploy API placement | `127.0.0.1:5432` reachable from the host only (not from another host, not from a tenant container); Caddy reaches `172.30.0.1:9090` and a tenant container cannot; the four AWID `ufw-before-input` rules are the first four; the firewall verifier still reports `hostInput: true` | netns test with real iptables; static compose/Caddyfile/snippet agreement |

Admission is enabled only when every gate has a dated, recorded pass. Passing the repository test suite is **not** a gate.
