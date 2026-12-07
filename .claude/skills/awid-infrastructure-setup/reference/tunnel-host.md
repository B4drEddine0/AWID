# The Tunnel host (gateway, dashboard, tunnels)

Runbooks: `docs/deployment.md` (production, sections 1-10), `docs/staging.md` (one VM, the setup the maintainer's instance runs on,
with its Azure checklist), `docs/configuration.md`, `docs/admin-dashboard.md`. Read the one you follow before starting; run its
verification after each step. Every command below runs on a production host: get approval first.

## 1. The VM

Created by `provision.sh` (Ubuntu 24.04, SSH key only, static Standard public IP, NSG: 22 from the admin's range, 80 and 443 from the
internet). Size: `Standard_B2s` (2 vCPU, 4 GiB) lets the images build on the VM; smaller sizes need swap (`docs/staging.md`).
Then, on the VM:

```bash
sudo apt-get update && sudo apt-get upgrade -y
# Docker Engine and the Compose plugin: the commands in docs/deploy-vm-setup.md section 3 (Docker's own apt repository)
sudo ufw default deny incoming && sudo ufw allow 22/tcp && sudo ufw allow 80/tcp && sudo ufw allow 443/tcp && sudo ufw enable   # docs/deployment.md section 1
grep -E '^PasswordAuthentication' /etc/ssh/sshd_config /etc/ssh/sshd_config.d/* 2> /dev/null   # must be "no" (Azure's default with an SSH key)
```

## 2. Checkout and configuration

```bash
git clone <the AWID repository or your fork> awid && cd awid     # check out a released tag in production
cp deploy/.env.example deploy/.env && chmod 600 deploy/.env
```

The user fills in `deploy/.env` on the VM (Claude never reads it back): `PUBLIC_DOMAIN`, `DASHBOARD_URL`, `ACME_EMAIL`,
`POSTGRES_PASSWORD` (generated, **before the first start**: PostgreSQL applies it only when it creates its volume), and the Cloudflare
token. Generate the database password into the file without displaying it:

```bash
umask 077; printf 'POSTGRES_PASSWORD=%s\n' "$(openssl rand -hex 32)" >> deploy/.env   # then remove any earlier POSTGRES_PASSWORD line by hand
```

Optional settings and their defaults are in `docs/deployment.md` section 4 and `docs/configuration.md` (operator token, administrators,
the Deploy integration's service secrets, the managed registry, email). All default to off.

**Cloudflare token** (`docs/staging.md`, "Token"): a token scoped to **Zone → DNS → Edit** and **Zone → Zone → Read** on the one zone.
Staging keeps it in a Compose secret file, `deploy/secrets/cloudflare_api_token` (mode 600 in a mode 700 directory, gitignored), so it
never appears in the container environment or Caddy's autosave; production still reads `CLOUDFLARE_API_TOKEN` from `deploy/.env`, and
`docs/deployment.md` section 3 recommends moving to the secret file before the first production deployment. Create the file without echoing:

```bash
install -d -m 700 deploy/secrets && (umask 077; read -rsp "Cloudflare token: " t; echo; printf '%s' "$t" > deploy/secrets/cloudflare_api_token; unset t)
```

Check the result with `scripts/secrets-audit.sh --gateway <checkout>` (modes and names only).

## 3. Build, migrate, start (`docs/deployment.md` section 5)

```bash
C="docker compose -f deploy/docker-compose.yml --env-file deploy/.env"    # staging: add -f deploy/docker-compose.staging.yml and use .env.staging
$C --profile tools build
$C up -d postgres
$C run --rm migrate        # explicit, idempotent
$C up -d gateway caddy
$C ps && $C logs --tail 50 gateway caddy    # never run "$C config" unfiltered: it prints the connection string
```

Then `reference/network-dns-tls.md` (DNS before Caddy can obtain certificates) and `reference/deploy-and-verify.md`.

## 4. Upgrades and rollback

Follow `docs/deployment.md` section 6 exactly: back up the database first, rebuild with `--profile tools`, migrate before the new Gateway
starts, recreate **only** the Gateway with `$C up -d --no-deps gateway` (never a bare `up -d`, which would also recreate Caddy and its
certificates), keep the previous image under a rollback tag.

## 5. Optional: the managed registry issuer (`docs/registry-operations.md`)

The Gateway can issue short-lived push tokens with a user-assigned managed identity. **Before** that identity is attached to the Tunnel VM,
the IMDS isolation in `deploy/imds-isolation/` must be installed and verified (otherwise every container on the VM could obtain the
identity's token). It is documented as proposed and not installed: installing it is a production firewall change that needs its own review
and approval (`deploy/imds-isolation/README.md`). Until then `plan.sh` shows the attachment as `blocked`; set `IMDS_ISOLATION_CONFIRMED=true`
only after the user confirms the isolation is installed and its checks passed.
