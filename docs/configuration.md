# Configuration reference

AWID has three configurable services: the **gateway** (tunnels, control plane, billing, dashboard hosting), the **Deploy API** and the **Runtime Manager** (both on the AWID Deploy VM). This page is the map; the full descriptions and procedures are in [deployment.md](deployment.md), [deploy-vm-setup.md](deploy-vm-setup.md), [deploy-operations.md](deploy-operations.md) and the product documents it links to. Every example value here is a placeholder: nothing on this page is a real credential or host.

## How configuration is read

All three services are ASP.NET Core applications, so a setting such as `Gateway:PublicDomain` can come from several places. Later sources override earlier ones:

1. `appsettings.json` (and `appsettings.<Environment>.json`) shipped with the service;
2. **user secrets**, in Development only (`dotnet user-secrets --project Awid.Gateway set "Name" "value"`);
3. **environment variables**, where `:` becomes `__`: `Gateway:PublicDomain` is `Gateway__PublicDomain`.

How the environment variables get there depends on where the service runs:

| Where | Mechanism |
|---|---|
| Local development | `dotnet user-secrets` for the gateway; the ignored `deploy/.env` for Compose |
| Gateway stack (Caddy, gateway, PostgreSQL) | `deploy/.env` (mode `0600`, never committed), which `deploy/docker-compose.yml` maps to the `Gateway__*` variables. Start from `deploy/.env.example` |
| Deploy VM | `/etc/awid/deploy-api.env` and `/etc/awid/runtime.env`, read by systemd as `EnvironmentFile=`; start from `deploy-vm/deploy-api.env.example` and `deploy-vm/runtime.env.example`. **Secrets are not in these files**: they are systemd credentials (see below) |

## Development and production

| | Development | Production |
|---|---|---|
| Database migrations | applied on startup (`Database:MigrateOnStartup` is `true`) | an explicit step; `Database__MigrateOnStartup` stays `false` |
| Public URL | `http`, `localhost` | `Gateway__PublicScheme` must be `https` (startup fails otherwise) |
| Anonymous tunnels | on | off unless `Gateway:AnonymousTunnels:Enabled` |
| The old `Gateway:AllowAnonymousTunnels` flag | on | startup fails if set |
| Dashboard URL for emails | not required | `ControlPlane:DashboardUrl` is required (startup fails without it) |
| Paddle (sandbox) settings | accepted | **any** `Billing:Paddle` setting stops the gateway; live (`live_…`) credentials stop it everywhere |
| Email | a development sender writes the messages to the log unless Azure Communication Services is configured | the option's own default is **on**, and outside Development the gateway refuses to start unless `Email__Enabled=false` or a connection string and sender address are set; `deploy/docker-compose.yml` sets `EMAIL_ENABLED` to `false` unless you change it |

## Safe defaults: what is off until an operator turns it on

| Feature | Switch | Default |
|---|---|---|
| Anonymous (temporary) tunnels | `Gateway:AnonymousTunnels:Enabled` (`ANONYMOUS_TUNNELS_ENABLED`) | off |
| AWID Deploy integration in the gateway | the four Deploy service values below | off (all empty) |
| Former free preview of AWID Deploy | `Gateway:DeployFreePreview:Enabled` (`DEPLOY_FREE_PREVIEW_ENABLED`) | obsolete and ignored: Deploy needs an active paid plan |
| Managed container registry | `Gateway:Registry:Enabled` (`REGISTRY_ENABLED`) | off |
| Custom domains | `Deploy:CustomDomains:Enabled` **and** an expected IPv4 address | off |
| Administrators | `Gateway:Admin:UserIds` (`ADMIN_USER_IDS`) | empty: nobody; `/api/admin/*` answers 404 |
| Email verification and password reset | `Email:Enabled` (`EMAIL_ENABLED`) | off in `deploy/docker-compose.yml`. Run the gateway some other way in production and you must set `Email__Enabled=false` or configure delivery, because the option defaults to on |
| Paid plans | an administrator offers them; the payment provider needs sandbox settings | not offered; no real payment can be taken |
| Cloudflare Turnstile | both `TURNSTILE_SITE_KEY` and `TURNSTILE_SECRET_KEY` | off |

## Gateway

Settings live under `Gateway:` unless noted. The README has the table of tunnel limits and timeouts ([Gateway configuration](../README.md#gateway-configuration)); the anonymous-tunnel limits are described in [deployment.md](deployment.md).

| Setting | Variable in `deploy/.env` | Secret | Meaning |
|---|---|---|---|
| `ConnectionStrings:Awid` | set by Compose from `POSTGRES_PASSWORD` | **yes** | The PostgreSQL connection. Without it the gateway runs tunnels only |
| `Database:MigrateOnStartup` | – | no | See the table above |
| `Gateway:PublicDomain`, `PublicScheme`, `PublicPort` | `PUBLIC_DOMAIN` | no | Tunnels are served at `<subdomain>.<PublicDomain>` |
| `Gateway:TrustedProxies`, `TrustedNetworks` | – | no | Proxies whose `X-Forwarded-*` headers are honoured (the Caddy network in Compose) |
| `Gateway:OperatorTokenSha256` | `OPERATOR_TOKEN_SHA256` | the token is | SHA-256 of the operator token that may stop abusive tunnels. Only the digest is stored |
| `Gateway:Admin:UserIds` | `ADMIN_USER_IDS` | no | Comma-separated user ids of administrators ([admin-dashboard.md](admin-dashboard.md)) |
| `Gateway:DeployApiUrl`, `GatewayDeployServiceTokenSha256`, `GatewayDeployServiceSecret` | `DEPLOY_API_URL`, `GATEWAY_DEPLOY_SERVICE_TOKEN_SHA256`, `GATEWAY_DEPLOY_SERVICE_SECRET` | the secret is | Gateway → Deploy API (`/api/deploy/*`). The raw secret must hash to the digest; the Deploy VM carries the same digest |
| `Gateway:DeployServiceTokenSha256` | `DEPLOY_SERVICE_TOKEN_SHA256` | no (a digest) | Deploy API → gateway (`/api/internal/*`). Empty: those routes answer 404 |
| `Gateway:Registry:*` | `REGISTRY_*` | none of them is | The managed registry: subscription, resource group, registry, login server, identity client id, credential lifetime and limits ([registry-operations.md](registry-operations.md)) |
| `Email:Enabled`, `ConnectionString`, `SenderAddress` | `EMAIL_ENABLED`, `ACS_EMAIL_CONNECTION_STRING`, `EMAIL_SENDER_ADDRESS` | the connection string is | Azure Communication Services. Use a separate resource for staging |
| `ControlPlane:DashboardUrl` | `DASHBOARD_URL` | no | Base URL for the links in emails |
| `ControlPlane:TurnstileSiteKey`, `ControlPlane:TurnstileSecretKey` | `TURNSTILE_SITE_KEY`, `TURNSTILE_SECRET_KEY` | the secret key is | Cloudflare Turnstile on browser login and registration; both must be set to turn it on |
| `Billing:Paddle:ApiKey`, `WebhookSecret`, `ClientToken`, `ReconcileMinutes`, `WebhookToleranceSeconds` | – (user secrets or `Billing__Paddle__*`) | **yes** (the first two; treat the token as one) | Paddle **sandbox** only ([paddle-sandbox.md](paddle-sandbox.md)) |

`deploy/.env.example` also documents `RELEASES_ORIGIN` (the storage host behind `/install.ps1` and `/releases/*`) and `GATEWAY_IMAGE` (the image tag Compose builds and runs).

## Deploy API (on the Deploy VM)

Read from `/etc/awid/deploy-api.env`; names map to `Deploy:*` (`Deploy__CoreUrl` is `Deploy:CoreUrl`).

| Variable | Required | Meaning |
|---|---|---|
| `ASPNETCORE_URLS` | yes | Where the service listens: a specific bridge address (`http://172.30.0.1:9090`), never a wildcard. Only Caddy may reach it |
| `Deploy__CoreUrl` | yes | The gateway's base URL |
| `Deploy__GatewayDeployServiceTokenSha256` | yes | SHA-256 of the token the gateway presents; only the digest is stored here |
| `Deploy__AcrHostname` | yes | The registry host; must equal `Runtime__AcrHostname` |
| `Deploy__RuntimeSocketPath`, `Deploy__PublicDomain`, `Deploy__DefaultMaxDeployments`, `Deploy__RecoveryMaxAttempts`, `Deploy__RemoveUnknownDeployments` | no | Defaults are in `Awid.Deploy/DeployOptions.cs` (leave `RemoveUnknownDeployments` false) |
| `Deploy__CustomDomains__Enabled`, `Deploy__CustomDomains__ExpectedIPv4__0` | no | Custom domains; off unless both are set ([custom-domains.md](custom-domains.md)) |

**Secrets are systemd credentials**, created by the operator as root-owned `0600` files that are never in the repository, in the package or in a log: `deploy-core-service-secret` (the token presented to the gateway) and `deploy-db-connection-string` (one line, the Npgsql connection string of the Deploy database). The package installer refuses an environment file that contains a secret or still contains a `REPLACE…` placeholder.

## Runtime Manager (on the Deploy VM)

Read from `/etc/awid/runtime.env`; names map to `Runtime:*`.

| Variable | Required | Meaning |
|---|---|---|
| `Runtime__AcrHostname` | yes | The only registry a tenant image may come from (digest-pinned, under the owner's user-id namespace) |
| `Runtime__QuotaTestImage` | yes | The BusyBox image used by the disk-quota check, pinned by digest and pulled by the operator beforehand |
| `Runtime__Capacity__MaxTenants`, `MaxTotalMemoryMb`, `MaxTotalCpuCores`, `MaxTotalDiskMb`, `MaxImageSizeMb`, `MaxTotalImageStorageMb` | yes, in the default Enforced mode | The VM's capacity. **Without them no tenant is admitted.** They depend on the VM size and are deliberately not set in the example |
| `Runtime__ImageRetention` | no | How long unused tenant images are kept (default 24 h) |
| `Runtime__CapacityMode` | no | `TestingUnlimited` is for isolated testing only, never production |
| `Runtime__FirewallExpectedV4Sha256`, `…V6Sha256` | yes | SHA-256 of the installed firewall rule files; change only together with a reviewed reinstall |
| `Runtime__CustomHostnameLease`, `Runtime__CustomHostnameAdoptionGrace` | no | Custom-domain names on a deployment's route (3 h lease, 15 min grace by default) |

## Compose variables for the gateway stack

`deploy/.env.example` is the authoritative list. The required four are `PUBLIC_DOMAIN`, `ACME_EMAIL`, `CLOUDFLARE_API_TOKEN` (a token with *Zone → DNS → Edit* on the zone, for the wildcard certificate) and `POSTGRES_PASSWORD` (generate with `openssl rand -hex 32`); `DASHBOARD_URL` is required in production. Everything else is optional and described by the comments in that file.

## Secrets management

* **Nothing secret in Git.** `.gitignore` excludes `.env`, `.env.*` (except the `.example` files), `deploy/secrets/` and `appsettings.*.local.json`. Tests use obviously fake values (for example `FAKE_TEST_VALUE`).
* **Prefer digests and credentials to raw secrets.** Services are given the SHA-256 of a service token where they only need to verify it; the raw token is stored once, by the party that presents it.
* **Files that hold secrets are `0600`**, owned by the account that needs them (`deploy/.env`, the systemd credential files, `/etc/awid/acr-credential`).
* **Back up key material separately from data.** The Deploy API's Data Protection key ring decrypts every tenant's environment variables; a database dump together with that key directory reveals them, so the two are never kept in the same place ([deploy-operations.md](deploy-operations.md), "Environment variable protection").
* **Sandbox is not production.** Use Paddle sandbox credentials only, in user secrets or a staging environment; the production gateway refuses them.
* **Rotate** any credential that was ever exposed (pasted in an issue, a log or a chat), and report a leak in the repository through [SECURITY.md](../SECURITY.md).

## Safe example values

| Setting | Example |
|---|---|
| `PUBLIC_DOMAIN` | `tunnel.example.com` |
| `DASHBOARD_URL` | `https://tunnel.example.com` |
| `ACME_EMAIL` | `ops@example.com` |
| `DEPLOY_API_URL` | `https://deploy.example.com` |
| `Deploy__CoreUrl` | `https://tunnel.example.com` |
| `Deploy__AcrHostname`, `Runtime__AcrHostname` | `myregistry.azurecr.io` |
| `REGISTRY_PUBLIC_HOST`, `Deploy__PublicRegistryHost` (what users see instead) | `registry.tunnel.example.com` |
| `Deploy__CustomDomains__ExpectedIPv4__0` | the Deploy VM's public IPv4 address (documentation range: `203.0.113.10`) |
| Local development database | `Host=127.0.0.1;Port=5432;Database=mytunnel;Username=mytunnel;Password=mytunnel-dev` (the loopback-only development container) |
