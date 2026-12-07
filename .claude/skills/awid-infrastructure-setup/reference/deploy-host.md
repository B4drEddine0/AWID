# The Deploy host (AWID Deploy)

Runbooks: `docs/deploy-vm-setup.md` (provisioning, sections 1-14 and the post-provisioning checklist), `docs/deploy-packaging.md` (the
release package: build, install, upgrade, rollback), `docs/deploy-operations.md` (install order, backups, restore, monitoring, the gates
before tenants are admitted), `docs/custom-domains.md`. This host runs other people's code: follow the order exactly and do not skip a
verification. Every step is a production change: approval first.

## Order (`docs/deploy-operations.md` section 2)

1. **VM** created by `provision.sh`: B2ms, Ubuntu 24.04, SSH key only, static IP, NSG 22 (admin) / 80 / 443, a data disk, a system identity.
2. **Data disk**: XFS with project quotas, mounted at `/var/lib/docker` (`docs/deploy-vm-setup.md` section 2). Identify the disk with
   `lsblk` and confirm it is the new, empty data disk before `mkfs` (formatting is destructive: show the user the `lsblk` output first).
   Use the disk's UUID in `/etc/fstab` rather than `/dev/sdX`, which can change between boots.
3. **Docker Engine** and `deploy-vm/docker-daemon.json` (section 3). Check the Docker address plan against the VNet first:
   `plan.sh` reports an overlap; `docs/deploy-operations.md` step 2 requires the `bip` assessment before the daemon file is installed.
4. **UFW** (section 4), **users and groups** `awid-deploy`, `awid-runtime`, `awid-deploy-api` with the documented primary groups (section 5).
5. **Key directory and Data Protection certificate** (section 6). The PFX password is read from the terminal, never typed on a command line;
   **back up the PFX and its password** at once (without them every tenant environment is unreadable).
6. **Firewall**: the M0 rules (section 7: `deploy-vm/iptables-setup.sh`, `deploy-vm/m0-preflight-readonly.sh`, `deploy-vm/m0-install-rules.sh`)
   and, when the runbook marks them for installation, M1 host-input protection and the firewall verifier (sections 13-14).
7. **Base stack**: `deploy-vm/awid-deploy.tmpfiles.conf` (the Caddy admin-socket directory), then `deploy-vm/.env` (from
   `deploy-vm/.env.example`: `POSTGRES_PASSWORD`, `DEPLOY_DOMAIN`, `ACME_EMAIL`, `CLOUDFLARE_API_TOKEN`; filled in by the user, mode 600),
   `docker compose up -d` in `deploy-vm/` (section 8), and the socket checks listed there.
8. **Registry pull credential** `/etc/awid/acr-credential` (section 9): created by the user, root-only, never seen by Claude
   (`reference/registry-and-identity.md`).
9. **Release package** (`docs/deploy-packaging.md` sections 3 and 6): build it from a clean commit (`deploy-vm/package/build-in-docker.sh`
   or `build-package.sh`), verify its SHA-256 out of band, then on the VM `install-package.sh stage`, fill in `/etc/awid/runtime.env` and
   `/etc/awid/deploy-api.env` from the installed examples, create the systemd credential files, `install-package.sh activate`, and
   `install-package.sh check` (must print CHECK PASSED; it reports names and verdicts only, never a value).
10. **Capacity**: `Runtime__CapacityMode=Enforced` refuses admission until the six limits in `/etc/awid/runtime.env` are set from the
    measured VM (`docs/deploy-operations.md` section 8); the BusyBox digest for the quota self-test is set by the operator.
11. **Start order**: Docker → firewall units → Compose (PostgreSQL, Caddy) → `awid-runtime` → `awid-deploy-api` → the Gateway's route
    (`Gateway__DeployApiUrl` and the two service secrets on the Tunnel host). Check the diagnostics (`docs/deploy-operations.md` section 6).
12. **Backups** installed and one backup restored into a scratch database (`reference/backups-and-restore.md`).
13. **Admission** stays off until every gate in `docs/deploy-operations.md` section 9 has a recorded pass.

## Values that must match across hosts

| Value | Tunnel host | Deploy host |
|---|---|---|
| Registry host (lower case) | `REGISTRY_LOGIN_SERVER` (if the issuer is used) | `Runtime__AcrHostname` and `Deploy__AcrHostname` (identical) |
| Gateway → Deploy API secret | `GATEWAY_DEPLOY_SERVICE_SECRET`, and its SHA-256 in `GATEWAY_DEPLOY_SERVICE_TOKEN_SHA256` | `Deploy__GatewayDeployServiceTokenSha256` (the same SHA-256) |
| Deploy API → Gateway secret | `DEPLOY_SERVICE_TOKEN_SHA256` (its SHA-256) | the credential file `/etc/awid/credentials/deploy-core-service-secret` |
| Deploy domain | (the dashboard links to it) | `DEPLOY_DOMAIN`, `Deploy__PublicDomain` |

Only hashes and names go in configuration files; the secrets themselves are created on the host that holds them
(`reference/secrets.md`). `install-package.sh check` fails when the two registry host values differ.

## Upgrades and rollback

`docs/deploy-packaging.md` section 7 and `docs/deploy-operations.md` section 3: a new package version, a database backup **verified** before a
release that carries a migration, `stage` → `check --release` → `activate` → restart the Runtime Manager, then the Deploy API; `rollback` if
anything is wrong (units and configuration are not rolled back by it).
