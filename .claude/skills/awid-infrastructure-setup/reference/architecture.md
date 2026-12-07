# What AWID runs on

Sources: `docs/architecture.md`, `docs/deploy-architecture.md`, `docs/deployment.md` (Topology), `docs/deploy-vm-setup.md`,
`docs/deploy-operations.md` section 1. Read them for detail; this is the map.

## Two independent hosts

| | Tunnel host | Deploy host |
|---|---|---|
| Product | AWID Tunnel, the dashboard, the API, the CLI download (`https://<tunnel domain>/`, tunnels at `https://<sub>.<tunnel domain>/`) | AWID Deploy: tenant containers at `https://<name>.<deploy domain>/` |
| Repository | `deploy/` (`docker-compose.yml`, `Caddyfile`, `caddy.Dockerfile`, `.env.example`; single-VM staging: `docker-compose.staging.yml`, `Caddyfile.staging`, `.env.staging.example`) | `deploy-vm/` (Compose stack, systemd units, firewall, backup scripts, env examples) and the release package `deploy-vm/package/` |
| Runs | Docker Compose: Caddy (ports 80, 443), the Gateway (`gateway:8080`, internal), PostgreSQL (internal) | Docker Compose: Caddy (80, 443), PostgreSQL (loopback only); systemd: the Runtime Manager (`awid-runtime`), the Deploy API (`awid-deploy-api`); one container per deployment |
| Size (documented) | 1-2 vCPU, 2 GB RAM to run; about 4 GiB RAM to build the images on the VM (`docs/staging.md`) | B2ms: 2 vCPU, 8 GB RAM, 32 GB OS disk + 64 GB XFS data disk with project quotas (`docs/deploy-vm-setup.md`) |
| TLS | Caddy: apex + wildcard certificate by ACME DNS-01 through Cloudflare | Caddy: apex + wildcard by DNS-01; custom domains by HTTP-01/TLS-ALPN-01 (when enabled) |
| Database | PostgreSQL in Compose, database and role `mytunnel` (historic name, kept) | PostgreSQL in Compose, database `awid_deploy` |

The hosts are independent: the Deploy host can be rebuilt or removed without touching the Tunnel host. The Gateway on the Tunnel host
forwards the Deploy management API to the Deploy API (`Gateway__DeployApiUrl`), and the Deploy API asks the Gateway for each user's
entitlement (`Deploy__CoreUrl`), each with its own service secret.

## Azure resources (what `scripts/plan.sh` manages)

Per host: a resource group, a VNet (must not overlap Docker's `172.17.0.0/16`, `172.30.0.0/24`, `172.31.0.0/16`), a network security
group (SSH from the admin's range only; 80 and 443 from the internet), a **Standard static** public IP, the VM (Ubuntu 24.04, SSH key only).
The Deploy VM also gets a data disk and a system-assigned identity.

Shared and optional: an Azure Container Registry (Basic, admin user off) for tenant images; optionally a user-assigned identity with a
custom role for the Gateway's push-token issuer (`docs/registry-operations.md`); optionally a backup resource group with a delete lock, a
storage account (no shared keys, firewall closed) and a create-only custom role for the Deploy VM's identity (`docs/deploy-operations.md`).

Outside Azure: DNS at Cloudflare (the Caddy builds include the Cloudflare DNS plugin; another DNS provider needs another plugin), the
domains, the GitHub releases of the CLI (`docs/distribution.md`), the payment provider (`docs/paddle-sandbox.md`).

## State: what must survive, and where it is

| State | Host | Where | Lost with the VM unless |
|---|---|---|---|
| Accounts, sessions, tokens, tunnels' subdomains, usage, audit, Data Protection keys of the Gateway | Tunnel | PostgreSQL volume (`mytunnel_pgdata`) | backed up (`docs/deployment.md` section 8) |
| Certificates and the ACME account | both | Caddy volume (`caddy_data`) | backed up; otherwise re-issued (rate limits apply) |
| Deployments (wanted state, configuration, encrypted environments), custom domains, activity | Deploy | PostgreSQL volume | backed up (`deploy-vm/awid-db-backup.sh`) |
| The key ring that decrypts tenant environments | Deploy | `/var/lib/awid-deploy/keys` | backed up separately (`awid-keyring-backup`); without it every stored environment is unreadable forever |
| Data Protection certificate of the Deploy API | Deploy | `/var/lib/awid-deploy/cert` | backed up with its password |
| Secrets: `deploy/.env`, `deploy/secrets/`, `/etc/awid/*.env`, `/etc/awid/acr-credential`, `/etc/awid/credentials/*` | both | host files, root or owner only | re-supplied by the operator (never in backups, never in Git) |
| Tenant images | — | Azure Container Registry | the registry is kept or its images imported |
