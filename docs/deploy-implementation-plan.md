# AWID Deploy — End-to-End Implementation Plan

> **Historical implementation plan (2026-11-11).** Written before the work was done; the status line below describes the plan, not the platform. For what exists now read [architecture.md](architecture.md), [deploy-operations.md](deploy-operations.md) and the [changelog](../CHANGELOG.md).

**Date:** 2026-11-11
**Status:** Plan — no code changes, no infrastructure provisioned
**Reference:** `docs/deploy-architecture.md` (architecture proposal, revised 2026-11-11)

---

## Table of Contents

1. [Current State](#1-current-state)
2. [Target State](#2-target-state)
3. [Repository Change Map](#3-repository-change-map)
4. [Milestone Dependency Diagram](#4-milestone-dependency-diagram)
5. [Milestones](#5-milestones)
   - [M0: Deploy VM and Infrastructure Foundation](#m0-deploy-vm-and-infrastructure-foundation)
   - [M1: Core Private API](#m1-core-private-api)
   - [M2: Runtime Manager](#m2-runtime-manager)
   - [M3: Deploy API](#m3-deploy-api)
   - [M4: CLI Deploy Commands](#m4-cli-deploy-commands)
   - [M5: Dashboard Integration](#m5-dashboard-integration)
   - [M6: Private Beta Hardening](#m6-private-beta-hardening)
   - [M7: Billing and Subscriptions](#m7-billing-and-subscriptions)
   - [M8: Public Launch Hardening](#m8-public-launch-hardening)
6. [Testing and Acceptance Matrix](#6-testing-and-acceptance-matrix)
7. [Production-Readiness Checklist](#7-production-readiness-checklist)
8. [Unresolved Decisions and Blockers](#8-unresolved-decisions-and-blockers)

---

## 1. Current State

The AWID repository contains a complete tunneling platform:

| Component | Location | Status |
|-----------|----------|--------|
| **Gateway** | `Awid.Gateway/` | Production. Handles tunnel routing, control-plane API (27 endpoints), dashboard hosting, security headers, rate limiting. |
| **Control Plane** | `Awid.ControlPlane/` | Production. 10 entities: User, UserSession, AccessToken, DeviceAuthorization, Project, ReservedSubdomain, UsageDaily, AuditEvent, PasswordResetToken, EmailVerificationToken. 8 services. |
| **CLI** | `Awid.Cli/` | Production. Commands: `http`, `login`, `logout`, `status`, `config`, `version`. Device-code login. Cross-platform credential store. |
| **Dashboard** | `dashboard/` | Production. React 19 + TypeScript 7 + Vite 8 + React Router 7. Pages: Overview, Tunnels, Projects, Tokens, Usage, Account. Custom CSS design system (plum-night/warm-sand themes). |
| **Contracts** | `Awid.Contracts/` | Shared tunnel protocol types, `SubdomainName` validation. |
| **Tests** | `Awid.Tests/` | ~6,500 lines. In-process integration tests with real PostgreSQL, GatewayHost/ControlPlaneHost harnesses, FakeEmailSender. |
| **Deploy config** | `deploy/` | Docker Compose (Caddy + Gateway + PostgreSQL), Caddyfile with Cloudflare DNS-01, staging variant. |
| **CI/CD** | `.github/workflows/` | 4 workflows: `ci.yml` (build+test+deployment-validate), `release.yml` (5-platform build), `publish-release.yml` (Azure Blob via OIDC), `oidc-preflight.yml`. |
| **Release tool** | `Awid.Release/` | Atomic publish to Azure Blob Storage with `latest.json`. |

**What does NOT exist:**

- No Deploy API, Runtime Manager, or container orchestration.
- No billing, subscriptions, or payment integration.
- No `awid.tech` DNS records or Deploy VM.
- No `awid deploy` CLI commands.
- No Deployments page in the dashboard.
- No service-to-service authentication between services.
- No container registry integration.

**Key technical facts from the codebase:**

| Fact | Detail |
|------|--------|
| Target framework | `net10.0` (all projects) |
| Solution format | `Awid.slnx` (7 projects) |
| Database | PostgreSQL 18, EF Core, snake_case naming (`EFCore.NamingConventions`) |
| Migrations | Bundled as self-contained `efbundle` binary; manual in production, auto in dev |
| Authentication | Cookie-based sessions (dashboard), `mt_`-prefixed access tokens (CLI), SHA-256 verified |
| Data Protection | `PersistKeysToDbContext`, app name frozen at `"MyTunnel"` (backward compat) |
| Cookie scheme | `"mytunnel"` (frozen for backward compat) |
| Email | Azure Communication Services (prod), DevEmailSender (dev), DisabledEmailSender (opt-out) |
| Usage tracking | `UsageAggregator` background service → `UsageDaily` upserts, `RetentionWorker` cleanup |
| Rate limiting | Sliding window + IPv6 /64 bucketing (`GatewayApplication.PerIp`) |
| Operator pattern | SHA-256 digest in config, raw token as `Authorization: Bearer`, `FixedTimeEquals` comparison |
| CLI config | `%APPDATA%\AWID\config.json` (Windows), `~/.config/awid/` (POSIX), DPAPI credential store on Windows |
| Dashboard build | Vite → `dist/`, served by Gateway via `UseStaticFiles` + SPA fallback |
| Frontend auth | `GET /api/me` on mount, `__Host-mytunnel` cookie, `X-Awid-Csrf` header on mutations |

---

## 2. Target State

AWID as a unified developer platform with two products:

```
┌─────────────────────────────────────────────────────┐
│                  AWID Platform                       │
│                                                      │
│  One account ─ One dashboard ─ One CLI ─ One billing │
│                                                      │
│  ┌──────────────────┐  ┌──────────────────────────┐ │
│  │   AWID Tunnel     │  │     AWID Deploy           │ │
│  │   *.awid.dev      │  │     *.awid.tech           │ │
│  │   Existing VPS    │  │     Separate VM            │ │
│  │   No changes      │  │     New implementation     │ │
│  └──────────────────┘  └──────────────────────────┘ │
└─────────────────────────────────────────────────────┘
```

---

## 3. Repository Change Map

### Existing projects — extended

| Project | Changes |
|---------|---------|
| `Awid.Gateway/` | Add `/api/internal/*` private endpoints (token validation, entitlements, usage). Add `ServiceTokenAuth` middleware. Add Deploy operator endpoints. |
| `Awid.ControlPlane/` | Add billing entities: `Subscription`, `SubscriptionItem` (persisted), `BetaEntitlement` (M1, private beta). Add `BillingService`, `EntitlementService`. `ProductEntitlement` is computed at query time, not persisted. Extend `UsageDaily` with Deploy metrics. Add EF Core migration(s). |
| `Awid.Contracts/` | Add `DeploymentName` validation (reuse `SubdomainName` pattern). Add shared Deploy DTOs if needed by both CLI and API. |
| `Awid.Cli/` | Add `deploy` command group: `init`, `push`, `status`, `logs`, `stop`, `delete`, `env`, `list`. Add `Awid.Cli/Deploy/` directory. |
| `Awid.Tests/` | Add `Deploy/` test directory. Extend CI with Deploy integration tests. |
| `dashboard/` | Add Deployments page, deployment detail, environment variables UI, deploy-specific usage. Extend navigation and routes. |
| `.github/workflows/ci.yml` | Extend to build and test `Awid.Deploy` and `Awid.Runtime` projects. |
| `deploy/` | No changes to existing Tunnel VPS stack. |

### New projects — created

| Project | Type | Location | Responsibility |
|---------|------|----------|----------------|
| `Awid.Deploy` | ASP.NET Core Web | `Awid.Deploy/` | Deploy API: deployment CRUD, push flow, log relay, auth caching. Runs as unprivileged container on Deploy VM. |
| `Awid.Runtime` | .NET Console / systemd | `Awid.Runtime/` | Runtime Manager: Docker lifecycle, health checks, Caddy admin API, network management. Runs as host process on Deploy VM. |
| `Awid.Deploy.Data` | Library (optional — could be inside `Awid.Deploy`) | `Awid.Deploy/Data/` | Deploy database entities, `DeployDbContext`, migrations. |

### New directories — created

| Directory | Contents |
|-----------|----------|
| `deploy-vm/` | Deploy VM Docker Compose stack, Caddyfile, systemd unit, iptables setup script, backup scripts. |
| `Awid.Cli/Deploy/` | CLI deploy command implementations, Dockerfile templates, project detection. |
| `dashboard/src/pages/Deployments/` | Deployment list and detail pages. |

### Files untouched

| Component | Why |
|-----------|-----|
| `deploy/docker-compose.yml` | Tunnel VPS stack is unchanged. |
| `deploy/Caddyfile` | Tunnel routing is unchanged. |
| `Awid.LocalServer/` | Test utility; unchanged. |
| `Awid.Release/` | CLI release pipeline; unchanged. |
| `Awid.Gateway/Tunnels/` | All tunnel source files; unchanged. |

---

## 4. Milestone Dependency Diagram

```mermaid
flowchart TB
    M0["M0: Deploy VM &<br/>Infrastructure"]
    M1["M1: Core Private API"]
    M2["M2: Runtime Manager"]
    M3["M3: Deploy API"]
    M4["M4: CLI Deploy Commands"]
    M5["M5: Dashboard Integration"]
    M6["M6: Private Beta<br/>Hardening"]
    M7["M7: Billing &<br/>Subscriptions"]
    M8["M8: Public Launch<br/>Hardening"]

    M0 --> M2
    M1 --> M3
    M2 --> M3
    M3 --> M4
    M3 --> M5
    M4 --> M6
    M5 --> M6
    M6 --> M7
    M6 --> M8
    M7 --> M8

    style M0 fill:#e8f5e9
    style M1 fill:#e8f5e9
    style M6 fill:#fff3e0
    style M8 fill:#ffebee
```

**Parallelism:**

- **M0 and M1 can run in parallel.** M0 is infrastructure; M1 is Gateway code.
- **M4 and M5 can run in parallel** after M3 is complete.
- **M7 and M8 can overlap partially** after M6. M8's preparatory security work (gVisor installation, Trivy integration, egress controls) can begin in parallel with M7. However, the **public-launch gate** requires both M7 and M8 to be complete — billing must be enforced and security review must pass before any untrusted public user is admitted. The `M7 --> M8` edge in the diagram represents this: M8's final acceptance (public launch) depends on M7's completion.
- Everything else is sequential.

---

## 5. Milestones

---

### M0: Deploy VM and Infrastructure Foundation

**Objective:** Provision the Deploy VM, install Docker, configure networking, set up the base service stack (Caddy, PostgreSQL), and validate the infrastructure before any application code runs on it.

**Dependencies:** None (can start immediately).

**Repository changes:**

| Path | Change |
|------|--------|
| `deploy-vm/docker-compose.yml` | New: Caddy + PostgreSQL containers for Deploy VM |
| `deploy-vm/Caddyfile` | New: `*.awid.tech` wildcard TLS, `deploy.awid.tech` → Deploy API |
| `deploy-vm/caddy.Dockerfile` | New: Caddy 2.11.7 + Cloudflare DNS plugin (same pattern as `deploy/caddy.Dockerfile`) |
| `deploy-vm/iptables-setup.sh` | New: idempotent loader/installer for the `DOCKER-USER` rules (`install`, `apply`, `check`, `print`) |
| `deploy-vm/firewall/docker-user.v4.rules`, `docker-user.v6.rules` | New: the IPv4 and IPv6 `DOCKER-USER` rules in `iptables-restore` format (order pinned by tests) |
| `deploy-vm/awid-docker-firewall-preload.service` | New: systemd unit ordered `Before=docker.service` that loads the rules at boot before Docker restores any container |
| `deploy-vm/awid-docker-firewall.service` | New: systemd unit that re-applies the rules after Docker is up (wanted by `docker.service`); `awid-runtime.service` requires it |
| `deploy-vm/awid-docker-service-dropin.conf` | New: `docker.service` drop-in whose `ExecStartPost` re-triggers the firewall unit after dockerd is ready, on every start path including crash auto-restart |
| `deploy-vm/docker-daemon.json` | New: Docker daemon config (log rotation, tenant address pool `172.31.0.0/16`); single source of truth for `/etc/docker/daemon.json` |
| `deploy-vm/awid-deploy.tmpfiles.conf` | New: creates `/run/caddy` (`root:awid-runtime`, `2750`) for the Caddy admin socket at every boot |
| `Awid.Tests/Deploy/DeployVmConfigTests.cs` | New: static tests of the M0 artefacts (rule order, address plan, admin socket, units, compose, Caddyfile) |
| `deploy-vm/m0-install-rules.sh`, `Awid.Tests/Deploy/InstallRulesScriptTests.cs` | New: controlled, hash-pinned, atomic-per-family install of the two rule files with backup, rollback generated from the live chains, post-install verification and automatic rollback; never restarts Docker or services |
| M1 Stage 1 (repository only; nothing installed or deployed): `Awid.Runtime/TenantNaming.cs`, `RequestValidator.cs`, `NetworkManager.cs`, `ContainerManager.cs`, `CaddyClient.cs`, `FirewallVerifier.cs`, `FirewallStatus.cs`, `SocketApi.cs`, `RuntimeOptions.cs`, `Program.cs` | Tenant bridge naming (`deploy-<8 hex>`, the contract with the firewall), ICC left enabled, IPv6 disabled and enforced, Caddy attach/detach/recovery, strict teardown and partial-failure clean-up, validated IDs/names/ports, Caddy routes by `@id` through `/id/<id>` (the old code serialised `id`, which a real Caddy rejects), hostname-takeover check, firewall gate that reads a root-written status (no `CAP_NET_ADMIN`), socket path `/run/awid-runtime/awid-runtime.sock`. Resolves M2 conflicts 1-5 in the repository |
| M1 Stage 1: `deploy-vm/awid-firewall-verify.sh`, `awid-firewall-verify.service`, `awid-firewall-verify.timer`, `awid-deploy.tmpfiles.conf`, `awid-runtime.service`, `Caddyfile` | Root-owned oneshot + timer writing an atomic, timestamped, hash-bound, boot-bound status that is invalidated first and on failure; `/run/awid-runtime` socket directory; the Caddyfile names its HTTPS server `deploy` |
| M1 Stage 1: `deploy-vm/ufw/before.rules.awid`, `before6.rules.awid`, `deploy-vm/tests/host-input-netns-test.sh` | Host-input protection for tenant bridges (reply-only accept + drop, IPv4 and IPv6); real-traffic test in throw-away namespaces. **Not installed** (runbook sections 13 and 14) |
| M1 Stage 1 tests: `Awid.Tests/Runtime/{FakeDocker,TenantNamingTests,RequestValidatorTests,NetworkManagerTests,ContainerManagerTests,CaddyClientTests,FirewallStatusTests}.cs`, `Awid.Tests/Deploy/{FirewallVerifyScriptTests,HostInputPolicyTests,CaddyBoundaryTests}.cs`, additions to `DockerUserPolicySimulationTests` and `DeployVmConfigTests` | Bridge naming and collisions, network attachment, teardown, partial failures, stale networks, Caddy recovery, IPv6 enforcement, firewall status (atomic/stale/hash/boot), host-input matrix IPv4 and IPv6, the Caddy access boundary. `docker-user.v4/v6.rules` are pinned byte-for-byte |
| M1 Stage 1.1 (repository only; security-review fixes): `Awid.Runtime/{KeyedLocks,DeploymentService,RuntimeReconciler,FirewallMonitor,SocketApiEndpoints,RuntimeServiceRegistration}.cs`, changes to `DeploymentRegistry`, `HealthChecker`, `SocketApi`, `CaddyClient`, `NetworkManager`, `ContainerManager`, `RequestValidator`, `RuntimeOptions`, `FirewallVerifier`, `FirewallStatus`, `Program` | `Stopping` state and per-deployment serialisation (H1, M4), resource-limit bounds (H2), gate failures not counted as restarts (M3), periodic reconciliation of attachments and routes (M5), `request_body` on generated routes (M8), freshness/alerting/health (M2), reader hardening (L1), network audit (L2); `docs/deploy-architecture.md` "Runtime lifecycle safety" |
| M1 Stage 1.1: `deploy-vm/awid-firewall-verify.sh`, `awid-firewall-verify.service/.timer`, `awid-firewall-verify-failed.service`, `awid-runtime.service`, `awid-deploy.tmpfiles.conf`, `runtime.env.example`, `m1-host-input-compose.sh` | Verifier removes the old verdict when it cannot write a new one (M1), 30 s timer, `OnFailure=` alert, exact host-input count, overrides honoured only under `AWID_VERIFY_TESTING=1` (L4); required `EnvironmentFile=/etc/awid/runtime.env` (M9); directories `2750` (M7); idempotent, verifying UFW compose tool (M6) |
| M1 Stage 1.1 tests: `Awid.Tests/Runtime/{KeyedLocks,ResourceLimit,DeploymentRegistryStopping,DeploymentService,SocketApiEndpoint,RuntimeReconciler,FirewallMonitor,CaddyRouteHardening,SocketPermission,FirewallReaderHardening,RuntimeComposition,CaddyAdminIntegration}Tests.cs`, `FakeCaddy.cs`, `Awid.Tests/Deploy/{HostInputComposeScript,RuntimeEnvironmentFile}Tests.cs`, additions to `FirewallVerifyScriptTests` and `HostInputPolicyTests` | A regression test for every corrected finding; integration tests that need a real Caddy, real ufw files or a privileged container are guarded by environment variables and run in the isolated Linux test container |
| M1 Stage 1.2 (repository only; durable lifecycle and image policy): `Awid.Runtime/{ImageReference,RegistryCredentials,CapacityManager,StartupChecks}.cs`, changes to `ContainerManager`, `DeploymentService`, `DeploymentRegistry`, `CaddyClient`, `NetworkManager`, `QuotaVerifier`, `RequestValidator`, `RuntimeOptions`, `ContractTypes`, `HealthChecker`, `SocketApiEndpoints`, `Program`; `Awid.Deploy/{DeletionConfirmer,DeletionRetryService}.cs`, changes to `DeployEndpoints`, `ReconciliationService`, `RuntimeClient`, `DeployOptions`, `Program`, `Data/*` and migration `AddDeleteConfirmation` | Durable, confirmed deletion across Deploy API and Runtime Manager restarts (N1); provisioning state so a start in flight is never "missing" (N2); image `VOLUME` refused and volumes cleaned up (N3); ACR-only, digest-only, per-user-namespace image policy with registry login, no cached-image fallback and digest verification (N4); applied limits and Docker warnings verified, global capacity admission (N5); firewall verdict read at the two exposure primitives (N6); start-up budget (N7); atomic registry (N10); Deploy API boundary validation and terminal failed starts (N14) |
| M1 Stage 1.2: `deploy-vm/{awid-runtime.service,runtime.env.example,docker-daemon.json,Caddyfile,docker-compose.yml}` | `Wants=`/`After=` the verifier (the in-process gate is authoritative), `TimeoutStartSec=180s`, `LoadCredential=` for the registry login, `bip` and `containerd-snapshotter=false` in the daemon config; comment drift (2770 vs 2750) fixed (N7, D2, D6, D8, N13) |
| M1 Stage 1.2 tests: `Awid.Tests/Runtime/{DurableDeletion,StartDeleteRace,ImagePolicy,VolumePolicy,AppliedConfiguration,Capacity,ExposureGate,RegistryAtomicity,StartupAndVerifier,RegistryCredential}Tests.cs`, `RuntimeApiHost.cs`; `Awid.Tests/Deploy/{DurableDeletionDeploy,DeployCreate,RuntimeClient}Tests.cs`, `DeployTestSupport.cs`, rewritten `ReconciliationServiceTests`, additions to `DeployVmConfigTests`, `DeploymentRepositoryTests` | A regression test for every corrected finding, including failure injection at every deletion boundary with a Runtime Manager restart, concurrent start/delete/reconcile, failed/unauthorised/name-only/cached/digest-pinned pulls, `VOLUME` images, Docker warnings and limit mismatches, verdict expiry during a pull, and stale registry writes against a concurrent remove |
| M1 Stage 1.3 (repository only; compatibility fixes and audit follow-ups): `Awid.Cli/Deploy/{DeployApiClient,DeployCommand,AwidToml}.cs`, `Awid.Gateway/ControlPlane/DeployProxy.cs`, `Awid.ControlPlane/Services/AuditLog.cs`, `Awid.Runtime/{CapacityManager,DeploymentRegistry,DeploymentService,SocketApiEndpoints}.cs`, `Awid.Deploy/{DeployEndpoints,Data/DeploymentRepository}.cs` | HTTP 202 shown and audited as pending, 204 as deleted; CLI help/examples follow the ACR per-user policy; restart takes a capacity reservation; a start that arrives after its delete is refused (Runtime) and re-asserted (Deploy); late status writes cannot revive a deleted row |
| M1 Stage 1.3 tests: `Awid.Tests/Cli/DeployDeleteCliTests.cs`, `Awid.Tests/Gateway/DeployDeleteThroughGatewayTests.cs`, additions to `CapacityTests`, `StartDeleteRaceTests`, `DurableDeletionTests`, `DeployCreateTests`, `DeploymentRepositoryTests`, `FakeDocker`/`DeployTestSupport` | CLI against 204/202/404/5xx, help text, the real proxy preserving 202 and auditing it as pending, restart-window capacity, late starts, teardown with the firewall verdict closed |
| M1 Stage 1.4 (repository only; CLI bearer authentication, orphan cleanup): `Awid.Gateway/ControlPlane/{DeployProxy,BearerFailureLimiter}.cs`, `Awid.Gateway/GatewayApplication.cs`, `Awid.Cli/Deploy/DeployApiClient.cs`, `Awid.Runtime/{DeploymentInventory,ContractTypes,SocketApi,SocketApiEndpoints}.cs`, `Awid.Deploy/{RuntimeClient,ReconciliationService,DeployOptions,Data/*Repository}.cs` | CLI access tokens accepted at `/api/deploy/*` only (header governs, no cookie fallback, server-derived identity, CSRF kept, failed-bearer throttle); Runtime `GET /deployments`; Deploy sweeps rows the Runtime holds after a confirmed delete, logs unknown ones (`RemoveUnknownDeployments` default false) |
| M1 Stage 1.4 tests: `Awid.Tests/Gateway/DeployProxyBearerTests.cs`, `Runtime/DeploymentInventoryTests.cs`, additions to `ReconciliationServiceTests`, `RuntimeClientTests`, `DeployDeleteCliTests`, `DeploymentRepositoryTests` | valid/invalid/expired/revoked/unverified-email tokens, cookie vs header precedence, throttle, CSRF, real CLI device-flow end to end, inventory content and failure, sweep rules |
| M1 Stage 1.5 (repository only; production-readiness): `Awid.Runtime/{ImageStorage,RuntimeDiagnostics,ContainerManager,RuntimeReconciler,RuntimeOptions,SocketApiEndpoints}.cs`, `Awid.Deploy/{ReconciliationService,DeployOptions}.cs`, `deploy-vm/awid-db-backup*.{sh,service,timer}`, `deploy-vm/runtime.env.example`, `docs/deploy-operations.md` | adoption of running containers after a Runtime restart; Deploy-driven bounded recovery of stopped deployments; image size/total limits and conservative garbage collection; `/diagnostics`; verified database backup (not installed); install/upgrade/rollback/DR/monitoring runbook and live gates G1-G10 |
| M1 Stage 1.5 tests: `Awid.Tests/Runtime/{AdoptionTests,ImageStorageTests,DiagnosticsTests}.cs`, `Awid.Tests/Deploy/DbBackupScriptTests.cs`, recovery tests in `ReconciliationServiceTests` | adoption rules and races, recovery bounds and re-assertion, limits/GC rules, no secrets in diagnostics, backup atomicity/verification/permissions/pruning |
| Packaging (repository only): `deploy-vm/package/{build-package,build-in-docker,verify-package,install-package}.sh`, `deploy-vm/awid-deploy-api.service`, `deploy-vm/deploy-api.env.example`, `Awid.Deploy/{SystemdCredentials,Program}.cs`, `docs/deploy-packaging.md` | self-contained linux-x64 builds of both services, a verified reproducible package, a Deploy API unit with its own account and systemd credentials, a repeatable stage/check/activate/rollback installer that never starts a service or overwrites live configuration |
| Packaging tests: `Awid.Tests/Deploy/PackagingTests.cs` | unit settings, credential/option mapping, example placeholders, real scripts under bash with fake publish output and a throw-away root (contents, reproducibility, verifier and check defects, stage/activate/rollback) |
| `deploy-vm/m0-preflight-readonly.sh`, `Awid.Tests/Deploy/PreflightScriptTests.cs` | New: read-only live-VM preflight (restore `--test`, `xt_physdev`, `br_netfilter`, Docker 29 chains, networks, conntrack boundary flows, counters, systemd lifecycle, workload impact); tests enforce that it cannot mutate anything |
| `Awid.Tests/Deploy/DockerUserPolicySimulationTests.cs` | New: evaluates modelled packets against the real rule files (tenant↔tenant, tenant↔infra, Caddy/Deploy API/PostgreSQL reachability, Wire Server DNS, IMDS, IPv6). Proves the rule file's logic only; the kernel/Docker 29 behaviour is checked on the host (runbook §7 checks (l)–(o)) |
| `deploy-vm/awid-runtime.service` | New: systemd unit for Runtime Manager |
| `deploy-vm/.env.example` | New: required environment variables for Deploy VM |
| `docs/deploy-vm-setup.md` | New: provisioning runbook |

**Implementation tasks (in order):**

1. **Provision Azure VM.** Ubuntu 24.04 LTS, B2ms (2 vCPU, 8 GB) for initial private beta. Assign static public IPv4. SSH key access only (password auth disabled). Add to resource group. See capacity budget below for deployment limits.
2. **Format data disk as XFS with pquota.** Mount at `/var/lib/docker`. Verify `pquota` mount option is active. Add to `/etc/fstab`.
3. **Install Docker Engine CE.** Verify `overlay2` storage driver is on XFS. Install `deploy-vm/docker-daemon.json` as `/etc/docker/daemon.json`: log driver `json-file` with `max-size=10m`, `max-file=3`; tenant address pool `172.31.0.0/16` (`/24` per network). The address plan is non-overlapping: `172.17.0.0/16` docker0, `172.30.0.0/24` infra-net, `172.31.0.0/16` tenants; confirm none of them overlaps the Azure VNet. Overlap is checked by `DeployVmConfigTests`.
4. **Install and configure UFW.** Allow 22 (SSH), 80, 443. Default deny inbound. Default allow outbound.
5. **Create system users and groups.**
   - User `awid-deploy-api` (primary group `awid-deploy-api`, supplementary group `awid-deploy`): runs the Deploy API container process, owns the key directory.
   - User `awid-runtime` (primary group `awid-runtime`, supplementary groups `docker`, `awid-deploy`): runs the Runtime Manager host service. Docker group for socket access; `awid-deploy` group for Runtime Manager Unix socket shared ownership.
   - Group `awid-deploy`: shared group for Runtime Manager Unix socket access (`/run/awid-runtime/awid-runtime.sock`). **Not** used for key directory access.
6. **Create key directory and Data Protection certificate.**
   - Key directory: `/var/lib/awid-deploy/keys/` owned by `awid-deploy-api:awid-deploy-api`, mode `0700`. Only the Deploy API process can read or write key files. The Runtime Manager has no access — it receives plaintext env vars from the Deploy API via the Unix socket. Set umask `0077` for the Deploy API process.
   - Certificate directory: `/var/lib/awid-deploy/cert/` owned by `awid-deploy-api:awid-deploy-api`, mode `0700`.
   - Generate a self-signed X.509 certificate (RSA 4096, 2-year validity) for `ProtectKeysWithCertificate`. Export as PFX to `/var/lib/awid-deploy/cert/deploy-dp.pfx`, mode `0600`. Store the PFX password in the Deploy API environment config (`Deploy__CertificatePassword`).
   - The certificate encrypts Data Protection key-ring XML at rest. Without the PFX file, key-ring backups are unreadable and all encrypted environment variables are irrecoverable.
   - Include the PFX file in backup procedures (see M6). Backup archives must be encrypted.
7. **Write the `DOCKER-USER` rules and `deploy-vm/iptables-setup.sh`.** All IPv4 and IPv6 rules from the architecture document (§6) live in `deploy-vm/firewall/*.rules` and are loaded atomically and idempotently with `iptables-restore --noflush`. Include the `168.63.129.16` port-53-only restriction (the port-53 ACCEPTs evaluated before the DROP), the infra-net and public-ingress exceptions, and the explicit tenant ↔ infra DROPs. Persist with `awid-docker-firewall-preload.service` (before Docker), `awid-docker-firewall.service` (after Docker) and the `docker.service` drop-in — not `netfilter-persistent save`, which snapshots Docker's own chains. Verify the boot order, re-application after `systemctl restart docker` and after a crash, idempotence, and the absence of an exposure window on the host (runbook section 7, checks (g)–(j3)).
8. **Run and verify firewall rules.** Execute the script. Verify with the 5-step procedure from the architecture document:
   (a) Dump rules: `iptables-save -t filter | grep DOCKER-USER` and `ip6tables-save -t filter | grep DOCKER-USER`.
   (b) Compare against expected rules — verify correct relative ordering (IMDS block before private-range block, ACCEPT for conntrack before default ACCEPT).
   (c) Test IMDS block: from a throwaway container, `curl -m 2 http://169.254.169.254/metadata/instance?api-version=2021-02-01` must time out.
   (d) Verify IPv6 rules: `fe80::/10` and `fc00::/7` DROP rules present in `DOCKER-USER`.
   (e) Verify SMTP blocks: test ports 25, 465, and 587 from a container.
   (f) Verify persistence: `systemctl restart docker`, then re-dump rules and confirm they survived.
   (g) Verify host traffic is unaffected: `curl http://168.63.129.16/` from the host succeeds (Wire Server); only container traffic is blocked by DOCKER-USER.
   Document results. Firewall must be verified before **any** tenant workloads can run (enforced by Runtime Manager startup check in M2).
9. **Write `deploy-vm/docker-compose.yml`.** PostgreSQL 18 on `infra-net` (internal), Caddy on `infra-net` with ports 80/443 published.
10. **Write `deploy-vm/Caddyfile`.** Wildcard `*.awid.tech` TLS via Cloudflare DNS-01. Route `deploy.awid.tech` → Deploy API `:9090`. All other `*.awid.tech` → placeholder 503 (until Runtime Manager is online). Caddy admin API on Unix socket (`/run/caddy/admin.sock`).
11. **Write `deploy-vm/caddy.Dockerfile`.** Build Caddy with `caddy-dns/cloudflare` module (same as `deploy/caddy.Dockerfile`).
12. **Deploy the base stack.** `docker compose up -d` with Caddy and PostgreSQL. Verify Caddy obtains the wildcard certificate.
13. **Set up ACR Basic.** Create Azure Container Registry (Basic tier). Create a service principal with `AcrPull` role. Store credentials on the Deploy VM for the Runtime Manager.
14. **Configure DNS.** Add `A` records for `awid.tech` and `*.awid.tech` → Deploy VM IPv4 in Cloudflare. **Do not add AAAA records** unless IPv6 connectivity is explicitly provisioned on the VM and firewall rules are verified for both IPv4 and IPv6 container egress. An AAAA record without working IPv6 causes connection failures for dual-stack clients that prefer IPv6.
15. **Validate XFS quota.** Run a test container with `--storage-opt size=1m`. Write >1 MB and confirm `ENOSPC`. Remove test container.
16. **Write `deploy-vm/awid-runtime.service`.** Systemd unit file (placeholder — actual binary comes in M2).
17. **Document the setup.** Write `docs/deploy-vm-setup.md` with step-by-step provisioning instructions.

**Required tests:**

| Test | Method |
|------|--------|
| VM reachable on port 443 | `curl -k https://awid.tech` returns Caddy response |
| Wildcard TLS works | `curl https://test.awid.tech` gets a valid Let's Encrypt certificate |
| PostgreSQL accessible from `infra-net` | `docker exec` into the Deploy API or Caddy container, then `pg_isready -h postgres -p 5432` (requires `postgresql-client` installed in the test container, or use a throwaway `postgres:18` container on `infra-net`: `docker run --rm --network infra-net postgres:18 pg_isready -h postgres -p 5432`) |
| PostgreSQL NOT accessible from host external IP | `psql` from outside fails (port not published) |
| XFS quota enforced | Test container write beyond limit returns ENOSPC |
| IMDS blocked from containers | `curl -m 2 http://169.254.169.254/...` from a container times out |
| Private IPv4 ranges blocked from containers | `curl -m 2 http://10.0.0.1/` from a container times out |
| SMTP ports 25, 465, 587 blocked from containers | From a test container: `nc -z -w 2 smtp.example.com 25` fails, `nc -z -w 2 smtp.example.com 465` fails, `nc -z -w 2 smtp.example.com 587` fails. Test all three ports explicitly — a rule for port 25 does not cover 465 or 587. |
| Caddy admin socket accessible from host | `curl --unix-socket /run/caddy/admin.sock http://localhost/config/` succeeds |
| Caddy admin socket NOT accessible from containers | Socket not mounted; no network path |

**Acceptance criteria:**

- Deploy VM running Ubuntu 24.04 with XFS+pquota on Docker storage.
- Caddy serving `*.awid.tech` with valid wildcard TLS.
- PostgreSQL running on `infra-net`, not externally accessible.
- All firewall rules verified and persisted.
- ACR Basic provisioned and accessible from the VM.
- DNS resolving `*.awid.tech` to the Deploy VM.

**Security considerations:**

- SSH key-only access. No password auth.
- UFW default deny inbound.
- All `DOCKER-USER` rules verified before any user containers exist.
- Caddy admin API on Unix socket only.
- PostgreSQL on internal Docker network only.

**Deployment and rollback:**

- The Deploy VM is fully independent from the Tunnel VPS. If anything goes wrong, delete the VM and DNS records. Zero impact on existing Tunnel service.
- No data to preserve at this stage — the VM can be reprovisioned from scratch.

**Capacity budget (B2ms: 2 vCPU, 8 GB RAM):**

| Component | Reserved memory | Reserved CPU |
|-----------|----------------|-------------|
| OS + kernel | 512 MB | — |
| Caddy | 128 MB | — |
| Deploy API | 256 MB | — |
| Runtime Manager | 128 MB | — |
| PostgreSQL | 256 MB | — |
| Docker Engine overhead | 128 MB | — |
| **Total infrastructure** | **~1.4 GB** | — |
| **Available for containers** | **~6.6 GB** | **~1.5 vCPU effective (burstable)** |

**Per-deployment defaults:** 256 MB memory, 0.25 vCPU, 512 MB disk, 128 PIDs.

**Maximum concurrent deployments on B2ms:**
- Memory-limited: ~6.6 GB / 286 MB (256 MB + ~30 MB kernel overhead) ≈ **23 containers**
- CPU-limited: B2ms baseline is ~40% of 2 vCPU after credit exhaustion ≈ 0.8 vCPU effective. At 0.25 vCPU per container, CPU limits enforcement at ~3 active containers under sustained load.
- **Practical limit: 8–10 deployments** on B2ms, assuming typical web workloads with intermittent CPU usage. The burstable CPU baseline is the binding constraint for CPU-active workloads.

**Enforcement:** The Deploy API must enforce a maximum concurrent deployment count (configurable, default 10 on B2ms). When capacity is exhausted, new deployment requests return 503 with `CAPACITY_EXHAUSTED` and a message directing the user to try again later or contact the operator.

**Upgrade path:** Resize to B4ms (4 vCPU, 16 GB) when approaching 10 deployments. B4ms supports ~20–25 practical deployments. For the M8 load test (30+ concurrent deployments), the VM **must** be resized to at least B4ms or D4s_v5 before running the test. The load test validates the target public-launch configuration, not the initial beta VM.

**Definition of done:** All tests pass. The VM is ready to host the Runtime Manager and Deploy API.

---

### M1: Core Private API

**Objective:** Add internal API endpoints to the existing Gateway so the Deploy API (on a separate VM) can validate user tokens, check entitlements, and report usage. No changes to existing public endpoints or tunnel behavior.

**Dependencies:** None (can start immediately, in parallel with M0).

**Repository changes:**

| Path | Change |
|------|--------|
| `Awid.Gateway/ControlPlane/InternalEndpoints.cs` | New: `POST /api/internal/validate-token`, `GET /api/internal/users/{id}/entitlements`, `POST /api/internal/usage` |
| `Awid.Gateway/ControlPlane/ServiceTokenAuth.cs` | New: service-token authentication filter (SHA-256 digest comparison, same pattern as `OperatorEndpoints`) |
| `Awid.Gateway/GatewayOptions.cs` | Add `DeployServiceTokenSha256` property (Deploy→Core), `GatewayDeployServiceTokenSha256` property (Gateway→Deploy), `DeployApiUrl` property |
| `Awid.Gateway/GatewayApplication.cs` | Register internal endpoints; add validation for `DeployServiceTokenSha256`; register Deploy proxy middleware |
| `Awid.Gateway/ControlPlane/DeployProxy.cs` | New: reverse proxy middleware for `/api/deploy/*` → Deploy API. Validates session, strips incoming identity headers, adds trusted identity headers + Gateway-to-Deploy service token. Handles streaming, timeouts, cancellation. |
| `Awid.Tests/Gateway/InternalApiTests.cs` | New: tests for all internal endpoints |
| `Awid.ControlPlane/Data/Entities.cs` | Add `BetaEntitlement` entity for private beta access control |
| `Awid.Gateway/ControlPlane/OperatorBetaEndpoints.cs` | New: `POST /api/operator/beta-entitlements`, `DELETE /api/operator/beta-entitlements/{userId}/{product}` |
| `Awid.Tests/Gateway/ServiceTokenAuthTests.cs` | New: auth filter tests (valid, invalid, missing, constant-time) |
| `Awid.Tests/Gateway/DeployProxyTests.cs` | New: proxy tests (session validation, header stripping, CSRF, streaming, timeout) |

**Implementation tasks (in order):**

1. **Add service token properties to `GatewayOptions`.** Two separate optional tokens:
   - `DeployServiceTokenSha256`: SHA-256 digest for Deploy API → Core private API calls. When unset, internal endpoints return 404.
   - `GatewayDeployServiceTokenSha256`: SHA-256 digest for Gateway → Deploy API proxy calls. When unset, the `/api/deploy/*` proxy returns 404.
   - `DeployApiUrl`: URL of the Deploy API (e.g., `https://deploy.awid.tech`). Required when `GatewayDeployServiceTokenSha256` is set.
   All validated as 64-char hex digest (same as `OperatorTokenSha256`).
2. **Implement `ServiceTokenAuth` endpoint filter.** Extract `Authorization: Bearer <raw-secret>` header. SHA-256 hash it. Compare against `DeployServiceTokenSha256` using `CryptographicOperations.FixedTimeEquals`. Return 401 on mismatch. Log warning with source IP (never the token).
3. **Implement `POST /api/internal/validate-token`.** Request body: `{ "accessToken": "mt_..." }`. Validate via `AccessTokenService.ValidateAsync`. Return `{ userId, email, emailVerified, scopes, expiresAt }` or 401.
4. **Implement `GET /api/internal/users/{id}/entitlements`.** For now, return hardcoded free-tier entitlements (no billing entities yet). The `deploy` field is determined by the beta allowlist (see below). Users not on the allowlist receive `deploy: null`. Users on the allowlist receive default beta entitlements: `{ maxDeployments: 2, maxMemoryMb: 256, maxCpuCores: 0.5, maxDiskMb: 512 }`.

**Private beta entitlement mechanism:**

Until billing is implemented in M7, Deploy access is gated by an operator-managed allowlist. This prevents all users from receiving unrestricted Deploy access simply because billing is not yet enforced.

| Property | Value |
|----------|-------|
| Storage | New `BetaEntitlement` entity in Core database: `UserId`, `Product` ("deploy"), `GrantedAt`, `RevokedAt`, `GrantedBy` (operator note). |
| Grant access | Operator calls `POST /api/operator/beta-entitlements` with `{ userId, product: "deploy" }` (operator token auth). |
| Check access | `GET /api/internal/users/{id}/entitlements` checks the `BetaEntitlement` table. If a non-revoked entry exists for "deploy", return beta-tier Deploy entitlements. Otherwise return `deploy: null`. |
| Revoke access | Operator calls `DELETE /api/operator/beta-entitlements/{userId}/deploy`. Sets `RevokedAt`. Existing running deployments are **not** stopped (the user cannot create new ones). |
| Resource quotas | Beta entitlements enforce the same resource limits as the free tier will in M7. Users cannot exceed these even during the beta. |
| Migration to billing (M7) | When M7 ships, the entitlement endpoint switches to checking `Subscription` / `SubscriptionItem` entities. The `BetaEntitlement` table remains as a fallback for beta users who have not yet subscribed — the operator can revoke these entries to force subscription. Add a migration path: operator runs a script to notify beta users that billing is now required, then revokes remaining beta entitlements after a grace period. |
| EF Core migration | Add `BetaEntitlement` table in the same migration that extends `UsageDaily` (task 6 below). |
5. **Implement `POST /api/internal/usage`.** Accept Deploy usage deltas: `{ userId, day, deploymentName, computeMinutes, bandwidthBytes }`. Store in `UsageDaily` (extend schema — see below).
6. **Extend `UsageDaily` entity and add `BetaEntitlement`.** Add nullable `ComputeMinutes` and `DeployBandwidthBytes` columns to `UsageDaily`. Add `BetaEntitlement` entity (UserId, Product, GrantedAt, RevokedAt, GrantedBy). Create a single EF Core migration covering both changes. Existing tunnel usage rows have Deploy columns as null. No users have beta entitlements until the operator grants them.
7. **Register endpoints in `GatewayApplication.cs`.** Map group `/api/internal` with `ServiceTokenAuth` filter. Rate-limit per source IP (reuse `PerIp` pattern).
8. **Implement Deploy proxy middleware (`DeployProxy.cs`).** For requests to `/api/deploy/*`:
   - Require authenticated session (existing cookie auth). Return 401 if not authenticated.
   - Validate `X-Awid-Csrf` header on mutation requests (POST, PUT, DELETE). Return 403 if missing.
   - **Strip all incoming `X-Awid-*` headers** from the client request before forwarding. This prevents identity header injection.
   - Add trusted identity headers: `X-Awid-User-Id`, `X-Awid-Email`, `X-Awid-Email-Verified` from the validated session.
   - Add `Authorization: Bearer <raw gateway-deploy service secret>` (the Gateway-to-Deploy token, distinct from the Deploy-to-Core token).
   - Forward the request to the Deploy API URL. Stream the response back to the browser.
   - Handle Deploy API unavailability: return 503 with `Retry-After`. Handle timeout (30s for non-streaming): return 504.
   - For SSE/log streaming: hold connection open up to 30 minutes. Propagate `CancellationToken` on browser disconnect.
9. **Write integration tests.** Test each internal endpoint with valid/invalid/missing service tokens. Test token validation with expired, revoked, and valid access tokens. Test usage reporting with valid data. Test Deploy proxy: valid session → forwarded with identity headers; no session → 401; injected X-Awid-* headers → stripped; mutation without CSRF → 403.

**Required tests:**

| Test | Validates |
|------|-----------|
| `POST /api/internal/validate-token` with valid `mt_` token → 200 with user data | Token validation works |
| Same with expired token → 401 | Expired tokens rejected |
| Same with revoked token → 401 | Revoked tokens rejected |
| Same with invalid format → 401 | Malformed tokens rejected |
| Any internal endpoint without `Authorization` header → 401 | Auth required |
| Any internal endpoint with wrong token → 401 | Wrong tokens rejected |
| Internal endpoints when `DeployServiceTokenSha256` is unset → 404 | Disabled by default |
| `GET /api/internal/users/{id}/entitlements` for user on beta allowlist → 200 with Deploy entitlements | Beta entitlement granted |
| `GET /api/internal/users/{id}/entitlements` for user NOT on allowlist → 200 with `deploy: null` | Deploy access denied by default |
| `POST /api/operator/beta-entitlements` with operator token → 201, user can now deploy | Operator grant works |
| `DELETE /api/operator/beta-entitlements/{userId}/deploy` → user loses Deploy entitlement | Operator revoke works |
| `POST /api/internal/usage` with valid data → 200, usage persisted | Usage recording works |
| Existing tunnel endpoints unchanged | No regression |

**Acceptance criteria:**

- All three internal endpoints functional and tested.
- Service-token auth uses constant-time comparison.
- Existing public API and tunnel behavior completely unchanged.
- Migration adds nullable columns to `UsageDaily` without breaking existing data.

**Security considerations:**

- Internal endpoints are gated by a secret token, but they are reachable on the public internet (same port as the dashboard). The service token must be strong (256-bit random). Post-MVP: restrict source IP to the Deploy VM IP.
- Never log the presented token value.
- The entitlements endpoint returns user data; it must be behind the service token, not public.

**Deployment and rollback:**

- Deploy with the next Gateway release. The internal endpoints are disabled by default (no `DeployServiceTokenSha256` configured).
- Rollback: deploy previous Gateway version. Migration is additive (nullable columns).
- Enable by adding `DEPLOY_SERVICE_TOKEN_SHA256` to the Tunnel VPS `deploy/.env` (compose forwards it as `Gateway__DeployServiceTokenSha256`; see docs/deployment.md, "AWID Deploy integration").

**Definition of done:** Internal endpoints pass all tests. Deployed to the Tunnel VPS. Deploy VM can call them with the configured service token.

---

### M2: Runtime Manager

**Objective:** Build the Runtime Manager — a systemd service on the Deploy VM that owns the Docker socket, manages container lifecycle, enforces resource limits, handles health checks, and updates Caddy routing via the admin Unix socket.

**Dependencies:** M0 (Deploy VM infrastructure must be ready).

**Repository changes:**

| Path | Change |
|------|--------|
| `Awid.Runtime/` | New project: .NET 10 console app |
| `Awid.Runtime/Program.cs` | Entry point, configuration, systemd integration |
| `Awid.Runtime/RuntimeOptions.cs` | Configuration: ACR hostname, resource limits, socket paths |
| `Awid.Runtime/ContainerManager.cs` | Docker container lifecycle (start, stop, remove, inspect, logs) |
| `Awid.Runtime/NetworkManager.cs` | Per-deployment Docker network create/attach/detach/remove |
| `Awid.Runtime/CaddyClient.cs` | Caddy admin API client over Unix socket |
| `Awid.Runtime/HealthChecker.cs` | HTTP health checks with configurable path/interval/timeout/startup |
| `Awid.Runtime/SocketApi.cs` | Unix socket HTTP server exposing the validated API contract |
| `Awid.Runtime/FirewallVerifier.cs` | Startup check for `DOCKER-USER` iptables rules |
| `Awid.Runtime/QuotaVerifier.cs` | Startup check for XFS+pquota disk quotas |
| `Awid.slnx` | Add `Awid.Runtime` project |
| `deploy-vm/awid-runtime.service` | Finalize systemd unit |
| `Awid.Tests/Runtime/` | New: unit tests for container manager, health checker, API validation |

**Implementation tasks (in order):**

1. **Create `Awid.Runtime` project.** .NET 10 console app. Target `linux-x64` only (runs on the Deploy VM). Reference `Docker.DotNet` for Docker Engine API. No reference to `Awid.Gateway` or `Awid.ControlPlane`.
2. **Implement `FirewallVerifier`.** At startup, dump `iptables-save` and `ip6tables-save`, verify all expected `DOCKER-USER` rules are present in the correct order. Refuse to start if any rule is missing.
3. **Implement `QuotaVerifier`.** At startup, create a test container with `--storage-opt size=1m`, attempt to write >1 MB, confirm failure. Clean up test container. Refuse to start if quotas are non-functional.
4. **Implement `SocketApi`.** HTTP/1.1 server on Unix socket `/run/awid-runtime/awid-runtime.sock`. Implement the 6 endpoints from the architecture (start, stop, delete, status, logs, restart). Validate all requests against the contract (clamped resource limits, allowed image hostname, valid name pattern, no host mounts/capabilities/privileged).
5. **Implement `ContainerManager`.** Translate validated `StartRequest` into Docker API calls. Enforce all hardening flags (`--user 1000:1000`, `--read-only`, `--cap-drop ALL`, `--security-opt no-new-privileges`, `--pids-limit`, `--memory`, `--cpus`, `--storage-opt size=`, seccomp default, AppArmor default). Create per-deployment network. Attach Caddy. Configure log driver with rotation. **Docker restart policy:** set `--restart unless-stopped` on all user containers so they survive VM reboots and Docker daemon restarts. The Runtime Manager's health-check restart logic is **separate** from Docker's restart policy — Docker handles process crashes (container exits), while the Runtime Manager handles application-level failures (HTTP health check failures). Both can trigger restarts; the Runtime Manager tracks its own restart counter independently.
6. **Implement `NetworkManager`.** Network names use opaque deployment identifiers, not user-controlled deployment names: `deploy-<deployment-id>` (where deployment-id is a short UUID or hash). This prevents resource name injection. Attach Caddy container to the new network. On teardown: remove Caddy route first (so traffic stops), disconnect Caddy from the network, stop container gracefully (SIGTERM + 10s timeout, then SIGKILL), remove container, remove network. Handle orphaned networks at startup: enumerate networks prefixed with `deploy-`, compare against known deployments, remove any orphans. Handle orphaned containers similarly.
7. **Implement `CaddyClient`.** Call Caddy admin API via Unix socket (`/run/caddy/admin.sock`). Add route: `<name>.awid.tech` → `<container-ip>:<port>`. Remove route on teardown. Retry on transient failures. **Route validation:** the Runtime Manager must validate that route configurations do not contain user-controlled content in directive positions (e.g., Caddy matcher syntax injection). Only the hostname (validated deployment name + `.awid.tech`) and upstream address (container IP from Docker inspect + validated port) should be inserted. Reject any route update where the hostname or upstream does not match expected patterns.
8. **Implement `HealthChecker`.** Background loop per deployment. Configurable path, interval, timeout, startup grace period. Restart container after 3 consecutive failures (post-startup). Exponential back-off on restart (10s, 20s, 40s, 80s, max 5 min). Mark `CrashLooping` after 5 consecutive restart failures.
9. **Implement startup recovery.** On Runtime Manager restart (including after VM reboot):
   - Enumerate existing Docker containers using label-based discovery (labels set at creation: `awid.deployment-id`, `awid.deployment-name`, `awid.port`).
   - Distinguish container states: running (re-register Caddy route, resume health checks), stopped-by-user (leave stopped, do not re-register route), exited-unexpectedly (Docker's `--restart unless-stopped` should have restarted it — if still stopped, log warning and attempt restart).
   - Re-register Caddy routes for all running containers. Clear any stale routes that don't correspond to running containers.
   - Resume health checks for running containers.
   - Clean up orphaned resources: networks without containers, containers without matching deployment records.
   - Handle partial lifecycle operations: if a previous start/stop/delete was interrupted (e.g., network created but container not started, or container stopped but network not removed), detect and complete or roll back the partial operation.
   - Log a summary: "Recovered N deployments, removed M orphaned resources, found K inconsistencies."
10. **Implement `RuntimeOptions`.** Configuration via `appsettings.json` and environment variables: ACR hostname, max resource limits, socket paths, Caddy container name.
11. **Finalize systemd unit.** `awid-runtime.service`: `Type=notify` (for ASP.NET `UseSystemd()`), `Restart=on-failure`, `User=awid-runtime`, supplementary group `docker`. `After=docker.service`.
12. **Write unit tests.** Test request validation (valid and invalid `StartRequest`), resource limit clamping, name regex, image hostname check. Test health checker state machine (startup → running → failing → restart → crash-looping). Test network lifecycle.

**Required tests:**

| Test | Validates |
|------|-----------|
| `StartRequest` with valid fields → container created with all hardening flags | Core lifecycle |
| `StartRequest` with image from wrong ACR → rejected | Image validation |
| `StartRequest` with privileged=true → rejected (field doesn't exist in contract) | Contract narrowness |
| `StartRequest` with memory > 2 GB → clamped to 2 GB | Resource clamping |
| Stop request → container stopped, network removed, Caddy route removed | Teardown |
| Health check fails 3 times → container restarted | Health check restart |
| 5 consecutive restart failures → CrashLooping state | Crash loop detection |
| Firewall verifier detects missing IMDS rule → refuses to start | Fail closed |
| Quota verifier detects non-functional quotas → refuses to start | Fail closed |
| Startup recovery finds existing containers → re-registers routes | Recovery |

**Acceptance criteria:**

- Runtime Manager starts as a systemd service on the Deploy VM.
- Can start, stop, and health-check a container via the Unix socket API.
- All container hardening flags applied.
- Per-deployment networks created and cleaned up.
- Caddy routes updated automatically.
- Firewall and quota verification pass at startup.

**Security considerations:**

- Runtime Manager runs as `awid-runtime` user, not root. Docker socket access via the `docker` group. **Membership in the `docker` group is effectively root-equivalent** — any process with Docker socket access can mount the host filesystem, escape namespaces, and control all containers. The Runtime Manager is therefore a **trusted privileged host component**, not a security-sandboxed service. The non-root UID prevents accidental host-wide damage but does not constitute a security boundary against a compromised Runtime Manager process.
- Unix socket ownership `awid-runtime:awid-deploy` mode `0660`, in the setgid directory `/run/awid-runtime` (M1 Stage 1) — only the Deploy API (in the `awid-deploy` group) can connect.
- Runtime Manager has **no access** to the Data Protection key directory (`/var/lib/awid-deploy/keys/`). It receives plaintext env vars from the Deploy API in StartRequest and does not perform cryptographic operations.
- Container images must belong to the configured ACR hostname. The Runtime Manager validates that the image reference starts with the expected registry prefix **and** that the repository path matches the deployment owner. User-controlled deployment names are not used directly as Docker container names — the Runtime Manager generates opaque container identifiers (e.g., `deploy-<deployment-id>`) to prevent resource name injection.
- Images should be referenced by immutable digest (`@sha256:...`) for activation where possible, rather than mutable tags that could be replaced between push and pull.
- No way to request host mounts, capabilities, or privileged mode through the API. The Runtime Manager rejects any StartRequest containing fields outside the validated contract.
- Resource limits (memory, CPU, disk, PIDs) are validated and clamped by the Runtime Manager independently of Deploy API input — the Runtime Manager does not trust that the Deploy API has already validated these values.

**Deployment and rollback:**

- Publish as a self-contained `linux-x64` binary. Copy to Deploy VM. Enable systemd service.
- Rollback: stop service, replace binary, restart.
- Containers created by the Runtime Manager survive a manager restart (Docker `--restart unless-stopped`).

**Definition of done:** Runtime Manager is running on the Deploy VM. Can create and destroy containers with full hardening. Health checks and Caddy routing work end-to-end.

---

### M3: Deploy API

**Objective:** Build the public-facing Deploy API that handles deployment CRUD, image push flow, log streaming, environment variable management, and communication with Core for authentication and entitlements.

**Dependencies:** M1 (Core private API), M2 (Runtime Manager running on Deploy VM).

**Repository changes:**

| Path | Change |
|------|--------|
| `Awid.Deploy/` | New project: ASP.NET Core web app |
| `Awid.Deploy/Program.cs` | Entry point, DI, middleware |
| `Awid.Deploy/DeployOptions.cs` | Configuration: Core URL, service token, ACR settings, socket path |
| `Awid.Deploy/Data/DeployDbContext.cs` | New: EF Core DbContext for Deploy database |
| `Awid.Deploy/Data/Entities.cs` | New: `Deployment`, `DeploymentEnvVar`, `DeploymentEvent` |
| `Awid.Deploy/Data/Migrations/` | New: initial migration |
| `Awid.Deploy/Services/CoreClient.cs` | HTTPS client to Core's `/api/internal/*` endpoints |
| `Awid.Deploy/Services/AuthCache.cs` | In-memory token validation cache (SHA-256 key, 5-min TTL, 1000 LRU) |
| `Awid.Deploy/Services/RegistryService.cs` | ACR token management (scope maps, credential generation) |
| `Awid.Deploy/Services/RuntimeClient.cs` | Unix socket client to Runtime Manager |
| `Awid.Deploy/Services/SecretEncryptor.cs` | Data Protection encrypt/decrypt for env vars |
| `Awid.Deploy/Api/DeployEndpoints.cs` | Minimal API endpoints: push, activate, status, logs, stop, delete, env |
| `Awid.Deploy/Api/AuthFilter.cs` | Extract `Authorization: Bearer mt_...`, validate via CoreClient + cache |
| `Awid.Deploy/Dockerfile` | Container image for Deploy API (unprivileged) |
| `deploy-vm/docker-compose.yml` | Add Deploy API service |
| `Awid.slnx` | Add `Awid.Deploy` project |
| `Awid.Tests/Deploy/DeployApiTests.cs` | New: integration tests |

**Implementation tasks (in order):**

1. **Create `Awid.Deploy` project.** ASP.NET Core web app, `net10.0`. Reference `Npgsql.EntityFrameworkCore.PostgreSQL`, `EFCore.NamingConventions`, `Microsoft.AspNetCore.DataProtection`. No reference to `Awid.ControlPlane` (separate database).
2. **Design and create entities.** `Deployment` (Id, UserId, Name, ProjectId, ImageRef, Status, Port, MemoryMb, CpuCores, DiskMb, PidsLimit, HealthCheckPath, HealthCheckInterval, CreatedAt, UpdatedAt, StartedAt, StoppedAt). `DeploymentEnvVar` (Id, DeploymentId, Key, EncryptedValue). `DeploymentEvent` (Id, DeploymentId, Type, Detail, CreatedAt). Status enum: `Pending`, `Building`, `Pushing`, `Starting`, `Running`, `Stopped`, `CrashLooping`, `Failed`.
3. **Create `DeployDbContext`.** Same conventions as `AwidDbContext` (snake_case, PostgreSQL). Configure Data Protection with `PersistKeysToFileSystem` (`/var/lib/awid-deploy/keys/`, mode `0700`, owned by `awid-deploy-api` only) + `ProtectKeysWithCertificate` (see certificate lifecycle below). The Deploy API is the sole process with key access — the Runtime Manager receives plaintext env vars via the Unix socket and never touches the key ring.
4. **Create initial migration.** Generate and review. Write a `deploy-vm/migrate.Dockerfile` or use the same `efbundle` pattern as Core.
5. **Implement `CoreClient`.** HttpClient configured with `Authorization: Bearer <raw service secret>`. Methods: `ValidateTokenAsync(accessToken)`, `GetEntitlementsAsync(userId)`, `ReportUsageAsync(...)`. Retry with exponential back-off on transient failures.
6. **Implement `AuthCache`.** In-memory `ConcurrentDictionary` with SHA-256(token) as key. 5-minute TTL. 1000-entry LRU eviction. Always check `tokenExpiresAt` before accepting cached entry. On cache miss: call `CoreClient.ValidateTokenAsync`.
7. **Implement `AuthFilter`.** Minimal API endpoint filter supporting two authentication paths:
   - **CLI path:** Extract `Authorization: Bearer mt_...` header. Validate via `AuthCache` (which calls Core). Set `HttpContext.Items["UserId"]` and `HttpContext.Items["Email"]`. Return 401 on failure. Include `Retry-After` header when Core is down.
   - **Gateway proxy path:** Extract `Authorization: Bearer <gateway-deploy service secret>`. Verify by SHA-256 hashing and comparing against `GatewayDeployServiceTokenSha256` (constant-time). If valid, trust `X-Awid-User-Id`, `X-Awid-Email`, `X-Awid-Email-Verified` headers from the request. If the service token is missing or invalid, **ignore all `X-Awid-*` headers** and return 401.
   - The filter must distinguish `mt_`-prefixed tokens (CLI) from non-prefixed tokens (service). All endpoints must be scoped to the authenticated user — never trust a caller-supplied user ID outside the validated auth context.
8. **Implement `SecretEncryptor`.** Wrapper around `IDataProtector` with purpose `"DeploymentSecrets"`. Encrypt/decrypt string values. Used for `DeploymentEnvVar.EncryptedValue`.
9. **Implement `RuntimeClient`.** HttpClient configured for Unix socket (`/run/awid-runtime/awid-runtime.sock`). Methods: `StartContainerAsync(StartRequest)`, `StopContainerAsync(name)`, `DeleteContainerAsync(name)`, `GetStatusAsync(name)`, `StreamLogsAsync(name, follow, tail)`, `RestartContainerAsync(name)`.
10. **Implement `RegistryService`.** ACR token/credential management:
    - `GetPushCredentialsAsync(userId, deploymentName)`: Creates or looks up the user's ACR repository-scoped token (one per user, scoped to `<userid>/*` repositories via scope map). Generates a new password (password2), invalidating the previous one. Returns credentials. The Deploy API validates that the deployment belongs to the requesting user before issuing credentials — never trust a caller-supplied user ID.
    - `InvalidateCredentialsAsync(userId, deploymentName)`: Regenerates the token password after push confirmation, invalidating the credential the CLI used. Called on successful push, failed push, cancelled push, and as a periodic cleanup for abandoned pushes (push started but never completed within 30 minutes).
    - `CleanupAbandonedPushesAsync()`: Background task running every 15 minutes. Finds push operations older than 30 minutes that never completed. Regenerates credentials to invalidate them. Marks the deployment as `Failed` if still in `Pushing` state.
    - **Concurrent push handling:** If a user starts a second push while a first is in progress, the Deploy API generates new credentials (invalidating the first push's credentials). The first push will fail with an auth error. The CLI should detect this and advise the user to retry.
    - **Push idempotency:** `POST /api/deploy/push` is not idempotent (each call generates new credentials). `POST /api/deploy/activate` should be idempotent for the same image digest — activating an already-active image with the same digest is a no-op.
    - Uses Azure SDK or REST API.
11. **Implement Deploy API endpoints:**
    - `POST /api/deploy/push` — Validate auth, check entitlements, check deployment exists (update) or create, return ACR push credentials.
    - `POST /api/deploy/activate` — Validate image reference. Resolve the image tag to an **immutable digest** (`@sha256:...`) by querying ACR before passing to the Runtime Manager — this prevents TOCTOU attacks where the tag is replaced between push and pull. Decrypt encrypted env vars (Deploy API is the sole decryptor). Call Runtime Manager to start container with the digest reference and plaintext env vars. Wait for health check. Return public URL. Idempotent for the same image digest (re-activating an already-running container with the same digest is a no-op).
    - `GET /api/deploy/deployments` — List user's deployments with status.
    - `GET /api/deploy/deployments/{name}` — Deployment detail with resource usage.
    - `GET /api/deploy/deployments/{name}/logs` — Stream logs from Runtime Manager.
    - `POST /api/deploy/deployments/{name}/restart` — Restart via Runtime Manager.
    - `POST /api/deploy/deployments/{name}/stop` — Stop via Runtime Manager.
    - `DELETE /api/deploy/deployments/{name}` — Stop, remove container, delete from DB.
    - `PUT /api/deploy/deployments/{name}/env` — Set environment variables (encrypted).
    - `GET /api/deploy/deployments/{name}/env` — List env var keys (not values).
    - `DELETE /api/deploy/deployments/{name}/env/{key}` — Remove env var.
12. **Implement email verification and entitlement gates.** Deployment creation requires:
    - `emailVerified` (from token validation response). Return 403 with `EMAIL_NOT_VERIFIED` code if not verified.
    - `deploy` entitlement is not null (from entitlements response). Return 403 with `DEPLOY_NOT_ENABLED` code if the user has no Deploy entitlement. During private beta, this requires the operator to have added the user to the beta allowlist (M1). After M7, this requires an active Deploy subscription.
    - Deployment count within `maxDeployments` quota. Return 403 with `PLAN_LIMIT_EXCEEDED` if exceeded.
13. **Implement deployment name validation.** Reuse `SubdomainName.IsValid` pattern. Check against reserved names list (from architecture §2). Check uniqueness in Deploy DB.
14. **Implement usage reporting background service.** Every 5 minutes, aggregate compute-minutes (container uptime) and flush to Core via `POST /api/internal/usage`. **Core unavailability handling:** If Core is unreachable, buffer usage records in the Deploy database (`PendingUsageFlush` table). On the next successful flush, include buffered records. Records are never lost — only delayed. Each flush attempt is idempotent: include a `flushId` (UUID) and `periodStart`/`periodEnd` timestamps so Core can deduplicate re-sent records.
15. **Write Dockerfile.** Multi-stage: SDK build → aspnet runtime. `USER app`. No Docker socket. Bind-mount Unix socket and key directory.
16. **Add to `deploy-vm/docker-compose.yml`.** Deploy API on `infra-net`. Bind-mount `/run/awid-runtime/awid-runtime.sock` (for Runtime Manager communication) and `/var/lib/awid-deploy/keys/` (for Data Protection key ring — Deploy API is the sole accessor). Also bind-mount the certificate PFX directory (read-only, see certificate lifecycle). Do **not** mount the key directory into any other container.
17. **Implement partial failure recovery.** Deployment operations touch three systems (Deploy database, Docker/Runtime Manager, Caddy). If any step fails mid-operation:
    - **Push started, never completed:** Cleanup task invalidates credentials after 30 minutes (see RegistryService).
    - **Activate: container started but health check failed:** Runtime Manager stops the container. Deploy API marks deployment as `Failed`. User can retry.
    - **Delete: container stopped but network not removed:** Next startup recovery (M2 task 9) cleans up orphaned networks.
    - **Caddy route added but container crashed:** Health checker detects failure and restarts. If crash-looping, route is removed when deployment is stopped.
    - All state transitions are recorded as `DeploymentEvent` entries for auditability.
18. **Write integration tests.** Test auth flow (valid token, expired, revoked, Core down with cache). Test deployment CRUD. Test env var encryption round-trip. Test deployment name validation and reserved names. Test partial failure scenarios: push abandoned, activate fails mid-way, delete interrupted.

**Required tests:**

| Test | Validates |
|------|-----------|
| Push flow with valid credentials → deployment created, push credentials returned | Happy path |
| Activate with valid image → container running, URL returned | End-to-end deploy |
| Auth with valid `mt_` token → user context set | Token validation |
| Auth with expired token → 401 | Expiry enforcement |
| Auth with Core down + cached token → succeeds | Cache resilience |
| Auth with Core down + no cache → 503 | Fail-safe |
| Env var set → encrypted in DB, decrypted at container start | Secret management |
| Deployment name "deploy" → 409 reserved | Reserved names |
| Unverified email → 403 `EMAIL_NOT_VERIFIED` | Verification gate |
| Delete deployment → container stopped, network removed, DB deleted | Cleanup |

**Acceptance criteria:**

- Deploy API running as a container on the Deploy VM.
- Full deployment lifecycle: push credentials → activate → running → logs → stop → delete.
- Authentication via Core with caching.
- Environment variables encrypted at rest.
- Deployment names validated and unique.

**Security considerations:**

- Deploy API has no Docker socket access.
- Environment variables encrypted with host-protected keyring.
- Auth cache limits revoked-token exposure to 5 minutes.
- All endpoints require valid access token.

**Deployment and rollback:**

- Deploy API is a Docker container on the Deploy VM. Update by pulling a new image and restarting.
- Database migrations run manually before updating the container (same pattern as Core).
- Rollback: restart previous container image. Reverse migration only if needed (design migrations to be backward-compatible).

**Definition of done:** A user can push an image and have it running at `<name>.awid.tech` with environment variables and health checks. All tests pass.

---

### M4: CLI Deploy Commands

**Objective:** Add `awid deploy` commands to the existing CLI. Users can initialize a project, build and push an image, manage deployments, and stream logs — all from the terminal.

**Dependencies:** M3 (Deploy API must be running).

**Repository changes:**

| Path | Change |
|------|--------|
| `Awid.Cli/Deploy/` | New directory with all deploy command implementations |
| `Awid.Cli/Deploy/DeployCommands.cs` | Command dispatch for `deploy init`, `push`, `status`, `logs`, `stop`, `delete`, `list`, `env` |
| `Awid.Cli/Deploy/ProjectDetector.cs` | Detect runtime from project files (Dockerfile, csproj, package.json, pyproject.toml) |
| `Awid.Cli/Deploy/DockerfileGenerator.cs` | Generate Dockerfile from templates for .NET and Node.js (Python deferred) |
| `Awid.Cli/Deploy/Templates/` | Embedded Dockerfile templates |
| `Awid.Cli/Deploy/TomlConfig.cs` | Read/write `awid.toml` configuration |
| `Awid.Cli/Deploy/DockerRunner.cs` | Invoke `docker build`, `docker login`, `docker push` via process execution |
| `Awid.Cli/Deploy/DeployApiClient.cs` | HTTP client for `deploy.awid.tech` API |
| `Awid.Cli/CliApp.cs` | Extend `HelpText`, add `deploy` command dispatch |
| `Awid.Cli/Configuration/CliSettings.cs` | Add `DeployGateway` setting (default: `https://deploy.awid.tech`) |
| `Awid.Tests/Cli/DeployCliTests.cs` | New: CLI command tests |

**Implementation tasks (in order):**

1. **Extend `CliApp` with `deploy` dispatch.** Route `awid deploy <subcommand>` to `DeployCommands`. Update `HelpText` to include deploy commands.
2. **Implement `awid deploy init`.** Create or extend `awid.toml`. Detect runtime via `ProjectDetector`. Prompt for deployment name (default: directory name, validated via `SubdomainName.IsValid`). Write `[deploy]` section with name, detected runtime, port default.
3. **Implement `ProjectDetector`.** Check in priority order: `Dockerfile` → `*.csproj`/`*.sln` → `package.json` → error. Python detection (`requirements.txt`/`pyproject.toml`) is deferred until Python templates are tested. For .NET: extract assembly name from csproj XML. For Node.js: read `scripts.start` from `package.json`.
4. **Implement `DockerfileGenerator`.** Embedded templates for .NET and Node.js. Parameterized: base image version, assembly name, start script, port. Node.js template uses selective COPY (not `COPY /app .`). .NET template uses `ASPNETCORE_HTTP_PORTS`. All templates use non-root user. **Python: explicitly deferred.** Python Dockerfile template is deferred until it can receive complete testing (virtualenv handling, pip vs poetry vs uv, WSGI/ASGI server selection). Do not claim Python support without evidence that the template works across common Python project structures.
   - **`.dockerignore` generation:** When generating a Dockerfile, also generate a `.dockerignore` file (or validate an existing one) that excludes: `.env`, `.env.*`, `*.pem`, `*.key`, `*.pfx`, `.git/`, `node_modules/` (for Node.js), `bin/`, `obj/` (for .NET), `__pycache__/`, `.venv/`, and any file matching common secret patterns. Warn the user if the build context contains files that match secret patterns.
5. **Implement `DockerRunner`.** Spawn `docker build` and `docker push` as child processes. Capture stdout/stderr for progress display. Requirements:
   - **Docker availability check:** Before any operation, verify Docker is installed (`docker --version`) and the daemon is running (`docker info`). If Docker is not installed, print a clear error with install URL. If the daemon is not running, print "Docker daemon is not running" — do not attempt to start it.
   - **Temporary `DOCKER_CONFIG`:** Set `DOCKER_CONFIG` environment variable to a temporary directory before `docker login` and `docker push`. This prevents credentials from being written to the user's `~/.docker/config.json`. Clean up the temporary directory after push completes — **including on cancellation (Ctrl+C) and on failure**. Register a cleanup handler that runs on process exit/cancellation.
   - **`--password-stdin`:** Always use `--password-stdin` for `docker login` to prevent the password from appearing in shell history or process listings.
   - **Process management:** Set timeouts: `docker build` (10 minutes default), `docker push` (10 minutes default). Propagate Ctrl+C / SIGINT to child processes. Return meaningful exit codes: 0 (success), 1 (build failed), 2 (push failed), 3 (activation failed), 4 (Docker not available).
   - **Cross-platform:** On Windows, use `%TEMP%` for the temporary directory. On macOS (Intel and ARM) and Linux, use `$TMPDIR` or `/tmp`. Test that `docker build` works with Docker Desktop (macOS/Windows) and Docker Engine (Linux). Note: Docker Desktop on macOS ARM uses Rosetta for x86 images — the generated Dockerfiles target `linux/amd64` (matching the Deploy VM).
6. **Implement `DeployApiClient`.** HTTP client for `deploy.awid.tech`. Methods mirror API endpoints. Uses the same `mt_` access token from the CLI credential store. Handles errors: 401 → "Please run `awid login` first.", 403 → "Email not verified.", 503 → "Deploy service unavailable."
7. **Implement `awid deploy push`.** Full flow: read `awid.toml` → check Docker → call API for push credentials → generate or use Dockerfile → `docker build` → `docker login` (temp config) → `docker push` → `docker logout` / cleanup temp → call activate endpoint → wait for health check → print URL.
8. **Implement `awid deploy status`.** Call API, print deployment name, URL, status, resource usage, health check state, last deployed time.
9. **Implement `awid deploy logs`.** Call API log-streaming endpoint. Print lines to stdout. Support `--follow` for continuous streaming. Support `--tail N`.
10. **Implement `awid deploy list`.** Call API, print table of deployments with name, URL, status.
11. **Implement `awid deploy stop` / `awid deploy delete`.** Call API endpoints. Confirm before delete.
12. **Implement `awid deploy restart`.** Call API restart endpoint.
13. **Implement `awid deploy env set KEY=VALUE`, `env list`, `env unset KEY`.** Call API env endpoints.
14. **Write tests.** Test project detection for each runtime. Test Dockerfile generation. Test `awid.toml` parsing and generation. Test command dispatch.

**Required tests:**

| Test | Validates |
|------|-----------|
| `ProjectDetector` with csproj → `dotnet` | .NET detection |
| `ProjectDetector` with package.json → `node` | Node.js detection |
| `ProjectDetector` with Dockerfile + csproj → `dockerfile` (priority) | Dockerfile priority |
| `ProjectDetector` with nothing → error | No-match error |
| `DockerfileGenerator` for .NET → valid Dockerfile with `ASPNETCORE_HTTP_PORTS` | Template correctness |
| `DockerfileGenerator` for Node.js → selective COPY, no build-stage `node_modules` | Template correctness |
| `awid deploy init` creates valid `awid.toml` | Config generation |
| `DeployApiClient` with 401 → descriptive error message | Error handling |

**Acceptance criteria:**

- `awid deploy push` works end-to-end: build → push → deploy → print URL.
- `awid deploy logs --follow` streams container output.
- `awid deploy env set` / `list` / `unset` manage environment variables.
- Docker credentials are cleaned up after push.
- All CLI tests pass.
- `awid --help` shows deploy commands.

**Security considerations:**

- Docker credentials stored in temporary directory, deleted after push.
- Access token read from the same credential store as tunnel auth.
- Environment variable values are sent over HTTPS, never logged by the CLI.

**Deployment and rollback:**

- CLI is distributed as a self-contained binary. New version published via the existing release pipeline (`release.yml` → `publish-release.yml`).
- Old CLI versions continue to work for tunnel commands. Deploy commands require the new version.

**Definition of done:** A developer can `awid deploy push` a .NET or Node.js app and see it running at `<name>.awid.tech`. Python support is explicitly deferred until template testing is complete. Cross-platform verification (Windows, macOS Intel/ARM, Linux) is completed in M6.

---

### M5: Dashboard Integration

**Objective:** Add Deploy pages to the existing dashboard. Users can view deployments, stream logs, manage environment variables, and see deployment status — all from the browser.

**Dependencies:** M3 (Deploy API must be running).

**Can run in parallel with M4.**

**Repository changes:**

| Path | Change |
|------|--------|
| `dashboard/src/routes.ts` | Add `deployments` to route constants |
| `dashboard/src/App.tsx` | Add deployment routes under `/dashboard` |
| `dashboard/src/api.ts` | Add Deploy API types and methods |
| `dashboard/src/components/Layout.tsx` | Add "Deployments" nav item |
| `dashboard/src/pages/DeploymentsPage.tsx` | New: deployment list |
| `dashboard/src/pages/DeploymentDetailPage.tsx` | New: deployment detail with logs, env vars, actions |
| `dashboard/src/pages/OverviewPage.tsx` | Extend to show deployment summary alongside tunnels |
| `dashboard/src/pages/UsagePage.tsx` | Extend to show deploy usage metrics |
| `dashboard/src/styles/components.css` | New styles for deployment components |
| `Awid.Gateway/GatewayApplication.cs` | Deploy proxy middleware already added in M1 (`DeployProxy.cs`). No additional Gateway changes needed in M5. |

**Dashboard architecture decision: Gateway proxy (confirmed).**

The dashboard is served by the Gateway on the Tunnel VPS. The Deploy API runs on a different VM. The Gateway proxies `/api/deploy/*` requests to the Deploy API. This decision is confirmed and implemented in M1 (`DeployProxy.cs`).

The browser never communicates directly with the Deploy API. No CORS configuration is needed. The browser uses the same cookie auth it already has. Service credentials are never exposed to JavaScript.

**Authentication and security requirements (enforced by M1's DeployProxy and M3's AuthFilter):**

- Gateway validates session cookie and CSRF header before proxying.
- Gateway strips all incoming `X-Awid-*` headers, then adds trusted identity headers from the validated session.
- Gateway adds the Gateway-to-Deploy service token (distinct from Deploy-to-Core token).
- Deploy API rejects identity headers unless accompanied by a valid service token.
- Environment variable **values** must never appear in list responses or server logs. The `GET /api/deploy/deployments/{name}/env` endpoint returns keys only.
- All Deploy API responses to the dashboard are scoped to the authenticated user's deployments.

**Proxy behavior for streaming and errors:**

| Scenario | Behavior |
|----------|----------|
| SSE / log streaming | Gateway holds connection open, streams response chunks. 30-minute timeout. Browser disconnect cancels upstream request. |
| Request cancellation | Gateway propagates `CancellationToken`. Non-streaming timeout: 30 seconds → 504. |
| Deploy API unavailable | 503 with `Retry-After`. Dashboard shows "Deploy service unavailable" state. |
| Deploy API returns error | Proxied through as-is. Dashboard shows appropriate error state with retry option for transient errors. |

**Implementation tasks (in order):**
1. **Add Deploy types to `api.ts`.** `Deployment`, `DeploymentDetail`, `DeploymentEnvVar`, `DeploymentEvent`, `DeploymentLog`. API methods: `listDeployments`, `getDeployment`, `streamLogs`, `stopDeployment`, `deleteDeployment`, `restartDeployment`, `setEnvVar`, `listEnvVars`, `deleteEnvVar`. All calls go to `/api/deploy/*` on the same origin (Gateway proxy, configured in M1). No CORS, no separate auth — the existing session cookie is used.
2. **Add "Deployments" to sidebar navigation.** In `Layout.tsx`, add nav item after "Tunnels". Use the same icon style. Show deployment count badge (if > 0).
3. **Build `DeploymentsPage`.** Table of deployments: name, URL (clickable), status (color-coded badge), runtime, last deployed. Empty state: "No deployments yet. Deploy your first app with `awid deploy push`." Link to CLI docs.
4. **Build `DeploymentDetailPage`.** Route: `/dashboard/deployments/:name`. Sections: status card (name, URL, status, resource usage, health), log viewer (streaming), environment variables (key list with set/unset), actions (restart, stop, delete with confirmation).
5. **Build log viewer component.** Auto-scrolling log view. Connect to SSE or polling endpoint via the Gateway proxy. Show timestamps. "Follow" toggle. "Clear" button. When the user navigates away or closes the viewer, explicitly close the SSE connection to release the upstream proxy connection and server resources.
6. **Build env var editor.** List of keys only (values are **never** returned by the API — not hidden, not masked, not present in the response at all). "Add variable" form (key + value input). "Delete" with confirmation. Value input is `type="password"` with toggle visibility. Never log environment variable values in the browser console.
7. **Extend `OverviewPage`.** Add a "Deployments" card alongside the existing "Tunnels" card. Show count, status summary.
8. **Extend `UsagePage`.** Add Deploy metrics tab: compute-minutes, bandwidth.
9. **Handle states.** Loading spinner (reuse existing `Loading` component). Error states: Deploy API unavailable → "Deploy service is temporarily unavailable" with retry button. Mutation errors → specific error message from API response with retry option for transient errors. Empty states with helpful guidance. Responsive design (same breakpoints as existing pages).
10. **Write tests.** Component tests with `@testing-library/react` for key interactions (deployment list rendering, log streaming, env var management).

**Required tests:**

| Test | Validates |
|------|-----------|
| DeploymentsPage renders deployment list | List rendering |
| DeploymentsPage empty state shows guidance | Empty state |
| DeploymentDetailPage shows status and actions | Detail view |
| Env var editor adds and removes variables | Env var management |
| Log viewer auto-scrolls | Log display |
| Navigation includes Deployments link | Nav integration |

**Acceptance criteria:**

- Deployments page shows all user deployments with status.
- Deployment detail page shows logs, env vars, and actions.
- All existing dashboard pages work unchanged.
- Responsive layout works on mobile and desktop.
- Consistent with existing AWID design system (plum-night/warm-sand themes).

**Security considerations:**

- Environment variable values are never returned by the API to the browser — the endpoint returns keys only, not masked or hidden values. Values exist only in the Deploy database (encrypted) and in running containers.
- CSRF protection (`X-Awid-Csrf` header) enforced by the Gateway proxy on all mutation requests (POST, PUT, DELETE).
- Gateway proxy validates session before forwarding to Deploy API. Strips all incoming `X-Awid-*` headers, adds trusted identity from the validated session.
- All dashboard requests are scoped to the authenticated user's deployments. The Deploy API enforces ownership — the dashboard cannot access another user's deployments even if it constructs the URL manually.

**Deployment and rollback:**

- Dashboard is built by the existing Dockerfile (Vite build → `dist/` → Gateway `wwwroot`). New pages are included automatically.
- Rollback: deploy previous Gateway image. Old dashboard doesn't have deploy routes — users see 404 for `/dashboard/deployments`.

**Definition of done:** Users can view and manage deployments from the browser. Logs stream in real time. Environment variables can be set and removed. All tests pass.

---

### M6: Private Beta Hardening

**Objective:** Stabilize the platform for a small number of invited users. Implement backup automation, monitoring, operator tooling, and end-to-end testing. Fix issues found during internal testing.

**Dependencies:** M4 and M5 complete.

**This is the gate for inviting external beta users.**

**Repository changes:**

| Path | Change |
|------|--------|
| `deploy-vm/backup.sh` | New: pg_dump to Azure Blob Storage, Caddy data backup |
| `deploy-vm/restore.sh` | New: restore procedure script |
| `Awid.Deploy/Api/OperatorEndpoints.cs` | New: `DELETE /api/operator/deployments/{name}` (same SHA-256 token pattern) |
| `Awid.Runtime/MetricsExporter.cs` | New: Prometheus metrics endpoint for container stats |
| `Awid.Tests/Deploy/EndToEndDeployTests.cs` | New: full push→deploy→verify→delete test |
| `.github/workflows/ci.yml` | Extend: build `Awid.Deploy` and `Awid.Runtime`, run deploy tests |
| `docs/deploy-operations.md` | New: operations runbook |

**Implementation tasks (in order):**

1. **Implement backup automation.** `deploy-vm/backup.sh` must include **all** material needed to restore the platform:
   - **Deploy PostgreSQL:** Daily `pg_dump --format=custom` to Azure Blob Storage (cool tier, 14-day retention).
   - **Data Protection key ring:** `/var/lib/awid-deploy/keys/` — weekly tar. Without these files, encrypted environment variables in the database are irrecoverable.
   - **Data Protection certificate:** `/var/lib/awid-deploy/cert/deploy-dp.pfx` — weekly tar. Without this PFX file, key-ring XML files from backups cannot be decrypted. The PFX file and its password together with the key-ring XML files are sufficient to decrypt all user secrets.
   - **Caddy data volume:** Weekly tar of `caddy_data` volume (ACME account, certificates). Without this, Caddy must re-obtain certificates (minutes of downtime, rate limit risk).
   - **Caddy configuration:** Git-tracked in `deploy-vm/` — no backup needed beyond the repository.
   - **Deployment metadata:** Included in the PostgreSQL dump (deployment records, image references, encrypted env vars).
   - **Backup encryption:** All backup archives must be encrypted at rest (`gpg --symmetric --cipher-algo AES256` or equivalent). The backup contains the PFX, key-ring, and database — together these can decrypt all user secrets. Store the backup encryption passphrase separately from the backups (e.g., in a password manager, not on the Deploy VM).
   - **Access restriction:** Azure Blob Storage container must have no public access. Use a dedicated storage account or container with SAS tokens scoped to the backup service only.
   - **Retention:** 14 days for daily database dumps, 4 weeks for weekly key/cert/Caddy backups.
   - Cron job on the Deploy VM (`0 2 * * *` for daily, `0 3 * * 0` for weekly).
2. **Test restore procedure.** The restore test must demonstrate that **existing deployments and encrypted environment variables can be recovered**, not merely that PostgreSQL starts:
   (a) Provision a clean VM (or wipe the data volume on a snapshot).
   (b) Restore PostgreSQL from the latest backup: `pg_restore --clean --if-exists -d awid_deploy backup.dump`.
   (c) Restore key-ring directory to `/var/lib/awid-deploy/keys/`. Set permissions (`0700`, owned by `awid-deploy-api`).
   (d) Restore PFX certificate to `/var/lib/awid-deploy/cert/deploy-dp.pfx`. Set permissions (`0600`, owned by `awid-deploy-api`).
   (e) Start Deploy API. Verify it starts without errors (can read key ring, can decrypt with certificate).
   (f) **Critical verification:** Read an encrypted environment variable for an existing deployment via the API or a test endpoint. Verify it decrypts to the expected value. If decryption fails, the backup is incomplete or the wrong PFX was restored.
   (g) Pull images from ACR for each deployment.
   (h) Start containers via Runtime Manager. Verify health checks pass.
   (i) Document any data loss (records created between last backup and failure).
   Run this test at least once before admitting beta users, and monthly thereafter.
3. **Implement operator deployment endpoint.** `DELETE /api/operator/deployments/{name}` with the same `OperatorTokenSha256` pattern. Force-stops a deployment regardless of ownership. Logs the action.
4. **Add monitoring.** Prometheus metrics from the Runtime Manager: container count, per-container CPU/memory/disk, health check status, restart count. Expose on a metrics endpoint (localhost only or via the Runtime Manager socket).
5. **Add alerting.** Basic alerting rules: disk >80%, memory >85%, any container in CrashLooping, Caddy certificate expiry <7 days. Initially: script-based checks that send email via Azure Communication Services (reuse existing email sender pattern).
6. **End-to-end deploy test in CI.** New CI job: start Deploy API + Runtime Manager in Docker, push a test image, verify container starts, verify Caddy route, verify health check, stop and delete.
7. **Cross-platform CLI verification.** Verify `awid deploy` commands work on Windows, macOS (Intel + ARM), and Linux. Ensure Docker Desktop and Docker Engine compatibility.
8. **Extend CI workflow.** Add `Awid.Deploy` and `Awid.Runtime` to the build and test steps. Run deploy-specific tests.
9. **Internal testing period.** Deploy the operator's own projects. Run for at least 1 week under real usage. Fix issues.
10. **Write operations runbook.** `docs/deploy-operations.md`: how to monitor, backup/restore, stop an abusive deployment, upgrade the Deploy VM, rotate service tokens.

**Required tests:**

| Test | Validates |
|------|-----------|
| End-to-end: push .NET app → running at URL → health check passes → stop → delete | Full lifecycle |
| End-to-end: push Node.js app → running at URL | Multi-runtime |
| Backup + restore → deployments recoverable AND encrypted env vars decryptable | Data protection (verifies PFX + key ring + database) |
| Operator delete → container stopped regardless of owner | Abuse handling |
| Container crash → restart with back-off → CrashLooping after 5 failures | Crash recovery |
| Deploy VM reboot → containers restart, Caddy routes restored | Recovery |

**Acceptance criteria:**

- Automated daily backups running.
- Restore procedure tested and documented.
- Operator can force-stop any deployment.
- CI builds and tests all Deploy projects.
- End-to-end deploy test passes in CI.
- Platform has been running the operator's own deployments for ≥1 week.

**Security considerations:**

- Backup archives contain the PFX certificate, key-ring XML, and database — together these can decrypt all user secrets. Archives must be encrypted at rest (GPG or equivalent). Backup encryption passphrase stored separately from the backups. Azure Blob Storage container has no public access.
- Operator token must be different from the service token (separate config key).
- Monitor for unusual container behavior (sustained 100% CPU, network anomalies).

**Definition of done:** Private beta ready. Operator has confidence in the platform's stability through internal testing.

---

### M7: Billing and Subscriptions

**Objective:** Add billing entities to Core, integrate a payment provider, enforce entitlements, and display billing in the dashboard. Users can subscribe to Tunnel-only, Deploy-only, or both.

**Dependencies:** M6 (platform must be stable before monetizing).

**Repository changes:**

| Path | Change |
|------|--------|
| `Awid.ControlPlane/Data/Entities.cs` | Add `Subscription`, `SubscriptionItem` entities. `ProductEntitlement` is a computed DTO, not a persisted entity. Add `ProcessedWebhookEvent` for webhook idempotency. |
| `Awid.ControlPlane/Data/AwidDbContext.cs` | Add new entity DbSets and configuration |
| `Awid.ControlPlane/Data/Migrations/` | New migration for billing entities |
| `Awid.ControlPlane/Services/BillingService.cs` | New: subscription management, entitlement resolution |
| `Awid.ControlPlane/Services/EntitlementService.cs` | New: resolve user's active entitlements from subscription items |
| `Awid.Gateway/ControlPlane/ApiEndpoints.cs` | Add billing/subscription endpoints: `GET /api/billing/subscription`, `POST /api/billing/checkout`, `POST /api/billing/portal`, `POST /api/billing/webhook` |
| `Awid.Gateway/ControlPlane/InternalEndpoints.cs` | Update `GET /api/internal/users/{id}/entitlements` to return real entitlements |
| `dashboard/src/pages/BillingPage.tsx` | New: subscription management UI |
| `dashboard/src/api.ts` | Add billing types and methods |

**Implementation tasks (in order):**

1. **Design billing entities.** `Subscription` (Id, UserId, StripeSubscriptionId, Status, StartedAt, CancelledAt, CurrentPeriodEnd). `SubscriptionItem` (Id, SubscriptionId, ProductId ["tunnel"/"deploy"], PriceId, TierId). `ProductEntitlement` is **computed at query time** from active `SubscriptionItem` rows — it is not persisted as a database entity. This avoids stale entitlement data and ensures entitlements always reflect the current subscription state. The `EntitlementService` resolves subscription items into entitlement DTOs.
2. **Create EF Core migration.** Add billing tables. Existing users have no subscription (free tier).
3. **Implement `EntitlementService`.** Given a user ID, resolve their active subscription items into a unified entitlement response. Free tier defaults when no subscription exists.
4. **Update internal entitlements endpoint.** Replace hardcoded free-tier response with actual entitlement resolution.
5. **Implement payment provider integration.** Based on the chosen provider (see Unresolved Decisions §8). Regardless of provider, the integration must support: create checkout session, handle payment webhooks, manage subscription lifecycle (active, past-due, cancelled), customer portal for self-service management.
6. **Implement billing API endpoints.** `GET /api/billing/subscription` → current plan. `POST /api/billing/checkout` → create checkout session for a product add-on. `POST /api/billing/portal` → redirect to self-service portal. `POST /api/billing/webhook` → handle payment events.
7. **Enforce entitlements in Deploy API.** On `POST /api/deploy/push`: check `deploy` entitlement exists and deployment count is within quota. On resource allocation: check memory/CPU limits match entitlement tier. Return 403 with `PLAN_LIMIT_EXCEEDED` code.
8. **Enforce entitlements in Gateway.** On subdomain reservation: check tunnel entitlement tier. On tunnel creation: check max tunnels limit.
9. **Build billing dashboard page.** Show current plan, active products, usage summary, upgrade/downgrade buttons, payment history. Link to customer portal.
10. **Handle payment failures and grace periods.**
    - Past-due subscription → show warning banner in dashboard with payment retry link.
    - Grace period: 7 days from first failed payment.
    - After grace period → subscription downgraded to free-tier entitlements. Existing running deployments continue serving traffic but cannot be updated, restarted, or scaled. New deployments are blocked. The user must resolve payment to restore full access.
    - Subscription cancelled → immediate downgrade to free tier after current period ends. Running deployments above the free-tier limit are **not** stopped automatically (data safety) but cannot be restarted if they stop.
11. **Implement webhook idempotency.** Each webhook event has a provider-assigned event ID. Store processed event IDs in a `ProcessedWebhookEvent` table (Id, EventId, EventType, ProcessedAt). Before processing, check if the event ID already exists — if so, return 200 without re-processing. This prevents duplicate subscription activations, double-downgrades, or repeated entitlement changes from webhook retries.
12. **Write integration tests.** Test entitlement resolution for each combination (free, tunnel-only, deploy-only, bundle, beta-allowlist-only). Test plan limits enforcement. Test webhook handling with duplicate event IDs (verify idempotency). Test grace period: subscription past-due → warning → grace period expires → free tier. Test transition from beta allowlist to billing: user with beta entitlement subscribes → billing entitlement replaces beta; user with beta entitlement doesn't subscribe → operator revokes beta → user loses access.

**Required tests:**

| Test | Validates |
|------|-----------|
| Free user → free-tier entitlements | Default behavior |
| Tunnel subscriber → tunnel entitlements, no deploy | Product isolation |
| Deploy subscriber → deploy entitlements, no tunnel extras | Product isolation |
| Bundle subscriber → both products | Combined plan |
| Deploy push exceeding quota → 403 | Limit enforcement |
| Webhook: subscription created → entitlements updated | Payment integration |
| Webhook: subscription cancelled → reduced to free tier | Downgrade |

**Acceptance criteria:**

- Users can subscribe to Tunnel, Deploy, or both.
- Entitlements correctly enforced in both Gateway and Deploy API.
- Dashboard shows plan, usage, and upgrade options.
- Payment webhook processing is reliable and idempotent.

**Security considerations:**

- Webhook endpoint must verify the payment provider's signature.
- Never store full payment card details.
- Billing endpoints require authentication.

**Deployment and rollback:**

- Billing migration is additive (new tables). Rollback by deploying previous Gateway version — new tables are ignored.
- Payment provider integration is configured via environment variables. Can be disabled by removing the config.

**Definition of done:** Users can pay for Tunnel, Deploy, or both. Entitlements are enforced. Dashboard shows billing status.

---

### M8: Public Launch Hardening

**Objective:** Harden the platform for untrusted public users. Install gVisor, add image scanning, implement egress controls, and pass a security review.

**Dependencies:** M6 (platform stability). M8 preparatory work (gVisor, Trivy, egress controls) can begin after M6, in parallel with M7. However, the **public-launch gate** — the final acceptance that allows untrusted public users — requires **both M7 and M8** to be complete. Billing must be enforced before public launch; security review must pass before public launch. Neither can be skipped.

**This is the gate for public launch. Both billing (M7) and security (M8) must pass before opening to untrusted users.**

**Repository changes:**

| Path | Change |
|------|--------|
| `Awid.Runtime/ContainerManager.cs` | Switch to gVisor (`runsc`) runtime |
| `Awid.Runtime/ImageScanner.cs` | New: Trivy integration for image scanning on push |
| `deploy-vm/docker-daemon.json` | Configure `runsc` as default runtime |
| `deploy-vm/install-gvisor.sh` | New: gVisor installation script |
| `docs/security-review.md` | New: security review findings and remediations |

**Implementation tasks (in order):**

1. **Install gVisor on the Deploy VM.** Install `runsc`. Configure Docker to use `runsc` as the default runtime. Verify existing workloads run correctly under gVisor.
2. **Benchmark gVisor performance.** Run representative .NET and Node.js workloads under `runsc` vs `runc`. Measure: cold start time, request latency, throughput, memory overhead. Document results. Acceptable if overhead is <20% for typical web workloads.
3. **Integrate Trivy image scanning.** Scan images after push, before activation. Block deployment of images with critical CVEs. Return scan results to the CLI. Make scanning optional (skip with `--skip-scan` flag) during private beta transition.
4. **Implement egress rate limiting.** Connection-rate limiting per container. Bandwidth metering per deployment. Configurable limits per entitlement tier.
5. **Implement abuse detection alerting.** Alert on: sustained 100% CPU, unusual outbound connection patterns, high error rates. Initially alert-only (no automatic action).
6. **Security review.** Review: container isolation (gVisor + hardening), network restrictions (iptables rules), API authentication, secret management, privilege boundaries. Document findings. Remediate critical/high findings.
7. **Load testing.** The VM **must** be resized to at least B4ms (4 vCPU, 16 GB) or D4s_v5 before this test. The load test validates the public-launch VM configuration, not the initial beta B2ms.
   - Deploy 30 concurrent containers (256 MB each, ~8.6 GB total + 1.4 GB infrastructure = ~10 GB; requires 16 GB VM).
   - Simulate traffic: 100 req/s distributed across all 30 deployments.
   - Measure: per-container response latency (p50, p95, p99), aggregate CPU/memory utilization, health check success rate, Caddy routing latency.
   - Verify: no container OOM kills, health checks continue passing, Caddy routing stable under load, Deploy API responsive for management operations.
   - Record infrastructure utilization metrics to establish capacity ceiling and inform VM sizing for production.
   - If 30 deployments cannot be sustained on B4ms, document the actual ceiling and whether D4s_v5 (non-burstable) resolves it.
8. **Update documentation.** User-facing deployment guides, CLI reference, troubleshooting. Security model documentation for users.
9. **Remove private-beta restrictions.** Remove invite-only gate. Enable self-service registration for Deploy.

**Required tests:**

| Test | Validates |
|------|-----------|
| .NET app runs correctly under gVisor | Runtime compatibility |
| Node.js app runs correctly under gVisor | Runtime compatibility |
| Trivy scan blocks image with critical CVE | Image scanning |
| 30 concurrent deployments on B4ms/D4s_v5 → all healthy under simulated traffic | Scale (requires VM resize from B2ms) |
| Container escape attempt (e.g., mount /proc/sysrq-trigger) → blocked by gVisor | Isolation |
| Security review findings → all critical/high remediated | Security |

**Acceptance criteria:**

- gVisor is the default container runtime.
- Image scanning blocks critical vulnerabilities.
- 30+ concurrent deployments stable under load on B4ms or D4s_v5 (VM must be resized before this test).
- Security review completed with no unresolved critical/high findings.
- User documentation published.

**Definition of done:** Platform is safe for untrusted public workloads. Public launch.

---

## 6. Testing and Acceptance Matrix

### Test categories by milestone

| Category | M0 | M1 | M2 | M3 | M4 | M5 | M6 | M7 | M8 |
|----------|----|----|----|----|----|----|----|----|----| 
| Infrastructure validation | ✓ | | | | | | ✓ | | |
| Unit tests | | ✓ | ✓ | ✓ | ✓ | | | ✓ | |
| Integration tests (in-process) | | ✓ | | ✓ | | | | ✓ | |
| CLI tests | | | | | ✓ | | ✓ | | |
| Dashboard tests (vitest) | | | | | | ✓ | | ✓ | |
| End-to-end deploy tests | | | | | | | ✓ | | ✓ |
| Security tests | ✓ | ✓ | ✓ | ✓ | | | | | ✓ |
| Performance/load tests | | | | | | | | | ✓ |
| Cross-platform verification | | | | | | | ✓ | | |
| Backup/restore tests | | | | | | | ✓ | | |

### Test infrastructure

| Component | How it's tested |
|-----------|----------------|
| Core private API | Extend existing `GatewayHost` harness. Use `TestTokens` with a service-token static token for internal endpoints. |
| Deploy API | New `DeployHost` harness (same pattern as `GatewayHost`). In-process Kestrel on ephemeral port. PostgreSQL test database (reuse `PostgresTestDatabase` pattern). |
| Runtime Manager | Unit tests for validation logic, health checker state machine, request contract enforcement. Integration tests require Docker — run in CI with Docker-in-Docker or on a dedicated test VM. |
| CLI deploy commands | Unit tests for project detection, Dockerfile generation, config parsing. Integration tests mock the Deploy API responses. |
| Dashboard | Vitest + React Testing Library for component tests. No E2E browser tests in MVP. |
| End-to-end | CI job that runs the full stack (Gateway + Deploy API + Runtime Manager + Docker) and executes a push→deploy→verify→delete sequence. |

### CI pipeline extension

```yaml
# New jobs added to ci.yml:

deploy-api:
  name: Deploy API build and tests
  runs-on: ubuntu-latest
  services:
    postgres:
      image: postgres:18
      # Same pattern as existing dotnet-linux job
  steps:
    - dotnet build Awid.Deploy
    - dotnet test Awid.Tests --filter "Category=Deploy"

runtime-manager:
  name: Runtime Manager build and tests
  runs-on: ubuntu-latest
  steps:
    - dotnet build Awid.Runtime
    - dotnet test Awid.Tests --filter "Category=Runtime"

deploy-e2e:
  name: End-to-end deploy test
  runs-on: ubuntu-latest
  needs: [deploy-api, runtime-manager, dashboard]
  # Requires Docker; uses actual containers
  steps:
    - Start PostgreSQL, Deploy API, Runtime Manager
    - Run awid deploy push with a test application
    - Verify container is running and reachable
    - Stop and delete
```

---

## 7. Production-Readiness Checklist

### Before private beta (after M6)

| Item | Status |
|------|--------|
| Deploy VM running and monitored | |
| Caddy serving `*.awid.tech` with valid TLS | |
| All container hardening flags enforced | |
| Per-deployment network isolation tested | |
| Firewall rules verified and persisted | |
| XFS disk quotas functional | |
| Backup automation running (daily DB, weekly keys/cert/Caddy) | |
| Backup archives encrypted at rest | |
| Restore procedure tested: PostgreSQL + key ring + PFX certificate restored, encrypted env vars verified decryptable | |
| Operator can force-stop any deployment | |
| Service token configured and rotated from initial value | |
| End-to-end deploy test passing in CI | |
| CLI deploy commands working on Windows, macOS, Linux | |
| Dashboard deploy pages working and responsive | |
| Error states handled (Deploy API down, Core down, Docker error) | |
| Operations runbook written | |
| Internal testing period ≥1 week | |

### Before public launch (after M8)

| Item | Status |
|------|--------|
| All private-beta items above | |
| gVisor installed and default runtime | |
| gVisor benchmarked with representative workloads | |
| Trivy image scanning active | |
| Billing and entitlements enforced (M7 complete) | |
| Payment webhook processing reliable and idempotent | |
| Beta allowlist → billing transition completed | |
| VM resized to B4ms or D4s_v5 for public-launch capacity | |
| Egress rate limiting implemented | |
| Abuse alerting configured | |
| Security review completed, critical/high findings remediated | |
| Load test: 30+ concurrent deployments stable | |
| User documentation published | |
| Monitoring and alerting for CPU, memory, disk, certificates | |

---

## 8. Unresolved Decisions and Blockers

### Approved architectural decisions

These are settled in the architecture document and should not be revisited:

| Decision | Resolution |
|----------|-----------|
| Deploy runs on a separate VM from Tunnel | Confirmed: blast radius, security boundary |
| Runtime Manager is a systemd host service, not a container | Confirmed: Docker socket ownership |
| Deploy API is an unprivileged container | Confirmed: no Docker socket |
| Per-deployment Docker networks for tenant isolation | Confirmed: ICC=false is broken for proxy use |
| Caddy admin API via Unix socket | Confirmed: no TCP exposure |
| Host-protected keyring for Data Protection | Confirmed: separate from Core |
| ACR Basic for OCI registry (MVP) | Confirmed: $5/mo, managed auth |
| Service-token auth (raw token → SHA-256 comparison) | Confirmed: same as OperatorEndpoints pattern |
| Cookie scheme stays `"mytunnel"` | Confirmed: backward compat |
| Data Protection app name stays `"MyTunnel"` | Confirmed: backward compat |

### Open decisions requiring action

| Decision | Options | Blocker for | Action needed |
|----------|---------|-------------|---------------|
| **Payment provider** | Stripe, Paddle, LemonSqueezy | M7 | Evaluate EU VAT/merchant-of-record requirements. Decision needed before M7 starts. |
| **Dashboard → Deploy API routing** | ~~Gateway proxy vs. direct CORS~~ | ~~M5~~ | **Resolved: Gateway proxy.** Implemented in M1 (`DeployProxy.cs`). Browser uses same-origin cookie auth. No CORS needed. Service credentials never exposed to browser. |
| **Python Dockerfile template** | Include in M4 or defer | M4 | **Deferred.** Python template requires testing across project structures (pip, poetry, uv, virtualenv, WSGI/ASGI). Include only after complete testing. Do not claim Python support without evidence. |
| **Persistent storage** | Include in MVP or post-MVP | M3 | Architecture defers to post-MVP. Confirm. |

### Technical assumptions requiring proof of concept

| Assumption | Risk if wrong | Test |
|------------|--------------|------|
| ACR scope map wildcards (`<userid>/*`) | Must create one scope map per deployment instead of per user | `az acr scope-map create` with wildcard pattern |
| ACR token credential regeneration invalidates previous immediately | Leaked credential has longer exposure window | Test `az acr token credential generate` twice; verify first password is invalid |
| Caddy Unix socket admin syntax (`unix//run/caddy/admin.sock`) | Must use published loopback port instead | Test with Caddy 2.11.7 + Cloudflare plugin build |
| `DOCKER-USER` rules persist across `systemctl restart docker` | Rules lost on Docker restart; containers start unprotected | Test on Ubuntu 24.04 + Docker CE |
| `docker network connect`/`disconnect` while Caddy serves traffic | Dropped connections during network changes | Load test with concurrent requests during attach/detach |
| `ProtectKeysWithCertificate` encrypts key-ring XML at rest | Key material is plaintext on disk | Inspect key-ring XML after configuring |
| gVisor (`runsc`) supports .NET 10 and Node.js 24 | Must stay on runc (insufficient for public launch) | Run representative workloads under gVisor; measure overhead |
| XFS pquota + `--storage-opt size=` on Ubuntu 24.04 + Docker CE | Disk quotas silently ignored; containers use unlimited disk | Create container with 1 MB limit; write 2 MB |

### External pricing/service claims requiring verification

| Claim | Action |
|-------|--------|
| Azure B2ms VM ~$60–80/mo | Check Azure pricing calculator for target region |
| Azure B4ms VM ~$120–150/mo | Check Azure pricing calculator for target region |
| ACR Basic ~$5/mo | Verify Azure pricing; check if free tier exists |
| Stripe supports multiple line items per subscription | Test with Stripe API |
| Stripe Tax handles EU VAT | Evaluate; compare with Paddle merchant-of-record model |
| Let's Encrypt wildcard rate limits | Verify renewal schedule for `*.awid.tech` |

### Security gates

| Gate | Required before | Test |
|------|-----------------|------|
| All container hardening flags verified | Private beta | Attempt privilege escalation from within a container |
| Firewall rules block IMDS, private ranges, SMTP | Private beta | Network probe tests from within a container |
| Per-deployment network isolation verified | Private beta | Cross-container TCP connect attempt |
| Backup and restore tested | Private beta | Full restore-from-backup exercise |
| gVisor installed and validated | Public launch | Representative workloads under gVisor |
| Image scanning active | Public launch | Push an image with known critical CVE; verify blocked |
| Security review completed | Public launch | External or thorough internal review of all attack surfaces |

---

*End of implementation plan.*
