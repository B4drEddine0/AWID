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
| Data Protection key ring (Deploy API): decrypts every tenant's environment variables | `/var/lib/awid-deploy/keys` (`awid-deploy-api`, `0700`) | yes | **lost unless backed up, and then every stored environment is unreadable for good** (see "Environment variable protection") |
| Certificate (Deploy API) | `/var/lib/awid-deploy/cert` | yes | lost unless backed up |
| Tenant image layers | Docker image store (outside every container quota) | yes | re-pulled |

**Consequence for backups:** the database backup holds each deployment's environment variables **encrypted** (`env_vars_json`, and the saved previous copy in
`previous_config_json`), with a key ring that is **not** in the database (section 4, "Environment variable protection"). The dump alone does not reveal them, but a dump together with
the key directory reveals every tenant's secrets, so the two are never kept in the same place. Rows written before this protection existed are rewritten when the Deploy API first starts
with it; **a dump taken before that start still holds them in clear text** and stays as sensitive as it was. A backup is still written `0600` in a `0700` directory and must not leave the host unencrypted.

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

* **`AddActiveNameUniqueness` (2026-11-25): a user can have only one ACTIVE deployment of a name.** It adds the unique partial index `ux_deployments_user_name_active` on `(user_id, name) WHERE stopped_at IS NULL` (deleted deployments keep their rows and do not count; two users may use the same name, because their hostnames are separated by the Runtime Manager, not by this index). **It deletes nothing and rewrites nothing, and it refuses to run if a user already has two active deployments of one name**: the migration raises `Cannot enforce unique active deployment names: ...` (naming up to five of them), PostgreSQL rolls the migration back, and the Deploy API **does not start** until the duplicates are resolved. **Check before staging the release (read-only, on the Deploy database):**
  `SELECT user_id, name, count(*) AS n, string_agg(deployment_id, ', ' ORDER BY created_at) AS ids FROM deployments WHERE stopped_at IS NULL GROUP BY user_id, name HAVING count(*) > 1;` -- no rows means the migration will apply. For each row returned, decide with the owner which deployment stays, and remove the others through the normal delete path (the owner's `awid deploy delete <id>`, or the operator takedown below, by **id**); then take the backup and stage the release. The repository cannot know whether production has such rows: this check has **not** been run against the real database. Until the index exists the Deploy API also refuses a duplicate create itself (409 "Name already in use"); the index is what makes it safe against two requests racing.
* **Environment encryption is not an EF migration**: it needs the key ring, so the Deploy API does it at every start, right after the schema migrations (`EnvironmentEncryptionMigration`): each row whose environment is still clear text (and the environment inside `previous_config_json` of an interrupted update) is rewritten as `dp1:` + the protected value, one row at a time, only if the row is still what was read, and only after the protected value has been read back identical. No other column is touched (no status, revision or timestamp changes). A second start finds nothing to do. It logs how many rows it protected (never a name or a value). A row whose clear text is itself unreadable is logged by deployment id and left as it is (it needs an operator). If the key ring cannot protect, the Deploy API does not start. **Rolling back the binaries after this has run is not free:** the previous release parses `env_vars_json` as JSON and cannot read the protected form: its updates fail, the recovery of a stopped container refuses to start it, and the variable names show as none. Treat the first start of this release as a one-way step for environments: restore the pre-upgrade dump (section 5) if you must go back.

### Upgrading the Deploy VM from 0.1.0 to 0.2.0 (the exact sequence)
Facts read-only on the Deploy VM on **2026-11-25 ~14:00 UTC** (nothing changed): only release `0.1.0` is installed and active (Runtime and Deploy API running since 2026-11-18); the Deploy database has **3 rows, all deleted** (`stopped_at` set, the 2026-11-21 smoke and health tests) and **0 active deployments**, so the duplicate-name query returns nothing and nobody's environment is in use; all 3 rows still hold a clear-text environment (the first start of 0.2.0 encrypts them); the installed `awid-deploy-api.service` is byte-identical to the one of commit `8c7113e` and lacks `ReadWritePaths=` (the 0.2.0 unit needs it); `/var/lib/awid-deploy/keys` exists (`awid-deploy-api`, `0700`, **empty**); **no `awid-db-backup` units are installed**; `/var/lib/docker` has 123 GB free. Re-run the checks that matter (the query, the active count) on the day: they are the gate.

Each step marked **[approval]** changes the VM or the repository and is done only on your explicit go-ahead, one at a time.
1. **Commit, then build (on this machine).** **[approval: commit]** Commit the working tree (Phase A, the entitlement-lookup fix, `VERSION` = `0.2.0`). Then `deploy-vm/package/build-in-docker.sh`; open `manifest.json`: `version` `0.2.0`, `gitWorkingTreeDirty` `"false"`, `gitCommit` the commit. Run `verify-package.sh` on the tarball in a Linux container, and write down the tarball's SHA-256.
2. **Back up the database first.** **[approval]** Install the backup artifacts (section 4: script to `/usr/local/sbin`, the three units, `systemctl enable --now awid-db-backup.timer`), `systemctl start awid-db-backup.service`, and verify the `OK:` line, the `.sha256` and `pg_restore --list` (section 4, "Verify a backup is usable", steps 1-2; the restore into a scratch database is step 3). With 0 active deployments the dump holds nothing a tenant could lose; the backup is still the rollback of the migration and the proof the procedure works before the first tenant exists.
3. **Copy and stage.** **[approval]** `scp` the tarball to the VM, compare the SHA-256 with the one from step 1, `tar -xzf`, `cd awid-deploy-0.2.0-linux-x64`, `sudo install/install-package.sh stage . && sudo install/install-package.sh check --release 0.2.0`. `stage` is expected to finish with **exit 3** ("a unit file differs from the installed one"): that is the new `ReadWritePaths=` line. The old release stays active and nothing is restarted.
4. **Replace the unit.** **[approval]** Keep the old one (`sudo cp -a /etc/systemd/system/awid-deploy-api.service /etc/systemd/system/awid-deploy-api.service.0.1.0`), copy `systemd/awid-deploy-api.service` from the package over it, `sudo systemctl daemon-reload`. Do not restart yet. (Without this line the 0.2.0 Deploy API cannot write its key ring and **does not start**: its self-test fails closed.)
5. **Activate and restart, Runtime first.** **[approval]** `sudo install/install-package.sh activate 0.2.0`, `sudo systemctl restart awid-runtime`, wait for `curl --unix-socket /run/awid-runtime/awid-runtime.sock http://localhost/diagnostics` (firewall verified, capacity `Enforced`; same check as the 0.1.0 start), then `sudo systemctl restart awid-deploy-api`. In `journalctl -u awid-deploy-api` expect, in order: the migration `AddActiveNameUniqueness` applied; `Protected the stored environment of 3 deployment(s) that were saved in the clear.`; no error naming the key ring.
6. **Verify (read-only).** `systemctl is-active awid-runtime awid-deploy-api`; `ls /var/lib/awid-deploy/keys` shows `key-*.xml`; `SELECT count(*) FROM deployments WHERE env_vars_json NOT LIKE 'dp1:%'` is `0`; `SELECT indexname FROM pg_indexes WHERE tablename='deployments'` lists `ux_deployments_user_name_active`; from the Gateway side the deployment list still answers (the Gateway-to-Deploy and Deploy-to-Gateway service tokens did not change).
7. **Back up the key ring at once, apart from the database dump** (section 4, "Environment variable protection"). Until a copy exists off the VM, a lost VM or disk loses every environment variable of every tenant created from now on. Custody and storage are your decision.
8. **Gateway (the Tunnel VM, an operator procedure: this tooling never connects there).** The Deploy API 0.2.0 works with the Gateway that is running now (create, list, delete, usage are unchanged). Restart, operator takedown, the `awid deploy restart` command and the dashboard's restart need the new Gateway image from the same commit: follow `docs/deployment.md`, "Replacing the Gateway image" (inspect, tag the running image for rollback, back up the tunnel database, build under a unique tag, run `migrate` before the Gateway, `up -d --no-deps gateway`). A control-plane migration is pending only if the Gateway running there predates `AddRegistryCredentials`; the procedure checks that with `git diff`.
9. **Real-Runtime verification of the new behaviour** (the smoke-test application, one deployment): create, open its HTTPS URL, **update** (new digest, same id and URL), **update with an image that cannot start** (the previous container must be restored and the deployment still answers), **restart**, **logs**, **operator takedown** and confirm the container, route and network are gone, **delete**. Each is a separate short step.
10. **Roll back** (before any tenant deploys on 0.2.0 this is safe and complete): `sudo install/install-package.sh rollback && sudo systemctl restart awid-runtime awid-deploy-api`, put `awid-deploy-api.service.0.1.0` back and `daemon-reload` first. The migration's index is harmless to 0.1.0. **After a tenant has deployed on 0.2.0, going back to 0.1.0 is not free** (it cannot read protected environments); restore the step-2 dump instead.

**Troubleshooting a Deploy-to-Core failure (the 2026-11-20 incident).** If creating, updating or restarting answers **503 "Access could not be checked"**, the Deploy API could not get an entitlement decision from the Gateway, and its journal says why (`Access of user ... could not be checked with the Core: ...`): `401`/`403` = `Deploy:DeployCoreServiceSecret` (the credential file `/etc/awid/credentials/deploy-core-service-secret`, trailing newline allowed) is not the value whose SHA-256 is the Gateway's `Gateway:DeployServiceTokenSha256`; `404` = the Gateway's internal API is switched off (that digest is empty) or the user does not exist; a redirect = `Deploy:CoreUrl` is wrong. Before this fix the same failure was reported to the user as **403 "Beta access required"**, which is what happened on 2026-11-20 at 23:05 UTC (the Core answered 401, the user had access); creates worked from 2026-11-21 01:01 UTC once the secret matched. A **403 "Beta access required"** now always means the Core answered that the account has no Deploy access.

### Caddy
* Pin the image digest in `caddy.Dockerfile`. The Runtime re-pushes every route at start and every reconcile, so a Caddy restart/upgrade is self-healing within one reconcile interval; during it tenant URLs answer 502/connection refused (no cross-tenant routing is possible: routes are per-host, exact-match).

---

## 4. Database backup (repository artifacts, **not installed**)

* `deploy-vm/awid-db-backup.sh` — `pg_dump --format=custom` from the Postgres container, **read back with `pg_restore --list`**, atomic rename, `0600`/`0700`, `.sha256`, prune only after a new verified backup exists.
* `deploy-vm/awid-db-backup.{service,timer}` + `awid-db-backup-failed.service` — daily 03:30 (+≤10 min jitter), `Persistent=true`, failure writes a **CRITICAL** journal entry tagged `awid-db-backup-ALERT`.
* Install **[LIVE]**: copy the script to `/usr/local/sbin/awid-db-backup.sh` (root, `0755`), units to `/etc/systemd/system/`, `systemctl enable --now awid-db-backup.timer`. Defaults: directory `/var/backups/awid-deploy`, keep 14.
* **A backup is as sensitive as every tenant's secrets.** The `deployments` table stores each tenant's environment variables encrypted (`env_vars_json`, and, while an update is running, the previous ones in `previous_config_json`; see "Environment variable protection" below), so a dump taken after the first start of the encrypting release does not reveal them without the key ring; a dump taken **before** it holds them in clear text. The dump still lists every tenant's deployments, images and owners. The on-VM copy is protected only by file permissions (`0600`, directory `0700`, root). **Encryption is therefore a requirement for every copy that leaves the VM** (storage account, laptop, another host, a ticket, an e-mail): encrypt it with a key that is **not** stored on the VM or next to the backup (public-key encryption to a recipient whose private key is kept elsewhere, or storage-side encryption with a customer-managed key plus a container that is not public), and never commit one to Git. Delete a restored scratch database (`DROP DATABASE awid_restore_check`) as soon as it has been checked. The off-host copy and its key management are not provided by the repository and remain an operator decision; until they exist, a lost VM or disk loses the database.
* **Install order matters for a release:** the script and units are installed by hand (above), the release package does not carry them, and the timer must exist and a first backup must have been **verified (below) before** the release that carries a migration is staged. `systemctl start awid-db-backup.service` in the release procedure fails if it was never installed.
* **Verify a backup is usable (do this once after installing, and for the pre-release backup):**
  1. `journalctl -u awid-db-backup.service -n 5 --no-pager` shows the `OK:` line; `ls -l /var/backups/awid-deploy` shows a `.dump` of plausible size and its `.sha256`, mode `0600`.
  2. `cd /var/backups/awid-deploy && sha256sum -c <stamp>.dump.sha256` prints `OK`.
  3. Restore into a scratch database (section 5, step 3) and compare it with the live database using the same query on both: `SELECT count(*), max(created_at), md5(string_agg(deployment_id || ':' || name || ':' || status || ':' || coalesce(env_vars_json, ''), ',' ORDER BY deployment_id)) FROM deployments;` The three values must be equal (the md5 reveals nothing about the values; equality is the point). Rows created or deleted since the dump will make the count differ: take the live figure immediately after the backup, with the Deploy API quiet.
  4. For a release that carries a migration, apply the new release's migration to that scratch database before touching production, and confirm the same query still returns the same count: the Deploy API applies it at start, so the first time it runs against real data must not be production.
* **Tested:** script behaviour against a stub `docker` (atomicity, verification failure, permissions, pruning, input validation, units); and, on 2026-11-24 against a throw-away PostgreSQL 18 container on a developer machine, the real script producing a dump and checksum, the restore into a scratch database with identical rows, and the new migration applied to the restored copy (both directions). **Not tested:** anything on the Deploy VM itself (systemd timer firing, the production container and role names, free disk), an off-host copy, and encrypted copies — gate G8 stays open until the first verified backup exists on the VM.

### Environment variable protection (the key ring) **[LIVE]**
* **What is protected.** Each deployment's environment variables (the tenants' secrets) are stored as `dp1:` followed by an ASP.NET Core Data Protection payload (the framework's authenticated encryption, purpose `Awid.Deploy.DeploymentEnvironment.v1`; never change the purpose, it is part of the key derivation). The same goes for the environment inside the saved previous configuration. They are opened only to start or replace a container and to list the variable **names** for the API (never the values: no endpoint returns one).
* **Where the key is.** `/var/lib/awid-deploy/keys` (`Deploy:KeyDirectory`): `awid-deploy-api:awid-deploy-api`, `0700` (`deploy-vm/awid-deploy.tmpfiles.conf`), files `key-<guid>.xml` (created under the unit's `UMask=0077`, so `0600`; not yet verified on the VM). The unit lists exactly this directory under `ReadWritePaths=` (the service writes nothing else). Data Protection starts a new key about every 90 days and **keeps the old ones, because old values need them: never delete, edit or "tidy" a key file.** The key files are not themselves encrypted (no certificate or Key Vault wrap is configured): this protects the **database, its dumps and every copy of them**, not an attacker who can read the Deploy API's directory or is root on the VM.
* **At start** the Deploy API round-trips a random value through the key ring (`SelfTest`). If the directory is missing, not writable or unusable it **does not start** and says so in the journal ("the key ring ... is the key ring writable?"). Then the schema migrations and the rewrite of old clear-text rows run (section 3).
* **Fail closed.** A request that has to **protect** a new environment and cannot (create, or an update that gives one) answers 500 "Environment unavailable" and stores nothing, never clear text. A request or recovery that has to **open** a stored environment and cannot (an update that keeps it, a restart, the recovery of a stopped container) is refused or skipped: **a container is never started with missing variables**, and the running one is left alone. The variable names of such a deployment are reported as unknown, not as none. The tenant's way out is an update that gives the complete environment, which replaces the unreadable one.
* **Back it up, separately from the database.** The key ring is as important as the database for environments: without it every stored environment is unreadable **permanently** (the platform cannot recover them; tenants must enter them again). Copy the directory (`tar -C /var/lib/awid-deploy -cf keys.tar keys`) after the first start of this release and again whenever a new `key-*.xml` appears (about every 90 days), encrypt the copy to a recipient whose private key is not on the VM, and store it **somewhere other than the database dumps**: whoever holds both holds every secret. The repository installs no job for this and chooses no storage: it is an operator decision (production-readiness report, decision 4).
* **Restore it** before the Deploy API starts against a restored database: stop the Deploy API, restore `keys/` with the same owner and modes (`0700` directory, `0600` files), start it, then check through the Gateway that `GET /api/deploy/deployments` reports a non-null `envVarNames` for the deployments you expect (null means that one's environment cannot be opened with this key ring). A key ring from a **different** installation cannot open these values: the start succeeds, the names are null.
* **Tested** (repository): the protector (round trip, legacy clear text, tampering, a different key ring, a key ring in a directory that survives a restart and a directory that does not exist or cannot be written), the start-up rewrite against PostgreSQL 18 in a throw-away container (legacy, interrupted-update, deleted and already-protected rows; idempotent; fail closed; a row changed during the run is not overwritten), and the API behaviour with a working and with a failing key ring. **Not tested:** anything on the Deploy VM (the unit's `ReadWritePaths=`, the real permissions, a backup and restore of the directory), and a key rotation boundary (Data Protection's own behaviour).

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
4. **Restore the Data Protection key ring (`/var/lib/awid-deploy/keys`) before the first start of the Deploy API**, from the copy described in "Environment variable protection". The database does not contain it, and without it every restored environment is unreadable: the Deploy API starts, but no tenant deployment can be restarted or recovered (container recovery skips what it cannot open) until its owner updates it with a new environment. Sessions and antiforgery tokens do not depend on it.

### Taking a deployment down (operator action)
For abuse, a legal request or a runaway tenant. Authenticated as the **gateway operator** (the same bearer token as the other `/api/operator/...` endpoints, `Gateway:OperatorTokenSha256`; without one configured the endpoint answers 404). A user's session or CLI token is not accepted, and the Deploy API refuses the request unless it carries the Gateway's service token **and** the `X-Awid-Operator: takedown` marker, which the user-facing proxy never forwards.

```
curl -sS -X DELETE -H "Authorization: Bearer $OPERATOR_TOKEN" -H "X-Awid-Csrf: 1" \
     "https://<gateway>/api/operator/deployments/<deployment-id-or-name>"
```
* Find the id first (there is no operator list endpoint): on the Deploy database, `SELECT deployment_id, user_id, name, status FROM deployments WHERE stopped_at IS NULL AND name = '<name>';`. A **name** is accepted only if exactly one active deployment has it (names are per user): several answer 409 with their ids; use an id.
* It is the user's own delete with the same durable mechanism, for anybody's deployment: the intent is recorded first (the deployment stops being wanted, so recovery, reconciliation and updates cannot bring it back; an update or restart sent afterwards is refused with 409), then the Runtime Manager is asked to stop the container and remove it, its route and its network. The answer says what is **known**:
  * `200 {"status":"removed"}` -- the Runtime Manager confirmed the removal **and** no longer reports the deployment.
  * `202 {"status":"deleting"}` -- not confirmed yet (the Runtime Manager did not answer, or its answer could not be checked). The deletion is recorded and retried by the Deploy API; **repeat the same request to ask again** (it is safe and idempotent), or look at the status.
  * `502 {"status":"still_present"}` -- confirmed, but the Runtime Manager still reports the deployment. It is no longer wanted and the orphan sweep removes it; repeat the request to check.
  * `404` unknown; `409` ambiguous name; `400` not an id or a name; `503` the Deploy API could not be reached (nothing was done); `504` no answer in time (the request may be running; repeat it).
* **Audited** for the deployment's owner as `deploy.operator_removed` with the detail `<name> <removed|deleting|still_present>` (it appears in that user's audit trail, not in a separate operator trail), and written to the Gateway and Deploy API logs with the target and the owner.
* It does **not** suspend the user, revoke their subscription (`DELETE /api/operator/subscriptions/{id}` does that), delete their other deployments, or remove the image from the registry: they can create a deployment again. Taking one down is not reversible by the platform.
* **Tested** against a Deploy API on fakes and a real Gateway (authentication, the marker, ownership, ambiguity, 200/202/502, a takedown during an update, nothing can restart it). **Not tested:** against the real Runtime Manager and Docker on the Deploy VM (the stop and remove path is the one the user's delete already uses).

### Restarting a deployment
Not an operator procedure but the supported way to start one again: `awid deploy restart [<id>]` or the dashboard's "Restart deployment" replaces the container with a new one from the **same** image, limits and environment, with the update machinery's guarantees (one change at a time per deployment, the previous container restored if the new one cannot start, recovery after a Deploy API crash, a lost answer is never sent again). It shares the update rate limit (5 per minute per user) and the update timeout.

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
