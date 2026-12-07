# Secrets: where each lives and how to create it unseen

The rule: a secret is created **on the host that uses it**, straight into a file only its owner can read, and is never displayed, typed
on a command line, logged, committed, pasted into chat or put in the skill's configuration file. Claude does not create, read or move
secret values; it gives the user the commands to run in **their own terminal** (not with `!`, which copies output into the conversation)
and afterwards checks names, owners and modes with `scripts/secrets-audit.sh`.

## Inventory

| Secret | Host | Location | Created by | Reference |
|---|---|---|---|---|
| Tunnel database password `POSTGRES_PASSWORD` | Tunnel | `deploy/.env` (600) | `openssl rand` into the file, before the first start | `docs/deployment.md` section 3 |
| Cloudflare API token | both | Tunnel: `deploy/secrets/cloudflare_api_token` (600 in 700) or `CLOUDFLARE_API_TOKEN` in `deploy/.env`; Deploy: `deploy-vm/.env` | Cloudflare dashboard, scoped to one zone | `docs/staging.md` "Token" |
| Operator token, Gateway↔Deploy service secrets | Tunnel / Deploy | `deploy/.env` (secret and SHA-256 values), `/etc/awid/credentials/*` (root 600) | `openssl rand`; only SHA-256 hashes cross to the other host | `docs/deployment.md` section 4, `docs/deploy-packaging.md` section 4 |
| Deploy database password | Deploy | `deploy-vm/.env`, and inside the connection string `/etc/awid/credentials/deploy-db-connection-string` (root 600, systemd credential) | `openssl rand` | `docs/deploy-vm-setup.md` section 8, `docs/deploy-packaging.md` section 4 |
| Registry pull credential | Deploy | `/etc/awid/acr-credential` (root 600) | `az ad sp create-for-rbac` by the user | `reference/registry-and-identity.md` |
| Data Protection certificate (PFX) and its password | Deploy | `/var/lib/awid-deploy/cert` (700), password as a systemd credential | `openssl`, password read with `read -rs` | `docs/deploy-vm-setup.md` section 6 |
| Key ring | Deploy | `/var/lib/awid-deploy/keys` (700, files 600) | the Deploy API on first start | `docs/deploy-operations.md` section 4 |
| Backup GPG private keys (two pairs) | **offline only** | the user's offline storage | `gpg` on the user's machine; only public keys go to the VM | `docs/deploy-operations.md` sections 4, 4b |
| Payment provider keys and webhook secret | Tunnel | `deploy/.env` | the provider's dashboard | `docs/paddle-sandbox.md` |
| GitHub release signing / OIDC | GitHub | repository secrets and federated credentials | the maintainer | `docs/distribution.md` |

## Patterns (give these to the user; adapt the path)

```bash
# A generated value appended to an env file, never displayed
umask 077; printf 'NAME=%s\n' "$(openssl rand -hex 32)" >> path/to/.env

# A value the user has (a token): read without echo, written to a root-only file
sudo bash -c 'umask 077; read -rsp "Value: " v; echo; printf "%s" "$v" > /etc/awid/credentials/<name>; unset v'

# Only the hash of a shared secret crosses to the other host
sudo sha256sum /etc/awid/credentials/<name> | cut -d" " -f1      # a hash, safe to copy
```

## Things that leak secrets (do not run them in the session)

`cat`/`less`/`grep`/`head` on an env or credential file; `docker compose config` (expands every variable); `docker inspect` of a
container with secret environment variables; `env`/`printenv`/`systemctl show-environment` on the hosts; `az ad sp create-for-rbac`,
`az ad sp credential reset`, `az acr credential show`, `az storage account keys list`, `az storage account show-connection-string`,
`... generate-sas`; `set -x` in a shell that handles secrets; `history` after a secret was typed on a command line.

## Git

`deploy/.env`, `deploy/.env.*` (except the two examples) and `deploy/secrets/` are gitignored; check with
`scripts/secrets-audit.sh --gateway <checkout>`. The skill's configuration file and inventories belong in `~/.awid-infra/`, never in the
repository. If a secret is ever committed: rotate it first (the history is already copied), then clean the history.

## Rotation

Rotate on exposure, staff change, or schedule: generate the new value on its host, update the other host's hash if it is a shared
secret, restart the one service that reads it, verify, and only then revoke the old value. The database passwords are applied by
PostgreSQL only when the volume is created: changing one on a running system needs `ALTER ROLE` in the database as well as the env file
(plan it as a maintenance step with approval).
