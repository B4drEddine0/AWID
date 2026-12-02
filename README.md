# AWID

AWID is a developer tunneling platform. It exposes a local HTTP application through a public URL, without opening inbound ports. The `awid` CLI opens an outbound WebSocket to the gateway. The gateway routes requests for `https://<subdomain>.<your-domain>` through that connection to your local app and streams the response back.

AWID also includes:

* **Accounts and a dashboard:** stable subdomains reserved in projects, access tokens for CI, browser login for the CLI, usage and security activity.
* **AWID Deploy:** runs a container image as a deployment with its own address, managed from the CLI and the dashboard (create, update in place with automatic rollback, environment variables, logs, stop, start, restart, delete).
* **Plans and billing:** Free, Starter, Pro and Business plans with enforced limits, and online payment through Paddle, so far in Paddle's **sandbox only**.

> **Status (2026-11-30):** early stage, run by its maintainer. What the repository's own records show:
>
> * **Running:** the maintainer's instance at `awid.dev` (the CLI's default gateway) on the single-VM setup in [`docs/staging.md`](docs/staging.md), and AWID Deploy on a separate VM with limited capacity ([`docs/deploy-operations.md`](docs/deploy-operations.md)). Published CLI releases: 0.1.0 to 0.1.4. CLI 0.2.0 (the `awid deploy` commands and `awid update`) is prepared in this repository but not yet released.
> * **Sandbox only:** paid plans and online payment. The Paddle sandbox checkout, webhooks and plan limits were verified end to end locally; no real payment can be taken, a production gateway refuses Paddle settings, and paid plans are not offered unless an administrator enables them ([`docs/pricing-and-billing.md`](docs/pricing-and-billing.md)).
> * **Implemented but off by default, not verified with real use:** email verification and password reset (they need Azure Communication Services, see [`docs/deployment.md`](docs/deployment.md#email-optional)), and the platform-managed container registry.
> * **Not verified on a real host:** the production stack in [`docs/deployment.md`](docs/deployment.md) (`deploy/docker-compose.yml`); CI builds and smoke-tests it.
> * **Planned, not started:** deploying images from other registries (Docker Hub, GHCR and others). Until then a deployment's image must be in the platform registry under the owner's user id, which ordinary accounts cannot push to while the managed registry is off.
>
> See [`docs/release-checklist.md`](docs/release-checklist.md).

> **Coming from MyTunnel?** AWID is the new name of MyTunnel. Your settings, sign-in and `MYTUNNEL_*` variables keep working; see [`docs/migrating-from-mytunnel.md`](docs/migrating-from-mytunnel.md).

## Project and maintainer

AWID is owned and maintained by **Badr Eddine Massaalkhayr** ([B4drEddine0](https://github.com/B4drEddine0) on GitHub). The source is at
[github.com/B4drEddine0/AWID](https://github.com/B4drEddine0/AWID).

AWID is licensed under the [Apache License 2.0](LICENSE); see also [`NOTICE`](NOTICE). Third-party components keep their own licenses and are listed in
`NOTICE`: the Impeccable design-skill instructions in `.claude/skills/impeccable/` (Apache 2.0, see that folder's `LICENSE`, `NOTICE.md` and `PROVENANCE.md`)
and the self-hosted fonts in `dashboard/src/assets/fonts/` (SIL Open Font License 1.1, see `OFL.txt`).

* Contributing: [`CONTRIBUTING.md`](CONTRIBUTING.md). Everyone taking part follows the [Code of Conduct](CODE_OF_CONDUCT.md).
* Security problems: report them privately as described in [`SECURITY.md`](SECURITY.md), never in a public issue.

## Repository layout

| Path | What it is |
|---|---|
| `Awid.Contracts/` | Shared wire protocol: messages, validation, binary body frames, transport, flow control |
| `Awid.ControlPlane/` | Accounts, sessions, access tokens, device login, projects, usage, audit (EF Core + PostgreSQL) |
| `Awid.Gateway/` | The deployable: tunnel gateway, REST API (`/api`), dashboard hosting, billing |
| `Awid.Deploy/` | AWID Deploy API: deployments, their environment variables and lifecycle (behind the gateway) |
| `Awid.Runtime/` | AWID Deploy runtime manager: runs, health-checks and routes the tenant containers on the Deploy VM |
| `Awid.Cli/` | The `awid` command (released as a Windows executable, see `install.ps1`; also packable as a .NET tool) |
| `dashboard/` | React + TypeScript web app (Vite): the public site at `/`, documentation at `/docs`, the dashboard at `/dashboard` |
| `Awid.LocalServer/` | Sample local app for trying things out |
| `Awid.Release/` | Publishes CLI releases to `awid.dev/releases` (used by `.github/workflows/publish-release.yml`) |
| `Awid.Tests/` | Unit, protocol-abuse, end-to-end and PostgreSQL integration tests |
| `deploy/`, `Dockerfile` | Gateway stack: Caddy (TLS) → gateway → PostgreSQL, for production and staging |
| `deploy-vm/` | Host files of the AWID Deploy VM: services, firewall, backups, packaging |
| `docs/` | [protocol](docs/protocol.md), [architecture & threat model](docs/architecture.md), [deployment](docs/deployment.md), [staging without a domain](docs/staging.md), [release checklist](docs/release-checklist.md), [registry credentials runbook](docs/registry-operations.md) |

## Prerequisites

* .NET SDK 10.0.302+
* Node.js 24+ (dashboard only)
* PostgreSQL 16+ (accounts, tokens and dashboard only; the tunnel itself runs without it)

## Quick start: tunnels only, no database

```powershell
dotnet run --project Awid.Gateway --launch-profile http        # gateway on :5018 (anonymous tunnels allowed in Development)
dotnet run --project Awid.LocalServer --launch-profile http    # sample app on :5019
$env:AWID_GATEWAY = 'http://localhost:5018'                    # the CLI defaults to https://awid.dev
dotnet run --project Awid.Cli -- http 5019
```

```
Requesting temporary tunnel...

Tunnel status: online (temporary)

Forwarding:
http://k3x9q2m7ab1c.localhost:5018
    -> http://localhost:5019
```

Open that URL in Chrome, Edge or Firefox, or use curl; all three resolve `*.localhost` to your machine.

* The URL is local only. A public URL needs a deployed gateway (`docs/deployment.md`).
* Ctrl+C stops the tunnel.
* Without a login this is a temporary anonymous tunnel, which the Development settings enable. If the gateway restarts, the CLI reconnects with a new random URL. A logged-in tunnel keeps its subdomain across reconnects.

## Full local stack: accounts, dashboard, browser login

1. Get a PostgreSQL database. Either run `docker compose -f docker-compose.dev.yml up -d`, or use any local PostgreSQL with an empty database.
2. Give the gateway the connection string through user secrets, so it never lands in a file in the repo:

   ```powershell
   dotnet user-secrets --project Awid.Gateway set "ConnectionStrings:Awid" "Host=127.0.0.1;Port=5432;Database=mytunnel;Username=mytunnel;Password=<password>"
   ```

3. Start the gateway (it migrates the database on startup in Development) and the dashboard:

   ```powershell
   dotnet run --project Awid.Gateway --launch-profile http
   cd dashboard; npm install; npm run dev       # http://localhost:5173, proxies /api to the gateway
   ```

4. Register at http://localhost:5173, then sign in from the CLI:

   ```powershell
   $env:AWID_GATEWAY = 'http://localhost:5018'   # the local gateway instead of the https://awid.dev default
   dotnet run --project Awid.Cli -- login     # opens the browser; approve the code shown in the terminal
   dotnet run --project Awid.Cli -- http 5019
   ```

In the dashboard (`/dashboard`) you can see live tunnels, create and revoke access tokens, reserve subdomains in projects, and view usage and security activity. The same app serves the public landing page at `/` and the user documentation at `/docs`. The CLI's browser-login page stays at `/activate`, and the dashboard's old addresses (`/tokens`, `/tunnels`, ...) redirect under `/dashboard`.

## Installing the CLI

### Windows (no .NET needed)

Run this in PowerShell. Administrator rights are not needed:

```powershell
irm https://awid.dev/install.ps1 | iex
```

The installer:

1. Downloads the latest release from `awid.dev` over HTTPS, and only from there.
2. Checks the file against the SHA-256 checksum published with that release.
3. Installs `awid.exe` into `%LOCALAPPDATA%\AWID\bin`, if needed adding that folder to your user `PATH` (never twice).
4. Runs `awid --version` to confirm it works.

The command works immediately in that window and in new terminals. Terminals that were already open need restarting.

**Requirements**

* Windows 10 or 11, 64-bit (x64).
* Windows 11 on ARM runs the x64 build under emulation. 32-bit Windows is not supported.
* Windows PowerShell 5.1 (included in Windows) or PowerShell 7.
* The executable is self-contained, so no .NET runtime is needed.

### Quick start: no account needed

```powershell
awid http 5173
```

```
Requesting temporary tunnel...

Tunnel status: online (temporary)

Forwarding:
https://k3x9q2m7ab1c.<gateway domain>
    -> http://localhost:5173
```

* No login, dashboard or token is needed: the gateway gives you a random public URL.
* The URL is **temporary**. It stops working when you press Ctrl+C, when the connection drops, or when the gateway's time limit is reached (2 hours by default). The CLI then stops and says why.
* Running the command again gives a new URL.
* Anyone who has the URL can reach your local app while the tunnel runs.
* The gateway operator must enable this (`Gateway:AnonymousTunnels:Enabled`). Otherwise the CLI answers "This gateway requires an account".
* On a sslip.io-only staging gateway, random hostnames have no certificate. There, use an account and `--subdomain demo`. Staging with `awid.dev` has a wildcard certificate for them (see `docs/staging.md`).

### With an account: your own subdomain

```powershell
awid login                          # opens the browser; approve the code shown in the terminal
awid http 5173 --subdomain demo     # https://demo.<gateway domain>, if you reserved it or it is free
```

An account gives you:

* Stable subdomains of your choice. Reserve them in a dashboard project and nobody else can use them, even while you are offline. The URL survives reconnects and gateway restarts.
* No anonymous time limit.
* Higher request limits.
* Your live tunnels, usage and security activity in the dashboard, plus access tokens you can revoke.

Once logged in, `awid http 5173` uses your account with a random subdomain. Add `--anonymous` to open a temporary tunnel that does not use your stored credentials.

If your stored token was revoked or has expired, `awid http 5173` says so and falls back to a temporary tunnel. With `--token`, `AWID_TOKEN` or `--subdomain`, it never falls back.

* Your settings and the access token (DPAPI-encrypted) are stored in `%APPDATA%\AWID`.
* `awid status` checks the gateway and whether your token is still valid.
* `awid --help` lists all commands.

### Upgrade, a specific version, or uninstall

Running the install command again upgrades to the latest release. Stop any running `awid` first (Ctrl+C), because Windows does not allow replacing a running executable.

```powershell
# install a specific version
& ([scriptblock]::Create((irm https://awid.dev/install.ps1))) -Version 0.1.0

# uninstall: removes awid.exe and its PATH entry
awid logout                      # optional: removes the stored token first
& ([scriptblock]::Create((irm https://awid.dev/install.ps1))) -Uninstall
```

Uninstalling keeps `%APPDATA%\AWID` (settings and token). Delete that folder to remove them, and revoke the token in the dashboard.

You can also download `awid-<version>-win-x64.zip` yourself from `https://awid.dev/releases/v/<version>/`. Check it against the `.sha256` file next to it (`Get-FileHash <zip>`) and put `awid.exe` anywhere on your `PATH`.

### Your own gateway (advanced)

The CLI uses the AWID gateway at `https://awid.dev`; there is nothing to configure. Only if you or your team run your own gateway (see `docs/deployment.md`, or `docs/staging.md` for testing):

```powershell
awid config set gateway https://<your-gateway>     # saved in config.json
awid config                                        # shows the gateway in use and where it comes from
```

`AWID_GATEWAY` overrides the saved gateway for one terminal, and `--gateway <url>` for one command. For a gateway on your own machine, use `http://localhost:5018`; plain `http://` is only accepted for localhost.

### Linux and macOS

Release builds exist for Linux (x64, ARM64) and macOS (Intel, Apple Silicon). The installer checks the SHA-256 of the archive against the release's checksum, puts `awid` in `~/.local/bin` and adds that folder to your shell profile if needed:

```sh
curl -sSfL https://awid.dev/install.sh | sh
curl -sSfL https://awid.dev/install.sh | sh -s -- -v 0.1.4     # a specific version
curl -sSfL https://awid.dev/install.sh | sh -s -- --uninstall
```

Running the installer again upgrades to the latest release. You can also download `awid-<version>-<linux|osx>-<x64|arm64>.tar.gz` from `https://awid.dev/releases/v/<version>/`, check it against the `.sha256` file next to it, and put `awid` anywhere on your `PATH`.

### As a .NET tool, or from source

With the .NET 10 SDK installed you can run the CLI from source (`dotnet run --project Awid.Cli -- <command>`) or install it as a .NET tool from a local package:

```powershell
dotnet pack Awid.Cli -c Release -o ./nupkg
dotnet tool install --global Awid.Cli --add-source ./nupkg     # then: awid --help
```

Nothing is published to nuget.org. If both the .NET tool and an installed release are present, whichever folder comes first on `PATH` wins; the installers warn you about this.

### Releasing a new CLI version

The CLI has its own version, separate from the Gateway image and the Deploy package (`deploy-vm/package/VERSION`). A published release is immutable: a version is never reused, so changed CLI code needs a new version.

1. Set `<Version>` in `Awid.Cli/Awid.Cli.csproj` and the same value in `dashboard/src/cliVersion.ts` (the website's examples), add a `## <version>` entry to `CHANGELOG.md`, and merge to `main`. `Awid.Tests/Cli/ReleaseAlignmentTests` fails the build if these disagree.
2. Tag that commit on `main`, then push the tag:

   ```sh
   git tag v0.2.0
   git push origin v0.2.0
   ```

`.github/workflows/release.yml` then:

1. Checks that the tag is `v<major>.<minor>.<patch>[-<prerelease>]`, matches the project version, and is on `main`.
2. Runs the whole test suite on Linux against PostgreSQL 18, with the same real Caddy and ufw files as `ci.yml`, and fails on any skipped test that is not on the allow-list.
3. Builds a self-contained single-file executable for `win-x64`, `linux-x64`, `linux-arm64`, `osx-x64` and `osx-arm64` (the Windows job also runs the Windows tests), checking each (`--version` where it can run, the file format where it cannot).
4. Creates the private GitHub Release with ten files: `awid-<version>-win-x64.zip` and `awid-<version>-<rid>.tar.gz`, each with its `.sha256`.

When that run succeeds, `.github/workflows/publish-release.yml` (from `main`, with an OIDC sign-in to Azure) copies the release to `https://awid.dev/releases`, publishes `install.ps1` and `install.sh`, and moves `latest.json` last. See `docs/distribution.md`.

A tag with a suffix such as `v0.3.0-beta.1` becomes a pre-release, which the installers' "latest" ignores.

### CLI reference

```
awid http <port> [--subdomain <name>] [--https] [--gateway <url>] [--token <token>] [--timeout <seconds>]
awid http <port> --anonymous [--https] [--gateway <url>] [--timeout <seconds>]
awid login [--no-browser] | login --token <token> | login --paste
awid logout
awid status [--gateway <url>]          gateway health + whether the stored token is still valid
awid config | config set gateway <url>
awid version
awid update [--check | --version <version>]   update the CLI itself (verified; see docs/distribution.md, "Updating the CLI")
awid deploy list | status [<id>] | logs <id> [--tail <n>] | restart [<id>] | stop [<id>] | start [<id>] | delete <id>
awid deploy create --name <name> --image <registry>.azurecr.io/<your-user-id>/<app>@sha256:<digest>
awid deploy init [--name <name>] [--tech <name>] [--print] | push [--tag <tag>] | env list|set|remove | registry status | registry revoke
```

* Gateway resolution order: `--gateway`, `AWID_GATEWAY`, `config.json` (`awid config set gateway`), then `https://awid.dev`. `login`, `status` and `http` all resolve it the same way.
* Token resolution order: `--token`, `AWID_TOKEN` (for CI), then the stored credential (DPAPI-encrypted on Windows). No token at all, or `--anonymous`, requests a temporary anonymous tunnel.
* Exit codes: `0` stopped with Ctrl+C, `1` error, `2` usage, `3` rejected by the gateway or ended by it (a temporary tunnel expired, or the operator stopped it).
* The CLI refuses plain `http://` for any non-loopback gateway.
* `awid update` installs the newest stable release from `https://awid.dev/releases`, `--check` only reports, `--version <v>` installs that release (also an older one). It needs no
  account. Only the executable the installers put in place updates itself; a .NET tool install is updated with `dotnet tool update --global Awid.Cli`. The archive is verified
  (SHA-256 against the manifest and the published `.sha256`, size, contents) before anything is run or replaced, and the previous version is kept as `awid.old` (`awid.exe.old`).
  CLIs older than 0.2.0 have no `awid update`: run the installer once.
* `awid deploy` manages container deployments (AWID Deploy). `awid deploy --help` lists every option; the website documents it at `/docs/deploy`. The image must be pinned by digest and live under your own user ID in the platform registry. `awid deploy push` builds, pushes and deploys from `awid.toml`; `awid deploy stop` stops a deployment without deleting it (its configuration, environment variables and address are kept) and `awid deploy start` runs it again; `delete` removes it for good. The first push creates the deployment, later ones update the same one in place (a brief interruption; the previous version is restored if the new one cannot start or is not healthy within 45 seconds). `awid deploy push` uses a short-lived registry credential the platform issues; where it issues none (`awid deploy registry status` says so), it uses your own `docker login`.

## Gateway configuration

Settings are under `Gateway:` (environment variables use the form `Gateway__Name`).

| Setting | Default | Meaning |
|---|---|---|
| `PublicDomain` | `localhost` | Tunnels are served at `<subdomain>.<PublicDomain>` |
| `PublicScheme` / `PublicPort` | `http` / unset | Builds public URLs. Must be `https` in Production. |
| `AnonymousTunnels:Enabled` | `false` (`true` in Development) | Temporary tunnels without an account. Limits under `AnonymousTunnels:*`; see [Anonymous tunnels: limits and security](#anonymous-tunnels-limits-and-security). |
| `OperatorTokenSha256` | unset | SHA-256 of the operator token for `DELETE /api/operator/tunnels/{subdomain}` (stop abusive tunnels) |
| `AllowAnonymousTunnels` | `false` (`true` in Development) | Old development flag: a shared anonymous user that may choose subdomains. Startup fails if enabled outside Development. |
| `StaticTokens` | empty | `[{UserId, TokenSha256}]` for tests or a gateway without a database |
| `RegistrationTimeout` / `ResponseHeadersTimeout` | 10 s / 30 s | |
| `MaxRequestBodyBytes` / `MaxResponseBodyBytes` | 10 MiB / 100 MiB | |
| `MaxConcurrentRequestsPerTunnel` / `RequestsPerMinutePerTunnel` | 64 / 1200 | |
| `MaxTunnelsPerUser` | 5 | |
| `TunnelConnectionsPerMinutePerIp` / `AuthRequestsPerMinutePerIp` | 30 / 10 | |
| `ReservedSubdomains` | www, api, app, admin, … | Never assignable |
| `TrustedProxies` / `TrustedNetworks` | empty | Proxies whose `X-Forwarded-*` headers are honoured |
| `DashboardPath` | wwwroot | Built dashboard to serve |

Other settings:

* `ConnectionStrings:Awid` enables the control plane.
* `Database:MigrateOnStartup` is `true` in Development.
* `ControlPlane:*` covers session, token and device-code lifetimes, per-user limits and retention.

Gateway-host endpoints: `/health`, `/ready` (checks the database), `/tunnel`, `/api/*`, and the dashboard.

## Anonymous tunnels: limits and security

Anonymous tunnels are off unless the operator sets `Gateway:AnonymousTunnels:Enabled` (`ANONYMOUS_TUNNELS_ENABLED=true` in `deploy/.env`). When on, these defaults apply:

| Limit | Default |
|---|---|
| Concurrent anonymous tunnels per client network (IPv4 address or IPv6 /64) | 3 |
| Concurrent anonymous tunnels on the gateway | 200 |
| Anonymous tunnel registrations per client network per hour | 30 |
| Lifetime of one anonymous tunnel | 2 hours |
| Requests per minute / in flight, per anonymous tunnel | 300 / 16 (accounts: 1200 / 64) |
| A subdomain used anonymously cannot be claimed by anyone else for | 24 hours |

All of them are configurable; see `docs/deployment.md`.

What is guaranteed:

* **Names cannot be guessed or chosen.** Anonymous tunnels get a random 12-character subdomain from a cryptographic RNG (about 62 bits). They cannot ask for a name, so they can never take a subdomain that is reserved or in use.
* **No path into accounts.** An anonymous tunnel has a random per-connection identity, never a user id. It creates no account rows, appears in nobody's dashboard, records no usage, and cannot be stopped or listed through the account API. It also cannot pass the reserved-subdomain check.
* **A bad token is not quietly downgraded.** The gateway rejects a wrong or revoked token, and the CLI falls back to anonymous only for a stale stored login, saying so.
* **Client addresses come from the connection.** `X-Forwarded-For` is used only from `TrustedProxies`/`TrustedNetworks`, so a client cannot dodge the per-network limits by sending its own header.
* **Nothing internal is reachable through a tunnel.** Visitors of a tunnel host only ever reach the CLI. Tunnel hosts never fall through to `/api`, `/tunnel` or the dashboard, and the reserved names (`api`, `www`, ...) are never routed to tunnels.
* **The CLI only talks to your local port.** It forwards to `localhost:<port>`, rebuilding every request against that origin, so a tunnel cannot be used to reach other hosts or cloud metadata endpoints. The gateway itself never makes outbound requests for tunnels.
* **Cleanup is automatic.** Disconnects, expiry and gateway restarts remove tunnels at once, since the registry is in memory. There is nothing left behind in the database.
* **The operator can stop abuse.** `DELETE /api/operator/tunnels/{subdomain}?block=true` stops any tunnel, and `BlockedNetworks` refuses networks permanently.

What remains your risk as an operator (details in `docs/architecture.md`):

* Anyone can serve content, including phishing, under your domain for up to the lifetime limit.
* Per-network limits are shared by everyone behind one NAT, and attackers with many addresses get more tunnels.
* Runtime blocks and the subdomain quarantine are lost on restart.
* There is no content scanning or abuse-report form.

## Tests

```powershell
dotnet test Awid.slnx                         # PostgreSQL tests are skipped (reported as skipped)
$env:AWID_TEST_POSTGRES = "Host=127.0.0.1;Port=5432;Username=postgres;Password=..."
dotnet test Awid.slnx                         # runs everything; each test uses a throwaway database
cd dashboard; npm test; npm run build
```

If the gateway or CLI is running from Visual Studio, their `.exe` files are locked. Stop them, or build elsewhere with `dotnet test --artifacts-path <dir>`.

Continuous integration (`.github/workflows/ci.yml`) runs on every push and pull request to `main`:

* .NET build and tests on Linux (with a PostgreSQL 18 service, so no test is skipped) and on Windows.
* Dashboard `npm ci`, tests, production build and `npm audit`.
* A deployment check: builds the Docker images, validates the Compose file and Caddyfile, migrates an empty database and smoke-tests the gateway container.

Release builds of the CLI come from a separate workflow, `.github/workflows/release.yml`, which runs only for `v*` tags (see [Releasing a new CLI version](#releasing-a-new-cli-version)).
