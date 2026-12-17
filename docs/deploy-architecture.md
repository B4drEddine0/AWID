# AWID Deploy — Architecture Proposal

> **Historical design proposal (2026-11-10, revised 2026-11-11).** Written before AWID Deploy was built; the implemented system differs in places and the status line below describes the proposal, not the platform. For the current design read [architecture.md](architecture.md) and [deploy-operations.md](deploy-operations.md).

**Date:** 2026-11-10
**Revised:** 2026-11-11 (second technical correction pass)
**Status:** Proposal — no code changes, no infrastructure provisioned

---

## Table of Contents

1. [Product Vision](#1-product-vision)
2. [Domain Strategy](#2-domain-strategy)
3. [Service Boundaries](#3-service-boundaries)
4. [CLI Workflow](#4-cli-workflow)
5. [Runtime Infrastructure](#5-runtime-infrastructure)
6. [Security and Isolation](#6-security-and-isolation)
7. [Database and Communication](#7-database-and-communication)
8. [Dashboard and Billing](#8-dashboard-and-billing)
9. [Cost and Scaling](#9-cost-and-scaling)
10. [Delivery Roadmap](#10-delivery-roadmap)
11. [Repository-Specific Recommendations](#11-repository-specific-recommendations)

---

## 1. Product Vision

AWID becomes a unified developer platform with two products sharing one account, dashboard, and billing system:

| Product | Purpose | Domain |
|---------|---------|--------|
| **AWID Tunnel** | Expose local development servers to the internet | `*.awid.dev` |
| **AWID Deploy** | Deploy applications to persistent public URLs | `*.awid.tech` |

### Design principles

1. **One identity, two products.** A developer signs up once, manages tokens, projects, billing, and both products from the same dashboard and CLI.
2. **Tunnel stability first.** Deploy workloads must never share processes, containers, or failure domains with the existing Tunnel gateway. A bug in the Deploy runtime must not affect tunnel routing.
3. **Modular, not micro.** Start with the fewest deployable services that maintain clear ownership boundaries. Split only when operational independence demands it.
4. **Untrusted by default.** User-deployed applications execute arbitrary code. The architecture must treat every deployment as potentially hostile.
5. **Private beta before public launch.** The isolation requirements for a handful of known early-access users are different from those for arbitrary public workloads. The architecture identifies both levels and the gate between them.

### What this means for the existing system

The current gateway (`Awid.Gateway`) continues to own tunnel routing, the control-plane API, and the dashboard. Deploy introduces new services on a separate machine — never on the Tunnel VPS, never inside the gateway process. No user workloads ever execute on the Tunnel VPS.

---

## 2. Domain Strategy

### Domain assignments

```
awid.dev                    → Main website, dashboard, account, billing, Tunnel API
*.awid.dev                  → Tunnel public URLs (existing)
awid.tech                   → Deploy platform landing / docs (future)
*.awid.tech                 → Deployed user applications
```

### Current state

| Domain | Cloudflare zone | DNS records | Infrastructure |
|--------|----------------|-------------|----------------|
| `awid.dev` | Active | A/AAAA + wildcard → Tunnel VPS | Caddy + Gateway + PostgreSQL |
| `awid.tech` | **Activated** (zone exists) | **None yet** | **No Deploy VM provisioned** |

The `awid.tech` zone is connected to Cloudflare but has no DNS records. No Deploy VM or IP address exists. DNS records will be created only after the Deploy VM is provisioned and assigned a static IP.

### Planned DNS configuration

**awid.dev (existing, unchanged):**
- `A` / `AAAA` → current Tunnel VPS
- `*.awid.dev` → same VPS via wildcard
- Caddy handles TLS via Cloudflare DNS-01 challenge for the wildcard certificate

**awid.tech (to be configured after Deploy VM is provisioned):**

| Record | Type | Value | Purpose |
|--------|------|-------|---------|
| `awid.tech` | `A` | Deploy VM IPv4 (TBD) | Platform landing (redirects to `awid.dev/deploy` initially) |
| `*.awid.tech` | `A` | Deploy VM IPv4 (TBD) | User application traffic |

> **No AAAA records until IPv6 is verified.** Do not configure AAAA records unless the Deploy VM has a verified IPv6 address, the `ip6tables` `DOCKER-USER` rules are tested, and the Caddy configuration handles IPv6 listeners. An AAAA record without working IPv6 causes connection failures for dual-stack clients that prefer IPv6. Add AAAA records only after IPv6 connectivity and firewall behavior are explicitly provisioned and tested.

The Deploy VM is a separate machine from the Tunnel VPS. Deploy traffic must not share the Tunnel gateway's network path.

### TLS certificates

| Domain | Challenge method | Certificate scope | Issuer | Notes |
|--------|-----------------|-------------------|--------|-------|
| `awid.dev` + `*.awid.dev` | Cloudflare DNS-01 | Wildcard (existing Caddy setup) | Let's Encrypt | Existing, unchanged |
| `*.awid.tech` | Cloudflare DNS-01 | Wildcard — covers `<name>.awid.tech` and `deploy.awid.tech` | Let's Encrypt | A wildcard cert covers subdomains but **not** the apex (`awid.tech` itself). |
| `awid.tech` | Cloudflare DNS-01 (or HTTP-01) | Apex only | Let's Encrypt | Separate certificate for the apex. Caddy handles this automatically when the apex is listed in the Caddyfile alongside the wildcard. |

Both domains use Cloudflare DNS. The Deploy VM runs its own Caddy instance with a **separate** Cloudflare API token scoped only to the `awid.tech` zone. This follows the existing pattern from `deploy/Caddyfile` and `deploy/caddy.Dockerfile` (Caddy 2.11.7 with the Cloudflare DNS plugin).

### Reserved deployment names

Deployment names become subdomains of `awid.tech`. The following names must be reserved and rejected by the Deploy API (and by the existing `SubdomainName` validator if reused):

| Reserved name | Reason |
|---------------|--------|
| `deploy` | Platform API endpoint (`deploy.awid.tech`) |
| `api` | Future platform API |
| `www` | Future platform landing page |
| `admin` | Platform administration |
| `registry` | OCI registry endpoint (if self-hosted fallback is used) |
| `status` | Future status page |
| `health` | Platform health endpoint |
| `mail`, `smtp`, `mx` | Email infrastructure (MX, SPF, DKIM) |
| `ns1`, `ns2` | DNS infrastructure |
| `_dmarc`, `_domainkey` | DNS TXT record names for email authentication |

This mirrors the existing `ReservedSubdomains` array in `GatewayOptions.cs` (which reserves names for `awid.dev`). The Deploy API should reference the same list plus the Deploy-specific names above. The validation must be case-insensitive.

### Domain ownership verification

Users do not bring custom domains in the MVP. Every deployment gets `<name>.awid.tech` automatically. Custom domains (CNAME-based with HTTP-01 verification) are a post-MVP feature.

### Routing summary

```mermaid
flowchart LR
    subgraph "awid.dev (Tunnel VPS)"
        CaddyT[Caddy] --> GW[Gateway :8080]
        GW --> PG[(PostgreSQL)]
        GW -->|WebSocket| CLI_T[CLI Tunnel Client]
    end

    subgraph "awid.tech (Deploy VM)"
        CaddyD[Caddy] --> Apps[User Containers]
        CaddyD --> DA[Deploy API]
        DA -->|unix socket| RM[Runtime Manager]
        DA -->|private API| GW
    end

    Browser -->|*.awid.dev| CaddyT
    Browser -->|*.awid.tech| CaddyD
    CLI_D[CLI Deploy] -->|HTTPS| DA
```

---

## 3. Service Boundaries

### Logical components

| Component | Responsibility | Privilege level |
|-----------|---------------|----------------|
| **Core** | Identity, accounts, sessions, tokens, projects, subdomains, billing, Tunnel routing | Full database access |
| **Deploy API** | Deployment CRUD, image validation, log relay, domain assignment | **No Docker socket.** No direct database to Core. |
| **Runtime Manager** | Start/stop/restart containers, health monitoring, resource enforcement | **Docker socket access.** Runs as a privileged local daemon. |
| **Build Worker** | (Deferred — MVP builds locally) Build OCI images from source on the server side | N/A for MVP |
| **Deploy Router** | Caddy routing `*.awid.tech` traffic to the correct container | TLS termination, reverse proxy |
| **Registry** | Store OCI images uploaded by CLI | See [§7 Registry Strategy](#registry-strategy) |

### Separating Deploy API from Runtime Manager

The Deploy API is a public-facing web process behind Caddy. It handles user authentication, deployment CRUD, and log streaming. It must **not** have the Docker socket mounted — a vulnerability in the API process should not grant control over all containers on the host.

The Runtime Manager is a separate privileged process that owns the Docker socket. It exposes a local-only interface (Unix domain socket at `/run/awid-runtime/awid-runtime.sock`) that the Deploy API calls to start, stop, inspect, and stream logs from containers.

```mermaid
flowchart TB
    subgraph "Deploy VM"
        subgraph "Public (behind Caddy)"
            API["Deploy API :9090<br/>No Docker socket"]
        end

        subgraph "Privileged (local only)"
            RM["Runtime Manager<br/>Docker socket + Unix socket"]
            Docker["Docker Engine"]
        end

        API -->|"/run/awid-runtime/awid-runtime.sock"| RM
        RM -->|"/var/run/docker.sock"| Docker
        Docker --> C1["User Container A"]
        Docker --> C2["User Container B"]
    end

    Caddy -->|reverse proxy| API
    Caddy -->|reverse proxy| C1
    Caddy -->|reverse proxy| C2
```

**Why separate processes, not just separate containers?**

Running both as containers would require mounting the Docker socket into the Runtime Manager container, which works but means the Runtime Manager container is as privileged as root on the host. Keeping the Runtime Manager as a systemd service (or a privileged container with the socket) while the Deploy API runs as an unprivileged container achieves the same separation with less indirection.

**Recommended MVP approach:** The Runtime Manager runs as a systemd service on the host. The Deploy API runs as a Docker container with no special privileges. The Unix socket (`/run/awid-runtime/awid-runtime.sock`) is bind-mounted into the API container read-write.

**Runtime Manager privilege boundary:**

The Runtime Manager runs as user `awid-runtime` (not root), but is a member of the `docker` group. **Membership in the `docker` group is effectively root-equivalent on the host** — any process with Docker socket access can mount the host filesystem, escape container namespaces, and control all containers. The Runtime Manager is therefore a **trusted privileged host component**.

The non-root UID protects against accidental host-wide damage (e.g., writing to system directories without explicit Docker operations), but does **not** constitute a security boundary against a compromised Runtime Manager process. If the Runtime Manager is compromised, the attacker has root-equivalent access to the host.

**Implications for the trust model:**

- The Runtime Manager **must validate every lifecycle request** from the Deploy API. It cannot trust that the Deploy API has already validated resource limits, image references, or deployment ownership.
- Images must belong to the expected ACR repository. The Runtime Manager validates that the image reference starts with the configured ACR hostname **and** that the repository path matches the deployment owner (user ID prefix).
- Where possible, the Runtime Manager should reference images by **immutable digest** (`@sha256:...`) for container activation, not by mutable tags that could be replaced between push and pull.
- User-controlled names (deployment names) must **not** be used directly as Docker container names or network names. The Runtime Manager generates opaque resource identifiers (e.g., `deploy-<deployment-id>-<short-hash>`) to prevent resource name injection or collision.
- The Runtime Manager rejects any request for: arbitrary host mounts, privileged containers, capabilities beyond the empty set, host/PID/IPC namespace sharing, non-default seccomp/AppArmor profiles, or resource limits outside the clamped ranges.
- The Runtime Manager validates and clamps resource limits independently — it does not trust that the Deploy API has already done so.

**What the Deploy API does NOT receive:**

| Resource | Deploy API access |
|----------|------------------|
| Docker socket | **None** — never mounted into the container |
| Caddy admin socket | **None** — no bind-mount |
| Data Protection key ring | Read-write (sole accessor) |
| Runtime Manager socket | Write (sends lifecycle requests) |
| Host filesystem | **None** beyond explicit bind-mounts (key dir, runtime socket) |

### Runtime Manager API contract

The Unix socket API is the Deploy API's only path to container operations. The Runtime Manager must **not** accept arbitrary Docker configurations. It exposes a narrow, validated set of operations:

**Socket:** `/run/awid-runtime/awid-runtime.sock`
**Ownership:** `awid-runtime:awid-deploy` (mode `0660`); the socket lives in `/run/awid-runtime/` (created at boot by `deploy-vm/awid-deploy.tmpfiles.conf`, `awid-runtime:awid-deploy`, mode `2750`) because the unprivileged Runtime Manager cannot create files directly in `/run`
**Authentication:** File-permission based. Only processes in the `awid-deploy` group can connect. The Deploy API container runs as a user in this group. No bearer token is needed — the OS enforces access.
**Protocol:** HTTP/1.1 over Unix socket (JSON request/response bodies).

**Operations:**

| Method | Path | Description | Request body |
|--------|------|-------------|--------------|
| `POST` | `/containers/start` | Pull image and start container | `StartRequest` (see below) |
| `POST` | `/containers/{name}/stop` | Graceful stop (SIGTERM + timeout) | — |
| `DELETE` | `/containers/{name}` | Stop and remove container + network | — |
| `GET` | `/containers/{name}/status` | Container state, resource usage, health | — |
| `GET` | `/containers/{name}/logs?follow=true&tail=100` | Stream stdout/stderr | — |
| `POST` | `/containers/{name}/restart` | Stop then start with same config | — |

**`StartRequest` — the only way to create a container:**

```json
{
  "name": "alice-myapp",
  "image": "<acr>.azurecr.io/alice/myapp:20261110-143001",
  "port": 8080,
  "memoryMb": 256,
  "cpuCores": 0.25,
  "diskMb": 512,
  "pidsLimit": 128,
  "env": { "PORT": "8080", "DATABASE_URL": "..." },
  "healthcheck": { "path": "/health", "intervalSeconds": 30, "timeoutSeconds": 5, "startupTimeoutSeconds": 60 }
}
```

**What the Runtime Manager enforces (regardless of request):**

| Constraint | Enforced value | Deploy API cannot override |
|------------|---------------|---------------------------|
| `--user` | `1000:1000` | Always non-root |
| `--read-only` | Always on | No writable root filesystem |
| `--security-opt no-new-privileges` | Always on | No setuid/setgid escalation |
| `--cap-drop ALL` | Always on | No capabilities granted |
| `--pids-limit` | From request, clamped to [64, 512] | Cannot exceed maximum |
| `--memory` | From request, clamped to [64m, 2g] | Cannot exceed maximum |
| `--cpus` | From request, clamped to [0.1, 2.0] | Cannot exceed maximum |
| `--storage-opt size=` | From request, clamped to [64m, 5g] | Cannot exceed maximum |
| Network | Per-deployment bridge (see §5) | Cannot specify host, none, or other network |
| Volumes | `/tmp` (tmpfs, 64 MB) only | No host mounts, no Docker socket, no named volumes (MVP) |
| Privileged | Always false | Cannot request privileged mode |
| Capabilities | Empty | Cannot add capabilities |
| Devices | None | Cannot mount host devices |
| IPC/PID/UTS namespace | Container-isolated | Cannot use host namespaces |
| Seccomp | Default Docker profile | Cannot disable |
| AppArmor | Default Docker profile | Cannot disable |

**Validation:** The Runtime Manager rejects any request where:
- `name` does not match `^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$`
- `image` does not start with the configured ACR hostname
- `port` is outside [1, 65535]
- `env` keys contain `=` or NUL bytes
- `memoryMb`, `cpuCores`, `diskMb`, or `pidsLimit` are outside their clamped ranges

The Deploy API has **no way** to request arbitrary Docker run flags, mount host paths, join host namespaces, or gain capabilities. The Runtime Manager is the only process that translates validated requests into Docker API calls.

### Initial deployment topology (MVP)

```mermaid
flowchart TB
    subgraph "Tunnel VPS (existing, unchanged)"
        Caddy_T[Caddy]
        Gateway[Awid.Gateway<br/>Tunnel + Control Plane + Dashboard]
        Postgres[(PostgreSQL)]
        Caddy_T --> Gateway --> Postgres
    end

    subgraph "Deploy VM (new)"
        Caddy_D["Caddy<br/>*.awid.tech TLS + routing<br/>admin API via Unix socket"]
        API["Deploy API (container, unprivileged)<br/>:9090 internal"]
        RM["Runtime Manager (systemd service)<br/>Docker socket + Unix socket"]
        Registry["OCI Registry<br/>(see §7)"]
        PG_D[(PostgreSQL)]
        Containers["User Containers"]

        Caddy_D --> API
        Caddy_D --> Containers
        API --> PG_D
        API -->|unix socket| RM
        RM --> Containers
    end

    API -->|"Private HTTPS API<br/>(auth, entitlements)"| Gateway
    CLI -->|"awid deploy push"| API
    Browser -->|"*.awid.tech"| Caddy_D
```

**Caddy admin API connectivity:** Caddy runs as a container, and the Runtime Manager runs on the host. Caddy's default admin listen address (`localhost:2019`) binds to the container's own loopback — unreachable from the host. The Runtime Manager must reach the admin API to update routes when containers start or stop.

**Options considered:**

| Approach | Pros | Cons |
|----------|------|------|
| Publish port on host loopback (`-p 127.0.0.1:2019:2019`) | Simple; host can reach it at `127.0.0.1:2019` | Any host process can reach it; relies on host firewall for external blocking |
| Unix domain socket (shared volume) | File-permission gated; no network exposure at all | Requires Caddy admin config change and a shared volume mount |
| Container bridge IP (`172.x.x.x:2019`) | No port publishing | IP changes on restart; fragile without static assignment |

**Recommendation: Unix domain socket.** Configure Caddy's admin listener as a Unix socket:

```json
{
  "admin": {
    "listen": "unix//run/caddy/admin.sock"
  }
}
```

Mount a shared directory between the Caddy container and the host:

```yaml
volumes:
  - /run/caddy:/run/caddy
```

The Runtime Manager calls the admin API via the socket (e.g., `curl --unix-socket /run/caddy/admin.sock http://localhost/...`). Access is controlled by filesystem permissions on `/run/caddy/admin.sock` — set ownership to `root:awid-runtime` with mode `0660`. No TCP port is opened, no firewall rule is needed, and no other container or remote attacker can reach the admin API.

**One authoritative location:** `/run/caddy/admin.sock`, identical on the host, in the Caddy container, in the Caddyfile (`admin unix//run/caddy/admin.sock|0660`) and in `RuntimeOptions.CaddyAdminSocket` — a named Docker volume must **not** be used, because it would place the socket under `/var/lib/docker/volumes/…` where the Runtime Manager does not look. `/run` is a tmpfs, so `systemd-tmpfiles` (`deploy-vm/awid-deploy.tmpfiles.conf`) recreates `/run/caddy` at every boot as `root:awid-runtime`, mode `2750`: the setgid bit makes the socket Caddy creates (as root, inside the container) inherit group `awid-runtime`, and there are no "other" permission bits. The directory is bind-mounted into the Caddy container only — not into the Deploy API, tenants, or any other service — and the Deploy API user is not in `awid-runtime`. Verification on the host is in `docs/deploy-vm-setup.md` section 8.

**Fallback (if Unix socket is impractical):** Publish on host loopback only (`-p 127.0.0.1:2019:2019`). The host firewall (`ufw deny 2019` or iptables `INPUT -p tcp --dport 2019 -j DROP` on non-loopback interfaces) blocks external access. This is acceptable but weaker — any process on the host can reconfigure Caddy.

### Why not run Deploy inside the Tunnel gateway?

1. **Blast radius.** A misbehaving user container that exhausts CPU, memory, or network on the Tunnel VPS would degrade tunnel latency for all users.
2. **Security boundary.** The Tunnel gateway process has access to session cookies, database credentials, and the Data Protection keyring. User containers must never share a host with these secrets.
3. **Independent scaling.** Tunnel traffic is I/O-bound (WebSocket relay). Deploy traffic is compute-bound (running user applications). They scale differently.
4. **Independent deployment.** Upgrading Deploy infrastructure (Docker engine, runtime policies) must not require restarting the Tunnel gateway.

### Communication patterns

| From | To | Method | Auth |
|------|----|--------|------|
| CLI → Deploy API | Public HTTPS (via Caddy on `deploy.awid.tech`) | User's access token (`Authorization: Bearer mt_...`). Deploy API validates via Core's private API (with caching). |
| Dashboard browser → Gateway → Deploy API | Gateway reverse proxy (`/api/deploy/*`) | See **Dashboard proxy authentication** below. |
| Deploy API → Core | Private HTTPS REST | `Authorization: Bearer <raw service secret>`; Core verifies by hashing and comparing to stored SHA-256 digest (constant-time). This is the **Deploy-to-Core service token**. |
| Gateway → Deploy API (proxy) | HTTPS | `Authorization: Bearer <raw gateway-deploy secret>`; Deploy API verifies by hashing and comparing. This is the **Gateway-to-Deploy service token** — a separate secret from the Deploy-to-Core token. |
| CLI → Registry | See [§7 Registry Strategy](#registry-strategy) | Short-lived token or ACR credential |
| Caddy → Containers | HTTP on per-deployment Docker networks | None (internal) |
| Deploy API → Runtime Manager | Unix domain socket (`/run/awid-runtime/awid-runtime.sock`) | File permissions (`awid-runtime:awid-deploy`, mode `0660`, in the `2750` directory `/run/awid-runtime`) |
| Runtime Manager → Docker | Unix domain socket (`/var/run/docker.sock`) | None (host-level) |
| Runtime Manager → Caddy admin API | Unix domain socket (`/run/caddy/admin.sock`) | File permissions (`root:awid-runtime`, mode `0660`) |

### Dashboard proxy authentication

The dashboard is served by the Gateway on the Tunnel VPS. Deploy API runs on the Deploy VM. The dashboard calls `/api/deploy/*` on the same origin — the Gateway proxies these requests to the Deploy API.

**Authentication flow:**

```mermaid
sequenceDiagram
    participant Browser
    participant Gateway
    participant DeployAPI as Deploy API

    Browser->>Gateway: GET /api/deploy/deployments<br/>Cookie: __Host-mytunnel<br/>X-Awid-Csrf: <token>
    Gateway->>Gateway: Validate session cookie (existing auth)<br/>Validate CSRF header on mutations
    Gateway->>Gateway: Strip ALL incoming identity headers<br/>(X-Awid-User-Id, X-Awid-Email, etc.)
    Gateway->>DeployAPI: GET /api/deploy/deployments<br/>Authorization: Bearer <gateway-deploy service secret><br/>X-Awid-User-Id: <validated user ID><br/>X-Awid-Email: <validated email><br/>X-Awid-Email-Verified: true
    DeployAPI->>DeployAPI: Verify service token (SHA-256, FixedTimeEquals)<br/>Only trust identity headers when service token is valid
    DeployAPI-->>Gateway: 200 OK (deployments)
    Gateway-->>Browser: 200 OK (deployments)
```

**Security requirements:**

1. **Gateway strips incoming identity headers.** Before adding trusted identity information, the Gateway must remove any `X-Awid-User-Id`, `X-Awid-Email`, or `X-Awid-Email-Verified` headers that the browser may have sent. This prevents a client from injecting identity headers that the Deploy API trusts.
2. **Deploy API rejects identity headers without a valid service token.** If the `Authorization: Bearer` header is missing or does not match the `GatewayDeployServiceTokenSha256` digest, the Deploy API ignores all `X-Awid-*` headers and returns 401. Identity headers are only meaningful when accompanied by a valid service-to-service credential.
3. **Two distinct service tokens.** The Gateway-to-Deploy service token (`GatewayDeployServiceTokenSha256`) is a separate secret from the Deploy-to-Core service token (`DeployServiceTokenSha256`). A compromise of either token does not grant access through the other path.
4. **CSRF protection.** The Gateway validates the `X-Awid-Csrf` header on mutation requests (POST, PUT, DELETE) before proxying. This extends the existing CSRF protection to Deploy API mutations.
5. **Service credentials never reach the browser.** The browser sends only its session cookie and CSRF token. The service token is added by the Gateway server-side.

**Proxy behavior:**

| Scenario | Gateway behavior |
|----------|-----------------|
| Valid session + valid CSRF | Proxy request with identity headers and service token |
| Valid session + missing CSRF on mutation | Return 403 (existing CSRF enforcement) |
| No session / expired session | Return 401 (existing cookie auth) |
| Deploy API returns 5xx or is unreachable | Return 503 with `Retry-After` header |
| Deploy API returns 401 (service token mismatch) | Return 502 (misconfiguration, log error) |
| SSE / log streaming | Gateway holds the connection open, streaming Deploy API's response chunks. Connection timeout: 30 minutes. If the browser disconnects, the Gateway cancels the upstream request. |
| Request cancellation | Gateway propagates `CancellationToken` to the Deploy API request. If the Deploy API does not respond within 30 seconds (for non-streaming requests other than a create or an update), the Gateway returns 504. A **create** waits up to `Gateway:DeployCreateTimeout` (default 90 seconds), because its first start pulls the image; the Deploy API cancels the pull when the Gateway stops waiting (the Runtime Manager's start honours the request's cancellation) and removes what it started through the durable cleanup, so a create that outlasts the limit leaves **no** deployment behind (pinned by `A_caller_that_goes_away_in_the_middle_of_the_start_still_gets_a_durable_cleanup`). The CLI, told only "no answer", says the deployment may or may not exist and was not created again; a second `awid deploy push` looks it up by name. If real images need longer than the limit to pull, the fix is a longer limit (below Cloudflare's 125 seconds) or a pre-pulled image, not continuing a create whose caller was told it failed. |
| In-place update (`PUT /api/deploy/deployments/{id}`) | Same session/token, CSRF and email-verified gates as every mutation. Its own per-user rate limit (5 per minute, a budget separate from creates; refusals are 429 with `Retry-After: 60`, forwarded to nobody, audited as nothing). Its own timeout, `Gateway:DeployUpdateTimeout` (default 90 seconds, 1 second to 10 minutes; `DEPLOY_UPDATE_TIMEOUT` in `deploy/.env`, passed through `deploy/docker-compose.yml`), because it pulls an image and restarts the container. A create has the same kind of limit, `Gateway:DeployCreateTimeout` (default 90 seconds, `DEPLOY_CREATE_TIMEOUT`), because its first start pulls the image; every other request keeps 30 seconds. When it runs out the Gateway answers 504 `application/problem+json` with `"outcome": "unknown"` and `Retry-After: 15` (also 503 with `"outcome": "unknown"` when the Deploy API cannot be reached): the update was sent, is **never repeated by the Gateway**, and is finished or rolled back by the Deploy API whatever the caller does, so the caller must read the deployment's status (`updating` while it runs) instead of assuming failure. |
| Public edge in front of the Gateway | **Checked 2026-11-24:** `awid.dev` and `api.awid.dev` resolve to Cloudflare addresses (104.21.x, 172.67.x, DNS evidence), i.e. the Gateway is behind Cloudflare's proxy. Cloudflare's current documentation (connection-limits page, modified 2026-11-13; error 524 page) gives a **Proxy Read Timeout of 125 seconds**, changeable only on Enterprise zones, after which it answers **524**; it also notes a possible ~1 second difference in practice. The docs do not say whether the timer runs to the first response byte or to the whole response. The Gateway's two limits (`Gateway:DeployUpdateTimeout` and `Gateway:DeployCreateTimeout`) therefore default to **90 seconds**, which leaves about 35 seconds for the time a request spends before the Gateway starts its own timer (TLS, the Caddy hop, the rate limiter). (The first version of this feature defaulted the update limit to 120 seconds, a margin of about 5 seconds; that was lowered before release.) Any value above about 120 s lets Cloudflare answer first, and the settings accept up to 10 minutes, so keep them at 100 seconds at most while Cloudflare proxies the Gateway. When Cloudflare answers first, the caller gets Cloudflare's page (HTML, `error code: 524` text, or JSON) instead of the Gateway's `"outcome": "unknown"` answer; the CLI and the dashboard treat **any 520-527, and any 5xx that is not a problem document, as "outcome unknown"** for exactly this reason, because the Deploy API never answers those statuses. The Deploy VM's Caddy (`deploy.awid.tech`, `*.awid.tech`) is not proxied (its names resolve to the VM itself) and its Caddyfile sets no timeout, so Caddy's defaults (no upstream response timeout) apply on that hop. |
| Update audit events | `deploy.updated` (Deploy API answered 2xx), `deploy.update_failed` (409, 422 or 5xx: it did not take effect; the detail has the status), `deploy.update_unconfirmed` (the Gateway saw no answer: `timeout`, `upstream_unreachable` or `client_disconnected`; the update may still be running, so it is never recorded as failed). Requests refused on their face (400, 401, 403, 404, 413, 429) are not audited. |
| Restart (`POST /api/deploy/deployments/{id}/restart`) | Treated exactly like an update by the proxy: the same gates, the same per-user budget (updates and restarts share the 5 per minute), the same `Gateway:DeployUpdateTimeout`, the same "outcome unknown" answers, never repeated. Audited as `deploy.restarted`, `deploy.restart_failed`, `deploy.restart_unconfirmed` with the same rules as the update events. |
| Operator takedown (`DELETE /api/operator/deployments/{idOrName}`) | **Not** under `/api/deploy`, so the user proxy can never forward to it. Requires the gateway operator token (`AuthOperator`, as the subscription endpoints); answers 404 when the operator token or the Deploy integration is not configured. The Gateway calls the Deploy API's own `DELETE /api/operator/deployments/{idOrName}` with the service secret and the marker header `X-Awid-Operator: takedown` (which the Deploy API requires and the user proxy's header allowlist can never forward) and relays its answer (200 `removed`, 202 `deleting`, 502 `still_present`, or 404/409/400). Audited for the OWNER as `deploy.operator_removed` (`<name> <outcome>`). Procedure and meaning: `docs/deploy-operations.md`, section 5. |

**Why not direct CORS?** Direct browser-to-Deploy-API calls would require: (a) CORS headers on the Deploy API, (b) a separate authentication mechanism (access tokens instead of cookies, since cookies are same-origin), (c) the browser to hold an access token in JavaScript memory or localStorage. The Gateway proxy avoids all of this — the browser uses the same cookie auth it already has, and no service credentials are exposed client-side.

---

## 4. CLI Workflow

### New commands

The existing CLI (`awid` binary, `Awid.Cli` project) gains a `deploy` command group:

```
awid deploy init                     Initialize deployment config
awid deploy push [--env prod]        Build, push, and deploy (first push creates, later pushes update in place)
awid deploy status [<id>]            Show deployment status (no id: the deployment named in awid.toml)
awid deploy logs <name> [--follow]   Stream application logs
awid deploy list                     List all deployments
awid deploy stop [<id>]              Stop a deployment WITHOUT deleting it (see "Stop and start" below)
awid deploy start [<id>]             Start a stopped deployment from its saved configuration
awid deploy delete <name>            Delete deployment and image
awid deploy restart [<id>]           Restart a deployment: a new container from the same image, limits and environment
awid deploy env set KEY=VALUE        Set environment variable
awid deploy env list                 List environment variables
awid deploy env unset KEY            Remove environment variable
```

### `awid deploy init`

Creates `awid.toml` (or extends an existing one) in the project root:

```toml
[deploy]
name = "my-app"           # Subdomain: my-app.awid.tech
                           # Auto-detected from directory name, validated (3-63 chars)
# port = 8080             # Container listen port (default: 8080)

# Auto-detected, or set explicitly:
# runtime = "dotnet"       # dotnet | node | python | dockerfile
# dockerfile = "Dockerfile" # Only when runtime = "dockerfile"

# [deploy.healthcheck]
# path = "/health"         # Default: GET / (any 2xx/3xx)
# interval = 30            # Seconds between checks
# timeout = 5              # Seconds before a check is considered failed
```

**Technology detection** (checked in order — explicit Dockerfile takes priority):

| Priority | Signal | Runtime | Base image |
|----------|--------|---------|------------|
| 1 | `Dockerfile` present | `dockerfile` | User-provided |
| 2 | `*.csproj` or `*.sln` present | `dotnet` | `mcr.microsoft.com/dotnet/aspnet:10.0` |
| 3 | `package.json` present | `node` | `node:24-slim` |
| 4 | `requirements.txt` or `pyproject.toml` present | `python` | `python:3.13-slim` |
| 5 | None of the above | Error | — |

A Dockerfile is checked first because it represents an explicit author decision that should not be overridden by the presence of a `package.json` or `*.csproj`. If the user has both a Dockerfile and framework files, the Dockerfile wins. To use auto-detection instead, the user sets `runtime = "dotnet"` (or similar) in `awid.toml` explicitly.

### `awid deploy push`

This is the primary deployment command. The full flow:

```mermaid
sequenceDiagram
    participant Dev as Developer
    participant CLI as awid CLI
    participant Docker as Local Docker
    participant API as Deploy API
    participant Reg as OCI Registry
    participant RM as Runtime Manager

    Dev->>CLI: awid deploy push
    CLI->>CLI: Check Docker is running
    CLI->>CLI: Read awid.toml, detect runtime
    CLI->>API: POST /api/deploy/push (name, metadata)
    API-->>CLI: Push credentials (registry URL, token, tag)
    CLI->>Docker: Build OCI image (generated or user Dockerfile)
    CLI->>Reg: Push image (docker push)
    CLI->>API: POST /api/deploy/activate (name, tag, env vars)
    API->>RM: Pull image, start container
    RM-->>API: Container running, health check passed
    API-->>CLI: Deployed at https://my-app.awid.tech
    CLI->>Dev: Live at https://my-app.awid.tech
```

**Step 1: Preflight checks**

```
$ awid deploy push

Checking prerequisites...
  Docker daemon: running (Docker 27.5.1)
  Authentication: alice@example.com
  Project: my-app
  Runtime: dotnet (detected from MyApp.csproj)
```

If Docker is not installed or the daemon is not running:

```
$ awid deploy push

Error: Docker is not running.

AWID Deploy builds your application as a container image using Docker.
Install Docker Desktop from https://docs.docker.com/get-docker/
and ensure the Docker daemon is started before running this command.
```

The CLI stops immediately — no partial work, no fallback.

**Step 2: Build image**

The CLI generates a Dockerfile from a template (unless `runtime = "dockerfile"` or a Dockerfile was auto-detected), builds the image locally, and tags it for the registry.

Example generated Dockerfile for a .NET project:

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# ASPNETCORE_HTTP_PORTS accepts a plain port number (.NET 8+).
# The Runtime Manager injects PORT=<configured-port> at container start;
# the ENTRYPOINT shell form expands it so ASP.NET Core binds correctly.
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "<detected-assembly>.dll"]
```

> **Why not `ASPNETCORE_URLS=http://+:${PORT:-8080}`?** Docker's `ENV` instruction does not invoke a shell — `${PORT:-8080}` would be treated as a literal string, not expanded. The Dockerfile sets a static default (`ASPNETCORE_HTTP_PORTS=8080`). The Runtime Manager overrides it at container start by passing `-e ASPNETCORE_HTTP_PORTS=<port>` (matching the `port` value from `awid.toml`). This ensures ASP.NET Core actually listens on the correct port. `ASPNETCORE_HTTP_PORTS` (introduced in .NET 8) is preferred over `ASPNETCORE_URLS` when only a port number is needed.

For Node.js:

```dockerfile
FROM node:24-slim AS build
WORKDIR /app
COPY package*.json ./
RUN npm ci
COPY . .
RUN npm run build --if-present

FROM node:24-slim
WORKDIR /app
COPY --from=build /app/package*.json ./
RUN npm ci --omit=dev
# Copy build output and source, but NOT node_modules from the build stage.
# The runtime stage's node_modules (production-only) was installed above.
COPY --from=build /app/dist ./dist/
COPY --from=build /app/src ./src/
COPY --from=build /app/*.js /app/*.mjs /app/*.cjs ./
ENV PORT=8080
EXPOSE 8080
USER node
CMD ["node", "<detected-start-script>"]
```

> **Note on COPY specificity:** The template above shows selective copying. The actual generated Dockerfile must avoid `COPY --from=build /app .` because that copies the build-stage `node_modules/` (with devDependencies) over the runtime stage's production-only `node_modules/`. The CLI's template engine should copy `package*.json`, the build output directory (commonly `dist/`, `build/`, or `.next/`), and source files — but explicitly exclude `node_modules/` via a `.dockerignore` entry or selective COPY directives. The exact COPY lines depend on the project structure detected by the CLI.

The Node.js template uses a two-stage approach: the build stage installs all dependencies (including devDependencies) and runs the build script. The runtime stage installs only production dependencies. The start script is detected from `package.json` `scripts.start` (or `main` field), with a fallback to `server.js`, `index.js`, or `app.js` in that order.

**Configurable port:** The container listens on the port specified in `awid.toml` (default 8080). The Runtime Manager injects both `PORT=<port>` (for Node.js, Python, and general convention) and `ASPNETCORE_HTTP_PORTS=<port>` (for .NET) as environment variables at container start. This ensures the application actually binds to the configured port regardless of runtime. The Runtime Manager configures Caddy to proxy to the correct port.

**Step 3: Push image**

The CLI authenticates to the registry using credentials obtained from the Deploy API (see [§7 Registry Strategy](#registry-strategy)), then pushes the image.

**Step 4: Activate**

The CLI tells the Deploy API to pull the image and start the container. The API (via the Runtime Manager) waits for the health check to pass (or a timeout), then reports the public URL.

### `awid deploy logs`

Streams `stdout`/`stderr` from the running container. The Deploy API calls the Runtime Manager, which reads from Docker's log driver and relays over an HTTP streaming response.

```
$ awid deploy logs my-app --follow
2026-11-10T14:30:01Z [info] Listening on http://+:8080
2026-11-10T14:30:02Z [info] Application started
^C
```

### `awid deploy status`

```
$ awid deploy status my-app
Name:      my-app
URL:       https://my-app.awid.tech
Status:    Running
Started:   2026-11-10 14:30:01 UTC (2 hours ago)
Memory:    87 MB / 256 MB
CPU:       0.3% (limit: 0.5 vCPU)
Restarts:  0
Health:    GET /health (passing)
```

### Create or update, and status without an id (as implemented)

The sections above are the original design. This is what `awid deploy push` and `awid deploy status` do today (`Awid.Cli/Deploy/DeployCommand.cs`).

**One name, one deployment.** The `name` in `awid.toml` identifies the deployment. Before the build the CLI lists the user's deployments and looks for that name (an exact match); it looks again right
before the deploy step, because the build and push take time:

| Found | `awid deploy push` | `awid deploy status` (no id) |
|-------|--------------------|------------------------------|
| none | creates the deployment (`POST`) | "No deployment named ..." (exit 1) |
| exactly one | **updates that deployment in place** (`PUT /api/deploy/deployments/{id}`): same id, name and URL; the container is replaced (a brief interruption); if the new version cannot start, or does not answer its health path with a success status within 45 seconds (`Runtime:ReplaceHealthTimeout`), the previous one is restored (the route is rewritten only after that check, but the new container normally takes over the old one's address, so it can receive traffic while it is checked; a failed update therefore costs about 45 s plus the rollback) and the push fails with the reason | shows it |
| several | stops before the build; creates and updates **nothing**; lists the ids | lists the ids, shows none |
| the lookup itself failed (auth, network, 5xx) | stops; creates nothing ("I could not look" is not "there is none") | reports the error |

The name must be 3-63 characters of `a-z`, `0-9`, `-` (checked before anything happens), and it cannot be changed (its address can, see `docs/deploy-operations.md`): the Deploy API answers 400 to an update that names another one. The answer to an
update must be for the same id, name and URL, or the CLI does not report success. A deployment that is already `updating` is not pushed to. An explicit id (`awid deploy status <id>`) works as before,
without `awid.toml`. The new settings (`port`, `memory`, `cpu`, `disk`, `health_check_path`) come from `awid.toml` and replace the old ones. **Environment variables are the exception, because their values cannot be read back:**
an `awid.toml` **with** an `[env]` section (or `--env` on the command line) states the deployment's *complete* set, which replaces the old one (an empty `[env]` removes them all); an `awid.toml` **without** an `[env]` section sends
no environment at all and the deployment keeps the variables it has. The API says the same: `envVars` **omitted** (or `null`) keeps the stored environment (a creation then has none), an object replaces it, `{}` clears it. Which one applies
is decided inside the update's transaction, from the row as it is at that moment.

**Restart.** `awid deploy restart [<id>]` (no id: the deployment named in `awid.toml`) is `POST /api/deploy/deployments/{id}/restart`: the same machinery as an update with nothing to change (the row lock, the rollback to the previous
container, the recovery after a crash, the unknown outcome that is never sent again, the 5-per-minute budget and the update timeout), answered like an update. The configuration restarted is the row's own when the restart begins,
so a restart can never put an older configuration back over an update that finished meanwhile. It is also the way to replace a container that stopped or keeps crashing; a deployment the Runtime Manager no longer holds at all is refused (409 "Deployment not running": the recovery loop, not the user, brings those back), as is a deleted one (409). Audited as `deploy.restarted`,
`deploy.restart_failed` and `deploy.restart_unconfirmed` (the Gateway saw no answer).

**Status.** `Status:` is followed by what it means: `running`, `starting` (not healthy yet), `updating` (an update is in progress; do not push again), `failed` (see `Last error`; after a failed update the
previous version is restored or being restored), `crashlooping`, `stopped`, `deleting`. `Updated:` shows when the last *successful* update completed (`updatedAt` in the API: it moves only when an update
succeeds, not when one begins, fails or is rolled back).

**An update whose outcome the CLI did not see.** The CLI waits up to 110 seconds for the update (a little more than the Gateway's own 90-second limit, `Gateway:DeployUpdateTimeout`, and below Cloudflare's 125 seconds). If there is no usable
answer - the connection fails or is dropped, the CLI times out, the Gateway answers 504 or `"outcome": "unknown"`, or the Deploy API says "Update did not finish" - the update may be running, finished or
rolled back, and **it is never sent again**. The CLI reads the deployment's status every 3 seconds for up to 5 minutes:

| What the status shows | Result |
|-----------------------|--------|
| `updating` | keeps waiting ("the platform is still applying the update") |
| not `updating` and `updatedAt` has moved since before the push | "Update confirmed: the new version was applied." (exit 0) |
| not `updating` for 10 seconds and `updatedAt` has not moved | "The update did NOT take effect: the previous version is still the one deployed" with the platform's last error (exit 1); a new push is safe |
| still `updating` after 5 minutes, or the status cannot be read | "Could not confirm the outcome ... do NOT push again until the status no longer says `updating`" (exit 1): not reported as success, and not as failure either |
| the deployment is gone (404) | reported (it was deleted meanwhile) |
| the token stops working | the error, plus "the outcome is NOT confirmed" |

Ctrl+C during the update or the wait stops the CLI only: the update itself carries on (the Deploy API finishes or rolls it back whatever the caller does), and the message says so.

Clear answers are not polled: a 409 (already updating, still being created, deleted), 422 (image refused), 429, a 5xx that says the previous version was restored, an email-not-verified or an authentication
error is reported once, with the platform's reason.

---

## 5. Runtime Infrastructure

### Deploy VM

A separate Azure VM dedicated to running user applications. Entirely independent from the Tunnel VPS. No user workloads execute on the Tunnel VPS under any circumstances.

**VM size options:**

| VM size | vCPU | RAM | Est. cost/mo | User container headroom | Suitable for |
|---------|------|-----|-------------|------------------------|--------------|
| **B2ms** | 2 | 8 GB | ~$60–80 | ~6.6 GB (~22 × 256 MB containers) | <10 deployments, early private beta |
| **B4ms** | 4 | 16 GB | ~$120–150 | ~14.6 GB (~50 × 256 MB containers) | 10–30 deployments, full private beta |
| **D4s_v5** | 4 | 16 GB | ~$140 | ~14.6 GB (non-burstable, consistent) | Public launch with predictable load |

Infrastructure overhead (~1.4 GB) is subtracted from total RAM in all cases — see capacity budget below.

**Recommendation: start with B2ms, upgrade to B4ms when approaching 10 deployments.** B2ms is burstable — sustained CPU from multiple containers will exhaust credits and throttle to ~20% baseline. Monitor CPU credit balance. Upgrade to B4ms (or D4s_v5 for non-burstable) before public launch.

**Common spec (all sizes):**

| Resource | Value |
|----------|-------|
| Disk | 128 GB Premium SSD (XFS, `pquota` mount option) |
| OS | Ubuntu 24.04 LTS |
| Docker | Docker Engine CE |
| Filesystem | XFS required for `--storage-opt` disk quotas |

### Architecture on the Deploy VM

```
┌──────────────────────────────────────────────────────┐
│                    Deploy VM                          │
│                                                       │
│  Host processes (systemd):                           │
│  ├─ Runtime Manager (awid-runtime.service)           │
│  │  └─ Owns /var/run/docker.sock                     │
│  │  └─ Owns /run/awid-runtime/awid-runtime.sock               │
│  │  └─ Calls Caddy admin API (/run/caddy/admin.sock) │
│  └─ Docker Engine                                     │
│                                                       │
│  Docker containers:                                   │
│  ┌────────────────────────────────────────────────┐  │
│  │ infra-net (internal Docker network)            │  │
│  │  Caddy (ports 80, 443)                         │  │
│  │  ├─ *.awid.tech wildcard TLS                   │  │
│  │  ├─ deploy.awid.tech → Deploy API :9090        │  │
│  │  └─ Admin API: Unix socket /run/caddy/admin.sock│  │
│  │                                                 │  │
│  │  Deploy API (:9090, unprivileged)              │  │
│  │  ├─ /run/awid-runtime/awid-runtime.sock (bind mount)    │  │
│  │  └─ No Docker socket                           │  │
│  │                                                 │  │
│  │  PostgreSQL (:5432, internal only)             │  │
│  │                                                 │  │
│  │  Registry (:5000, internal only)               │  │
│  │  └─ See §7 for registry strategy               │  │
│  └────────────────────────────────────────────────┘  │
│                                                       │
│  Per-deployment networks (Caddy attached to each):   │
│  ┌──────────────────────────┐ ┌────────────────────┐ │
│  │ deploy-alice-myapp       │ │ deploy-bob-api     │ │
│  │  Caddy + alice-myapp     │ │  Caddy + bob-api   │ │
│  │  (:8080)                 │ │  (:3000)           │ │
│  └──────────────────────────┘ └────────────────────┘ │
└──────────────────────────────────────────────────────┘
```

### How Caddy reaches containers without connecting tenants

Docker's ICC=false setting inserts a blanket `-i br-<id> -o br-<id> -j DROP` rule (in `DOCKER-FORWARD` in Docker 29; read from the moby source, see "Docker 29 ICC behaviour" below). This drops **all** intra-bridge traffic — including Caddy→app, not just app→app — once iptables sees bridged frames, which it does on the Deploy VM because `br_netfilter` is loaded. Published-port ACCEPT rules only apply to traffic arriving from outside the bridge (DNAT from the host's external interface), not to container-to-container traffic on the same bridge. A shared ICC=false network would prevent Caddy from proxying to applications.

**Approaches compared:**

| Approach | Isolation | Caddy reaches apps? | Complexity | Scalability |
|----------|-----------|---------------------|------------|-------------|
| **Per-deployment network** (recommended) | Network-level: each app on its own bridge; no shared L2 | Yes: Caddy joins each network | Medium: Caddy must be dynamically attached/detached | Good to ~50 networks; kernel limit is higher |
| Shared proxy-net with ICC=false | iptables `DROP` on same bridge | **No** — Caddy is also blocked | N/A (broken) | N/A |
| Host-mode Caddy + loopback-published ports | Port-level: apps publish on `127.0.0.1:<port>` | Yes: Caddy in host-net reaches loopback | Medium: port allocation needed | Port exhaustion above ~16k deployments |
| Shared network + DOCKER-USER iptables rules | Rule-level: explicit ACCEPT for Caddy IP | Yes, if Caddy IP is stable | High: rules tied to container IPs; fragile across restarts | Fragile |

**Recommendation: per-deployment networks.**

Each deployment gets its own Docker bridge network (`deploy-<name>`). Caddy is attached to every deployment network. The container is the only member of its network besides Caddy — there is no L2 path between tenants because they are on different bridges entirely.

```mermaid
flowchart LR
    subgraph "deploy-alice-myapp"
        Caddy1["Caddy"]
        A["alice/my-app"]
    end
    subgraph "deploy-bob-api"
        Caddy2["Caddy"]
        B["bob/api"]
    end
    subgraph "infra-net"
        Caddy3["Caddy"]
        API["Deploy API"]
        PG["PostgreSQL"]
    end
    Caddy1 -->|proxy| A
    Caddy2 -->|proxy| B
    A -.-x|"different bridges,<br/>no L2 path"| B
```

(Caddy1/2/3 are the same container attached to multiple networks.)

**Lifecycle:**

1. Runtime Manager creates network: `docker network create deploy-<name>`
2. Runtime Manager starts the app container on that network
3. Runtime Manager attaches Caddy to the network: `docker network connect deploy-<name> caddy`
4. Runtime Manager updates Caddy routing via admin API (see above)
5. On teardown: Runtime Manager removes the Caddy route, disconnects Caddy from the network, stops the container, removes the network

**Docker network limits:** Each bridge network creates a Linux bridge device and a veth pair per container. The kernel supports thousands; the practical limit is ~1024 bridge devices (configurable). At MVP scale (10–20 deployments), this is not a concern. Monitor with `docker network ls | wc -l`.

**Infrastructure network:** Deploy API, PostgreSQL, and Registry live on a separate `infra-net` that user containers are never connected to. Caddy is also on `infra-net` to proxy `deploy.awid.tech` → Deploy API. ("Internal" here means *not shared with tenants*; it is not a Docker `internal: true` network, which would block Caddy's published ports and its ACME DNS-01 egress.)

**Docker address plan and interface names.** Three ranges, all inside `172.16.0.0/12` (so the private-range firewall rules cover them) and required never to overlap each other or the Azure VNet. A test fails the build if the repository configuration overlaps:

| Range | Used by | Defined in |
|-------|---------|------------|
| `172.17.0.0/16` | `docker0` default bridge (no containers use it) | Docker default |
| `172.30.0.0/24` | `infra-net`, kernel bridge **`awid-infra`** | `deploy-vm/docker-compose.yml` |
| `172.31.0.0/16`, `/24` per network | per-deployment tenant bridges, kernel bridge **`deploy-<8 hex>`** (≤256 networks) | `deploy-vm/docker-daemon.json` |

(An earlier revision gave the daemon pool `172.31.0.0/16` *and* `infra-net` `172.31.0.0/24`, which overlapped.) The firewall matches bridges by kernel name, so these names are a contract: the compose file pins `awid-infra`, and the Runtime Manager must create tenant networks with `com.docker.network.bridge.name=deploy-<8 hex>`.

**Required tests before implementation:**

| Test | Validates |
|------|-----------|
| Container A on `deploy-a` cannot reach container B on `deploy-b` (TCP connect, ping) | Network-level tenant isolation |
| Caddy (attached to both) can proxy to both A and B | Reverse proxy connectivity |
| Container A cannot reach `infra-net` IPs (Deploy API, PostgreSQL) | Infrastructure isolation |
| Container A cannot reach the host's Docker socket port (2375/2376) | Docker API isolation |
| Container A cannot reach Azure IMDS (169.254.169.254) | Metadata isolation |
| Removing `deploy-a` network does not affect container B or Caddy→B connectivity | Teardown isolation |
| Caddy restart re-attaches to all existing deployment networks | Recovery |

**Trade-off:** Per-deployment networks add operational complexity (create/attach/detach/remove on every deploy/teardown). The Runtime Manager must handle this lifecycle reliably, including cleanup of orphaned networks. For public launch, gVisor's per-container network stack provides stronger isolation regardless of Docker network topology.

### How applications receive public HTTPS URLs

1. User deploys `my-app`. The Runtime Manager creates a per-deployment network (`deploy-<name>`), starts the container on it, and attaches Caddy to that network (see [§5 How Caddy reaches containers](#how-caddy-reaches-containers-without-connecting-tenants)).
2. The Runtime Manager calls the Caddy admin API (via Unix socket `/run/caddy/admin.sock`) to add a route: `my-app.awid.tech → <container-IP-on-deploy-network>:<port>`.
3. Caddy handles TLS termination using the `*.awid.tech` wildcard certificate.
4. Requests to `my-app.awid.tech` are proxied to the container over the per-deployment bridge network.

**How Caddy reaches each deployment while tenants remain isolated:**

Caddy is attached to every per-deployment network plus the `infra-net`. Each deployment container is on exactly one per-deployment network. Because each deployment is on a separate Linux bridge, there is no L2 path between tenant containers — they cannot discover or reach each other at the Ethernet level. Caddy, being the only other container on each bridge, is the sole entity that can communicate with each deployment.

The Caddy admin socket (`/run/caddy/admin.sock`) is protected by filesystem permissions (`root:awid-runtime`, mode `0660`). User containers cannot access it because:
- The socket is on the host filesystem, not bind-mounted into any user container
- Even if a container could reach the host, the file permission prevents access (containers run as UID 1000, not in the `awid-runtime` group)
- The socket is a Unix domain socket with no network endpoint — it is unreachable via TCP/IP from any network

**Cross-network verification tests (in addition to those in §5):**

| Test | Expected result |
|------|----------------|
| From container A, attempt TCP connection to container B's IP on a different bridge | Connection refused or timeout (no L2 path) |
| From container A, attempt to reach Caddy's admin socket path | Permission denied or path not found (not mounted) |
| From container A, attempt to reach `infra-net` IPs (Deploy API, PostgreSQL) | Connection refused or timeout (not connected to `infra-net`) |
| Caddy proxies to container A successfully | HTTP 200 from the application |
| Caddy proxies to container B simultaneously | HTTP 200, no interference with container A |

The listen port defaults to 8080 but is configurable in `awid.toml`. The `PORT` and `ASPNETCORE_HTTP_PORTS` environment variables are injected into the container to match.

### Health checks

Health checks are configurable per deployment via `awid.toml`. Not every application responds at `GET /`.

| Setting | Default | Configurable via |
|---------|---------|-----------------|
| Path | `/` | `deploy.healthcheck.path` in `awid.toml` |
| Expected response | HTTP 2xx or 3xx | Not configurable (MVP) |
| Interval | 30s | `deploy.healthcheck.interval` |
| Timeout | 5s | `deploy.healthcheck.timeout` |
| Startup grace period | 60s | `deploy.healthcheck.startup_timeout` |
| Failure threshold | 3 consecutive failures → restart | Not configurable (MVP) |

If the application provides no HTTP endpoint (e.g., a background worker), the user can set `deploy.healthcheck.path = "none"` to disable HTTP health checks. In that case, only Docker's process-exit monitoring applies.

The Runtime Manager performs health checks, not the Deploy API, because the Runtime Manager controls the container lifecycle (restart on failure).

**Health check behavior during startup:** During the startup grace period (`startup_timeout`, default 60s), health check failures are ignored — the container is not restarted. After the grace period, the first passing health check transitions the deployment to `Running`. If the grace period expires without a passing check, the container is restarted (counting toward the failure threshold).

**Health check behavior after successful startup:** Once `Running`, the Runtime Manager checks at the configured interval. After `failure_threshold` (3) consecutive failures, the container is restarted. A single passing check resets the failure counter.

Restart policy: exponential back-off (10s, 20s, 40s, 80s, max 5 min). After 5 consecutive restart failures, the deployment is marked `CrashLooping` and the user is notified.

### Log rotation and retention

Container logs are managed by Docker's `json-file` log driver with rotation:

```yaml
# Applied by Runtime Manager to every user container
logging:
  driver: json-file
  options:
    max-size: "10m"
    max-file: "3"
```

| Setting | Value | Rationale |
|---------|-------|-----------|
| Max log file size | 10 MB | Prevents a single verbose app from filling the disk |
| Max log files per container | 3 (30 MB total) | Keeps recent logs available; old logs rotated out |
| Infrastructure service logs | systemd journal (Runtime Manager), Docker logs (Caddy, Deploy API, PostgreSQL) | Managed by logrotate / journald defaults |
| Log retention for `awid deploy logs` | Last 30 MB (3 × 10 MB files); older logs are lost | MVP limitation; post-MVP: ship to Loki for longer retention |

**Runtime Manager and Deploy API logs:** The Runtime Manager logs to journald (systemd). Deploy API logs to Docker's log driver (same settings). Both are covered by the host's `logrotate` and `journald` configuration (default Ubuntu settings: journal max 4 GB, auto-rotated).

### Backup and restore testing

**Backup schedule (implemented in Phase 1):**

| Data | Method | Frequency | Retention | Storage |
|------|--------|-----------|-----------|---------|
| Deploy PostgreSQL | `pg_dump --format=custom` | Daily, 02:00 UTC | 14 days | Azure Blob Storage (cool tier) |
| Data Protection key ring | `tar` of `/var/lib/awid-deploy/keys/` | Weekly | 4 weeks | Azure Blob Storage |
| Data Protection certificate | `tar` of `/var/lib/awid-deploy/cert/deploy-dp.pfx` | Weekly | 4 weeks | Azure Blob Storage |
| Caddy data volume | `tar` of `caddy_data` volume | Weekly | 4 weeks | Azure Blob Storage |
| ACR images | Managed by ACR (geo-redundant in Basic tier: no; single-region only) | N/A | Retention policies (see §7) |
| Container state | **Not backed up** — recreated from registry images | N/A | N/A |
| Host configuration | Git-tracked in `deploy-vm/` directory | On change | In repository |

**Backup encryption:** All backup archives must be encrypted at rest. The database dump, key-ring files, and PFX certificate together are sufficient to decrypt all user secrets. Archives must be encrypted with a passphrase stored separately from the backups (e.g., operator password manager). Azure Blob Storage container must have no public access.

**Restore testing:** The operator must test the restore procedure at least once before admitting beta users, and monthly thereafter:

1. Provision a clean VM (or use a snapshot of the Deploy VM with the data volume wiped)
2. Restore PostgreSQL from the latest backup: `pg_restore --clean --if-exists -d awid_deploy backup.dump`
3. Restore key-ring directory to `/var/lib/awid-deploy/keys/` (owner `awid-deploy-api`, mode `0700`)
4. Restore PFX certificate to `/var/lib/awid-deploy/cert/deploy-dp.pfx` (owner `awid-deploy-api`, mode `0600`)
5. Start Deploy API. Verify it reads the key ring and certificate without errors
6. **Critical: verify encrypted env var decryption.** Read an encrypted environment variable for an existing deployment. Verify it decrypts to the expected value. If decryption fails, the backup is incomplete or the wrong PFX/key ring was restored. This is the only reliable restore verification — PostgreSQL starting is necessary but not sufficient.
7. Pull images from ACR for each deployment
8. Start containers via Runtime Manager
9. Verify health checks pass

**Recovery time objective (RTO):** 30–60 minutes with automation (restore script + manual DNS update). Not formally guaranteed at MVP — this is an acceptable risk for a private beta with known users.

### Resource limits and aggregate capacity

**Per-container limits:**

| Resource | Free tier | Paid tier | Enforced by |
|----------|-----------|-----------|-------------|
| Memory | 256 MB | Up to 2 GB | Docker `--memory` (cgroup hard limit) |
| CPU | 0.25 vCPU | Up to 2 vCPU | Docker `--cpus` (CFS quota) |
| Disk (ephemeral) | 512 MB | Up to 5 GB | Docker `--storage-opt size=512m` (requires XFS + pquota) |
| PIDs | 128 | 256 | Docker `--pids-limit` |

**Disk quota enforcement:** Docker's `--storage-opt size=<limit>` requires the Docker storage driver to be `overlay2` backed by an XFS filesystem mounted with the `pquota` option. The Deploy VM must be formatted with XFS and mounted as:

```
/dev/sda1 /var/lib/docker xfs defaults,pquota 0 0
```

Without XFS+pquota, the `--storage-opt` flag is silently ignored. The Runtime Manager must verify at startup that disk quotas are functional (create a test container with a 1 MB limit and confirm writes beyond 1 MB fail). If quotas are non-functional, the Runtime Manager should refuse to start and log the misconfiguration.

**Aggregate VM capacity budget:**

The VM must reserve capacity for infrastructure before allocating to user containers.

| Component | Reserved memory | Reserved CPU |
|-----------|----------------|-------------|
| OS + kernel | 512 MB | — |
| Caddy | 128 MB | — |
| Deploy API | 256 MB | — |
| Runtime Manager | 128 MB | — |
| PostgreSQL | 256 MB | — |
| Docker Engine overhead | 128 MB | — |
| **Total infrastructure** | **~1.4 GB** | — |

**Capacity by VM size (at 256 MB per container + ~30 MB kernel overhead per container):**

| VM size | Total RAM | Available for containers | Max small deployments | Available vCPU |
|---------|-----------|------------------------|-----------------------|----------------|
| B2ms (8 GB) | 8 GB | ~6.6 GB | ~22 | ~1.5 vCPU (burstable from 2) |
| B4ms (16 GB) | 16 GB | ~14.6 GB | ~50 | ~3.5 vCPU (burstable from 4) |
| D4s_v5 (16 GB) | 16 GB | ~14.6 GB | ~50 | ~3.5 vCPU (consistent) |

CPU is less likely to be the bottleneck for typical web applications. On burstable B-series VMs, sustained CPU usage from many containers exhausts credits — monitor the credit balance and upgrade before it consistently drops to zero.

> **Note:** All Azure pricing in this document is provisional. Costs depend on region, commitment tier (pay-as-you-go vs. reserved instances), and current Azure pricing, which changes. Verify against the Azure pricing calculator before making purchasing decisions.

### Resilience when Core is unavailable

The Deploy VM must continue operating if the Tunnel VPS (Core) is temporarily down.

**Authentication caching:**

The Deploy API caches token validation results from Core in memory. The cache key is the token's SHA-256 hash (the raw token is not stored). Each cache entry contains the user ID, email, scopes, and the token's expiry time as returned by Core.

| Cache parameter | Value | Rationale |
|----------------|-------|-----------|
| Cache TTL | 5 minutes | Limits exposure window for revoked tokens |
| Cache size | 1,000 entries (LRU eviction) | Bounded memory; exceeding this evicts oldest entry |
| Cache key | SHA-256(access token) | Avoids storing raw tokens in memory |
| Stored per entry | `{ userId, email, scopes, tokenExpiresAt, cachedAt }` | Minimum needed for authorization decisions |

**Token expiry and revocation behavior:**

| Scenario | Behavior |
|----------|----------|
| Token not expired, not revoked, Core up | Cache miss → validate with Core → cache result. Cache hit → use cached result |
| Token not expired, not revoked, Core down | Cache hit → use cached result. Cache miss → **reject** (cannot validate; user gets "Core unavailable" error) |
| Token expired (past `tokenExpiresAt`) | **Always rejected**, even if cached. The Deploy API checks `tokenExpiresAt` before accepting a cached entry |
| Token revoked by user (password change, explicit revoke) | **Served from cache until TTL expires** (up to 5 minutes). This is the accepted trade-off: a revoked token is valid for at most 5 minutes on the Deploy API. Core-side revocation is immediate |
| Token revoked + Core up | Next cache miss (after TTL) → Core says invalid → cache entry removed → rejected |
| Token revoked + Core down | Cache entry served until TTL expires, then rejected on cache miss (Core unreachable) |

**Entitlement caching during Core outage:**

Entitlements (plan limits, deployment quotas) are cached alongside the token validation result with the same 5-minute TTL. During a Core outage:

- **Existing deployments** continue running. No entitlement check is needed for serving traffic.
- **Management operations** (logs, status, stop, delete) use cached entitlements. If the cache entry has expired and Core is unreachable, these operations fail.
- **New deployments** always require fresh entitlements from Core (to prevent exceeding quota). These fail during a Core outage.

| Operation | Requires Core? | Core-down behavior |
|-----------|---------------|-------------------|
| Serving traffic to running apps | No | Caddy → container, fully local |
| Container health checks and restarts | No | Runtime Manager operates independently |
| `awid deploy logs` (own deployment) | **Cached auth** | Works if token was validated within 5 min |
| `awid deploy status` (own deployment) | **Cached auth** | Same |
| `awid deploy stop` / `delete` | **Cached auth** | Works with cached auth; the Runtime Manager acts locally |
| New deployment (`awid deploy push`) | **Yes** (fresh auth + entitlements) | Fails: "Cannot verify account. Core service unavailable." |
| Billing entitlement changes | Yes | Cached entitlements used; may be stale up to 5 min |

**Ownership enforcement during Core outage:** The Deploy API stores the `(userId, deploymentName)` mapping in its own PostgreSQL. When Core is down, the API uses its cached token→userId mapping to verify ownership against its local database. It does not need Core to answer "does user X own deployment Y?" — only to answer "is this token valid and who does it belong to?"

Running containers are **never** stopped because of a transient Core outage.

### Single-VM failure domain and recovery

The Deploy VM is a single point of failure for all deployed applications.

**What happens when the Deploy VM goes down:**
- All user applications become unreachable.
- DNS continues pointing to the dead IP; browsers get connection refused.
- The Tunnel VPS and `awid.dev` are completely unaffected.

**Recovery strategy:**

| Scenario | Recovery |
|----------|---------|
| VM reboot (OS update, crash) | Docker containers restart automatically (`--restart unless-stopped`). Caddy re-obtains routes from the Runtime Manager at startup. Downtime: 1–3 minutes. |
| VM disk failure | Restore from backup: Deploy PostgreSQL (daily pg_dump to Azure Blob Storage), registry images (replicated to Azure Blob Storage or ACR), Caddy certificates (re-issued automatically within minutes). Data since last backup is lost. |
| VM destroyed entirely | Provision a new VM, restore from backup, update DNS A record for `*.awid.tech`. Downtime: 30–60 minutes with automation, longer manually. |

**Backups (implemented in Phase 1):**
- Deploy PostgreSQL: daily `pg_dump` to Azure Blob Storage (14-day retention)
- Registry images: stored in ACR (if chosen) or backed up to Azure Blob Storage
- Caddy data: `caddy_data` volume backed up (ACME account + certificates)
- Container state: **not backed up** — containers are recreated from registry images

**Future mitigation:** For production-grade availability, move to two Deploy VMs behind an Azure load balancer or adopt AKS (Phase 3+). This is not justified at MVP scale.

### Persistent storage (post-MVP)

MVP deployments are ephemeral — the container filesystem is lost on restart. The MVP advises users to use external databases (e.g., Neon, Supabase, PlanetScale).

Post-MVP: mount a named Docker volume at a configurable path (e.g., `/data`), backed by the host filesystem, periodically backed up to Azure Blob Storage, size-limited by XFS project quotas.

---

## 6. Security and Isolation

User applications execute arbitrary code. Every container is treated as hostile.

### Private beta vs. public launch requirements

| Control | Private beta (known users) | Public launch (untrusted users) |
|---------|---------------------------|--------------------------------|
| Container runtime | Docker with runc + hardening below | **gVisor (runsc) required** |
| Image scanning | Terms-of-service warning only | Trivy scan on push; block critical CVEs |
| Egress monitoring | Minimal (block obvious abuse vectors) | Connection tracking, bandwidth metering |
| Abuse response | Manual operator action | Automated detection + operator tooling |
| Network isolation | Per-deployment bridge networks (see §5) | gVisor network stack (per-container) |

**Docker with runc is not sufficient isolation for arbitrary untrusted public workloads.** The Linux kernel is a shared attack surface; a container escape via a kernel vulnerability grants root on the host and access to all other containers. For the private beta, the hardening controls below plus careful user vetting provide acceptable risk. Before public launch, the container runtime must be switched to gVisor.

### Container hardening (all phases)

| Control | Implementation |
|---------|---------------|
| **Non-root execution** | All generated Dockerfiles use `USER app` or `USER node` (UID 1000). Runtime Manager enforces `--user 1000:1000` even for custom Dockerfiles. |
| **Read-only root filesystem** | `--read-only` flag. Writable directories: `/tmp` (tmpfs, 64 MB) and `/data` (if persistent storage enabled). |
| **No new privileges** | `--security-opt no-new-privileges` prevents `setuid`/`setgid` escalation. |
| **Dropped capabilities** | `--cap-drop ALL`. No capabilities granted. User code cannot bind privileged ports, load kernel modules, or use raw sockets. |
| **No Docker socket** | The Docker socket is accessible only to the Runtime Manager (host process). It is never bind-mounted into any container — not the Deploy API, not user containers. |
| **PID namespace isolation** | Each container has its own PID namespace. Cannot see or signal other containers' processes. |
| **Network namespace** | Each container gets its own network namespace. |
| **Seccomp profile** | Default Docker seccomp profile (blocks ~44 syscalls including `mount`, `reboot`, `kexec_load`, `bpf`). |
| **AppArmor** | Default Docker AppArmor profile on Ubuntu. |
| **PID limit** | `--pids-limit 128` (free) / `--pids-limit 256` (paid). Prevents fork bombs. |
| **Disk quota** | `--storage-opt size=512m` (requires XFS+pquota). See §5. |

### Network restrictions (MVP minimum)

Every user container has outbound network access restricted by iptables/ip6tables rules on the host. The Runtime Manager applies these rules using the `DOCKER-USER` chain, which Docker evaluates before its own forwarding rules. Rules are applied at VM setup time (not per-container), targeting traffic originating from container subnets.

**Policy: default-deny for infrastructure destinations, default-allow for internet.**

**The authoritative rules are `deploy-vm/firewall/docker-user.v4.rules` and `docker-user.v6.rules`**, loaded atomically and idempotently with `iptables-restore --noflush` (see below). **Rule order is significant — the first matching rule wins.** The table below is kept in step with those files and pinned by `Awid.Tests.Deploy.DeployVmConfigTests`.

> **Revision (M0 correction).** The original table was applied literally by the first `iptables-setup.sh` and had three defects, now fixed: (1) `ESTABLISHED,RELATED` was listed *after* the private-range DROPs, but replies to infra-net containers (ACME, Core API) are addressed to a `172.x` address and would be dropped — it is now first; (2) DNAT'd inbound 80/443 reaches Caddy addressed to `172.30.0.x` and would match the `172.16.0.0/12` DROP, so the published ports would be unreachable — rule 4 now admits exactly that traffic; (3) `infra-net` internal traffic (Caddy → Deploy API → PostgreSQL) is same-bridge traffic that also passes through `DOCKER-USER` (`br_netfilter`) and was dropped by the same rule — rule 2 admits it. Tenant ↔ infrastructure isolation is now an explicit rule (3) rather than relying on Docker's own isolation chains alone.

**Interface names.** `-i`/`-o` match *kernel interface names*, not Docker network names (Docker names a bridge `br-<id>` unless `com.docker.network.bridge.name` is set). The infra bridge is fixed as `awid-infra` in `deploy-vm/docker-compose.yml`; the Runtime Manager must create every tenant network with `com.docker.network.bridge.name=deploy-<8 hex>` (≤15 characters). The `deploy-+` match in the rules refers to those bridge names.

**IPv4 rules (`iptables-restore --noflush`, chain `DOCKER-USER`):**

| # | Match | Action | Reason |
|---|-------|--------|--------|
| 0 | `-i deploy-+ -o deploy-+ -m physdev ! --physdev-is-bridged` | DROP | Tenant ↔ tenant isolation, explicit, and **first** — ahead of rule 1, so an already-established cross-tenant flow cannot survive on the conntrack accept (see "Tenant-to-tenant isolation" below). Matches routed traffic from one tenant bridge to a *different* one; traffic switched inside one bridge is "bridged" and untouched |
| 0b | `-i deploy-+ -o awid-infra` and `-i awid-infra -o deploy-+` | DROP | Tenant ↔ infrastructure isolation, explicit, and also **ahead of rule 1** for the same stale-conntrack reason as rule 0. Caddy → tenant is same-bridge (`in == out == deploy-X`) and unaffected; no AWID flow crosses these two bridges |
| 1 | `-m conntrack --ctstate ESTABLISHED,RELATED` | ACCEPT | Return traffic of already-permitted connections. Ahead of every destination-based rule, so replies to infra-net containers are not caught by the private-range DROPs. Cannot admit a new connection |
| 2 | `-i awid-infra -o awid-infra` | ACCEPT | infra-net internal traffic: Caddy → Deploy API `:9090`, Deploy API → PostgreSQL `:5432` (same bridge) |
| 4 | `-o awid-infra -p tcp -m conntrack --ctstate DNAT -m multiport --dports 80,443` | ACCEPT | Public ingress: DNAT'd TCP 80/443 to Caddy only (tenants were already dropped by rule 0b) |
| 5 | `-d 169.254.169.254/32`, `-d 169.254.0.0/16` | DROP | Azure IMDS (leaks VM identity tokens, subscription metadata, managed-identity access tokens) and the whole IPv4 link-local range |
| 6 | `-d 10.0.0.0/8` | DROP | Azure VNet private range; blocks adjacent VMs, internal load balancers, and host services |
| 7 | `-d 172.16.0.0/12 ! -o deploy-+` | DROP | Docker's private range; blocks other Docker networks (including `awid-infra`) and host-side Docker IPs. The `! -o deploy-+` exception leaves a tenant's own bridge alone |
| 8 | `-d 192.168.0.0/16`, `-d 127.0.0.0/8` | DROP | Private and loopback ranges |
| 9 | `-d 168.63.129.16/32 -p udp --dport 53` and `-p tcp --dport 53` | ACCEPT | Container DNS (see Wire Server below). **Must precede rule 10** |
| 10 | `-d 168.63.129.16/32` | DROP | All other container traffic to the Wire Server |
| 11 | `-p tcp --dport 25` / `465` / `587` | DROP | Outbound SMTP / SMTPS / submission: prevents spam |
| 12 | `-p tcp --dport 2019` / `2375` / `2376` | DROP | Caddy admin API and Docker API (defence in depth) |
| 13 | (default) `-j RETURN` | — | Everything else (HTTP, HTTPS, DNS, custom APIs) continues to Docker's own chains |

**IPv6 rules (`ip6tables-restore --noflush`, chain `DOCKER-USER`):**

| # | Match | Action | Reason |
|---|-------|--------|--------|
| 0 | `-i deploy-+ -o deploy-+ -m physdev ! --physdev-is-bridged` | DROP | Tenant ↔ tenant isolation by *interface* (any IPv6 prefix), first, same reasoning as IPv4 rule 0 |
| 0b | `-i deploy-+ -o awid-infra`, `-i awid-infra -o deploy-+` | DROP | Tenant ↔ infrastructure isolation by *interface*, so it holds for any IPv6 prefix a network is ever given; also ahead of rule 1 (IPv4 rule 0b) |
| 1 | `-m conntrack --ctstate ESTABLISHED,RELATED` | ACCEPT | Return traffic |
| 3 | `-d fe80::/10` | DROP | IPv6 link-local: blocks neighbor discovery attacks, router solicitation, and link-local service access |
| 4 | `-d fc00::/7` | DROP | IPv6 unique-local addresses (ULA): equivalent of RFC 1918 private ranges |
| 5 | `-p tcp --dport 25` / `465` / `587` | DROP | SMTP / SMTPS / submission |
| 6 | (default) `-j RETURN` | — | Allow other outbound |

IPv6 is not enabled for container networks. Declaring the chain in the IPv6 file creates it when Docker is not managing IPv6, so the rules exist (and the Runtime Manager's check passes) before IPv6 is ever enabled; enabling it requires an infra-net exception before the ULA drop and a fresh review.

**Docker firewall interaction:** Docker inserts its own rules in the `FORWARD` and `DOCKER` chains. The `DOCKER-USER` chain is evaluated **before** Docker's chains, so rules there take precedence. This is the officially supported extension point for custom firewall rules. Docker's own ICC rules and per-deployment network isolation (see §5) provide the baseline; `DOCKER-USER` adds the egress restrictions above and states tenant isolation explicitly.

**Tenant-to-tenant isolation (Docker Engine 29, `iptables` backend) — what is established and what is not.**

- *Docker's mechanism.* Read from the moby source at tag `docker-v29.0.0` (`iptabler/network.go`, `port.go`) and the 29.0.0 release notes — **not** from Docker's user documentation, which says only that Docker "creates firewall rules to implement network isolation" and names no chains: `FORWARD → DOCKER-FORWARD → DOCKER-CT / DOCKER-INTERNAL / DOCKER-BRIDGE`; `DOCKER-BRIDGE` has `-o br-X -j DOCKER` per bridge, and the `DOCKER` chain ends each bridge's section with `! -i br-X -o br-X -j DROP`. A packet from tenant bridge A to tenant bridge B therefore matches `-o br-B` and is dropped, unless Docker was told otherwise. This replaced the `DOCKER-ISOLATION-STAGE-1/2` chains removed in 29.0.0.
- *Why that is not enough to rely on alone.* (1) The chain layout is an implementation detail: it changed in 29.0 and Docker documents no stable contract for it. (2) Docker deliberately lifts the drop for `gateway_mode` `routed` / `nat-unprotected`, the `allow-direct-routing` daemon option, `trusted_host_interfaces`, `--bridge-accept-fwmark`, and the per-port `ACCEPT` rules for published ports (29.0.0 note: containers "can now access ports published to host addresses by containers in other networks"). Any of those, set by mistake in a future Runtime Manager change, would open cross-tenant traffic with `DOCKER-USER` silent. (3) The observed timeout on the live host is consistent with this mechanism but does not identify it: a timeout cannot tell Docker's `DOCKER`-chain DROP from a raw-table drop, a routing failure or a closed port (host checks (l)–(m) separate them with packet counters).
- *Why the rule is first (rule 0), ahead of the `ESTABLISHED,RELATED` accept.* Conntrack entries outlive a rule reload (TCP `ESTABLISHED` times out after 5 days by default). A cross-tenant flow established while the rule was absent — before the first install, or admitted by Docker under a lifted gateway mode — would keep matching the conntrack accept, in both directions, if the drop sat behind it. A new cross-tenant connection cannot become established once the rule is loaded, so this only matters for flows that pre-date it; placed first, the rule cuts those on their next packet. No legitimate flow is affected: the rule matches only routed traffic between two different tenant bridges, which no AWID flow uses. The same applies to rule 0b (tenant ↔ infra-net), now also ahead of rule 1 in both files. Legitimate flows checked against that move: Caddy → app is same-bridge on the tenant's own network (Caddy is attached to every tenant network, §5); Caddy → Deploy API → PostgreSQL is same-bridge on `awid-infra`; ACME / Core API replies and public-ingress replies use the host NIC (`-i eth0`/`-o eth0`), not a tenant bridge; the Runtime Manager's health checks and Docker API calls originate on the host and never traverse `DOCKER-USER`. If Caddy is ever *not* attached to a tenant network, Caddy → app would be routed `awid-infra → deploy-X` — already dropped for new connections before this move, so nothing newly breaks (this is part of unresolved M2 conflict 4).
- *The explicit rule (0).* `-i deploy-+ -o deploy-+` alone would also drop traffic *within* one deployment's bridge (it reaches this chain when `br_netfilter` is active, which is why rule 2 exists), and iptables cannot compare the two interface names. `-m physdev ! --physdev-is-bridged` separates them: frames switched inside one bridge are "bridged"; traffic routed from one bridge to another is not. With `br_netfilter` absent, same-bridge traffic never reaches the chain and the rule still matches exactly the routed cross-bridge case, so it is correct either way.
- *Known consequences.* A tenant container that reaches a sibling **on its own network** through a host-published port (hairpin: routed back out of the bridge it arrived on) is dropped too; tenants publish no ports. Traffic into a tenant bridge from an arbitrary *other* bridge (`docker0`, an ad-hoc `br-*`) is not matched by `DOCKER-USER` (rule 7's `! -o deploy-+` exception lets it through to Docker's own drop); AWID runs no containers on other networks and the operating rule is that none may be added to the Deploy VM. `xt_physdev` must be available: `iptables-restore --test` fails (and the install script refuses to load) when it is not, so the policy fails closed rather than silently lacking the rule.

**Other Docker networks and ranges:** Rules 5–8 (link-local and private IPv4 ranges) block *forwarded* traffic from a container to other Docker networks (including `awid-infra` and its PostgreSQL and Deploy API), to the VNet, to loopback and to the link-local range. The specific service ports (5432, 9090, 5000) therefore need no individual rules *for traffic that is routed to them*. Individual port rules (2019, 2375, 2376) are retained as defence-in-depth in case the private-range rules are misconfigured.

> **Correction (M1 Stage 1).** An earlier revision of this paragraph said Rules 5–8 also block "the Docker host's IP addresses on bridge interfaces, the host gateway, and any services listening on the VM". That is **not true**. `DOCKER-USER` is a `FORWARD` chain: it never sees a packet addressed to the host itself (the tenant bridge's gateway address, or any address the host owns), which takes the `INPUT` chain. There, `ufw` accepts tcp 22, 80 and 443 from every interface (measured on the Deploy VM), so before the host-input rules below a tenant container could reach the host's sshd. Demonstrated with real traffic in an isolated Linux container: `deploy-vm/tests/host-input-netns-test.sh` (baseline: a tenant reaches the host gateway on :22, :80 and :443).

### Traffic addressed to the host itself (host-input protection, M1)

Two rules, first in ufw's input chain, IPv4 (`/etc/ufw/before.rules`) and IPv6 (`before6.rules`); the snippets are `deploy-vm/ufw/before.rules.awid` and `before6.rules.awid` (**not installed**, procedure in `docs/deploy-vm-setup.md` section 13):

| # | Match | Action | Reason |
|---|-------|--------|--------|
| H1 | `-i deploy+ -m conntrack --ctstate RELATED,ESTABLISHED --ctdir REPLY` | ACCEPT | Replies to connections the **host** started towards a tenant (the Runtime Manager's health checks). Only the reply direction: a flow the tenant started is not accepted even if conntrack holds it as `ESTABLISHED`, so a flow that pre-dates the rule is cut on its next packet |
| H2 | `-i deploy+` | DROP | A tenant bridge may not start any connection to the host: no ssh, no 80/443, no database, no DNS, no ping, no DHCP/mDNS |

`deploy+` is the same kernel-name contract as `DOCKER-USER`'s (`TenantNaming`): a network Docker names `br-<id>` would bypass these rules, which is why `NetworkManager` refuses an existing tenant network with another bridge name. **Not covered:** containers on `awid-infra` (trusted infrastructure) and the IPv6 neighbour discovery that a future IPv6-enabled tenant network would need (explicitly dropped today; enabling IPv6 needs a reviewed ICMPv6 exception). **Integration with ufw and Docker** (researched; the sources are in the M1 report): `before.rules`/`before6.rules` are applied by ufw on every start and reload, so the rules survive `ufw reload`, `ufw disable`/`enable` and reboot; Docker adds no `INPUT` rules (moby `docker-v29.0.0`, `iptabler`, read from source); ufw's `MANAGE_BUILTINS` (documented default `no`) must stay `no`, otherwise ufw flushes the built-in chains on reload. Whether `ufw reload` runs the `before.init`/`after.init` hooks is not stated by the ufw manual (it says `ufw-init` calls them for start, stop, status and flush-all), so they are **not** relied on. The root-owned verifier (`awid-firewall-verify.sh`) checks that H1 and H2 are the first two rules of the input chain, every 30 seconds, and the Runtime Manager refuses to start containers when it does not report `ok`.

### Docker 29 ICC behaviour and the firewall assumptions: verified versus assumed

| Statement | Status | Evidence |
|-----------|--------|----------|
| With `enable_icc=false` Docker adds `-i <br> -o <br> -j DROP` (and `-i <br> ! -o <br> -j ACCEPT`) in `DOCKER-FORWARD` | **Read from source**, not tested on a host | moby `docker-v29.0.0`, `daemon/libnetwork/drivers/bridge/internal/iptabler/network.go` (`setIcc`), fetched during M1 Stage 1 |
| That rule affects same-bridge traffic only when iptables sees bridged frames, i.e. `br_netfilter` is loaded | **Assumption** (the source excerpt says nothing about `br_netfilter`); consistent with the kernel's behaviour | to be shown with real Docker 29 in Stage 2 |
| `br_netfilter` is loaded on the Deploy VM, with `bridge-nf-call-iptables`, `-ip6tables`, `-arptables` = 1 | **Measured** (M0 install, 2026-11-16) | the install log |
| Therefore `enable_icc=false` would cut Caddy off from a tenant; `NetworkManager` creates tenant networks with `enable_icc=true` and rejects an existing network with it disabled | Design decision; the Runtime-side behaviour is **tested** (`NetworkManagerTests`), Docker's side is the assumption above | |
| Cross-bridge isolation in Docker 29: `DOCKER-BRIDGE` `-o br -j DOCKER`, and `! -i br -o br -j DROP` per bridge | **Read from source** (earlier M0 review); the explicit `DOCKER-USER` rules do not depend on it | |
| Docker adds no rules to the `INPUT` chain | **Read from source** for `network.go` only; not shown for the whole daemon | Stage 2 re-checks `iptables -S INPUT` before and after creating networks |
| Docker lifts isolation for `gateway_mode_ipv4` `routed`/`nat-unprotected`, `trusted_host_interfaces`, `allow-direct-routing` | **Read from source/release notes** | `NetworkManager` rejects those options on a tenant network (`PolicyProblems`) |

Behaviour that is **verified by tests in this repository** is limited to what the in-memory Docker and the interpreters model; see
the "what this proves / does not prove" comments at the top of each test class. Behaviour verified with a **real kernel iptables**
(isolated container, real traffic): `deploy-vm/tests/host-input-netns-test.sh` (host-input rules, stale-flow cut, health-check replies,
the verifier against real `iptables-save` output) and the M0 install scenarios. Behaviour verified with a **real Caddy 2.11.7**
(isolated container): the Caddyfile adapts with the HTTPS server named `deploy`, and the admin-API requests `CaddyClient` makes
(`PATCH /id/<id>` 404 for an unknown id, `PUT .../routes/0` inserts first, `PATCH` replaces, `DELETE` removes, a second `DELETE` is 404).
**Still assumed** until Stage 2 (real Docker 29): Docker's bridge and chain layout for the tenant network options, `DisableContainerIpv6`
accepted by Docker for the two sysctls, and everything about the live Deploy VM.

### Caddy access boundary (M1)

Caddy is attached to every tenant bridge, so a tenant can open connections to Caddy's listeners on its own bridge (80, 443). Decision
**D3**: tenants may reach **public route**s, including another tenant's public hostname (the same content anyone on the internet can
fetch). What keeps that safe is what Caddy serves, not the network:

- Caddy's admin API is a Unix socket only (`admin unix//run/caddy/admin.sock|0660`); no TCP admin listener exists, `2019` is never published, and
  the socket directory is mounted into Caddy only; tenant containers get **no** bind mounts (`ContainerManagerTests`). `DOCKER-USER` also drops tcp 2019, 2375, 2376 and 25
  for bridged same-bridge traffic (simulated in `DockerUserPolicySimulationTests`).
- The Caddyfile serves nothing private: no `metrics`, `pprof`, `debug`, `file_server`; the only explicit hosts are `deploy.<domain>` (a static 503 until M3; when M3 adds the
  `reverse_proxy` it may sit only inside the handler matched by that exact host) and a static `/health`; everything else is a static 503 until a route exists
  (`CaddyBoundaryTests`).
- A tenant can never register a **reserved** hostname (`deploy`, `www`, `api`, `admin`, `caddy`, `postgres`, `registry`, `metrics`, ... — `TenantNaming.ReservedNames`) or a hostname another
  deployment already serves (`CaddyClient.HostnameInUseException`: routes are inserted first, so a duplicate would otherwise take a hostname over), and a route can only point inside the tenant
  address pool (`172.31.0.0/16`), never at `awid-infra` or a host address (`CaddyClientTests`).
- The Deploy API behind `deploy.<domain>` (M3) must authenticate every request itself; a tenant can reach it through Caddy exactly as the internet can.

### Runtime lifecycle safety (M1 Stage 1.1)

The security review of Stage 1 found that the lifecycle code was correct step by step but not as a whole. These are the rules that now
hold, each with the test class that pins it. **Verified here** means in-memory Docker and Caddy plus the real Caddy 2.11.7 for the Caddy
calls; nothing in this section has run against real Docker 29 or on the Deploy VM yet.

| Rule | Mechanism | Tests |
|------|-----------|-------|
| A delete that half-fails never loses the deployment and never lets the health checker bring it back | `DeploymentService.StopAsync` marks the deployment **`Stopping`** (a sticky registry state plus a tombstone, also for unregistered deployments) *before* any teardown; a failure leaves it `Stopping`; a retry, or the reconciler, finishes it | `DeploymentServiceTests`, `DeploymentRegistryStoppingTests`, `SocketApiEndpointTests` |
| The health checker acts only on deployments it owns | only `Starting`, `Running` and `Failed` (bounded retries) are monitored; `Stopping`, `Stopped` and `CrashLooping` are skipped | `DeploymentServiceTests` |
| Lifecycle operations of one deployment never interleave | one `KeyedLocks` table: `deployment:<id>` (start, restart, delete, reconcile — the last two take it **without waiting**), then `host:<name>` inside `CaddyClient` (check **and** write), `bridge:<name>` inside `NetworkManager` (collision check **and** create). Lock order is fixed (deployment, then host or bridge), so no deadlock | `KeyedLocksTests`, `DeploymentServiceTests`, `CaddyRouteHardeningTests`, `CaddyAdminIntegrationTests` |
| A closed firewall gate is not a failed restart | the gate is checked **before** a restart is counted; a gate that closes in between takes the attempt back; neither can lead to `CrashLooping` | `DeploymentServiceTests` |
| Resource limits cannot be turned off | each limit has a **minimum** (default 32 MB, 0.05 CPU, 64 MB disk, 16 PIDs): below it, zero, negative, NaN or infinite is **rejected** before Docker is called (Docker reads 0, and -1 for PIDs, as unlimited); above the maximum is **clamped** (the documented contract) | `ResourceLimitTests` |
| Caddy's attachments and routes are repaired, not lost | `RuntimeReconciler` at startup and every 30 s: re-attaches Caddy and rewrites routes from Docker's labels and addresses (Caddy does not persist routes), removes orphan routes and networks, finishes interrupted deletes; repairs that *expose* a tenant are skipped while the firewall is not verified; an unsafe or crowded network is reported and left alone | `RuntimeReconcilerTests` |
| Generated routes limit the request body | a `request_body` handler (64 MB, as the Caddyfile's site block) precedes `reverse_proxy`; a route inserted ahead of the site block would otherwise skip the site block's limit | `CaddyRouteHardeningTests`, `CaddyAdminIntegrationTests` |
| A bad firewall verdict is visible | `FirewallMonitor` logs `FIREWALL NOT VERIFIED` at critical; `GET /health` is 503 while it is not good; the verifier's `OnFailure=` writes a critical journal entry | `FirewallMonitorTests`, `SocketApiEndpointTests`, `FirewallVerifyScriptTests` |
| The status reader trusts only what it should | no symlink, no group- or other-writable file **or directory**, mode judged on the open handle, JSON nulls are a clean failure | `FirewallReaderHardeningTests` |
| The socket directory and socket are least-privilege | directory `2750` (the group may connect, not replace the socket), socket `0660` set in-process; the service refuses to start otherwise | `SocketPermissionTests` |

**Known limits of Stage 1.1 (corrected in Stage 1.2 below):** the `Stopping` tombstone is in memory only, so a Runtime Manager *restart* in the middle of a failed
delete lost it. An earlier revision of this paragraph said the Deploy API's own reconciliation of deleted deployments was a second line of defence; **it was not**:
the Deploy API marked the row stopped before it asked the Runtime Manager, ignored a failed request, answered 204 to a repeated delete without asking again, and its
reconciliation only ever looked at rows that were *not* stopped. Stage 1.2 makes the Deploy database the durable authority for deletion and adds the retry that was
missing (next section). A directory root cannot write cannot be repaired by the verifier; the reader's 90-second staleness is the backstop.

### Durable lifecycle, image policy and capacity (M1 Stage 1.2)

Stage 1.2 closes the findings of the second read-only audit (N1–N7, N10, N14). **Verified here** means the in-memory Docker and Caddy, real Caddy 2.11.7 for
the Caddy calls, a real Kestrel for the endpoints, and PostgreSQL for the repository; nothing in this section has run against real Docker 29, real ACR, systemd or
a real Runtime Manager process kill on the Deploy VM yet (Stage 2).

**Who holds what (the authority for a delete).** The Deploy database is the only durable record of what the user wants. A deployment has `StoppedAt` (the intent:
it is no longer wanted, and no longer counts against the user's limit) and `DeleteConfirmedAt` (the Runtime Manager answered 204, or 404 because nothing was left).
A row with the first and without the second is **`deleting`**. The Runtime Manager keeps no durable state of its own, by design: its registry and its `Stopping`
tombstone are memory, and what it recovers after a restart it recovers from Docker's labels. So the Runtime Manager can never be the one that remembers a delete; the
Deploy API re-asserts it until it is confirmed, and the Runtime Manager's own ordering makes an interrupted delete safe in the meantime.

**Deletion, step by step** (a crash or failure at every boundary is tested, followed by a Runtime Manager restart: empty registry, Docker and Caddy unchanged):

| Step | Deploy API | Runtime Manager | If it fails or the process dies here |
|------|-----------|-----------------|--------------------------------------|
| 1 | records `StoppedAt` + status `deleting` (the intent) | | nothing was asked yet; the retry loop (`DeletionRetryService`) finds the row |
| 2 | `DELETE` to the Runtime Manager | marks the deployment `Stopping` (memory) and cancels a start of it that is still pulling | no answer: the row stays `deleting`, the user gets **202**, the loop retries with back-off (30 s x 2^failures, at most 5 min) |
| 3 | | **stops the container** (it stays, exited) | the container may still run and the route still exists: the delete has had no effect yet; the retry completes it |
| 4 | | removes the route | the container is already stopped: a restarted Runtime Manager's reconciler sees an exited container, never re-publishes it, and removes the orphan route |
| 5 | | removes the container (with its anonymous volumes), detaches Caddy, removes the network | each step is idempotent and retried; leftovers are removed by the reconciler or by the retry |
| 6 | on 204/404 records `DeleteConfirmedAt`, status `stopped` (a failed start keeps `failed`) | | the row stays `deleting` and is asked again; both sides are idempotent |

The stop is the **first** step precisely because an exited container is never re-exposed by the reconciler: that, not the in-memory tombstone, is what stops a
deleted deployment from being published again after a Runtime Manager restart. It also means a delete no longer needs Caddy to be reachable to stop a tenant.
The user sees **204** only when the Runtime Manager confirmed, **202** (`status: deleting`) until then; a repeated `DELETE` asks again instead of answering "done".
A deployment that is `deleting` is reported from its record, not from the container that is about to be removed. Rows stopped before this mechanism existed have no
confirmation and are retried once (a deployment that is really gone answers 404).

**Start in flight.** A start (an image pull can take minutes) registers the deployment as *provisioning* before the pull: reported as `Starting`, never
health-checked or restarted, skipped by the reconciler (it holds the deployment lock), and removed again if the start fails or is cancelled (what was registered before
comes back). The Deploy API's reconciliation no longer marks such a row stopped: a `starting` row the Runtime Manager does not know is left alone for `StartGrace`
(10 min); after that, or for any other row the Runtime Manager has lost, it goes through the **same** durable path as a user's delete (`failed` for a start that never
completed, `deleting` otherwise), so whatever a late start leaves behind is removed and confirmed. A start request has its own timeout (`RuntimeStartTimeout`, 5 min);
the shared HTTP client has none. A failed start is **terminal**: the row stops counting against the limit at once, the cause is returned to the caller (an image the
user can fix and a full VM are said; internals are not), and the cleanup is the durable one.

**Image policy.** The only accepted reference is `<Runtime:AcrHostname>/<user-id>/<repository>@sha256:<64 hex>`: the configured registry (a DNS name, never an IP or a
loopback name), a digest (no tag, no name alone, no bare image ID), and the repository under the **authenticated server-side user ID** (`StartRequest.OwnerId`, set by
the Deploy API from the trusted gateway identity, never from the body). The Deploy API checks it first (400, no record), the Runtime Manager enforces it on every start.
The image is **always pulled**, with the registry login from the systemd credential (`LoadCredential=acr-credential:/etc/awid/acr-credential`, created on the VM by the
operator; two lines, user name then secret; never logged, never in an exception, re-read on each pull). Docker reports most registry failures *inside* the pull's
progress stream, not as an HTTP error, so the stream is read and any error fails the start: **a container is never created from a cached image after a failed pull**. After
the pull the image is inspected (its repo digests must contain the requested digest; it must not declare a `VOLUME`); after create, **before start**, the container is
inspected (it must run exactly that image ID).

**Volumes.** The disk quota bounds the writable layer only. An image that declares `VOLUME` would get an anonymous host directory outside it, so such images are refused,
a volume that nevertheless appears on a created container is caught after create, and removing a container sets `RemoveVolumes` (only that container's anonymous volumes
go; named volumes and bind-mounted paths are never touched, and no volume is ever listed, pruned or removed by name).

**Applied configuration.** Docker gets a limit; whether it took effect is read back (memory, memory+swap, CPU, PIDs, `storage-opt size`, no privilege, `CapDrop=ALL`, no
added capability, `no-new-privileges`, the tenant network only, no restart policy, no bind mount or other mount) and any Docker **warning** on create is a failure; the
container is removed and never started. The Deploy record then stores the limits that were really applied.

**Capacity.** Admission is global and atomic: check and reservation are one critical section, the reservation is held until the start has finished, and what is already on
the VM is read from Docker (so it survives a restart; an unreadable container counts at the per-container maximum, never zero; Docker unreadable means refused). The limits
are the number of deployments and the **sum** of memory, CPU and disk. There are no defaults: `Runtime:CapacityMode` is **`Enforced`** unless set otherwise, and then no
tenant is admitted until all four limits are configured; `TestingUnlimited` (isolated testing only) admits with unset limits and logs a warning, and limits that are set are
still enforced. A health-check restart is not an admission.

**Exposure.** Joining Caddy to a tenant network and writing a route are the two ways to publish a tenant. Both read the **current** firewall verdict immediately before
they act, inside the primitives themselves (`NetworkManager.AttachCaddyAsync`, `CaddyClient.UpsertRouteAsync`), so start, restart and reconciler all fail closed, a verdict that
expires during a pull publishes nothing (the start removes what it created), and a path added later cannot forget the check. Removals and teardown are never gated. The
ungated network reconciliation that used to exist was removed. A closed gate does not stop tenants that already run: it makes the failure visible and refuses new exposure.

**Start-up and systemd.** The pre-flight checks (configuration, firewall, quota, reconciliation) run in one budget, `Runtime:StartupTimeout` (120 s); a check that fails,
throws or outlasts it ends the start-up with exit code 1. `awid-runtime.service` signals ready only afterwards and sets `TimeoutStartSec=180s` (systemd's default 90 s would
kill it inside a legitimate check; a test pins that the unit's value exceeds the budget). The firewall verifier is **wanted and ordered before**, not required: the
in-process check is the authority, so a verifier that failed once at boot makes the Runtime Manager exit non-zero and `Restart=on-failure` retries with back-off until the
verifier's timer (30 s) reports good, instead of leaving the unit "dependency failed" and never retried. The quota check uses a digest-pinned, operator-pre-pulled BusyBox image
(`Runtime:QuotaTestImage`), never pulls, and has a time limit.

**Registry atomicity.** Every registry read and write, tombstones included, runs under one lock, so an update based on a stale read can no longer recreate a deployment a delete
removed; a health result carries the container it probed and is dropped if the deployment has since moved to another container.

| Rule | Mechanism | Tests |
|------|-----------|-------|
| A deleted deployment is never published again, across restarts of either side | intent in the Deploy database, confirmed by the Runtime Manager; retry loop; container stopped first | `DurableDeletionTests`, `DurableDeletionDeployTests`, `RuntimeClientTests` |
| A start in flight is never "missing"; a delete during a start wins | provisioning state, cancel-on-delete, grace period, durable cleanup of late starts | `StartDeleteRaceTests`, `ReconciliationServiceTests`, `DeployCreateTests` |
| Only digest-pinned images of the owner's namespace of the configured ACR run, and exactly those | `ImageReference`, authenticated pull, stream errors fatal, digest and image-ID checks | `ImagePolicyTests`, `RegistryCredentialTests` |
| The disk limit cannot be bypassed with an image volume | `VOLUME` refused, mounts checked after create, `RemoveVolumes` on removal | `VolumePolicyTests` |
| A limit is only trusted once Docker reports it applied | post-create inspection, warnings fatal | `AppliedConfigurationTests` |
| The VM is never over-committed, and never without configured limits in production | atomic admission, `Enforced` by default | `CapacityTests` |
| Exposure always follows a current good verdict | check inside the two exposure primitives | `ExposureGateTests` |
| Start-up is bounded and systemd agrees | `StartupChecks`, `TimeoutStartSec=180s`, `Wants=` verifier, gate recovers with the verifier | `StartupAndVerifierTests`, `DeployVmConfigTests` |
| Registry updates are atomic | one lock; results bound to the container probed | `RegistryAtomicityTests` |
| Bad requests never create records; failed starts are terminal | boundary validation with the Runtime Manager's rules | `DeployCreateTests` |

**What Stage 1.2 does not prove (Stage 2 and later).** A real Runtime Manager process killed at each deletion step on the VM; real Docker 29 (the exact fields `inspect` returns
for each verified option, the `Warnings` it gives for an unsupported limit, the progress messages of a failed pull, the `RepoDigests` it records, behaviour of `RemoveVolumes`);
a real ACR with the operator's credential; `systemd` semantics (`LoadCredential=`, `Wants=` with `Restart=on-failure`, `TimeoutStartSec=`); the capacity numbers, which depend
on the VM and are the operator's to choose. Still outstanding as separate work: rebuilding the registry after a restart so recovered tenants are health-checked and restarted
(containers are created with no restart policy, so after a VM reboot they stay down), and a per-tenant bandwidth or connection limit.

### Compatibility fixes and audit follow-ups (M1 Stage 1.3)

**CLI and Gateway.** `awid deploy delete` prints "Deployment deleted." only for HTTP **204**. HTTP **202** (the Deploy API recorded the delete and the Runtime Manager has not
confirmed it) is shown as *pending* with how to check (`awid deploy status <id>`), and any other success status is an error, never "deleted". The Gateway proxy preserves the
202 and its body, and audits it as `deploy.delete_pending`, not `deploy.deleted` (which is recorded for the 204 only). Help text, `awid deploy init` and the error messages follow
the server's image policy (`<registry>.azurecr.io/<your-user-id>/<name>@sha256:<digest>`); `init` writes an upper-case placeholder that the server would reject, and `push`
refuses it. The CLI does not duplicate the registry or namespace rules: it only requires a digest, and shows the server's reasons when a request is refused. (Since Stage 1.4 the
Gateway's deploy proxy accepts the CLI's bearer token; the earlier note that a real CLI was answered 401 no longer applies.)

**Capacity, again.** A restart now takes a *reservation* (not an admission) before it removes its old container: between the removal and the creation of the new container Docker
shows neither, and a concurrent admission would have counted that deployment as using nothing. Reservations are counted once per deployment, together with its container.

**A start that arrives after its delete.** A user can delete a deployment while its start is still in flight (it is listed as soon as its row exists). If the delete reaches the Runtime
Manager first it is answered "nothing there" (confirmed), and the late start would create a deployment nobody wants. The Runtime Manager now remembers, in memory for 30 minutes,
that a teardown *completed* and refuses a start of that id (409); the Deploy API, when a start returns, looks at the row again and, if it was deleted meanwhile, asks the Runtime
Manager to remove what the start created and answers 409. A status write to a row that is no longer wanted is ignored, so a handler finishing late cannot show a deleted deployment as
`starting`. The memory is not durable: after a Runtime Manager restart that happens inside the same window the Deploy API's re-assertion is the only protection.

**Exposure and teardown.** The exposure primitives (Caddy attach, route write) are the only code that publishes a tenant, called from start, restart and the reconciler, each behind a
current verdict. Teardown, orphan-route removal and finishing an interrupted delete never need a verdict and are tested with the verdict closed.

**IPv6 neighbour discovery and the host-input rules (test flake, fixed in the test only).** The privileged real-iptables test (`HostInputNetnsIntegrationTests`) intermittently failed
its *IPv6* "host -> tenant, reply accepted" check (2 of 4 runs during this stage on unchanged code; both Stage 1.2 runs passed). Cause, established by pinning: IPv6 neighbour discovery is ICMPv6,
and with a cold neighbour cache neither side can resolve the other (the tenant's NS to the gateway meets the host-input DROP, so the SYN/ACK cannot be sent); the baseline stage left entries
whose age (garbage collection after about 60 s) decided the outcome. `deploy-vm/tests/host-input-netns-test.sh` now pins both entries before that check, so it tests the conntrack reply path it
is about (4 of 4 runs passed afterwards). The rules are unchanged. The design observation stands and is harmless today: tenant networks are IPv4-only and the Runtime Manager's health checks are
IPv4 (ARP is not filtered by iptables); if IPv6 were ever enabled on a tenant network, ICMPv6 neighbour discovery would have to be admitted first.

**Azure platform endpoints — host vs. container traffic:**

`168.63.129.16` is Azure's virtual public IP for platform services. **Host processes** require unrestricted access to it for DHCP lease renewal, DNS resolution, VM health probes, and Azure Guest Agent communication. The `DOCKER-USER` chain only affects **forwarded** (container) traffic, not traffic originating from the host itself — so host access to `168.63.129.16` is never affected by container firewall rules.

**Container access to `168.63.129.16`:**

Docker's embedded DNS server (at `127.0.0.11` inside the container) intercepts DNS queries and resolves them — it does not forward directly to `168.63.129.16`. Containers do **not** need direct access to `168.63.129.16` for DNS. However, Docker's embedded DNS may in some configurations fall back to the host's resolv.conf nameserver, which on Azure VMs is `168.63.129.16`.

| Endpoint | IP | Host traffic | Container (forwarded) traffic |
|----------|-----|-------------|-------------------------------|
| IMDS | `169.254.169.254` | Host does not use IMDS by default (unless managed identity is configured) | **Blocked** (Rule 1) |
| Wire Server (DHCP, health probes, Guest Agent) | `168.63.129.16` (non-DNS ports) | **Required** — never blocked (host-originated, not in DOCKER-USER) | **Blocked** (see below) |
| DNS | `168.63.129.16:53` | **Required** — not affected by DOCKER-USER | See below |

**Recommended container rules for `168.63.129.16`:**

Add to the `DOCKER-USER` chain (after the private-range DROPs, before the SMTP rules). **The two port-53 ACCEPTs must be evaluated before the catch-all DROP for the same address** — an earlier script inserted them with `iptables -I`, which reverses the order and made the DROP match first:

```
# Allow DNS (UDP+TCP port 53) to Wire Server. Docker's embedded resolver forwards upstream queries from inside the
# container's network namespace, so on Azure they are forwarded traffic addressed to 168.63.129.16:53.
-A DOCKER-USER -d 168.63.129.16/32 -p udp --dport 53 -j ACCEPT
-A DOCKER-USER -d 168.63.129.16/32 -p tcp --dport 53 -j ACCEPT
# Block all other container traffic to Wire Server
-A DOCKER-USER -d 168.63.129.16/32 -j DROP
```

This prevents containers from reaching the Azure Guest Agent, extensions endpoint, or health probe interfaces on `168.63.129.16`, while preserving DNS fallback if Docker's embedded DNS forwards queries there.

> **Requires testing:** Verify on the target Azure VM that (a) container DNS resolution works with the `168.63.129.16` non-53 DROP rule in place, (b) host DHCP renewal and Guest Agent communication are unaffected by `DOCKER-USER` rules, and (c) the rule ordering does not conflict with Docker's own chains. The `DOCKER-USER` chain only processes forwarded packets — host-originated traffic to `168.63.129.16` traverses the `OUTPUT` chain, which these rules do not touch.

**Required host ports (not affected by DOCKER-USER, listed for completeness):**

| Port | Protocol | Purpose | Direction |
|------|----------|---------|-----------|
| 22 | TCP | SSH access (operator) | Inbound |
| 80 | TCP | HTTP (Caddy, redirects to HTTPS) | Inbound |
| 443 | TCP | HTTPS (Caddy, all user and API traffic) | Inbound |
| 53 | UDP/TCP | DNS resolution (host → Azure DNS or external) | Outbound |
| 123 | UDP | NTP (systemd-timesyncd) | Outbound |
| 443 | TCP | HTTPS outbound (APT, ACR pull, Core API, Let's Encrypt ACME) | Outbound |
| 68 | UDP | DHCP (Azure → host) | Inbound |

**Firewall verification:**

The Runtime Manager must verify at startup that the expected firewall rules are in place. A generic `iptables -L DOCKER-USER -n` listing is not sufficient — it does not verify rule ordering, completeness, or IPv6 rules.

**Verification procedure (fail closed):**

1. **Dump actual rules:** `iptables-save -t filter | grep DOCKER-USER` and `ip6tables-save -t filter | grep DOCKER-USER`
2. **Compare against expected rules:** The Runtime Manager maintains a list of expected rule patterns (the rules defined above). For each expected rule, verify it appears in the output in the correct relative order.
3. **Verify IMDS block specifically:** Attempt an HTTP GET to `http://169.254.169.254/metadata/instance?api-version=2021-02-01` from a test container. If the request succeeds or does not time out within 2 seconds, the IMDS block is not working.
4. **Verify IPv6 rules are present:** The `ip6tables` rules are commonly forgotten. Check that `fe80::/10` and `fc00::/7` DROP rules exist in `DOCKER-USER`.
5. **If any check fails:** The Runtime Manager refuses to start user containers and logs: `"FATAL: Container firewall rules are missing or incomplete. Run deploy-vm/iptables-setup.sh and restart."` Existing running containers are not stopped (they were started under a previous verified state).

**Persistence across Docker restarts:**

Docker recreates the `DOCKER-USER` chain on daemon restart but preserves custom rules if they were added to `DOCKER-USER` (not to `DOCKER` or `FORWARD`). However, a full `iptables --flush` or `iptables-restore` from a file that does not include the `DOCKER-USER` rules will wipe them. The `deploy-vm/iptables-setup.sh` script must be:

- Run at VM provisioning time
- **Idempotent and atomic:** the rules are loaded with `iptables-restore --noflush`, which leaves every other chain untouched. Each rule file declares `:DOCKER-USER`, flushes it explicitly (`-F DOCKER-USER`) and refills it inside one `*filter … COMMIT` transaction, so the result is the same whether the chain was absent, empty or already loaded; a re-run never duplicates rules and there is no flush-then-append window.
- **Persisted by systemd units, not `netfilter-persistent save`.** `netfilter-persistent save` snapshots the whole filter table including Docker's generated chains and restores that stale copy at boot before Docker starts — the conflict noted below. This is the "apply rules only to the `DOCKER-USER` chain" option. Three pieces cooperate:
  1. `awid-docker-firewall-preload.service` (`Before=docker.service`, wanted by `docker.service`) loads the rules at boot **before Docker restores any container**, closing the boot-time window in which a container with a restart policy would otherwise run unfiltered. It is never ordered after Docker (that would be a cycle).
  2. `awid-docker-firewall.service` (`After=`/`Requires=`/`PartOf=docker.service`, `Before=awid-runtime.service`, wanted by `docker.service`) re-applies the identical policy once Docker is up. `docker.service` is `Type=notify`, so "started" means dockerd has finished initialising and has created its chains. `awid-runtime.service` `Requires=` and is ordered after it, so a failed firewall fails closed.
  3. A `docker.service` drop-in (`ExecStartPost=-/usr/bin/systemctl --no-block restart awid-docker-firewall.service`) re-triggers (2) after dockerd reports ready on **every** start path — boot, `systemctl restart`, package upgrade and the automatic restart after a crash — so correctness does not depend on how systemd propagates restarts to dependent units. `--no-block` is mandatory (the unit is ordered after Docker; a blocking restart from inside Docker's own start would deadlock) and the leading `-` keeps a failure from taking Docker down.

  The static order (preload → docker → firewall → runtime) and the absence of ordering cycles are pinned by `Awid.Tests.Deploy.DeployVmConfigTests`; that systemd executes it that way, that Docker leaves an existing `DOCKER-USER` chain alone, and that no packet is unfiltered during a reload are verified on the host (`docs/deploy-vm-setup.md` section 7, checks (g)–(j3)).
- Verified by the Runtime Manager at every startup

> **Note:** `ufw` and `iptables-persistent` can conflict with Docker's own iptables management. The setup script must be tested to ensure Docker's chains are not disrupted. If conflicts arise, use `iptables-restore --noflush` or apply rules only to the `DOCKER-USER` chain.

**Post-MVP additions:** Per-deployment egress allowlists, bandwidth metering, and connection-rate limiting. (The `168.63.129.16` port-53-only restriction is part of the MVP firewall rules above, not deferred.)

### CLI bearer authentication, crash recovery, image storage and diagnostics (M1 Stages 1.4 and 1.5)

**CLI bearer authentication (1.4).** The Gateway deploy proxy (`/api/deploy/*`) used to accept only the browser session cookie, so the CLI's access token (`mt_<prefix>_<secret>`) was
rejected with 401. It now accepts the token **on that route only**: the `Authorization` header governs (an invalid token is a 401, never a silent fall-back to a cookie), the token is
validated by the same `AccessTokenService` as everywhere else (revoked/expired/unknown fail), the identity forwarded to the Deploy API is derived from the token's owner on the server (a client-supplied
identity header is never trusted), the email-verified gate and the create rate limit apply to the token owner, a per-IP failed-bearer throttle (20/min, 429) limits guessing, and the CSRF header is still required on
mutations. Decision and consequence: access tokens are **unscoped** in this codebase (90-day CLI lifetime), so a leaked CLI token can create/delete that user's deployments until revoked. Token scopes are an open decision.

**Recovery after a crash or restart (1.5).**

| Failure | What recovers it | Bound |
|---|---|---|
| Runtime Manager restarts | running containers are **adopted** from Docker labels (`awid.owner`, `awid.health-path`, limits from inspect, validated as a start request); only RUNNING, unregistered, not stopping and not deleted in the last 30 min; adoption exposes nothing and needs no firewall verdict | one reconcile interval |
| Runtime restarts mid-teardown | reconciler finishes the stop (container stopped first, then route, container, network) | one reconcile interval |
| Container stopped/crashed (Runtime reports Stopped, DB wants it) | Deploy API restarts it from the stored parameters; a delete that overtook is re-asserted | `RecoveryMaxAttempts` (5) consecutive failures, then status `crashlooping`; a 503/409 ("not now": firewall, capacity) is not counted; Running resets the counter |
| Deploy API restarts | DB is the authority: pending deletes retried, stale `starting` rows reconciled after `StartGrace`, orphans swept | backoff 30 s |
| Runtime holds a deployment the DB confirmed deleted | orphan sweep removes it; unknown deployments (not in DB) are only **logged** unless `Deploy:RemoveUnknownDeployments` | — |

**Image storage (1.5).** Container disk quotas cover only the writable layer; image layers sit in the engine's store, unbounded. `MaxImageSizeMb` and `MaxTotalImageStorageMb` (both required in
`Enforced` mode, no defaults) bound them. Only images with a repo digest under the configured registry host count or are ever removed. Unused tenant images are removed before a pull when the store is full and by
a collector every `ImageCollectionInterval` once unused for `ImageRetention` (default 24 h); an image used by any container (stopped included), pulled in the last 10 minutes, or refused by the engine is kept; removal is never forced.
Limitation: the size is known only after the pull, so one start can transiently exceed the budget by one image. Cost consequence: the budget is disk capacity the operator pays for; the repository provides no number.

**Diagnostics (1.5).** `GET /diagnostics` on the Runtime socket: firewall verdict, capacity mode/problem, deployment counts, reserved memory/CPU/disk, tenant image bytes, stopping ids, last reconcile and its problems. No env, configuration or credentials.

**Backup (1.5).** `deploy-vm/awid-db-backup.sh` and units (installed on the Deploy VM and verified 2026-11-25): verified `pg_dump`, **GPG-encrypted to a public key** (the VM never holds the private key), `0600`, checksum, newest 14 kept, **uploaded off-host** to Azure Blob Storage with the VM's managed identity under a create-only role (`Content-MD5`, `If-None-Match: *`, a unique name per attempt, a name collision is reported and never retried), failure alert in the journal. Known consequence: **restoring an old backup resurrects deployments deleted after it was taken** (the database is the authority for what is wanted); see `docs/deploy-operations.md` section 5.
Environment variables are encrypted at rest (2026-11-25): `EnvVarsJson` holds `dp1:` + an ASP.NET Core Data Protection payload, and the key ring is in a host directory outside the database (`Deploy:KeyDirectory`), so a database backup alone does not reveal them. Residual risks, by design of what was built: the key files are not wrapped by a certificate or a Key Vault key (anyone who can read the Deploy API's directory can read them); the key ring must be backed up separately from the database, and losing it makes every stored environment permanently unreadable (fail closed: nothing starts with missing variables); dumps taken before the first start of the encrypting release still hold clear text; the Runtime Manager still receives the values in plain text over its socket to start a container (unchanged). See `docs/deploy-operations.md`, "Environment variable protection".

Full procedures, the live gates (G1–G10) and what is tested versus assumed: `docs/deploy-operations.md`.

### Deploy API placement: host service on the infra bridge gateway (decision after M1 Stage 1.5)

The Deploy API runs as a **host systemd service** (`awid-deploy-api.service`, own account, `docs/deploy-packaging.md`), not as a container on `awid-infra`; the earlier container diagrams and the `:9090` rows of this document describe the superseded
placement. Decided: it listens on `172.30.0.1:9090` (the `awid-infra` bridge gateway, i.e. the host); only Caddy (`172.30.0.2`, now a fixed address in `docker-compose.yml`) may reach it; PostgreSQL (`172.30.0.3`) is published on `127.0.0.1:5432` only
and the Deploy API connects there. Because Caddy-to-host traffic is addressed to the host it takes INPUT, not DOCKER-USER, so the M0 rule files are unchanged; the access rule is a separate two-rule block placed after the tenant host-input
block (`deploy-vm/ufw/before.rules.deploy-api.awid`: ACCEPT Caddy to `172.30.0.1:9090`, DROP everything else to that port on `awid-infra`), and every tenant packet to any host address is dropped first by the tenant block. Consequence for the
"Traffic addressed to the host itself" section above: `awid-infra` is no longer entirely uncovered for the one new port. Verified with real packets (netns test); the loopback publication and the Caddy-to-listener path need the live gates in `docs/deploy-packaging.md` section 5.

### Tenant isolation

```mermaid
flowchart TB
    subgraph "Deploy VM"
        subgraph "deploy-alice-myapp"
            CaddyA["Caddy"]
            A1["alice/my-app"]
        end
        subgraph "deploy-bob-api"
            CaddyB["Caddy"]
            B1["bob/api"]
        end
        subgraph "infra-net (internal)"
            CaddyI["Caddy"]
            DS[Deploy API]
            PG[(PostgreSQL)]
        end
    end
    CaddyA -->|proxy| A1
    CaddyB -->|proxy| B1
    A1 -.-x|"different networks"| B1
    A1 -.-x|"not connected"| DS
    A1 -.-x|"not connected"| PG
```

(CaddyA/CaddyB/CaddyI are the same Caddy container attached to multiple networks.)

### Secrets and environment variables

User secrets (database URLs, API keys) are stored encrypted in the Deploy database and injected as environment variables at container start.

**Encryption and key ownership:**

The Deploy API encrypts user environment variables before storing them in PostgreSQL. At container start time, the Deploy API decrypts the env vars and passes the plaintext values to the Runtime Manager in the `StartRequest.env` field. The Runtime Manager injects them as `docker run -e` arguments without performing any cryptographic operations. This means only the Deploy API needs access to the encryption keys.

**Options considered:**

| Approach | Encrypt/Decrypt | DB compromise exposes | Key compromise exposes |
|----------|-----------------|-----------------------|----------------------|
| Keys in PostgreSQL (Data Protection default) | Deploy API (both) | Ciphertext + keys → plaintext | Same |
| Keys on host filesystem (recommended) | Deploy API (both; Runtime Manager receives plaintext via Unix socket) | Ciphertext only (keys not in DB) | Plaintext |
| Azure Key Vault (managed HSM) | Deploy API (both; wrapping key in HSM) | Ciphertext only | Requires Azure auth compromise |

**Recommendation: host-protected keyring on the Deploy VM filesystem.**

ASP.NET Data Protection is configured with `PersistKeysToFileSystem` pointing to a host directory (`/var/lib/awid-deploy/keys/`).

**Key creation and access model:**

Only the Deploy API creates, writes, and reads key files. The Runtime Manager has **no access** to the key directory.

The Deploy API decrypts environment variables before passing them to the Runtime Manager in the `StartRequest.env` field (which already contains plaintext values). The Runtime Manager injects these plaintext values as `docker run -e` arguments. This means the Runtime Manager never needs to perform cryptographic operations and never needs access to the Data Protection key ring.

| Process | Key directory access | How | Justification |
|---------|---------------------|-----|---------------|
| **Deploy API** (container) | Read-write (sole accessor) | Bind-mount `/var/lib/awid-deploy/keys/` into the container. Runs as UID matching `awid-deploy-api`. Creates new key XML files; encrypts on write, decrypts on read. | Only process that touches ciphertext in the database. |
| **Runtime Manager** (host systemd service) | **None** | No bind-mount. No group membership granting key access. Receives plaintext env vars from Deploy API via Unix socket. | Least privilege: the Runtime Manager's role is container lifecycle, not cryptography. |

**Filesystem permissions:**

```
/var/lib/awid-deploy/keys/
  owner: awid-deploy-api
  group: awid-deploy-api
  mode:  0700 (owner only: rwx, group: ---, other: ---)

key-*.xml files (created by Deploy API):
  owner: awid-deploy-api
  group: awid-deploy-api
  mode:  0600 (owner only: rw-, group: ---, other: ---)
```

The Deploy API process runs with umask `0077`, ensuring all created files are owner-only by default.

**Why `0700` and not `2770`?** Mode `2770` (setgid + owner rwx + group rwx) grants group members full write access to the directory — directly contradicting read-only group intent. Mode `0750` would restrict the group to read+traverse, but there is no group that needs even that access. Since the Runtime Manager does not decrypt anything, the key directory needs no group access at all. Mode `0700` with owner `awid-deploy-api` is the least-privilege arrangement.

**System users and groups:**

| User | Primary group | Supplementary groups | Purpose |
|------|--------------|---------------------|---------|
| `awid-deploy-api` | `awid-deploy-api` | `awid-deploy` | Runs the Deploy API container process. Owns the key directory. |
| `awid-runtime` | `awid-runtime` | `docker`, `awid-deploy` | Runs the Runtime Manager. Docker group for socket access. `awid-deploy` group for Runtime Manager Unix socket shared ownership. |

The `awid-deploy` group is used for the Runtime Manager Unix socket (`/run/awid-runtime/awid-runtime.sock`, owned by `awid-runtime:awid-deploy`, mode `0660`, inside `/run/awid-runtime`) — it grants the Deploy API container permission to connect to the Runtime Manager. It is **not** used for key directory access.

**Key files** are XML (ASP.NET Data Protection format). By default, key content is AES-256-CBC for payload encryption with HMAC-SHA256 for authentication.

**Key-ring encryption at rest:**

By default, `PersistKeysToFileSystem` writes key material as **unencrypted XML**. This means any process that can read the key files can decrypt all protected payloads. To add encryption at rest:

**MVP: `ProtectKeysWithCertificate`**

Configure Data Protection to encrypt the key-ring XML with an X.509 certificate:

```csharp
services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo("/var/lib/awid-deploy/keys"))
    .ProtectKeysWithCertificate(certificate)
    .SetApplicationName("awid-deploy");
```

| Property | Value |
|----------|-------|
| Certificate location | PFX file at `/var/lib/awid-deploy/cert/deploy-dp.pfx` |
| Private key password | Stored in the Deploy API's environment config (e.g., `Deploy__CertificatePassword` in `deploy-vm/.env`). Only the Deploy API needs the password — the Runtime Manager does not access the certificate. |
| Directory permissions | `/var/lib/awid-deploy/cert/` owned by `awid-deploy-api:awid-deploy-api`, mode `0700`. PFX file mode `0600`. |
| What it protects | The XML key-ring files are encrypted. Reading the `.xml` files without the certificate exposes only ciphertext. |
| What it does NOT protect | The private key of the certificate and its password are on the same host as the running Deploy API process. A root compromise or a compromised Deploy API process can access both — this is inherent to single-VM architectures. Do not imply that key-ring encryption protects against a compromised process that holds the private key. |

**Certificate lifecycle:**

| Event | Procedure |
|-------|-----------|
| **Initial generation** | Generate a self-signed X.509 certificate with 2-year validity: `openssl req -x509 -newkey rsa:4096 -keyout /dev/null -out deploy-dp.crt -days 730 -nodes -subj "/CN=awid-deploy-dataprotection"`, then export as PFX: `openssl pkcs12 -export -in deploy-dp.crt -inkey key.pem -out deploy-dp.pfx`. Store only the PFX. Set permissions (`0600`, owned by `awid-deploy-api`). |
| **Rotation (before expiry)** | Generate a new certificate. Add the new PFX path to the Deploy API config. **Retain the old PFX** — ASP.NET Data Protection uses the old certificate to decrypt existing key-ring entries and the new certificate for newly created keys. Only after all key-ring entries protected by the old certificate have expired (default: 90 days after last key rotation) can the old PFX be removed. |
| **Backup** | The PFX file must be included in every backup alongside the PostgreSQL dump and key-ring directory. Without the PFX, encrypted key-ring files from backups are unreadable — all encrypted environment variables become **irrecoverable**. Users would need to re-enter all secrets. |
| **Backup encryption** | Backup archives containing the PFX must be encrypted at rest (e.g., `gpg --symmetric` or Azure Blob Storage encryption). The PFX file, key-ring XML files, and PostgreSQL dump together are sufficient to decrypt all user secrets — they must not be stored unprotected. |
| **Access restriction** | Backup storage (Azure Blob Storage) must use a dedicated storage account or container with access restricted to the operator. No shared-access signatures or public access. |
| **Recovery** | Restore procedure must verify that existing encrypted environment variables are decryptable: (1) restore PostgreSQL, (2) restore key-ring directory, (3) restore PFX to `/var/lib/awid-deploy/cert/`, (4) start Deploy API, (5) read an encrypted env var via the API or a test endpoint and confirm it decrypts to the expected value. If decryption fails, the backup is incomplete or the wrong PFX was restored. |
| **Recovery test** | Monthly: provision a clean environment, restore from backup, verify at least one deployment's encrypted environment variables decrypt correctly. This is the **only** reliable test — verifying that PostgreSQL starts is necessary but not sufficient. |

**Post-MVP: `ProtectKeysWithAzureKeyVault`**

Data Protection supports wrapping keys with Azure Key Vault:

```csharp
services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo("/var/lib/awid-deploy/keys"))
    .ProtectKeysWithAzureKeyVault(keyUri, credential)
    .SetApplicationName("awid-deploy");
```

The master key never leaves the Key Vault HSM. This defends against host disk theft (reading the XML files yields only ciphertext, and the wrapping key is in Azure). It does **not** defend against a live root compromise (the running process has the Azure credential and can call Key Vault).

**Key rotation:**

ASP.NET Data Protection rotates keys automatically (default: every 90 days). New keys are created by the Deploy API; old keys remain in the directory for decryption of existing ciphertext. Key lifetime is configurable via `SetDefaultKeyLifetime`. No manual rotation is required under normal operation.

**What this means:**

- Core's Data Protection keys never leave the Tunnel VPS. Deploy has its own independent keyring, application name, and purpose.
- A compromise of the Deploy database exposes only ciphertext (encrypted env vars). The attacker also needs the key-ring files (and the certificate/password if `ProtectKeysWithCertificate` is configured) to decrypt.
- A compromise of the Deploy VM host (root access) exposes everything — keys, certificate, ciphertext, and running container env vars. This is inherent to any single-VM architecture.
- **Backup recovery:** Restoring from backup requires both the PostgreSQL dump (ciphertext) and the key directory + certificate file. If either is lost, encrypted environment variables are irrecoverable. Users would need to re-enter their secrets.

**Actual threat model for environment variables:**

Environment variables passed to Docker containers are **not truly secret** from the infrastructure operator. They are visible in:

| Location | Who can see them |
|----------|-----------------|
| Docker daemon memory | Any process with Docker socket access (the Runtime Manager) |
| `docker inspect <container>` | Anyone with Docker socket access |
| `/proc/<pid>/environ` on the host | Root on the Deploy VM |
| Container process memory | The application itself |
| Deploy PostgreSQL (encrypted) | Requires database credentials **and** host filesystem access to `/var/lib/awid-deploy/keys/` |

They are **not** visible to:
- Other user containers (PID namespace isolation, no Docker socket access)
- Caddy or any other infrastructure container (no key directory mount, no Docker socket)
- Network observers (env vars are never transmitted over the wire; only the encrypted form passes through the Deploy API)
- An attacker with only database access and no key-ring files (ciphertext without keys)

**Trust boundary warning:** The Deploy API has read-write access to both the database (ciphertext) and the key-ring directory (decryption keys). A compromised Deploy API process — for example, through an RCE vulnerability — can decrypt **all** deployment secrets for **all** users. The Runtime Manager's separate process does not protect against this, because the Deploy API already has sufficient access to decrypt independently. The separation between Deploy API and Runtime Manager protects the Docker socket, not the key material. This is a fundamental trade-off of the single-VM architecture: the API must encrypt and the decryptor must be co-located.

**Implication:** Environment variables provide tenant-to-tenant isolation, not isolation from the platform operator. This is the standard model for PaaS platforms (Heroku, Railway, Fly, Render). Users who need stronger guarantees should use external secret managers (e.g., Azure Key Vault, HashiCorp Vault) and fetch secrets at application startup.

### Image scanning

**Private beta:** No automated scanning. The CLI warns users that uploaded images are subject to the terms of service.

**Public launch:** Integrate Trivy to scan images on push. Block deployment of images with critical CVEs. Notify users of high-severity vulnerabilities.

### Abuse handling

| Scenario | Containment | Operator response |
|----------|-------------|-------------------|
| Crypto mining | CPU cgroup quota limits the container to its allocated share. The container uses its full CPU allocation but cannot exceed it. **This is resource limiting, not detection** — the operator is not automatically alerted that the workload is mining rather than legitimately CPU-intensive. | Monitor for sustained 100% CPU usage across containers. Investigate manually. Post-MVP: alert on sustained CPU saturation. |
| Outbound spam | Ports 25, 465, 587 blocked by iptables (IPv4 and IPv6). SMTP traffic is dropped before leaving the VM. | Prevented by default. No operator action needed. |
| Phishing site | No automated detection in MVP. Relies on user reports or external monitoring. | Operator stops container via `DELETE /api/operator/deployments/{name}`, disables account. |
| Storage abuse | XFS pquota enforces the per-container disk limit. Writes beyond the quota fail with `ENOSPC`. **The container process may crash, hang, or behave unpredictably** depending on how the application handles write failures — it does not necessarily continue running normally. | Monitor disk usage per container. Applications that log heavily or write temp files may hit the quota and malfunction. |
| Fork bomb | `--pids-limit` caps the number of processes. New `fork()` calls fail with `EAGAIN` once the limit is reached. Existing processes continue. | Contained automatically. The container is constrained but not killed. |
| Network abuse | No detection in MVP beyond the iptables egress restrictions. | Post-MVP: connection-rate tracking, bandwidth metering, automated rate limiting. |

The existing operator endpoint pattern (`DELETE /api/operator/tunnels/{subdomain}` with `OperatorTokenSha256`) extends to Deploy: `DELETE /api/operator/deployments/{name}`.

### Docker vs. gVisor / microVMs

| Approach | Isolation | Performance | When to use |
|----------|-----------|-------------|-------------|
| Docker + runc + hardening | Process-level (shared kernel) | Native | **Private beta only** (known, vetted users) |
| Docker + gVisor (`runsc`) | Syscall interception (separate application kernel) | Reported 5–15% overhead on I/O (varies by workload; **must be benchmarked** with .NET and Node.js before committing) | **Required before public launch** |
| Firecracker / microVMs | Full VM isolation (separate kernel) | Reported ~125ms cold start (varies; **untested** in this context) | Future: 100+ untrusted concurrent workloads |

**Gate for public launch:** gVisor must be deployed and validated before the first untrusted public user. The private beta phase is explicitly for validating the platform with known users while gVisor integration is completed.

---

## 7. Database and Communication

### Data ownership

| Data | Owner | Storage |
|------|-------|---------|
| Users, sessions, access tokens | Core (existing PostgreSQL) | `Awid.ControlPlane` entities |
| Projects, subdomains | Core (existing) | `Awid.ControlPlane` entities |
| Billing plans, subscriptions, invoices | Core (new, in same PostgreSQL) | New entities in `Awid.ControlPlane` |
| Deployments (name, image ref, status, config) | Deploy Service | Deploy's own PostgreSQL (on Deploy VM) |
| Environment variables (encrypted) | Deploy Service | Deploy's own PostgreSQL |
| Deployment logs | Deploy Service | Docker log files on Deploy VM |
| Container metrics | Deploy Service | In-memory + periodic flush to Deploy DB |
| OCI images | Registry | See Registry Strategy below |

### Why Deploy gets its own database

1. **Failure isolation.** A slow query in Deploy's database must not block Core's auth or tunnel operations.
2. **Deployment independence.** The Deploy VM can be rebuilt or migrated without touching Core's PostgreSQL.
3. **Security boundary.** The Deploy Service never has credentials to Core's database. It cannot accidentally read session secrets, password hashes, or Core's Data Protection keys.

### Private API between Deploy and Core

The Deploy Service needs to verify tokens and check entitlements. Instead of direct database access, it calls Core's API over HTTPS with a service-to-service credential.

**New private endpoints on the Gateway** (prefix `/api/internal/`, gated by a service token):

| Endpoint | Purpose |
|----------|---------|
| `POST /api/internal/validate-token` | Validate an access token, return user ID and scopes |
| `GET /api/internal/users/{id}/entitlements` | Return user's plan, resource limits, deployment quota |
| `POST /api/internal/usage` | Report Deploy usage (compute-minutes, bandwidth) for billing |

The service token follows the existing `OperatorTokenSha256` pattern in `OperatorEndpoints.cs`:

- **Core stores:** `Gateway:DeployServiceTokenSha256` (env `Gateway__DeployServiceTokenSha256`) — a SHA-256 hex digest (64 chars). The raw secret is never in Core's config.
- **Deploy stores:** The raw secret as the systemd credential `Deploy__DeployCoreServiceSecret` (`Deploy:DeployCoreServiceSecret`, file `/etc/awid/credentials/deploy-core-service-secret`).
- **The other direction (Gateway → Deploy) is a second, independent token:** the Gateway stores the raw secret (`Gateway:GatewayDeployServiceSecret`) next to its digest (`Gateway:GatewayDeployServiceTokenSha256`) and `Gateway:DeployApiUrl` (https); the Deploy API stores only the same digest (`Deploy:GatewayDeployServiceTokenSha256`). The Gateway refuses to start with the digest but without the raw secret or an https URL.
- **On each request:** Deploy sends the raw secret as `Authorization: Bearer <raw-secret>`. Core hashes the received value with SHA-256, then compares the resulting digest against the stored `DeployServiceTokenSha256` using `CryptographicOperations.FixedTimeEquals` (constant-time comparison, preventing timing attacks).
- **Never send the stored hash as the credential.** The hash is a verifier, not a credential. If an attacker reads the config, they still cannot authenticate because they need the pre-image.

```mermaid
sequenceDiagram
    participant CLI
    participant DeployAPI as Deploy API
    participant Core as Core (Gateway)

    CLI->>DeployAPI: POST /api/deploy/push<br/>Authorization: Bearer mt_...
    DeployAPI->>Core: POST /api/internal/validate-token<br/>Authorization: Bearer <raw service secret>
    Note over Core: SHA-256(received) == stored digest?<br/>CryptographicOperations.FixedTimeEquals
    Core-->>DeployAPI: { userId, email, valid: true }
    DeployAPI->>Core: GET /api/internal/users/{id}/entitlements<br/>Authorization: Bearer <raw service secret>
    Core-->>DeployAPI: { plan: "pro", maxDeployments: 5, ... }
    DeployAPI-->>CLI: 200 OK, push credentials
```

> **Superseded for push authentication (the registry credential issuer).** The per-user persistent ACR tokens, the Deploy-API-generated tokens and the `docker login` flow described in this section and the next two were the first design. The implemented design is: the **Gateway** (not the Deploy API) issues one short-lived token per push, with its own scope map confined to `repositories/<user id>/*`, using a user-assigned managed identity with a custom role scoped to the registry; one open credential per user (409, never superseded), 30-minute lifetime, 6 attempts per user per hour, at most 60 live; the CLI writes a temporary `DOCKER_CONFIG` with a single `auths` entry (no `docker login`) and revokes the credential after the push; revoke is CLI-only and the dashboard is read-only. The Deploy VM keeps only its pull-only credential. See `docs/registry-operations.md`. The comparison of ACR and a self-hosted registry below still holds.

### Registry strategy

The CLI must be able to push images, but the registry must be protected from unauthorized access. Two approaches compared:

| | Azure Container Registry (ACR) Basic | Self-hosted (Zot or Distribution) |
|---|---|---|
| **Monthly cost** | ~$5 (Basic tier, 10 GB storage) | $0 (runs on Deploy VM) |
| **Authentication** | Built-in (Azure AD, token-based, repository-scoped) | Must build a token auth service or use htpasswd |
| **CLI push flow** | Deploy API generates a short-lived ACR token → CLI runs `docker login <acr>.azurecr.io` → `docker push` | Deploy API generates a short-lived token → CLI pushes to `registry.awid.tech:443` (proxied through Caddy or direct) |
| **Image scanning** | Not included on Basic (requires Premium + Defender for Cloud) | External (Trivy, run on push) |
| **Garbage collection** | Automatic retention policies | Manual or cron job (`registry garbage-collect`) |
| **Storage quotas** | Configurable per-repository (ACR policies) | Must enforce externally (disk quotas, admission checks) |
| **DNS/endpoint** | `<name>.azurecr.io` (Azure-managed) | Requires `registry.awid.tech` DNS record → Deploy VM |
| **Availability** | Azure SLA (99.9% for Basic) | Same as Deploy VM (single point of failure) |
| **Operational burden** | Low (Azure manages) | Medium (storage, GC, auth, TLS, monitoring) |

**Recommendation: ACR Basic for MVP.** The $5/month cost eliminates the need to build a token authentication service, manage storage quotas, configure garbage collection, or expose another TLS endpoint. The CLI pushes to `<name>.azurecr.io` using short-lived tokens generated by the Deploy API (via Azure AD service principal or managed identity).

**ACR authentication mechanisms:**

ACR supports two distinct authentication models. They are separate systems and must not be conflated:

**1. Entra ID (Azure AD) — service principal / managed identity:**

Used for server-side operations where a long-lived identity is appropriate.

| Property | Value |
|----------|-------|
| Identity type | Azure AD app registration (service principal) or VM managed identity |
| Auth flow | OAuth2 client-credentials → ACR OAuth2 exchange (`POST /oauth2/exchange`) → ACR refresh token → `POST /oauth2/token` for access token |
| Scope | Azure RBAC role on the entire registry (`AcrPull`, `AcrPush`, `AcrDelete`) |
| Credential lifetime | Service principal client secret: max 2 years (set via `az ad sp credential reset`). Managed identity: no secret to manage |
| Repository scoping | **Not supported via RBAC** — the role applies to the entire registry, not per-repository |
| Use case here | Runtime Manager pulling images (needs `AcrPull` on the whole registry) |

**2. ACR repository-scoped tokens (non-Entra):**

ACR has a built-in token system separate from Azure AD. These tokens are managed via the ACR management API (`az acr token create`) and are scoped to specific repositories via **scope maps**.

| Property | Value |
|----------|-------|
| Created via | `az acr token create --name <token-name> --scope-map <map-name>` or ACR REST API |
| Scope map | Defines permissions per repository: `repositories/<repo> content/read content/write` |
| Password | Generated by `az acr token credential generate`. ACR supports two passwords per token (for rotation) |
| Password lifetime | Does not expire automatically. Must be revoked explicitly (`az acr token credential delete`) or the token itself deleted |
| Revocation | Delete the token or regenerate its passwords |
| Use case here | CLI push — one token per user, scoped to `<userid>/*` repositories |

> **Important:** The previous revision incorrectly described generating 15-minute repository-scoped tokens via `POST /oauth2/token` with a service principal. That endpoint exchanges Entra credentials for an ACR access token scoped to Entra RBAC roles — it does **not** create non-Entra repository-scoped tokens. Repository-scoped tokens are a separate ACR feature with their own password lifecycle.

**CLI push flow:**

1. CLI calls Deploy API: `POST /api/deploy/push`
2. Deploy API validates user token against Core, checks entitlements and storage quota
3. Deploy API looks up (or creates) the user's ACR repository-scoped token:
   - Token name: `user-<userid-prefix>` (one per user, created on first push)
   - Scope map: `repositories/<userid>/*/content/read repositories/<userid>/*/content/write` — the user can push to any repository under their user ID prefix but not to other users' repositories
   - If the token already exists, the Deploy API generates a new password (password2), invalidating the previous one
   - **Provisional note:** ACR scope map wildcard support (`<userid>/*`) requires verification against Microsoft's documentation. If wildcards are not supported, one scope map per deployment is needed, which increases management complexity.
4. Deploy API returns to CLI: `{ registryUrl: "<acr>.azurecr.io", username: "<token-name>", password: "<generated-password>", repository: "<userid>/<name>", tag: "<timestamp>" }`
5. CLI pushes (see credential handling below)
6. After successful push confirmation, the Deploy API regenerates the password (invalidating the one the CLI used). This limits the credential's useful lifetime to the duration of the push operation.

**Runtime Manager pull flow (Entra service principal):**

1. The Runtime Manager authenticates to ACR using an Azure AD service principal (client ID + client secret stored in the Runtime Manager's environment config on the host)
2. The service principal has the `AcrPull` RBAC role on the registry — it can pull any repository but cannot push or delete
3. Pull: `docker pull <acr>.azurecr.io/<userid>/<name>:<tag>`
4. Client secret rotation: manually, every 12 months. `az ad sp credential reset`. Set a calendar reminder.

**CLI credential cleanup:**

`docker login` writes credentials to `~/.docker/config.json` by default. Passing `--password-stdin` prevents the password from appearing in shell history but does **not** prevent it from being persisted to the config file. To avoid leaving ACR credentials on the developer's machine:

1. The CLI sets `DOCKER_CONFIG` to a temporary directory before running `docker login` and `docker push`:
   ```
   DOCKER_CONFIG=$(mktemp -d)
   echo "<password>" | docker login --username <token-name> --password-stdin <acr>.azurecr.io
   docker push <acr>.azurecr.io/<repo>:<tag>
   ```
2. After push completes (success or failure), the CLI deletes the temporary directory (`rm -rf $DOCKER_CONFIG`).
3. The Deploy API also regenerates the token password after push confirmation (see step 6 above), so even a leaked credential is invalid.

**Fallback:** If temporary `DOCKER_CONFIG` is impractical (e.g., on Windows where temp directories have different semantics), the CLI runs `docker logout <acr>.azurecr.io` after push and warns the user if logout fails.

**What ACR Basic does NOT include:**
- Defender for Containers (image scanning) — requires ACR Premium + Microsoft Defender for Cloud. MVP defers image scanning to Trivy (post-MVP).
- Geo-replication — Basic is single-region only. Images are a single point of failure unless backed up externally.
- Content trust / Notary — not available on Basic tier.

**Self-hosted fallback:** If ACR cost or Azure dependency is unacceptable, deploy Zot on the Deploy VM behind Caddy at `registry.awid.tech`. This requires:
- A DNS A record for `registry.awid.tech` → Deploy VM IP
- Caddy TLS termination and reverse proxy to Zot :5000
- A custom token auth endpoint in the Deploy API (implementing the [Docker Registry Token Authentication](https://docs.docker.com/registry/spec/auth/token/) spec)
- A cron job for garbage collection

**Registry storage quotas and retention:**

| Policy | Value | Enforcement |
|--------|-------|-------------|
| Per-user storage | 2 GB (free), 10 GB (paid) | Checked before accepting push (Deploy API) |
| Image retention | Keep last 5 tags per deployment | ACR retention policy or manual GC |
| Untagged manifests | Delete after 7 days | ACR retention policy or `registry garbage-collect` |
| Total registry storage | 10 GB (ACR Basic included) | Monitor; upgrade tier if needed |

### Billing entitlements and usage metering

**Entitlement flow (synchronous):**
Core owns the billing state. When Deploy needs to know whether a user can create a deployment or how much memory they're entitled to, it asks Core's private API. Core responds based on the user's current subscription.

**Usage metering (asynchronous):**
The Deploy Service tracks compute-minutes and bandwidth locally. Every 5 minutes (similar to the existing `UsageAggregator` pattern in `ControlPlaneAdapters.cs`), it flushes usage deltas to Core via `POST /api/internal/usage`. Core stores these in `UsageDaily` (extending the existing schema with Deploy-specific metrics) for dashboard display and billing calculation.

If Core is temporarily unreachable, the Deploy Service buffers usage locally and retries on the next flush cycle. Usage data is never lost — only delayed.

### Asynchronous messaging (post-MVP)

For the MVP, synchronous HTTPS calls between Deploy and Core are sufficient. If latency or reliability becomes a concern, introduce a lightweight message queue:

- **Option A:** PostgreSQL `LISTEN/NOTIFY` + a polling table (no new infrastructure)
- **Option B:** Redis Streams (if Redis is deployed for caching)
- **Option C:** Azure Service Bus (managed, reliable, but adds cost and vendor lock-in)

Events that benefit from async delivery:
- Deployment status changes (running, crashed, stopped) → Core for dashboard updates
- Billing threshold alerts → Core for email notification
- Account suspension → Deploy for container shutdown

---

## 8. Dashboard and Billing

### Unified dashboard navigation

The existing dashboard (`dashboard/src/`) has this sidebar structure:

```
Overview        → /dashboard
Tunnels         → /dashboard/tunnels
Projects        → /dashboard/projects
Tokens          → /dashboard/tokens
Usage           → /dashboard/usage
Account         → /dashboard/account
```

The proposed unified navigation:

```
Overview        → /dashboard              (combined: tunnels + deployments summary)
Tunnels         → /dashboard/tunnels      (existing, unchanged)
Deployments     → /dashboard/deployments  (new)
  └─ Detail     → /dashboard/deployments/:name
Projects        → /dashboard/projects     (existing, extended with deploy domains)
Domains         → /dashboard/domains      (new: custom domains, post-MVP)
Usage & Billing → /dashboard/usage        (existing, extended with deploy metrics)
Account         → /dashboard/account      (existing, unchanged)
```

### Deployments page

| View | Contents |
|------|----------|
| List | Name, URL, status (Running/Stopped/CrashLooping), runtime, memory usage, last deployed |
| Detail | Logs (streaming), environment variables (names only), resource usage, health check status, restart/stop/delete actions |
| Create | Link to CLI instructions (`awid deploy push`) — no browser-based deployment in MVP |

### Deploy in the dashboard (as implemented)

The proposed table above is the original design. What exists (`dashboard/src/`): Deploy is one entry in the existing sidebar (`/dashboard/deploy`, `/dashboard/deploy/:id`), behind the same session, cookie and CSRF
header as the Tunnel pages; there is no separate login or API client.

| Page | What it does |
|------|--------------|
| Overview (`/dashboard`) | A **Deployments** card beside the tunnels: counts (all, running, updating, needing attention), the first five deployments, a link to the Deploy page. It loads on its own: if Deploy cannot be read, the tunnel overview is unchanged. |
| Deploy (`/dashboard/deploy`) | The list - name, status, address, **resources** (the memory, CPU and disk each deployment is set to use), **last updated**, created - plus the create form and the registry card. Refreshes quickly while anything is starting, updating or being deleted. |
| Deployment (`/dashboard/deploy/:id`) | Status with an explanation, address, created and **last updated**, the **configuration** (image, resources, port, health check, the *names* of the environment variables - never their values), logs, **update**, **restart**, delete. |

**Update.** "Update or redeploy" opens a form that starts from what the deployment runs now (the Deploy API returns it, read-only, with the response fields `imageRef`, `port`, `memoryMb`, `cpuCores`, `diskMb`,
`healthCheckPath` and `envVarNames`). The name is shown but cannot change. An update replaces the whole configuration except the environment variables, whose values the platform cannot show: an empty environment box **keeps** them (the request leaves `envVars` out), variables entered in the
box are the deployment's complete new set (they replace all of them), and ticking "Remove all" is the only way to clear them (an empty set); entering variables and ticking "Remove all" together is refused. The page also has a **Restart deployment** card
(a confirmation, then `POST .../restart`): the same blocking and the same unknown-outcome handling as an update, with its own wording ("The restart was sent, but the platform did not confirm it"), and not offered to a user who has not verified their email address. It sends `PUT /api/deploy/deployments/{id}` and is blocked while another update runs, while the outcome of the previous
one is unknown, and while the deployment is being deleted. The image is pushed with the CLI, not from the page.

**Unknown outcomes.** If the answer to an update is lost (a connection error, the gateway's 504 with `"outcome": "unknown"`, a bodyless 502/503/504, or the Deploy API's "Update did not finish"), the page says the outcome is
not confirmed, does not send it again, reads the deployment more often, and decides from its record, exactly as the CLI does: `updatedAt` moved = applied; not `updating` and unchanged for 10 seconds = did not take effect
(with the platform's last error); still `updating` after 5 minutes = still not confirmed (neither success nor failure is claimed).

**Resources.** The columns and cards show what each deployment is *configured* to use. Live consumption (current memory or CPU) is not available from any Deploy API endpoint and is not shown.

### Billing model

No billing code exists today. The system tracks usage (`UsageDaily`) but does not monetize it.

**Design constraint:** Users must be able to subscribe to Tunnel features only, Deploy features only, or both. The billing model should not force users to pay for products they don't use.

**Proposed approach: base plan + product add-ons**

Rather than monolithic tiers that bundle both products, separate the billing into a base account and per-product entitlements:

| Component | Free | Paid |
|-----------|------|------|
| **Account** (always included) | Dashboard, 1 project, email-verified identity | Same |
| **Tunnel add-on** | 1 anonymous tunnel | $5/mo: 5 authenticated tunnels, reserved subdomains, usage analytics |
| **Deploy add-on** | — | $5/mo: 2 deployments (256 MB each), deploy logs, env vars |
| **Platform bundle** | — | $12/mo: Tunnel + Deploy at a discount |

Higher tiers (Pro, Team) add more capacity within each product. The key insight: a user paying $5/mo for Tunnel-only never sees Deploy billing, and vice versa.

**Implementation:**

```csharp
public class Subscription
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string? StripeSubscriptionId { get; set; }
    public SubscriptionStatus Status { get; set; } // Active, PastDue, Cancelled, Trialing
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public DateTimeOffset CurrentPeriodEnd { get; set; }
}

public class SubscriptionItem
{
    public Guid Id { get; set; }
    public Guid SubscriptionId { get; set; }
    public string ProductId { get; set; }     // "tunnel", "deploy"
    public string PriceId { get; set; }       // Stripe price ID
    public string TierId { get; set; }        // "starter", "pro", "team"
}

// Computed at query time from active SubscriptionItems — NOT a persisted entity.
public class ProductEntitlement
{
    public string ProductId { get; set; }     // "tunnel" or "deploy"
    public string TierId { get; set; }
    public int MaxTunnels { get; set; }       // 0 for deploy-only
    public bool ReservedSubdomains { get; set; }
    public int MaxDeployments { get; set; }   // 0 for tunnel-only
    public int MaxDeployMemoryMb { get; set; }
    public decimal MaxDeployCpuCores { get; set; }
    public int MaxDeployDiskMb { get; set; }
}
```

This uses Stripe Subscriptions with multiple line items (one per product). Adding or removing a product is a subscription update, not a cancellation-and-recreation.

**Entitlement resolution:** When the Deploy API calls `GET /api/internal/users/{id}/entitlements`, Core aggregates the user's active subscription items into a single entitlement response:

```json
{
  "tunnel": { "maxTunnels": 5, "reservedSubdomains": true },
  "deploy": { "maxDeployments": 2, "maxMemoryMb": 256, "maxCpuCores": 0.5, "maxDiskMb": 512 },
  "plan": "tunnel-starter+deploy-starter"
}
```

A user with no subscription gets the free-tier entitlements. A user with only a Tunnel subscription gets `"deploy": null`.

**Payment processor:** Stripe (Checkout Sessions for subscription creation, Webhooks for payment events, Customer Portal for self-service management). Stripe is the standard choice for developer tools and handles SCA, invoicing, and tax compliance.

> **Requires external validation:** Stripe pricing, Stripe Tax availability in target markets, and whether Paddle or LemonSqueezy would better handle EU VAT/merchant-of-record requirements. This is a business decision, not an architectural one — the entity model works with any processor.

### How billing gates features

The existing `RequireVerifiedEmailAsync` gate pattern in `ApiEndpoints.cs` extends to subscription checks:

| Action | Gate |
|--------|------|
| Create anonymous tunnel | Email verified (existing) |
| Create authenticated tunnel | Email verified + Tunnel subscription (free tier allows 1) |
| Reserve subdomain | Tunnel paid tier |
| Create deployment | Email verified + Deploy subscription |
| Access dashboard | None (always available) |

---

## 9. Cost and Scaling

> **All costs in this section are provisional estimates.** They are based on Azure pay-as-you-go list prices as of late 2026 and may vary by region, commitment tier, and promotional pricing. Verify against the [Azure pricing calculator](https://azure.microsoft.com/en-us/pricing/calculator/) before making purchasing decisions.

### Option A: Separate Deploy VM (recommended for MVP)

**Starting with B2ms (upgrade path to B4ms):**

| Resource | B2ms (start) | B4ms (upgrade) |
|----------|-------------|----------------|
| VM | 2 vCPU, 8 GB, burstable | 4 vCPU, 16 GB, burstable |
| VM cost | ~$60–80/mo | ~$120–150/mo |
| OS Disk | 128 GB Premium SSD (XFS, pquota) | Same |
| Disk cost | ~$20/mo | ~$20/mo |
| Static IP | Public IPv4 | Same |
| IP cost | ~$4/mo | ~$4/mo |
| ACR Basic | 10 GB included storage | Same |
| ACR cost | ~$5/mo | ~$5/mo |
| Bandwidth | 5 GB egress included | Same |
| **Total** | **~$90–110/mo** | **~$150–180/mo** |

**Why start with B2ms instead of B4ms?** For a private beta with <10 deployments, B2ms provides ~6.6 GB for user containers (after ~1.4 GB infrastructure overhead). At 256 MB per container, that supports ~22 containers theoretically, though burstable CPU credits will be the practical limit. Monitor CPU credit balance; upgrade to B4ms when credits consistently approach zero or deployment count exceeds ~10.

**Why not B2s (4 GB)?** After infrastructure overhead (~1.4 GB), only ~2.6 GB remains — barely enough for 8 containers with no headroom for spikes.

### Option B: Azure Container Instances (ACI)

Each deployment runs as a separate ACI container group.

| Pro | Con |
|-----|-----|
| Per-second billing (no idle cost) | ~$30/mo per always-on container (1 vCPU, 1 GB) |
| No VM management | Cold start latency (~5–15s) |
| Built-in isolation (Hyper-V) | Networking complexity (VNET integration required) |
| | No persistent local disk |
| | No Docker socket (different management model) |

ACI is expensive for always-on workloads and requires a fundamentally different architecture (no Runtime Manager, no Docker socket, no local registry). It makes sense only if most deployments are ephemeral.

### Option C: Kubernetes / AKS (future scale)

| Pro | Con |
|-----|-----|
| Automatic scaling and scheduling | Minimum 2 nodes for HA (~$120–200/mo) |
| Pod security policies, gVisor runtime class | Operational complexity |
| Ecosystem (Helm, monitoring, autoscaling) | Overkill for <50 deployments |

AKS becomes worthwhile when Deploy exceeds ~50 concurrent deployments or needs multi-node high availability.

### Recommended scaling path

```
Phase 1 (MVP):     Single Deploy VM (B2ms → B4ms, ~$90–180/mo)
                    B2ms for <10 deployments; upgrade to B4ms at ~10
                    Docker + runc, private beta users only

Phase 2 (Growth):  B4ms or D4s_v5 (4 vCPU / 16 GB, ~$140–150/mo)
                    Supports ~20–30 concurrent deployments
                    gVisor runtime, public launch

Phase 3 (Scale):   AKS cluster (2–3 nodes, auto-scaling)
                    Supports 100+ concurrent deployments
                    Per-node gVisor, network policies, pod security standards
```

### Existing infrastructure cost (for context)

The Tunnel VPS already runs Caddy + Gateway + PostgreSQL. Its cost is unchanged by Deploy. New costs are: Deploy VM, ACR Basic ($5/mo), and the `awid.tech` domain registration (already completed).

---

## 10. Delivery Roadmap

### Phase 0: Foundation (3–4 weeks)

**Goal:** Private API, CLI scaffolding, VM setup. No user-facing Deploy features yet.

| Task | Details | Estimate |
|------|---------|----------|
| Add `/api/internal/validate-token` to Gateway | New endpoint, service-token auth (`DeployServiceTokenSha256`), return user ID | 2–3 days |
| Add `/api/internal/users/{id}/entitlements` | Return hardcoded "free" plan for now | 1 day |
| Add `awid deploy` command group to CLI | Subcommand routing, `--help` text, Docker detection | 2–3 days |
| Add `awid deploy init` | Technology detection, `awid.toml` generation, port config | 3–4 days |
| Provision Deploy VM | Ubuntu 24.04, XFS+pquota, Docker CE, UFW (22/80/443) | 2–3 days |
| Set up ACR Basic | Azure Container Registry, service principal for Runtime Manager | 1–2 days |
| Deploy VM base stack | Caddy + PostgreSQL + Caddy admin API lockdown | 2–3 days |
| Runtime Manager skeleton | systemd service, Unix socket API, Docker lifecycle | 4–5 days |
| DNS: `*.awid.tech` → Deploy VM | After VM is provisioned and verified | 1 day |

**Why longer than the original estimate:** The original "2–3 weeks" underestimated VM provisioning with XFS, the Runtime Manager as a separate process, ACR setup, and network hardening. 3–4 weeks is more realistic for one developer.

### Phase 1: MVP (5–7 weeks)

**Goal:** The operator and a small number of invited users can deploy .NET and Node.js apps to `<name>.awid.tech`.

| Task | Details | Estimate |
|------|---------|----------|
| Deploy API (.NET project) | `Awid.Deploy/`: deployment CRUD, push flow, log relay | 2 weeks |
| `awid deploy push` | Full flow: build → push to ACR → activate → health check | 1 week |
| `awid deploy status/logs/stop/delete` | Lifecycle management via Runtime Manager | 3–4 days |
| Container hardening | Non-root, read-only FS, cap-drop, PID limit, quotas, iptables | 3–4 days |
| Iptables network restrictions | Metadata block, private-range block, SMTP block, infra block | 2 days |
| Health check system | Configurable path/interval, startup grace, restart back-off | 2–3 days |
| Deploy database schema | EF Core: Deployment, DeploymentEnvVar, DeploymentEvent | 2–3 days |
| Dashboard: Deployments page | List + detail view + log streaming | 3–4 days |
| Backup automation | pg_dump to Azure Blob Storage (daily, 14-day retention) | 1–2 days |
| Integration testing | CI workflow for Deploy Service, end-to-end push test | 2–3 days |

### Phase 2: Multi-user and Billing (4–6 weeks)

**Goal:** Multiple users can deploy. Billing gates resource limits.

| Task | Details |
|------|---------|
| Subscription and ProductEntitlement entities | EF Core migration in `Awid.ControlPlane` |
| Stripe integration | Checkout Sessions, Webhooks, Customer Portal |
| Entitlement enforcement | Deploy API checks plan limits via Core private API |
| Usage metering | Compute-minutes, bandwidth → Core via private API (5-min flush) |
| Dashboard: Usage & Billing page | Plan display, product add-ons, usage charts, upgrade prompts |
| Environment variable management | `awid deploy env set/list/unset`, encrypted storage in Deploy DB |
| Python runtime support | Dockerfile template for Python projects |
| Auth caching and Core-down resilience | 5-min token cache, local ownership checks |
| Registry storage quotas | Per-user limits, retention policies, GC |

### Phase 3: Public Launch Hardening (3–4 weeks)

**Goal:** Safe for untrusted public users. This phase is the **gate** for public launch.

| Task | Details |
|------|---------|
| **gVisor runtime** | Install `runsc`, switch Docker default runtime, validate all workloads | **Required before public launch** |
| Image scanning | Trivy on push, block critical CVEs |
| Egress controls | Connection-rate limiting, bandwidth metering |
| Operator tooling | `DELETE /api/operator/deployments/{name}`, abuse dashboard |
| Monitoring and alerting | Prometheus metrics, container health alerts, disk/CPU/memory alerts |
| Documentation | CLI reference, deployment guides, troubleshooting |
| Load testing | Concurrent deployments, traffic simulation, failure injection |
| Security review | External review of container isolation, network rules, API auth |

### Phase 4: Advanced Features (ongoing)

| Feature | Details |
|---------|---------|
| Custom domains | CNAME verification, Let's Encrypt HTTP-01 per domain |
| Server-side builds | Build Worker service, build from Git push |
| Preview deployments | Per-branch ephemeral deployments |
| Persistent volumes | Managed Docker volumes with XFS quota + Azure Blob backup |
| Horizontal scaling | Multiple Deploy VMs behind a load balancer, or AKS |
| GitHub integration | Deploy on push, status checks, deployment environments |

---

## 11. Repository-Specific Recommendations

### What already exists and can be reused

| Component | Location | Reuse for Deploy |
|-----------|----------|-----------------|
| Identity, sessions, tokens | `Awid.ControlPlane/Services/AccountService.cs`, `AccessTokenService.cs` | CLI authentication for `awid deploy` uses the same access tokens |
| Cookie auth + CSRF | `Awid.Gateway/ControlPlane/ControlPlaneSetup.cs` | Dashboard auth for Deploy pages |
| Project model | `Awid.ControlPlane/Data/Entities.cs` (`Project`, `ReservedSubdomain`) | Extend to track deployment-to-project associations |
| Usage tracking | `UsageStore`, `UsageAggregator`, `UsageDaily` entity | Extend schema with Deploy metrics (compute-minutes, bandwidth) |
| Audit logging | `AuditLog` service, `AuditEvent` entity | Add Deploy event types (`deployment.created`, `deployment.stopped`, etc.) |
| CLI framework | `Awid.Cli/CliApp.cs` (command parsing, config, auth) | Add `deploy` subcommand group |
| CLI credential store | `Awid.Cli/Configuration/CliSettings.cs`, `DeviceLogin.cs` | Same token used for Deploy API |
| Dashboard layout | `dashboard/src/components/Layout.tsx` | Add "Deployments" nav item |
| Dashboard API client | `dashboard/src/api.ts` | Add Deploy endpoint wrappers |
| Docker build pipeline | `Dockerfile` (multi-stage .NET + React build) | Reference pattern for Deploy's generated Dockerfiles |
| Caddy + Cloudflare | `deploy/Caddyfile`, `deploy/caddy.Dockerfile` | Same Caddy + Cloudflare DNS-01 pattern for Deploy VM |
| CI pipeline | `.github/workflows/ci.yml` | Extend to test Deploy Service |
| EF Core conventions | `AwidDbContext` (snake_case, PostgreSQL, NamingConventions) | Deploy DB uses same conventions |
| Release distribution | `Awid.Release`, `publish-release.yml` | CLI binary already distributed; no change needed |
| Rate limiting pattern | `GatewayApplication.PerIp()` with sliding window + IPv6 /64 | Reuse in Deploy API |
| Operator token pattern | `GatewayOptions.OperatorTokenSha256` | Same pattern for Deploy operator endpoints |
| Subdomain validation | `Awid.Contracts/SubdomainName.cs` (3–63 chars, lowercase) | Reuse for deployment name validation |

### What must be created

| Component | Proposed location | Description |
|-----------|------------------|-------------|
| Runtime Manager | `Awid.Runtime/` (new .NET project, runs as systemd service) | Docker lifecycle, health checks, Caddy admin API, Unix socket server |
| Deploy API | `Awid.Deploy/` (new .NET project, runs as container) | Deployment CRUD, push flow, log relay, auth caching |
| Deploy database entities | `Awid.Deploy/Data/` | Deployment, DeploymentEnvVar, DeploymentEvent |
| Deploy API endpoints | `Awid.Deploy/Api/` | Push, activate, status, logs, env vars |
| Private API endpoints | `Awid.Gateway/ControlPlane/InternalEndpoints.cs` | Token validation, entitlements, usage reporting |
| Service-token auth | `Awid.Gateway/ControlPlane/ServiceTokenAuth.cs` | Authenticate Deploy→Core private API calls |
| CLI deploy commands | `Awid.Cli/Deploy/` (new directory) | `init`, `push`, `status`, `logs`, `stop`, `delete`, `env` |
| Dockerfile templates | `Awid.Cli/Deploy/Templates/` | .NET, Node.js, Python generated Dockerfiles |
| Technology detector | `Awid.Cli/Deploy/ProjectDetector.cs` | Detect runtime from project files |
| Dashboard deploy pages | `dashboard/src/pages/DeploymentsPage.tsx`, `DeploymentDetailPage.tsx` | List, detail, logs |
| Deploy VM Compose stack | `deploy-vm/docker-compose.yml` | Caddy, Deploy API, PostgreSQL |
| Deploy VM Caddyfile | `deploy-vm/Caddyfile` | `*.awid.tech` routing, `deploy.awid.tech` API proxy |
| Runtime Manager systemd unit | `deploy-vm/awid-runtime.service` | systemd service file |
| Billing entities | `Awid.ControlPlane/Data/Entities.cs` (extend) | Subscription, SubscriptionItem, ProductEntitlement |
| Stripe integration | `Awid.ControlPlane/Services/BillingService.cs` | Checkout, webhooks, customer portal |
| Deploy CI workflow | `.github/workflows/deploy-ci.yml` | Build and test Deploy + Runtime projects |
| Network hardening script | `deploy-vm/iptables-setup.sh` | Iptables rules for container egress restrictions |

### Open decisions

| Decision | Options | Recommendation | Trade-off |
|----------|---------|----------------|-----------|
| **OCI Registry** | ACR Basic ($5/mo), self-hosted Zot ($0) | **ACR Basic** (managed auth, GC, scanning) | ACR adds Azure dependency + $5/mo; Zot requires building token auth |
| **Container runtime (beta)** | Docker + runc | **runc** (simplest for private beta) | Acceptable only for vetted users; must migrate to gVisor |
| **Container runtime (public)** | gVisor, Firecracker | **gVisor** (strong isolation, Docker-compatible) | Reported I/O overhead varies by workload (must benchmark); required before public launch |
| **Deploy Service language** | .NET, Go, Rust | **.NET** (team expertise, shared conventions) | Go would be lighter; .NET keeps the stack uniform |
| **Payment processor** | Stripe, Paddle, LemonSqueezy | **Stripe** (best API, developer standard) | Paddle/Lemon handle EU VAT as merchant-of-record |
| **Deploy DB** | On Deploy VM, Azure managed PostgreSQL | **On Deploy VM** (MVP), managed (later) | Local is cheapest; managed adds ~$15/mo but handles HA |
| **Log storage** | Docker log files, Loki | **Docker log files** (MVP), Loki (later) | Free but limited retention; Loki adds search |
| **Inter-service auth** | Shared secret, mTLS, signed JWT | **Shared secret** (MVP), mTLS (later) | Simplest; rotate manually; mTLS for multi-service |
| **Build on server** | CLI-only, optional server builds | **CLI-only (MVP)**, server builds (Phase 4) | Avoids server CPU cost; blocks GitHub-push integration |
| **VM size** | B2ms ($60–80), B4ms ($120–150), D4s_v5 ($140) | **Start B2ms, upgrade to B4ms at ~10 deployments** | B2ms is burstable + tight; B4ms/D4s for growth |
| **awid.tech landing** | Static site, redirect to `awid.dev/deploy` | **Redirect** (MVP) | Avoids second site; dedicated landing later |

### Claims requiring external validation

| Claim | What to verify |
|-------|---------------|
| Azure VM pricing (B2ms, B4ms, D4s_v5) | Check Azure pricing calculator for target region |
| ACR Basic pricing ($5/mo) | Verify current Azure pricing; check if free tier exists |
| ACR scope map wildcards (`<userid>/*`) | Verify whether ACR scope maps support wildcard repository patterns; if not, one scope map per deployment is needed |
| ACR repository-scoped tokens: password generation and revocation | Test `az acr token create` + `az acr token credential generate` on an ACR Basic instance; verify credential lifecycle |
| ACR Entra OAuth2 exchange flow for service principal | Test `POST /oauth2/exchange` → `POST /oauth2/token` with service principal credentials |
| Stripe subscription with multiple line items | Confirm Stripe supports per-product add-on pricing |
| Stripe Tax / EU VAT handling | Evaluate whether Stripe Tax or a merchant-of-record (Paddle) is needed |
| gVisor compatibility with .NET / Node.js workloads | Benchmark representative workloads under `runsc` — reported overhead varies; do not assume specific percentages |
| XFS pquota + Docker overlay2 `--storage-opt` | Test on target Ubuntu 24.04 + Docker CE version |
| Per-deployment network isolation | Verify containers on separate bridges cannot reach each other (TCP, ICMP) |
| Caddy multi-network attachment | Verify Caddy attached to N networks can proxy to all; test dynamic attach/detach under load |
| Caddy admin API via Unix socket | Verify `admin.listen = "unix//run/caddy/admin.sock"` configuration syntax on Caddy 2.11.7 |
| `168.63.129.16` port-53-only restriction | Verify container DNS resolution works with non-53 traffic to Wire Server blocked |
| `DOCKER-USER` policy persistence and re-application across Docker start paths | On the host (runbook §7 checks (g)–(j3)): boot order preload → docker → firewall; re-applied after `systemctl restart docker` and after `kill -9` of dockerd (drop-in path); repeated application changes only `DOCKER-USER` with no duplicates; no leak to IMDS during repeated reloads; whether Docker itself preserves an existing `DOCKER-USER` chain |
| `iptables`/`ufw`/Docker interaction | Test that `iptables-persistent` does not conflict with Docker's own chain management |
| Let's Encrypt wildcard rate limits for awid.tech | Confirm renewal schedule stays within LE rate limits |
| `ASPNETCORE_HTTP_PORTS` in .NET 10.0 | Confirmed supported since .NET 8; verify behavior unchanged in .NET 10 |
| Data Protection `ProtectKeysWithCertificate` with `PersistKeysToFileSystem` | Verify that key-ring XML files are encrypted when both are configured; test key rotation across certificate renewal |

### Security risks and unresolved questions

| Risk | Severity | Mitigation |
|------|----------|------------|
| Container escape via kernel vulnerability | Critical | Private beta: accept risk with hardening. Public launch: gVisor required. |
| Docker socket exposure to Deploy API | Critical | Eliminated: Runtime Manager is separate process; Deploy API has no socket access. |
| Docker socket exposure to user containers | Critical | Never mounted. Verified by Runtime Manager at container creation. |
| Registry unauthorized push/pull | High | ACR handles auth; repository-scoped tokens with password regenerated after each push; service principal for pull. |
| Single-VM failure (all deployments down) | High | Backups + restore procedure. Future: multi-VM or AKS. |
| Noisy neighbor (CPU/memory contention) | Medium | cgroup limits enforced; aggregate capacity budgeted; monitor and alert. |
| Outbound abuse (spam, DDoS relay) | Medium | SMTP ports 25/465/587 blocked (IPv4 + IPv6); private ranges blocked; metadata blocked. Post-MVP: egress metering. |
| Stale entitlement cache | Low | 5-min TTL; always check fresh on new deployment. |
| Private API credential compromise | High | Rotate service token; firewall limits source IP; move to mTLS post-MVP. |
| Data loss on Deploy VM failure | Medium | Daily backups to Azure Blob Storage; test restore procedure. |
| Env vars visible to platform operator | Low (accepted) | Standard PaaS model; document for users; recommend external secret managers for high-security use. |

---

## Appendix A: Existing File Reference

Key files referenced in this document:

| File | Relevance |
|------|-----------|
| `Awid.Gateway/GatewayApplication.cs` | Rate limiting pattern (`PerIp`), security headers, Caddy integration pattern |
| `Awid.Gateway/GatewayOptions.cs` | Configuration model with validation — pattern for Deploy options |
| `Awid.Gateway/ControlPlane/ApiEndpoints.cs` | API route registration — extend with `/api/internal/*` |
| `Awid.Gateway/ControlPlane/ControlPlaneSetup.cs` | Service wiring, Data Protection setup — pattern for Deploy (separate keyring) |
| `Awid.Gateway/ControlPlane/ControlPlaneAdapters.cs` | Background workers (UsageAggregator, RetentionWorker) — pattern for Deploy |
| `Awid.ControlPlane/Data/Entities.cs` | All entity classes — extend with billing entities |
| `Awid.ControlPlane/Data/AwidDbContext.cs` | DbContext with snake_case + PostgreSQL — Deploy DB uses same conventions |
| `Awid.ControlPlane/Services/AccessTokenService.cs` | Token validation — exposed via internal endpoint for Deploy |
| `Awid.ControlPlane/Services/UsageStore.cs` | Usage persistence — extend with Deploy metrics |
| `Awid.Cli/CliApp.cs` | CLI command framework — add deploy subcommands |
| `Awid.Cli/Configuration/CliSettings.cs` | Config resolution (CLI → env → file → default) — reuse for deploy settings |
| `Awid.Contracts/SubdomainName.cs` | Subdomain validation (3–63 chars, lowercase) — reuse for deployment names |
| `dashboard/src/routes.ts` | Frontend routing — add deploy routes |
| `dashboard/src/api.ts` | API client — add deploy endpoints |
| `dashboard/src/components/Layout.tsx` | Sidebar nav — add Deployments link |
| `deploy/docker-compose.yml` | Production stack — reference for Deploy VM stack |
| `deploy/Caddyfile` | Caddy config with Cloudflare DNS-01 — reference for Deploy VM |
| `deploy/caddy.Dockerfile` | Caddy 2.11.7 + Cloudflare plugin — reuse for Deploy VM |
| `.github/workflows/ci.yml` | CI pipeline — extend for Deploy Service |

## Appendix B: Glossary

| Term | Definition |
|------|-----------|
| **Core** | The existing Awid.Gateway + Awid.ControlPlane system on the Tunnel VPS |
| **Deploy API** | The public-facing web service in `Awid.Deploy`, running as an unprivileged container on the Deploy VM |
| **Runtime Manager** | The privileged host process (`Awid.Runtime`) that owns the Docker socket and manages container lifecycle |
| **Deploy VM** | A separate Azure VM dedicated to running user application containers; no relation to the Tunnel VPS |
| **Tunnel VPS** | The existing Azure VM running Caddy + Gateway + PostgreSQL for tunnel and control-plane services |
| **OCI image** | Open Container Initiative image format (Docker images are OCI-compatible) |
| **ACR** | Azure Container Registry — managed OCI registry |
| **Registry** | The OCI-compliant image registry storing pushed container images (ACR or self-hosted) |
| **Deploy Router** | Caddy on the Deploy VM, routing `*.awid.tech` to user containers |
| **Entitlement** | A user's subscription-derived resource limits (max deployments, memory, CPU) |
| **Private API** | HTTPS endpoints on Core (`/api/internal/*`) accessible only to the Deploy Service |
| **deploy-\<name\>** | Per-deployment Docker bridge network; Caddy is attached to each; tenants are isolated by being on separate bridges |
| **infra-net** | Internal Docker network for Deploy infrastructure (API, PostgreSQL, Registry) |
| **ICC** | Inter-Container Communication — a Docker bridge network setting |

## Stop and start (non-destructive)

A deployment can be **stopped without being deleted** and **started again** from its saved configuration. Delete stays separate and is the only way to remove a deployment.

* **Runtime Manager** - `POST /deployments/{id}/stop` (`DeploymentService.SuspendAsync`). Under the deployment's lock: the registry entry is marked `Stopped` first (the health
  checker never restarts it), the container is stopped (an exited container is never re-exposed by the reconciler), the route is removed, then the container and its network
  go (its capacity is free again). It is deliberately **not** the delete: no `Stopping` tombstone and no "recently deleted" mark, so `POST /deployments` with the same id starts it
  again at once. Idempotent (204 also when nothing is held); 409 during a delete or while a start is in flight.
* **Deploy API** - `POST /api/deploy/deployments/{id}/stop|start` (`DeploymentLifecycle`). The intent lives in the row: `stop_requested_at` (meant to be stopped),
  `start_requested_at` (a start in flight), `stopped_by` (`owner` or `admin`). Each begin reads the row with `FOR UPDATE`, so a stop, a start, an update, a restart, an
  environment change and a delete of one deployment take turns; the loser is refused with a reason (409). `stopped_at` (which marks a DELETION) is never written by these
  transitions, and a stopped deployment keeps its limit slot, name, URL, configuration and encrypted environment.
  * running -> **stopping** -> (Runtime confirmed) **stopped**; a stop the Runtime Manager did not confirm stays `stopping` (202) and is completed by the reconciliation or by
    a repeated stop.
  * stopped -> **starting** -> (Runtime started it) meant to run again; the start uses the owner's **current** plan limits and the stored environment. A failed start leaves
    it stopped with status `failed` and a reason the owner can act on; a start that got no answer is stopped again so nothing runs behind a record that says "stopped".
  * An update, restart or environment change of a stopped deployment is refused (409 "Deployment stopped"). An owner cannot start what an administrator stopped (403).
* **Reconciliation** - a stopped row is never recovered and never deleted for being absent from the Runtime Manager. A stop that was not confirmed is finished, a start that
  nobody runs any more (the Deploy API died) is resolved (completed if the Runtime Manager holds it, otherwise failed and still stopped), and anything the Runtime Manager still
  holds for a stopped deployment is stopped.
* **Usage** - compute minutes stop at the stop time and count again from the start.
* **Gateway** - forwards both through the `/api/deploy` proxy; a start uses the per-user update budget (a stop is never throttled); both are audited for the user
  (`deploy.stopped`, `deploy.stop_pending`, `deploy.started`, `deploy.start_failed`).

## Activity history

`deployment_events` (Deploy database, append-only: a trigger refuses `UPDATE` and `DELETE`) records what happened to each deployment in words: created, updated, rolled back,
restarted, environment changed, stop requested, stopped, start requested, started, start failed, recovered automatically, crash-looping, deleted, taken down - with who
(`owner`, `admin`, `system`) and when; never a secret. Owners read it at `GET /api/deploy/deployments/{id}/events` (the dashboard's Activity card) and their notable events at
`GET /api/deploy/events` (the dashboard's notifications: failures, successful updates, stops, starts and recoveries of the last 30 days). Administrators search it through
`/api/operator/admin/events`.
