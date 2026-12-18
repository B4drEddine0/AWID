# AWID

[![CI](https://github.com/B4drEddine0/AWID/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/B4drEddine0/AWID/actions/workflows/ci.yml)
[![License: Apache-2.0](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)

**AWID is an open-source developer platform with two products that share one account, one dashboard and one command-line tool.**

* **AWID Tunnel** exposes a local HTTP application through a public URL without opening inbound ports. The `awid` CLI opens an outbound WebSocket to the gateway, and the gateway routes requests for `https://<subdomain>.<your-domain>` through that connection to `localhost:<port>`.
* **AWID Deploy** runs a container image as a *deployment* with its own address (`https://<name>.awid.tech` on the maintainer's instance), managed from the CLI and the dashboard.

The whole platform is in this repository: the gateway and control plane (ASP.NET Core), the Deploy API and runtime manager, the CLI, the web dashboard, the deployment files and the tests.

## Features

**Tunnels**

* Requests are multiplexed over one WebSocket with per-stream flow control and bounded buffers ([protocol](docs/protocol.md)). The gateway never opens a connection to your machine, and the CLI only talks to the local port you gave it.
* Stable subdomains reserved in projects, access tokens for CI, browser login for the CLI (device-code flow), and usage and security activity per account.
* Temporary anonymous tunnels, **off unless the operator enables them**, with per-network limits ([limits and security](#anonymous-tunnels-limits-and-security)).

**AWID Deploy**

* `awid deploy init` recognises a project (Next.js, Node.js, Vite, Angular, ASP.NET Core, FastAPI, Flask, Django, Go, Spring Boot, Laravel, Rails and others) and writes `awid.toml`, a non-root `Dockerfile` and a `.dockerignore`; `awid deploy push` builds, pushes and deploys.
* Updates replace the same deployment in place and roll back automatically if the new version does not start or does not answer its health path. Environment variables are secret or plain, encrypted at rest, and never read back. Logs, stop, start, restart and delete.
* Requires an **active Starter, Pro or Business plan**: the Free plan covers tunnels and the dashboard only. Without an active paid plan (including a renewal whose payment failed) nothing can be created, started or changed, and running deployments are stopped, never deleted, after a 72-hour grace period (`Deploy:Eligibility`).
* Plans with enforced limits, an administration dashboard for operators, and **custom domains** (an extra host name for a deployment; on at `awid.dev` since 2026-12-11, off by default on a self-hosted platform, see [docs/custom-domains.md](docs/custom-domains.md)).

**Accounts, billing and administration**

* Server-side sessions, hashed access tokens, optional email verification and password reset, optional Cloudflare Turnstile on browser login.
* Free, Starter, Pro and Business plans and online payment through Paddle, **in Paddle's sandbox only** ([docs/paddle-sandbox.md](docs/paddle-sandbox.md), [docs/pricing-and-billing.md](docs/pricing-and-billing.md)); live support exists but is not enabled ([docs/paddle-live.md](docs/paddle-live.md)).
* Public Terms, Privacy, Refund and cancellation and Contact pages, with an unchecked acceptance box before a first purchase; not final until the operator's details are supplied ([docs/legal-pages.md](docs/legal-pages.md)).

## Project status

> **The hosted service (intended offering).** AWID is meant to be used as a hosted service at `awid.dev`, run by its maintainer: AWID Tunnel free during the public preview, and AWID Deploy on the paid plans (Starter, Pro, Business). That is the product the website and the documentation describe. It is a description of the offering, **not a statement that the service is up**: its availability is not monitored or verified by this repository.

> **Status (2026-12-10):** early stage, run by its maintainer. What is deployed and verified:
>
> * **Live, availability not guaranteed:** `awid.dev` (website, dashboard, API, tunnels on `*.awid.dev`, and the installers and CLI releases) on the setup in [`docs/staging.md`](docs/staging.md), and AWID Deploy (`*.awid.tech`) on a separate VM with limited capacity ([`docs/deploy-operations.md`](docs/deploy-operations.md)). Both run on small Azure VMs operated by one person; everything in this repository also works against a gateway you run yourself.
> * **On at `awid.dev`:** registration with email verification and Cloudflare Turnstile, browser login for the CLI, tunnels, the dashboard, and AWID Deploy for accounts with an active paid plan (running deployments are stopped, never deleted, 72 hours after a renewal payment fails). The public Terms, Privacy, Refund and cancellation and Contact pages are published but **not final** until the operator's details are supplied ([`docs/legal-pages.md`](docs/legal-pages.md)).
> * **Not sold yet:** paid plans. No payment can be taken at `awid.dev`; Paddle was verified in its sandbox only, and live mode stays off until the operator's business details are approved ([`docs/paddle-live.md`](docs/paddle-live.md)). Until then a paid plan can only be granted by an administrator (audited, with an end date).
> * **On at `awid.dev` since 2026-12-10:** self-service `awid deploy push` with the platform-managed container registry. Each push gets a short-lived credential confined to the user's own namespace, revoked when the push ends ([`docs/registry-operations.md`](docs/registry-operations.md)). Verified end to end on the hosted platform: build, push, first deployment, update in place, refusals of other namespaces and registries, and an interrupted push.
> * **On at `awid.dev` since 2026-12-11:** custom domains for deployments on a paid plan (1, 3 or 10). Ownership checks, refusals and removal were verified on the hosted platform; a certificate from Let's Encrypt for a real customer domain is verified in CI against Let's Encrypt's test CA and awaits its first production use ([`docs/custom-domains.md`](docs/custom-domains.md)).
> * **Planned, not started:** deploying images from other registries (Docker Hub, GHCR and others).
>
> See [`docs/release-checklist.md`](docs/release-checklist.md). The latest CLI release is **0.2.5**, installed from `https://awid.dev`; see the [changelog](CHANGELOG.md).
>
> **Versions.** Each part of AWID has its own version line, and the numbers are not meant to match: the **CLI** (`Awid.Cli/Awid.Cli.csproj`, tags `vX.Y.Z`, [changelog](CHANGELOG.md)); the **AWID Deploy server package** (`deploy-vm/package/VERSION`, tags `deploy-vX.Y.Z`, [notes](docs/deploy-packaging.md)); the **gateway and dashboard**, identified by the Git commit they were built from; and the **tunnel protocol**, an integer (currently 1) that the CLI and the gateway check when a tunnel connects.

> **Coming from MyTunnel?** AWID is the new name of MyTunnel. Your settings, sign-in and `MYTUNNEL_*` variables keep working; see [`docs/migrating-from-mytunnel.md`](docs/migrating-from-mytunnel.md).

## Architecture at a glance

```
 awid CLI ──── WebSocket (/tunnel) ───┐
 visitors ──── https://<name>.<domain>┼──▶  Gateway  (ASP.NET Core, one process)
 browser  ──── dashboard and /api ────┘     ├─ tunnel registry and Host-based routing
                                            ├─ control plane: accounts, tokens, projects, usage, billing  ──▶ PostgreSQL
                                            └─ /api/deploy/*  (proxy, service token) ─────────┐
                                                                                              ▼
                                         AWID Deploy VM (separate machine, never the gateway's)
                                            Caddy (TLS, routes) ◀── Runtime Manager ──▶ Docker (one container per deployment)
                                                                          ▲  Unix socket
                                                      Deploy API ─────────┘ ──▶ PostgreSQL (deployments, encrypted env)
```

The control plane runs inside the gateway process (a modular monolith), so a revoked token disconnects its tunnels immediately and there is no broker to operate. AWID Deploy runs on a separate machine so that user workloads never share a process, container or failure domain with the tunnel gateway. Details, trust boundaries and the threat model are in [docs/architecture.md](docs/architecture.md).

## Technology stack

| Area | Technology |
|---|---|
| Gateway, control plane, Deploy API, runtime manager, CLI | .NET 10, ASP.NET Core, WebSockets |
| Persistence | PostgreSQL with Entity Framework Core (Npgsql); CI runs PostgreSQL 18 |
| Dashboard and website | React, TypeScript, Vite; tests with Vitest |
| Edge and TLS | Caddy 2 (automatic HTTPS, wildcard certificates by DNS challenge on Cloudflare) |
| Containers | Docker and Docker Compose; tenant containers run under Docker on the Deploy VM |
| Payments (sandbox only) | Paddle |
| Optional services | Azure Communication Services (email), Azure Container Registry (managed registry), Cloudflare Turnstile |
| Tests and CI | xUnit, Vitest, GitHub Actions |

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
| `install.ps1`, `install.sh` | The CLI installers served from `awid.dev` (see [Installing the CLI](#installing-the-cli)) |
| `.claude/skills/awid-infrastructure-setup/` | A Claude skill for setting up and running AWID's own infrastructure on Azure: discovery, a costed plan, approval-gated provisioning, host setup, DNS/TLS, backups, verification and migration (see [Infrastructure with Claude](docs/README.md#infrastructure-with-claude)) |
| `.claude/skills/impeccable/`, `.impeccable/` | Vendored third-party design guidance used with AI coding tools while building the UI. Not part of the product; Apache 2.0, see `NOTICE` |
| `docs/` | [protocol](docs/protocol.md), [architecture & threat model](docs/architecture.md), [deployment](docs/deployment.md), [staging without a domain](docs/staging.md), [release checklist](docs/release-checklist.md), [registry credentials runbook](docs/registry-operations.md) |

## Prerequisites

* .NET SDK 10.0.302+
* Node.js 24+ (dashboard only)
* PostgreSQL for accounts, tokens, billing and the dashboard (the tunnel itself runs without it); the tests and `docker-compose.dev.yml` use PostgreSQL 18
* Docker (optional): the development database, the container tests and the deployment checks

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

5. **Verify your email address, locally.** Creating an access token and reserving a subdomain need a verified email address, and a Development gateway sends no email (it only logs the recipient and subject, never the link). So the dashboard answers "Please verify your email address" until you mark your own account as verified in the development database:

   ```powershell
   docker compose -f docker-compose.dev.yml exec -e PGPASSWORD=mytunnel-dev postgres psql -h 127.0.0.1 -U mytunnel -d mytunnel -c "update users set email_verified_at = now() where email = 'you@example.com';"
   ```

   Use the address you registered with; the credentials are those of the development container. On a real deployment users verify through the emailed link instead ([email delivery](docs/deployment.md#email-optional)).

In the dashboard (`/dashboard`) you can see live tunnels, create and revoke access tokens, reserve subdomains in projects, and view usage and security activity. The same app serves the public landing page at `/` and the user documentation at `/docs`. The CLI's browser-login page stays at `/activate`, and the dashboard's old addresses (`/tokens`, `/tunnels`, ...) redirect under `/dashboard`.

## Database setup and migrations

The tunnel itself needs no database. Accounts, tokens, projects, usage and billing live in PostgreSQL, through EF Core migrations in `Awid.ControlPlane/Data/Migrations`.

* **Local development:** start the development database with `docker compose -f docker-compose.dev.yml up -d` (PostgreSQL 18 on `127.0.0.1:5432`, development credentials only), set the connection string with `dotnet user-secrets` as shown above, and run the gateway in Development: it applies pending migrations on startup (`Database:MigrateOnStartup` is `true` in Development).
* **Production:** migrations are an explicit step and `Database__MigrateOnStartup` stays `false`. The Docker image has a `migrations` target that builds a self-contained, idempotent migration bundle; the Compose stack runs it with `docker compose -f deploy/docker-compose.yml run --rm migrate` (see [docs/deployment.md](docs/deployment.md), "Build, migrate, start"). Back up the database before a release that carries a migration.
* **AWID Deploy** has its own PostgreSQL database on the Deploy VM, separate from the gateway's. The Deploy API applies its own migrations (`Awid.Deploy/Data/Migrations`) when it starts.

## Dashboard development

The dashboard, the public website at `/` and the user documentation at `/docs` are one React + TypeScript app in `dashboard/`.

```powershell
cd dashboard
npm ci
npm run dev       # http://localhost:5173, proxies /api to the gateway (AWID_GATEWAY, default http://localhost:5018)
npm test          # Vitest
npm run build     # type-check (tsc -b) and production build into dashboard/dist
```

In production the Docker image builds the dashboard and the gateway serves it (`DashboardPath`, default `wwwroot`).

## Installing the CLI

The installers and the CLI releases are served from `awid.dev`, which the maintainer runs and which may be unavailable. If it is, build the CLI from source ([As a .NET tool, or from source](#as-a-net-tool-or-from-source)) and point it at your own gateway.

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

### With a package manager

The package managers install the same release files as the installers, checked against the same SHA-256 checksums, and update and remove AWID themselves:

```sh
# Scoop (Windows)
scoop bucket add awid https://github.com/B4drEddine0/AWID
scoop install awid                # update: scoop update awid    remove: scoop uninstall awid

# Homebrew (macOS Intel/Apple Silicon, Linux x64/ARM64)
brew tap B4drEddine0/awid https://github.com/B4drEddine0/AWID
brew install B4drEddine0/awid/awid   # update: brew update && brew upgrade awid    remove: brew uninstall awid

# .NET tool (any OS with the .NET 10 runtime or later)
dotnet tool install --global AWID    # update: dotnet tool update --global AWID    remove: dotnet tool uninstall --global AWID
```

`bucket/awid.json` and `Formula/awid.rb` are generated from each release (`packaging/update-manifests.sh`, see `docs/distribution.md`).

### As a .NET tool, or from source

With the .NET 10 SDK installed you can run the CLI from source (`dotnet run --project Awid.Cli -- <command>`) or install it as a .NET tool from a local package:

```powershell
dotnet pack Awid.Cli -c Release -o ./nupkg
dotnet tool install --global AWID --add-source ./nupkg     # then: awid --help
```

The package is named `AWID` and needs the .NET 10 runtime or later. If both the .NET tool and an installed release are present, whichever folder comes first on `PATH` wins; the installers warn you about this.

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
awid version | --version | -v
awid update [--check | --version <version>]   update the CLI itself (verified; see docs/distribution.md, "Updating the CLI")
awid deploy list | status [<id>] | logs <id> [--tail <n>] | restart [<id>] | stop [<id>] | start [<id>] | delete <id>
awid deploy create --name <name> --image <app>@sha256:<digest>
awid deploy init [--name <name>] [--tech <name>] [--print] | push [--tag <tag>] | env list|set|remove | registry status | registry revoke
```

* Gateway resolution order: `--gateway`, `AWID_GATEWAY`, `config.json` (`awid config set gateway`), then `https://awid.dev`. `login`, `status` and `http` all resolve it the same way.
* Token resolution order: `--token`, `AWID_TOKEN` (for CI), then the stored credential (DPAPI-encrypted on Windows). No token at all, or `--anonymous`, requests a temporary anonymous tunnel.
* Exit codes: `0` stopped with Ctrl+C, `1` error, `2` usage, `3` rejected by the gateway or ended by it (a temporary tunnel expired, or the operator stopped it).
* The CLI refuses plain `http://` for any non-loopback gateway.
* `awid update` installs the newest stable release from `https://awid.dev/releases`, `--check` only reports, `--version <v>` installs that release (also an older one). It needs no
  account. Only the executable the installers put in place updates itself; a .NET tool install is updated with `dotnet tool update --global AWID`, and Scoop, Homebrew and WinGet installs with their own update command. The archive is verified
  (SHA-256 against the manifest and the published `.sha256`, size, contents) before anything is run or replaced, and the previous version is kept as `awid.old` (`awid.exe.old`).
  CLIs older than 0.2.0 have no `awid update`: run the installer once.
* `awid deploy` manages container deployments (AWID Deploy). `awid deploy --help` lists every option; the website documents it at `/docs/deploy`. The image must be pinned by digest and live under your own user ID in the platform registry. `awid deploy push` builds, pushes and deploys from `awid.toml`; `awid deploy stop` stops a deployment without deleting it (its configuration, environment variables and address are kept) and `awid deploy start` runs it again; `delete` removes it for good. The first push creates the deployment, later ones update the same one in place (a brief interruption; the previous version is restored if the new one cannot start or is not healthy within 45 seconds). `awid deploy push` uses a short-lived registry credential the platform issues; where it issues none (`awid deploy registry status` says so), it uses your own `docker login`.

## AWID Deploy from the CLI

AWID Deploy needs a gateway with the Deploy integration switched on, and an account on it. Whether the maintainer's instance accepts new deployments depends on its current capacity and plans; see [Project status](#project-status). The commands below are the ones `awid deploy --help` lists:

```powershell
awid login
awid deploy init                 # detects the project; writes awid.toml, Dockerfile and .dockerignore (only creates files)
awid deploy push                 # builds for linux/amd64, pushes the image and creates or updates the deployment
awid deploy list
awid deploy status
awid deploy logs <id> --tail 100
awid deploy env set NAME         # runtime variables; values come from a hidden prompt, --stdin, --from-env or --from-file
awid deploy stop                 # keeps the configuration, address and history; `start` runs it again
awid deploy domains add app.example.com   # custom domains: only where an operator has enabled them
```

Use [`docs/deployment.md`](docs/deployment.md) and [`docs/deploy-operations.md`](docs/deploy-operations.md) to run the platform yourself. The Deploy VM setup is in [`docs/deploy-vm-setup.md`](docs/deploy-vm-setup.md).

## Docker

```powershell
docker build -t awid-gateway .                              # gateway, control-plane API and dashboard in one image
docker build --target migrations -t awid-migrate .          # the one-shot migration bundle
docker compose -f docker-compose.dev.yml up -d              # local PostgreSQL only, for development
docker compose -f deploy/docker-compose.yml --profile tools config --quiet   # validate the production stack file (needs the variables of deploy/.env.example)
```

The production stack (Caddy for TLS, the gateway, PostgreSQL and the migration job) is `deploy/docker-compose.yml`; [`docs/deployment.md`](docs/deployment.md) describes it, and [`docs/staging.md`](docs/staging.md) shows a staging setup without a domain. That stack is built and smoke-tested in CI but has **not** been verified on a real host with DNS and TLS.

## Gateway configuration

The complete reference, including the Deploy API, the runtime manager and the Compose variables, is [docs/configuration.md](docs/configuration.md).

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

## Tests and continuous integration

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

## Documentation

The [documentation index](docs/README.md) lists every document and separates the guides from the dated reports and design records.

| Document | What it covers |
|---|---|
| [docs/architecture.md](docs/architecture.md) | System overview, components, data flows, trust boundaries, threat model, known limitations |
| [docs/development.md](docs/development.md) | Setting up a development machine, building, testing, troubleshooting |
| [docs/configuration.md](docs/configuration.md) | Settings and environment variables of the gateway, Deploy API and runtime manager |
| [docs/deployment.md](docs/deployment.md) | Running the gateway stack; what is verified and what is only documented |
| [docs/deploy-vm-setup.md](docs/deploy-vm-setup.md), [docs/deploy-operations.md](docs/deploy-operations.md) | Provisioning and operating the AWID Deploy VM |
| [.claude/skills/awid-infrastructure-setup](.claude/skills/awid-infrastructure-setup/SKILL.md) | A Claude skill that walks through provisioning, configuring, verifying, backing up and migrating the infrastructure, with a plan and your approval before anything is created |
| [docs/protocol.md](docs/protocol.md) | The tunnel wire protocol |
| [docs/custom-domains.md](docs/custom-domains.md), [docs/pricing-and-billing.md](docs/pricing-and-billing.md), [docs/paddle-sandbox.md](docs/paddle-sandbox.md), [docs/admin-dashboard.md](docs/admin-dashboard.md) | Product areas |

## Security

Report vulnerabilities privately as described in [SECURITY.md](SECURITY.md); never in a public issue. The security model and its known limitations are in [docs/architecture.md](docs/architecture.md).

## Contributing

Contributions are welcome; read [CONTRIBUTING.md](CONTRIBUTING.md) first. Everyone taking part follows the [Code of Conduct](CODE_OF_CONDUCT.md). Open an issue to agree on larger changes before writing code.

## Roadmap

What the repository's records say is open, in no particular order and without dates:

* Verify the production stack on a real host with DNS and TLS, and publish a CLI release that contains AWID Deploy (0.2.0).
* Enable and verify, with real use, what is implemented but off by default: email delivery, the managed registry and custom domains (each has prerequisites in its document). On `awid.dev` all three are on.
* Move online payment from Paddle's sandbox to production, which needs a separate, deliberate step and is not done.
* Deploy images from registries other than the platform's own (planned, not started).

## Maintainer, license and third-party notices

AWID is owned and maintained by **Badr Eddine Massaalkhayr** ([B4drEddine0](https://github.com/B4drEddine0) on GitHub). The source is at
[github.com/B4drEddine0/AWID](https://github.com/B4drEddine0/AWID).

AWID is licensed under the [Apache License 2.0](LICENSE); see also [`NOTICE`](NOTICE). Third-party components keep their own licenses and are listed in
`NOTICE`: the Impeccable design-skill instructions in `.claude/skills/impeccable/` (Apache 2.0, see that folder's `LICENSE`, `NOTICE.md` and `PROVENANCE.md`)
and the self-hosted fonts in `dashboard/src/assets/fonts/` (SIL Open Font License 1.1, see `OFL.txt`).
