# Deploying AWID

> **No domain yet?** Test on a single VM first with [`docs/staging.md`](staging.md). It keeps the sslip.io hostnames with HTTP-01 certificates for fixed names, adds `awid.dev` and `*.awid.dev` with Cloudflare DNS-01, and leaves this production setup unchanged.
>
> **Status: not yet verified on a real host.** CI builds the images, validates the Compose files and Caddyfiles, migrates an empty database and smoke-tests the gateway container. Nothing has run on a real host with DNS and TLS. These parts **were** also verified locally:
>
> * The gateway's Release publish.
> * The EF migration bundle, applied to a brand-new PostgreSQL 18 database. It is idempotent on re-run.
> * The full stack (PostgreSQL, gateway, dashboard, CLI) running as local processes.
>
> Treat the first deployment as a test: follow the [verification steps](#7-verify-the-deployment) before announcing the service.

## Verification status

This repository documents more than has been run on real infrastructure. Read this table before relying on a procedure. "Tested in CI" means the automated tests and checks in `.github/workflows/ci.yml` pass; it does **not** mean the procedure has run on a real host.

| Area | Where it is described | What has been verified |
|---|---|---|
| Gateway stack (`deploy/docker-compose.yml`, `deploy/Caddyfile`) | this document | **Tested in CI** (images build, Compose and Caddyfile validate, an empty database migrates twice, the gateway container passes a smoke test). **Not verified on a real host** with DNS and TLS |
| Single-VM staging (sslip.io and `awid.dev`) | [staging.md](staging.md) | The setup the maintainer's instance runs on, according to the repository's records |
| Deploy VM install, upgrade, rollback and database backup | [deploy-vm-setup.md](deploy-vm-setup.md), [deploy-operations.md](deploy-operations.md) | Written from, and used on, the maintainer's Deploy VM; the operations runbook marks the live steps and the date the backup went live. Each admission gate in its section 9 needs a dated, recorded pass **on the VM**; passing the repository's tests is explicitly not a gate |
| Tenant isolation, Caddy routing and crash recovery | [deploy-operations.md](deploy-operations.md) | **Tested in CI** with fakes, real-socket tests, a real Caddy in a container and firewall tests in a disposable container; live gates are listed in the runbook |
| Custom domains | [custom-domains.md](custom-domains.md) | Implemented and tested (including against a real Caddy). **Off by default**, with prerequisites to check before enabling; not verified with real use |
| Paid plans and Paddle | [paddle-sandbox.md](paddle-sandbox.md), [pricing-and-billing.md](pricing-and-billing.md) | **Sandbox only.** Verified end to end locally; a production gateway refuses the settings. No real payment can be taken |
| Email verification and password reset | the "Email (optional)" section below | Implemented, **off by default**, not verified with real use |
| Managed container registry | [registry-operations.md](registry-operations.md) | Implemented, **off by default**; needs Azure prerequisites that are listed in the runbook |
| Free preview of AWID Deploy | "AWID Deploy free preview" below | Implemented, **off by default** |
| CLI releases | [distribution.md](distribution.md), [README.md](../README.md#installing-the-cli) | 0.1.4 is the latest published; 0.2.0 (with AWID Deploy) is prepared and unreleased |

## Topology

```
Internet ──443──▶ Caddy (TLS: apex + *.domain wildcard cert)
                    │  reverse_proxy (HTTP + WebSocket)
                    ▼
                 gateway:8080  (tunnels, API, dashboard)  ──▶  postgres:5432 (internal network only)
                    ▲
developer CLI ──wss://domain/tunnel (outbound only)
```

* `https://<domain>/` serves the dashboard and API. `wss://<domain>/tunnel` accepts CLI connections.
* `https://<sub>.<domain>/` serves tunnels. The gateway routes by Host header.
* Only Caddy publishes ports (80, 443). The gateway and PostgreSQL are not reachable from outside.

## 1. Host

A small VPS is enough to start: 1–2 vCPU and 2 GB RAM (for example a Hetzner CX22 or a DigitalOcean/Lightsail 2 GB instance, roughly 5–12 USD per month). The gateway is I/O-bound. Each tunnel needs one WebSocket, and each in-flight request buffers at most about 256 KiB per direction.

Install Docker Engine and the Compose plugin. Firewall:

```bash
ufw default deny incoming
ufw allow 22/tcp      # restrict to your IP if possible
ufw allow 80/tcp      # ACME HTTP challenge + redirect to HTTPS
ufw allow 443/tcp
ufw enable
```

## 2. Domain and DNS

Pick a domain dedicated to tunnels, written as `tunnel.example.com` below. Create:

| Record | Name | Value |
|---|---|---|
| A (and AAAA if IPv6) | `tunnel.example.com` | VPS IP |
| A (and AAAA) | `*.tunnel.example.com` | VPS IP |

**Security recommendation:** tunnels serve arbitrary third-party content on sibling subdomains of the dashboard. Before opening sign-ups to the public:

* Serve tunnels from a registrable domain separate from anything else you run.
* Consider submitting it to the [Public Suffix List](https://publicsuffix.org/), as ngrok did for `ngrok-free.app`, so browsers isolate cookies between tunnels.

Session cookies already use the `__Host-` prefix, so tunnels cannot read or overwrite them.

## 3. TLS certificates

A wildcard certificate requires the ACME **DNS-01** challenge. `deploy/caddy.Dockerfile` builds Caddy with the Cloudflare DNS plugin, and the token needs **Zone → DNS → Edit** on the zone only. For another DNS provider, replace the plugin (`github.com/caddy-dns/<provider>`) and the `dns` line in `deploy/Caddyfile`.

Caddy obtains and renews certificates automatically and stores them in the `caddy_data` volume. Back that volume up so a rebuild doesn't hit Let's Encrypt rate limits.

**Token exposure in this production setup (unchanged so far).** The token comes from `CLOUDFLARE_API_TOKEN` in `deploy/.env`, and `deploy/Caddyfile` reads it as `{$CLOUDFLARE_API_TOKEN}`. That placeholder is substituted when the Caddyfile is adapted, so the token is in plain text in:
* Caddy's container environment: `docker inspect`, `docker compose config`, `docker exec … env`;
* the adapted configuration, which Caddy autosaves to `/config/caddy/autosave.json` in the `caddy_config` volume;
* Caddy's admin API inside the container.

Staging already avoids all three with a Compose secret file read through `{file./run/secrets/cloudflare_api_token}` (`docs/staging.md`, "Token"). The recommendation is to move production to the same mechanism before its first deployment.
* That change makes every production operator create `deploy/secrets/cloudflare_api_token`.
* `CLOUDFLARE_API_TOKEN` then leaves `deploy/.env` and `deploy/docker-compose.yml`, and the staging placeholder for it is no longer needed.

It has not been made yet. As on staging, keep the token's format valid, because the Cloudflare module prints a malformed value in its error message.

## 4. Configure

```bash
git clone <repo> awid && cd awid
cp deploy/.env.example deploy/.env
chmod 600 deploy/.env
# edit deploy/.env: PUBLIC_DOMAIN, ACME_EMAIL, CLOUDFLARE_API_TOKEN, POSTGRES_PASSWORD (openssl rand -hex 32)
```

Gateway settings use environment variables (`Gateway__Name`). See the README table for all settings. Production-relevant ones:

| Variable | Value |
|---|---|
| `ConnectionStrings__Awid` | set by compose from `POSTGRES_PASSWORD` |
| `Gateway__PublicDomain` | your domain |
| `Gateway__PublicScheme` | `https` (startup fails in Production otherwise) |
| `Gateway__TrustedNetworks__0` | the Caddy network (`172.30.0.0/24` in compose) |
| `Database__MigrateOnStartup` | `false`; migrations are an explicit step |
| `Gateway__AllowAnonymousTunnels` | must stay unset (startup fails outside Development). This is the old development flag, not the anonymous tunnels below. |
| `Gateway__AnonymousTunnels__Enabled` | from `ANONYMOUS_TUNNELS_ENABLED` in `deploy/.env`, default `false` (see below) |
| `Gateway__OperatorTokenSha256` | from `OPERATOR_TOKEN_SHA256` in `deploy/.env`, default empty (see below) |
| `Gateway__GatewayDeployServiceTokenSha256`, `Gateway__GatewayDeployServiceSecret`, `Gateway__DeployApiUrl` | from `GATEWAY_DEPLOY_SERVICE_TOKEN_SHA256`, `GATEWAY_DEPLOY_SERVICE_SECRET`, `DEPLOY_API_URL` in `deploy/.env`, default empty: Gateway → Deploy API integration off (see "AWID Deploy integration") |
| `Gateway__DeployServiceTokenSha256` | from `DEPLOY_SERVICE_TOKEN_SHA256` in `deploy/.env`, default empty: `/api/internal/*` answers 404 (see "AWID Deploy integration") |
| `Gateway__DeployFreePreview__Enabled` | from `DEPLOY_FREE_PREVIEW_ENABLED` in `deploy/.env`, default `false` (see "AWID Deploy free preview") |
| `Gateway__Admin__UserIds` | from `ADMIN_USER_IDS` in `deploy/.env`, default empty: nobody is an administrator and `/api/admin/*` answers 404 (see `docs/admin-dashboard.md`) |
| `Gateway__Registry__Enabled`, `__SubscriptionId`, `__ResourceGroup`, `__RegistryName`, `__LoginServer`, `__ManagedIdentityClientId`, `__CredentialLifetime`, `__IssuancesPerUserPerHour`, `__MaxLiveCredentials`, `__RemoveUnknownResources` | from the `REGISTRY_*` variables in `deploy/.env`; **`Gateway__Registry__Enabled` defaults to `false`**, the others to empty (or the approved numbers). None is a secret (see "AWID Deploy registry credentials" and `docs/registry-operations.md`) |
| `ControlPlane__DashboardUrl` | from `DASHBOARD_URL` in `deploy/.env`; base URL for password-reset and email-verification links. Defaults to `https://awid.dev` in Compose; **startup fails in non-Development without it.** |

Data Protection keys (which sign session cookies) are stored in PostgreSQL. Sessions therefore survive restarts.

### Email (optional)

AWID sends transactional email (password reset, email verification) through Azure Communication Services (ACS). Email is **disabled by default** — `EMAIL_ENABLED` defaults to `false` and the gateway starts without any email credentials.

To enable, add the following three keys to `deploy/.env` (chmod 600, never commit the real file):

```bash
EMAIL_ENABLED=true
ACS_EMAIL_CONNECTION_STRING=endpoint=https://<resource>.communication.azure.com/;accesskey=<key>
EMAIL_SENDER_ADDRESS=DoNotReply@<your-verified-acs-domain>
```

| Variable | Meaning |
|---|---|
| `EMAIL_ENABLED` | Master switch. `false` (default) starts with `DisabledEmailSender` — no ACS credentials needed. |
| `ACS_EMAIL_CONNECTION_STRING` | Connection string from **Azure portal → Communication Services resource → Settings → Keys**. Keep this secret — it grants full send rights on the resource. |
| `EMAIL_SENDER_ADDRESS` | The "From" address. Must be a verified sender domain in your ACS resource. `DoNotReply@awid.dev` is the default if the variable is unset. |

If `EMAIL_ENABLED=true` is set but `ACS_EMAIL_CONNECTION_STRING` or `EMAIL_SENDER_ADDRESS` is missing, the gateway refuses to start in Production with:

> `Email:ConnectionString and Email:SenderAddress are required in non-Development environments when Email:Enabled is true. Set Email:Enabled=false to disable email delivery.`

**Staging:** use a separate, dedicated ACS resource for staging. Never copy the production connection string into `deploy/.env.staging`. With email disabled (the default), all email-flow tests pass using `DisabledEmailSender`.

### Anonymous (temporary) tunnels, optional

With `ANONYMOUS_TUNNELS_ENABLED=true`, anyone can run `awid http <port>` without an account. Each tunnel gets a random subdomain that stops working when it disconnects or expires.

Read the risks in `docs/architecture.md` ("Known limitations") first. In short, this turns your domain into a public relay that anyone can use for up to `MaxDuration`.

They need the wildcard certificate this deployment already has, because their names are random. On the staging setup only the awid.dev names could serve them; its fixed sslip.io names cannot.

The limits below are keys of `Gateway:AnonymousTunnels`. To change one, add an environment variable such as `Gateway__AnonymousTunnels__MaxDuration: "01:00:00"` to the gateway in `deploy/docker-compose.yml`.

| Setting | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Master switch. Off means a CLI without a token gets "This gateway requires an account". |
| `MaxTunnelsPerIp` | 3 | Concurrent anonymous tunnels per client network |
| `MaxTunnels` | 200 | Concurrent anonymous tunnels on the gateway |
| `CreationsPerHourPerIp` | 30 | Anonymous registrations (including reconnects) per client network per hour |
| `MaxDuration` | `02:00:00` | Lifetime of one anonymous tunnel. The CLI then stops and says why. |
| `RequestsPerMinutePerTunnel` | 300 | Public requests per anonymous tunnel per minute |
| `MaxConcurrentRequestsPerTunnel` | 16 | In-flight requests per anonymous tunnel |
| `SubdomainQuarantine` | `24:00:00` | How long nobody can claim a name that an anonymous tunnel used (in memory) |
| `BlockedNetworks` | empty | CIDR ranges that may not open anonymous tunnels (`BlockedNetworks__0`, `__1`, ...) |

How client networks are counted:

* The client address is taken from the connection, or from `X-Forwarded-For` only when the request comes from `TrustedProxies`/`TrustedNetworks`. In this stack that means Caddy.
* An IPv4 address counts as one network. An IPv6 address counts by its /64.
* If the gateway is ever exposed without Caddy, do not add the public internet to `TrustedNetworks`, or clients could pick their own address.
* **Check that the gateway sees real client addresses before enabling anonymous tunnels.** Start a tunnel from a known machine and look for its address in the gateway log line `Tunnel ... registered for user ... from <address>`.
  * If you see a `172.x` Docker address instead, every client shares one allowance: 3 anonymous tunnels for everybody.
  * A common cause is clients reaching Caddy over IPv6 (an `AAAA` record) while Docker's IPv6 support is off. Docker's userland proxy then replaces the client address. Either drop the `AAAA` records or enable IPv6 for Docker and the `edge` network.

### Stopping an abusive tunnel

Generate an operator token and keep it in your password manager. Put only its SHA-256 digest in `deploy/.env`:

```bash
token=$(openssl rand -hex 32)       # store this somewhere safe; it is not printed again below
printf '%s' "$token" | sha256sum | cut -d' ' -f1   # -> OPERATOR_TOKEN_SHA256 in deploy/.env
$C up -d gateway
```

Then stop any tunnel, anonymous or not, by its subdomain:

```bash
curl -X DELETE -H "Authorization: Bearer $token" "https://$PUBLIC_DOMAIN/api/operator/tunnels/<subdomain>?block=true"
```

* `204`: the tunnel is stopped, and the CLI exits with "stopped by the gateway operator".
* `?block=true`: for an anonymous tunnel, also refuses further anonymous tunnels from that client network until the gateway restarts. For a permanent block, add the range to `BlockedNetworks`.
* Without `OPERATOR_TOKEN_SHA256` the endpoint answers 404.
* For an account's tunnels, revoking the account's tokens is the durable step.

### AWID Deploy integration (optional)

AWID Deploy (docs/deploy-architecture.md) uses **two independent service tokens**, one per direction. Generate each with `openssl rand -hex 32`, never reuse one for the other, and never print or paste a raw token: move only SHA-256 digests between machines.

| Direction | Raw token lives | SHA-256 digest lives |
|---|---|---|
| Gateway → Deploy API (`/api/deploy/*`) | **here**: `GATEWAY_DEPLOY_SERVICE_SECRET` in `deploy/.env` (mode 0600) | here as `GATEWAY_DEPLOY_SERVICE_TOKEN_SHA256`, and on the Deploy VM as `Deploy__GatewayDeployServiceTokenSha256` in `/etc/awid/deploy-api.env` (the same value) |
| Deploy API → Core (`/api/internal/*`) | on the Deploy VM only (credential `deploy-core-service-secret`) | here as `DEPLOY_SERVICE_TOKEN_SHA256` |

`DEPLOY_API_URL` is the Deploy API's absolute `https://` URL (for example `https://deploy.<deploy domain>`). For Gateway → Deploy, the digest `GATEWAY_DEPLOY_SERVICE_TOKEN_SHA256` is what enables the integration. When it is set, the gateway requires `GATEWAY_DEPLOY_SERVICE_SECRET` (whose SHA-256 must be exactly that digest) and an https `DEPLOY_API_URL`, and **refuses to start** without them or when the secret does not match the digest. When the digest is empty the integration stays off and the other two are ignored. The Deploy → Core digest is independent and has no further requirement. All four empty = Deploy integration off.

Generating without showing a value (a root or deploy-user shell on the gateway host, history off, `umask 077`): append the raw token straight to the file, then print only its digest. The block is safe to run twice: it never adds a second secret (to rotate, delete the `GATEWAY_DEPLOY_SERVICE_SECRET=` line first), it removes an empty placeholder line, and it copes with a file that has no trailing newline.

```bash
set +o history; umask 077
f=deploy/.env
if grep -q '^GATEWAY_DEPLOY_SERVICE_SECRET=.' "$f"; then
  echo "GATEWAY_DEPLOY_SERVICE_SECRET is already set in $f: not generating another"
else
  sed -i '/^GATEWAY_DEPLOY_SERVICE_SECRET=$/d' "$f"          # an empty placeholder
  [ -z "$(tail -c1 "$f")" ] || printf '\n' >> "$f"           # the file did not end in a newline
  { printf 'GATEWAY_DEPLOY_SERVICE_SECRET='; openssl rand -hex 32; } >> "$f"
fi
grep '^GATEWAY_DEPLOY_SERVICE_SECRET=' "$f" | cut -d= -f2- | tr -d '\n' | sha256sum | cut -d' ' -f1   # -> GATEWAY_DEPLOY_SERVICE_TOKEN_SHA256 here and Deploy__GatewayDeployServiceTokenSha256 on the Deploy VM
```

Then `$C up -d gateway`. Through the gateway, `/api/deploy/*` answers 404 when the integration is off, 401 when the digest on the Deploy VM does not match the token, 503 when the Deploy API is unreachable, 502 when it answers with a redirect (the gateway never follows redirects: check `DEPLOY_API_URL`).

### AWID Deploy free preview

Who may deploy is decided by the Gateway, in one place, for both the dashboard (`GET /api/me/deploy`) and the Deploy API (`GET /api/internal/users/{id}/entitlements`). The first source that applies wins:

0. a **suspended** account (an administrator's suspension) gets nothing, whatever it would otherwise have;
1. an **active beta entitlement** (the operator allowlist, `POST /api/operator/beta-entitlements`);
2. an **active subscription** (`free`, `starter`, `pro` or `business`, status `active` or `past_due`, inside its period; a `pending` one, whose payment was not verified, never counts) - see `docs/pricing-and-billing.md`;
3. the **free preview** (= the Free plan), when `DEPLOY_FREE_PREVIEW_ENABLED=true` in `deploy/.env` **or** an administrator turned on "Free plan for every verified account" in the administration dashboard;
4. otherwise nothing.

The free preview gives **2 deployments, 256 MB memory, 0.5 CPU cores and 512 MB disk** to an account that has a **verified email address**, is **not disabled** and has **no beta entitlement row for Deploy at all**. A revoked beta entitlement is a refusal and also blocks the preview; revoking is therefore still how the operator cuts an account off. Existing beta users and subscribers keep exactly what they had.

It is **off by default** (unset or `false`): nothing changes until it is turned on, with `DEPLOY_FREE_PREVIEW_ENABLED=true` and `$C up -d gateway`. The setting needs no database change and applies to everyone at the next Gateway start; setting it back to `false` removes the preview again (deployments already running are not stopped by it). Both endpoints report where the access comes from as `access` (`beta`, `subscription`, `preview` or `none`); `GET /api/me/deploy` keeps `betaAccess`, which is true only for `beta`.

The Runtime Manager's own capacity limits still apply to every deployment: when the host is full, a new deployment is refused with 503 whatever the entitlement says.

### AWID Deploy registry credentials (optional)

`awid deploy push` can obtain a **short-lived, namespace-confined Azure Container Registry credential** from the Gateway instead of relying on the user's own `docker login`. It is **off by default** (`REGISTRY_ENABLED` unset or `false`): `/api/registry/*` and `/api/operator/registry/*` answer 404, the janitor does nothing, and the CLI keeps pushing with the user's own login. The Gateway holds **no registry secret**: it authenticates to Azure with a user-assigned managed identity attached to this VM, and `REGISTRY_*` values are coordinates (subscription, resource group, registry, login server, the identity's client id), not credentials.

**Do not enable it before** the Azure prerequisites in [`registry-operations.md`](registry-operations.md) are done: the identity and its role, the IMDS firewall rule and `cap_drop: [NET_RAW]` for Caddy (`deploy/imds-isolation/`), and the database migration below. The Gateway refuses to start when it is enabled with a malformed or missing value and names the setting; it does not contact Azure at start.

Order of a release that adds it: run `$C run --rm migrate` (it adds the `registry_credentials` and `registry_settings` tables), deploy the new Gateway with the registry still off, check that `/api/registry` answers 404, set the `REGISTRY_*` values and `REGISTRY_ENABLED=true`, and `$C up -d gateway`. Pause, revoke-all, the janitor, recovery and how to switch it off safely are in the runbook.

What users see: `awid deploy push` requests a credential right before the push, pushes from a temporary Docker configuration that only the push sees, and revokes the credential when the digest is known; `awid deploy registry status` and `awid deploy registry revoke` show or remove it. The dashboard's Deploy page has a read-only "Push your image" card (registry, namespace, image path, the credential's state); it can neither issue, show nor revoke a credential.

## 5. Build, migrate, start

```bash
C="docker compose -f deploy/docker-compose.yml --env-file deploy/.env"
$C --profile tools build   # include the migrate image (it is in the "tools" profile)
$C up -d postgres
$C run --rm migrate          # applies EF Core migrations (idempotent)
$C up -d gateway caddy
$C logs -f gateway caddy
```

## 6. Upgrades and rollback

1. Back up the database first (section 8).
2. Run `git pull`, then `$C --profile tools build`. Without `--profile tools` the migrations image is not rebuilt, and the next step would apply the previous release's migrations.
3. Run `$C run --rm migrate`. Migrations are additive. Review each new migration for destructive operations before running it in production.
4. Run `$C up -d --no-deps gateway`. This is the Gateway-only replacement: it recreates the Gateway and nothing else, so Caddy (and with it every HTTPS name and its certificates) and PostgreSQL are left alone. Connected CLIs reconnect automatically with backoff and keep their subdomains. A bare `$C up -d`, or any command that also names `caddy`, recreates Caddy whenever its definition changed (see "Replacing the Gateway image" below).

Rollback: check out the previous tag, rebuild, and run `$C up -d --no-deps gateway` (or, with `GATEWAY_IMAGE`, put the previous image tag back, below). The migrations are additive, so the previous version is expected to run against the migrated schema. That is **inferred from the code** (the previous Gateway has no mapping for the new tables) and has **not been rehearsed**. Do **not** restore the pre-upgrade backup over the live database as a routine rollback: that discards everything written since the backup (accounts, tokens, usage, registry credential rows). A restore is disaster recovery, and goes into a new, empty database (section 8).

Upgrading a deployment made under the MyTunnel name needs no extra step. The Compose project, volumes, database and role keep the name `mytunnel`, and the old configuration names are still read. See [`migrating-from-mytunnel.md`](migrating-from-mytunnel.md).

### Replacing the Gateway image (the Gateway, the dashboard and the CLI download are in one image)

The Gateway runs the image Compose builds from this checkout. **Do not run a Gateway from an image tag that is not recorded here or from a file outside the checkout** (a `docker compose -f` override in a temporary directory leaves no record of what is running and cannot be reproduced). Use the `GATEWAY_IMAGE` setting instead: it names the image Compose builds and runs, and its default (`mytunnel-gateway:latest`) is what Compose would have chosen anyway.

1. **Inspect first** (read-only; no `docker compose config` without a `grep` behind it, its output contains the database connection string): `git -C <checkout> status --short`, `git -C <checkout> log -1 --format=%H`, `docker inspect <gateway container> --format '{{.Config.Image}} {{.Image}}'`, and `docker image ls 'mytunnel-gateway*'`. Write down the **running** image's tag and ID: that is the rollback target. The checkout must be clean and on the commit you are releasing; a local edit to `deploy/docker-compose.yml` is not acceptable: copy it aside, compare it with the repository file (the Deploy variables such a hand edit added are in the repository file now), `git checkout -- deploy/docker-compose.yml`, and put any remaining value in `deploy/.env`.
2. **Keep the running image under its own tag**, so that rollback needs no rebuild: `docker tag <running image ID> mytunnel-gateway:rollback-<date>`.
   **Back up the tunnel database** (database and role `mytunnel`, Compose service `postgres`) before any release that carries a control-plane migration. It is a different database from the Deploy API's on the Deploy VM, and the repository has no backup script or timer for it, so make the backup by hand and check it (section 8 shows the restore check):
   ```bash
   umask 077; mkdir -p -m 700 ~/backups/tunnel; B=~/backups/tunnel/mytunnel-$(date -u +%Y%m%dT%H%M%SZ).dump
   $C exec -T postgres pg_dump -U mytunnel -Fc mytunnel > "$B" && sha256sum "$B" > "$B.sha256"
   $C exec -T postgres pg_restore --list < "$B" > /dev/null && echo "dump readable"   # a truncated or corrupt dump fails here
   ```
   Then restore it into a scratch database and compare row counts, as section 8 describes. The dump holds password hashes, access-token and reset-token hashes, sessions, usage and audit records, the ASP.NET data-protection keys and the registry credential rows: keep it mode `0600`, never copy it anywhere unencrypted, and drop the scratch database afterwards.
3. **Build the new images under a unique tag** from the checked-out commit: set `GATEWAY_IMAGE=mytunnel-gateway:<version-or-short-commit>` in `deploy/.env`, then `$C build gateway`. Also build the migration image when the release carries a control-plane migration (check `git diff <previous-commit>..HEAD --stat -- Awid.ControlPlane/Data/Migrations`; the release that adds the registry credential tables, `AddRegistryCredentials`, does): `$C --profile tools build migrate`. A Gateway release without a new control-plane migration needs neither the `migrate` image build nor the `migrate` run.
   **Run the migration BEFORE the new Gateway starts**, while the old Gateway keeps running (the new tables are additive, and the old Gateway, which has no mapping for them, is expected to ignore them: **code-inferred, not rehearsed**): `$C run --rm --no-deps migrate`. It applies every pending migration in order, so a database that predates this release may also receive `AddDeploySupport` and `AddSubscriptions`. The Gateway does not migrate on start (`Database__MigrateOnStartup` is `false`). From reading the code, a new Gateway on an unmigrated database should still start, and its hourly retention purge should fail on the missing `registry_credentials` table and log `Retention purge failed` until the migration is applied. This is **code-inferred and has not been tested at runtime**: do not rely on it, migrate first. Check the result in the migration history: `$C exec -T postgres psql -U mytunnel -d mytunnel -Atc 'SELECT migration_id FROM "__EFMigrationsHistory" ORDER BY 1'` must include `20261122173200_AddRegistryCredentials`.
4. **Recreate only the Gateway**: `$C up -d --no-deps gateway` is the Gateway-only replacement command. Never name `postgres` or `caddy`, and do not use a bare `$C up -d`. Without `--no-deps`, Compose also reconciles the services the Gateway depends on (PostgreSQL), and recreates one whose definition changed. Connected tunnel clients reconnect by themselves (a few seconds of dropped tunnels).
5. **Verify** with section 7's checks (`/health`, `/ready`, the dashboard) and `docker inspect` of the gateway container: the image tag is the new one. `docker compose logs gateway` must show no options-validation error naming `Gateway:` (the Gateway refuses to start on a bad setting, for example a timeout outside 1 second to 10 minutes).
6. **Roll back** by setting `GATEWAY_IMAGE` back to the rollback tag and `$C up -d --no-deps gateway`. A Gateway release with no migration can always be rolled back this way. After `AddRegistryCredentials` the same rollback is expected to work, because the migration only adds two tables that the previous Gateway never reads (**code-inferred, not rehearsed**: rehearse it on a scratch database first). If the registry was enabled, switch it off safely first (`registry-operations.md`): the previous Gateway does not clean up Azure credentials. Do not restore the backup over the live database to "undo" a release (section 8).

Caddy is not part of a Gateway release. This release's compose file adds `cap_drop: [NET_RAW]` to Caddy, which changes Caddy's definition. After the checkout is updated to this release, the first Compose command that targets Caddy (a bare `$C up -d`, or any command naming `caddy`) therefore replaces the running Caddy container. That is an outage of every HTTPS name while the container restarts (its length has not been measured); the certificates are kept in the `caddy_data` volume. `$C up -d --no-deps gateway` does not touch Caddy. Replace Caddy deliberately, in its own step, and not as a side effect of replacing the Gateway.

Settings a Deploy-capable release adds, all optional with safe defaults: `DEPLOY_CREATE_TIMEOUT` and `DEPLOY_UPDATE_TIMEOUT` (default `00:01:30` each; keep them under 100 seconds while Cloudflare proxies the Gateway, whose origin limit is 125 seconds), `GATEWAY_IMAGE`.

## 7. Verify the deployment

```bash
curl -fsS https://tunnel.example.com/health     # {"status":"Healthy",...}
curl -fsS https://tunnel.example.com/ready      # {"status":"Ready"} (checks DB)
curl -sI https://nothing.tunnel.example.com/   # 404, X-Awid-Error: tunnel_not_found
```

Then, from a different network than the server:

1. Register in the dashboard at `https://tunnel.example.com/`.
2. Run `awid config set gateway https://tunnel.example.com`, then `awid login`.
3. Start something locally and run `awid http 3000`.
4. Open the printed `https://<sub>.tunnel.example.com` URL from another device, for example a phone on mobile data.
5. Revoke the token in the dashboard. The tunnel should drop and refuse to reconnect.

Only after these steps succeed can the tunnel be called publicly usable.

## 8. Backups

```bash
$C exec -T postgres pg_dump -U mytunnel -Fc mytunnel > backup-$(date +%F).dump    # daily via cron; keep 14+
```

Copy backups off the host (encrypted: a dump holds password hashes, token hashes, sessions and the data-protection keys). **Check that a backup restores**, always into a scratch database and never over the live one:

```bash
$C exec -T postgres createdb -U mytunnel mytunnel_restore_check
$C exec -T postgres pg_restore -U mytunnel -d mytunnel_restore_check --no-owner < backup.dump
# compare a row count (for example users) in mytunnel and mytunnel_restore_check; they match when the Gateway has been quiet since the dump
$C exec -T postgres dropdb -U mytunnel mytunnel_restore_check
```

A restore is **disaster recovery, not a rollback**. Restoring over the live database (`pg_restore --clean`) throws away everything written since the backup, and a failure half-way leaves a database that is neither old nor new. Use it only when the live database is lost or corrupt: stop the Gateway first (`$C stop gateway`), restore into a newly created, empty database (no `--clean`), check it, and keep the damaged database until the new one is verified. **The last step, making the Gateway use the restored database, is deliberately not specified here.** The compose file names the database `mytunnel` in several places (the Gateway and `migrate` connection strings and the PostgreSQL health check), so the switch is not a one-line change, and no procedure for it has been written or rehearsed. Work one out and rehearse it on a scratch copy before you ever need it; until then this paragraph is a warning, not a runbook. To undo a release, roll back the image or the checkout (section 6).

The database also holds the registry credential rows (names of Azure resources and their state, never a password). If you restore a backup, credentials issued after it have no rows and show up as `critical` "no registry credential row" log lines until they expire (30 minutes); see `registry-operations.md` section 7.

## 9. Logs and monitoring

* Both containers log to stdout (`docker compose logs`). The Caddyfile drops URIs and headers from access logs, and the gateway never logs tokens, request bodies or query strings.
* External uptime check: `GET /ready` every minute.
* Metrics: the `Awid.Gateway` meter (`awid.requests`, `awid.request.duration`, `awid.registrations`, `awid.tunnels.active`, `awid.tunnels.anonymous`).
  * `awid.registrations` is tagged by outcome. Rising `rate_limited`, `anonymous_limit_reached` or `anonymous_not_allowed` counts point at anonymous abuse or at limits that are too tight.
* Operator actions are logged at Warning level: `Operator stopped tunnel ...`, `Operator blocked anonymous tunnels from ...`, and `Rejected operator request from <address>` for a missing or wrong token. The token itself is never logged. Add an OpenTelemetry exporter when you have a metrics backend. Until then, run `dotnet-counters` inside the container for ad-hoc inspection.
* Retention runs hourly inside the gateway: usage 400 days, audit 365 days, expired device codes and old sessions are purged.

## 10. Troubleshooting

| Symptom | Check |
|---|---|
| CLI: `Refusing to connect to a remote gateway over unencrypted http://` | Use `https://` for the gateway URL. |
| CLI loops on "Reconnecting" | `$C logs caddy gateway`. Verify 443 is reachable and DNS points to the VPS. |
| Visitors get 404 `tunnel_not_found` | The CLI isn't connected, or the subdomain differs. Check the dashboard's Tunnels page. |
| Visitors get 502 `local_unreachable` | The developer's local app isn't running on the forwarded port. |
| Certificate errors | Check the Cloudflare token scope and that the wildcard DNS record exists. Caddy logs ACME details. |
| `/ready` returns 503 `DatabaseUnavailable` | Check that PostgreSQL is healthy (`$C ps`) and that the password in `.env` matches the volume's original password. |
| Client IPs appear as 172.30.0.x | `Gateway__TrustedNetworks__0` must match the Caddy network. |
