# AWID Deploy — Production-Readiness Report (end of M1 Stage 1.5, repository-only)

> **Dated report (2026-11-17).** A snapshot of the repository at the end of that stage. Later work, including what has since been carried out on the Deploy VM, is recorded in [deploy-operations.md](deploy-operations.md).

Date: 2026-11-17. Scope: everything done in the repository during M1 Stages 1 to 1.5. **Nothing was installed, deployed or committed; no VM, Azure resource or credential was touched;
the Tunnel VM was never contacted.**

## Verdict

**AWID Deploy is NOT production-ready and tenant admission must stay disabled.** The repository now contains the mechanisms and the evidence a fake/isolated-container environment can give;
none of the ten live gates (section 4) has been run on the Deploy VM. "Tests pass" is not a gate.

## 1. What the repository evidence covers (verified in this session)

| Check | Result |
|---|---|
| Complete isolated suite (Linux SDK container: real Caddy 2.11.7, real ufw files, privileged netns traffic tests, real PostgreSQL, real Kestrel on a Unix socket) | **1879 passed, 0 failed, 0 skipped** |
| Mutation set Stage 1.2 (`mutation12`) | 48/48 killed |
| Mutation set Stage 1.3 (`mutation13`) | 60/60 result lines killed |
| Mutation set Stage 1.4 (`mutation14`) | 20/22 killed; the two others are documented non-defects: one mutant does not compile (the guarded check is covered by the format-validation tests), one is a sweep-ordering mutant that is equivalent in behaviour |
| Mutation set Stage 1.5 (`mutation15`, 44 mutants: adoption, recovery, image storage, pull scope, backup script) | 43/44 killed; the survivor is **equivalent** (adoption's "not stopping" check duplicates an earlier branch of the reconciler that already returns) |
| Mutation testing found real defects/gaps this stage | a masked image-removal path (the fake engine hid a missing own check), a race between collection and a concurrent pull (fixed with a pull scope), a partial-dump case, a zero-interval spin |
| M0 rule files | byte-identical (sha256 d4343e7f…d4beb / 69fa6641…d8918); M0 units and `m0-install-rules.sh` unchanged |
| HEAD / commits | still `c7c89f2`; nothing committed or pushed |

Not covered by any of the above: real Docker 29, real ACR, real systemd, real XFS quota, real Azure networking, real Let's Encrypt, real crash (kill -9 / reboot) behaviour, real monitoring.

## 2. What changed (Stages 1.4 and 1.5)

* CLI bearer authentication at the Gateway deploy proxy (header governs, throttled, server-derived identity, CSRF kept) — the CLI deploy commands could not work against a real Gateway before.
* Durable orphan cleanup: Runtime `GET /deployments`, Deploy sweep (unknown deployments are logged, never auto-removed).
* Crash/restart recovery: Runtime adopts running containers from labels; Deploy restarts DB-wanted stopped deployments (bounded, 503/409 not counted, delete re-asserted).
* Image storage: per-image and total limits, conservative tenant-only garbage collector with retention, pull grace, in-flight-pull guard, never-forced removal.
* `GET /diagnostics`; verified database backup script and units (installed and verified on the Deploy VM 2026-11-25); `docs/deploy-operations.md` (install order, upgrade, rollback, restore, DR, monitoring, Caddy/certificates, capacity sizing, gates).

## 3. Prioritised remaining risks

**Blockers (admission cannot start until closed):** all gates G1–G10 below.

**High**
1. **R-ENV** — tenant environment variables were stored in plain text in the Deploy database (`EnvVarsJson`) and therefore in every backup. **Mitigated in the repository (2026-11-25, not yet released or deployed):** they are encrypted at rest with a Data Protection key ring in a host directory (`/var/lib/awid-deploy/keys`), and old rows are rewritten at the first start. Open: the key ring's backup and custody (separate from the database dumps), whether to wrap it with a Key Vault key, and that dumps taken before the first start still hold clear text (see section 5 and `docs/deploy-operations.md`, "Environment variable protection").
2. **R-SUPPLY** — images are digest-pinned and namespace-restricted per owner, but there is no signature verification and no vulnerability scanning; the Runtime pulls with one shared registry credential.
3. **R-DR** — a restored backup resurrects deployments deleted after it was taken (the DB is the authority for "wanted"); no off-host backup exists; the Data Protection key ring is not backed up.
4. **R-MON** — no monitoring stack: only journal signals and `/diagnostics`; no metrics, log shipping, external probe or disk alert.
5. **R-TOKEN** — CLI access tokens are unscoped (90-day lifetime); a leaked token can create/delete that user's deployments until revoked.
6. **R-CAP** — no capacity numbers exist (by design); until the operator measures the VM and sets all six limits, Enforced mode admits nobody.

**Medium**
7. Runtime registry (health history, 30-minute deletion memory, reservations) is in memory; after a Runtime restart the late-start protection relies on the Deploy DB re-assertion (tested) rather than the memory.
8. After a VM reboot tenants have no restart policy; recovery depends on the Deploy API reconcile loop restarting them sequentially (bounded, but a slow pull stalls the pass; no concurrency limit tuning exists).
9. Image size is known only after the pull: one start can transiently exceed the image budget by one image (headroom required on the disk).
10. `docker logs` retrieval needs the Docker CLI where the Runtime runs (Stage 2 check); `bip 172.17.0.1/16` is in `docker-daemon.json` but must not be applied without a live overlap assessment and separate approval.
11. `RuntimeOptions.ReconcileInterval`/other intervals have no zero/negative guard (only the new image-collection interval has).

## 4. Mandatory live gates (Deploy VM only; each needs separate approval; full procedures in `docs/deploy-operations.md` sections 2 and 9)

| Gate | Pass criterion |
|---|---|
| G1 Docker 29 | version, overlay2 (snapshotter off), memory/CPU/pids enforced (OOM kill, fork-bomb contained) |
| G2 Image storage & GC | largest allowed image pulled, budget reached → refusal; GC removes only unused tenant images; disk accounting matches `/diagnostics` |
| G3 ACR via systemd credential | digest pull works through the Runtime; credential absent from env, ps, journal, inspect; bad credential fails the start |
| G4 XFS quota | write beyond `DiskMb` fails (ENOSPC) for that tenant only |
| G5 Firewall & isolation | M0 intact; tenant↔tenant, tenant→host, IMDS/private/SMTP blocked; verifier fails closed; boot order |
| G6 Crash recovery | kill -9 Runtime with N tenants → all adopted, none duplicated; Deploy API killed mid-create/delete → converges; Docker restart; VM reboot |
| G7 Caddy & TLS | per-tenant routing, cross-host isolation, wildcard issuance/renewal (staging CA first), Caddy restart |
| G8 DB backup/restore | scheduled backup, **restored into a scratch DB and compared**, migration applied on the restored copy |
| G9 Capacity | six limits from measured capacity; a refusal at each limit observed |
| G10 Monitoring & rollback | each alert fired once on purpose; a binary rollback rehearsed |

## 5. Decisions needed from the user (not guessed)

1. **Image-storage numbers and cost:** `MaxImageSizeMb`, `MaxTotalImageStorageMb`, `ImageRetention` — they set the disk size you pay for. Alternatives: (a) small shared budget + aggressive GC (cheapest, more re-pulls), (b) budget = N × typical image, 24 h retention (default mechanism), (c) dedicated image disk.
2. **Capacity limits** (tenants, memory, CPU, disk) after sizing the VM.
3. **BusyBox digest** for the quota self-test (operator pre-pulls an official digest; none invented).
4. **Env-var protection:** (a) encrypt `EnvVarsJson` with a key from systemd credentials/Key Vault (recommended; needs key backup/rotation design) -- **implemented in the repository on 2026-11-25 as option (a) with the key ring in a host directory and no Key Vault wrap; what remains to decide is the key ring's off-host backup and custody and whether to add the Key Vault wrap**, (b) pass secrets via a secret store reference instead of values, (c) accept and document the risk (not recommended).
5. **Supply chain:** (a) ACR content trust/Notation signature verification before pull, (b) Defender/Trivy scan gate at push, (c) digest pinning only (current).
6. **Token scopes** for CLI tokens (deploy-only scope vs unscoped).
7. **Off-host backup target** and encryption/key custody; whether to automate the post-restore "mark deleted" reconciliation.
8. **`bip` overlap assessment** approval (live read-only network inspection of the Deploy VM).
9. **Monitoring destination** (Azure Monitor, Prometheus, other) for the alerts in `docs/deploy-operations.md` section 6.

## 6. Interactions reviewed across stages (and what that review found)

* Adoption × durable delete × recovery: a deployment deleted in the database is never revived by adoption (running only, not stopping, not recently deleted) or by recovery (re-asserted after start); tested together.
* Capacity × restart × recovery: restarts hold a reservation; Docker is the source of truth after a restart; recovery refusals (503/409) are not counted as failures.
* Image GC × start/restart × pull: **found and fixed** an unguarded window between a pull finishing and its verification (a concurrent start's collection could remove the new image); a pull scope now blocks collection while any pull is in flight. A refused restart (store full) happens before the old container is removed, so the running deployment is not taken down.
* Exposure gate × teardown × adoption: teardown never gated; adoption exposes nothing; routes are re-pushed only with a healthy verdict.
* Backup × restore × recovery: documented consequence (resurrection) — not fixable in code without a deletion log outside the database.

## 7. Update: packaging and installation (repository only)

The blocker "no build or install path for the Runtime Manager and the Deploy API" is removed in the repository: `deploy-vm/package/{build-package,build-in-docker,verify-package,install-package}.sh`, `deploy-vm/awid-deploy-api.service`,
`deploy-vm/deploy-api.env.example`, and `Awid.Deploy/SystemdCredentials.cs` (the Deploy API's two secrets are systemd credentials). See `docs/deploy-packaging.md`. Still open and **not** decided in the repository: the network placement of the
Deploy API on the host (listen address, how it reaches PostgreSQL, the Caddy route to it, the UFW rule), which are infrastructure changes needing separate approval; and the unverified-on-a-real-host items listed in `docs/deploy-packaging.md` section 8.

## 8. Update: Deploy API network placement (repository only)

Decided and implemented in the repository: Deploy API on `172.30.0.1:9090` (host service), Caddy fixed at `172.30.0.2` and the only allowed client, PostgreSQL published on `127.0.0.1:5432` only, tenants blocked by the existing host-input
tenant block that stays first; package version `0.1.0`; build image pinned by verified digest. See `docs/deploy-packaging.md` section 5 for the topology, the proof (real packets through a real iptables) and the remaining live gates
(Docker 29 loopback publication, Caddy-to-listener, tenant timeout), now G11 in `docs/deploy-operations.md`. No blocker was found in the existing firewall architecture; the M0 files are byte-identical.

## 9. Update: registry credential issuer (repository only)

The Gateway can issue short-lived, namespace-confined push credentials (`docs/registry-operations.md`). It is **off by default** and nothing here changes the Deploy VM, which keeps only its pull credential. Verified in the repository: the issuance, janitor, operator controls, CLI and dashboard card, against a strict fake Azure and, for the CLI's isolation mechanism, a real authenticating registry. **Not verified against real Azure** (operator drills, runbook section 9).

**Gates before `REGISTRY_ENABLED=true` in production** (each needs the operator, and its own approval):

1. The managed identity, its custom role at registry scope only, and its attachment to the Tunnel VM only; the Deploy VM verified to have no registry-management identity.
2. The IMDS firewall rule (`deploy/imds-isolation/`) installed and verified **before** the identity is attached, and `cap_drop: [NET_RAW]` on Caddy.
3. The registry kept in the legacy role-assignment mode (the pull service principal's `AcrPull` is not honored in `rbac-abac` mode).
4. The database migration applied (`registry_credentials`, `registry_settings`).
5. The kill-switch, pause and alert drills passed, and the unverified Azure behaviors in runbook section 9 measured (token revocation latency, role sufficiency, concurrency, expiry enforcement).
6. Storage alerts (60 % and 90 % of 10 GiB) and a budget created and test-fired.
7. The CLI push verified on Windows, macOS and Linux.

**Accepted risks:** a compromised Gateway can mint credentials for any namespace; no per-user byte cap while users push directly; the lifetime of an already-issued bearer token after revocation is undocumented by Microsoft; account deletion (not yet a feature) must revoke registry credentials first. The free preview stays disabled until the runbook's free-preview gate (section 10) is met.
