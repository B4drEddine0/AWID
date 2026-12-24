# Changelog

Releases of the AWID CLI. Each version is published from a `v<version>` tag as `awid-<version>-win-x64.zip` and
`awid-<version>-<linux|osx>-<x64|arm64>.tar.gz`, each with its `.sha256` checksum (see "Releasing a new CLI version" in `README.md`).

**Versions.** This file covers the CLI only (tags `v<version>`). The AWID Deploy server package has its own version line
(`deploy-vm/package/VERSION`, tags `deploy-v<version>`, notes in `docs/deploy-packaging.md`); the gateway and dashboard are
identified by the Git commit they were built from; the tunnel protocol has its own integer version (currently 1). The latest
released CLI is **0.2.7**. **Unreleased** lists changes to the platform (gateway, Deploy API, runtime, dashboard) that are not
part of any CLI release.

## Unreleased

### AWID Deploy

* **Plan resource limits are enforced, never silently reduced.** A creation or an update that asks for more memory, CPU or disk than the
  account's plan allows is refused (HTTP 422, `PLAN_LIMIT_EXCEEDED`) with what was asked and what the plan allows, and nothing is created or
  changed. Before, the request was accepted and quietly capped to the plan. The same check applies to the dashboard, the CLI and direct API
  calls. `GET /api/deploy/limits` returns the plan's limits. Administrator grants with grandfathered limits keep them.
* **Start, restart and environment changes check the saved resources against the current plan.** After a downgrade, a deployment saved with
  more memory, CPU or disk than the plan now allows is not started, restarted or restarted with a new environment (HTTP 422,
  `PLAN_LIMIT_EXCEEDED`, `configuration: "saved"`), by its owner or by an administrator; nothing is changed or reduced. Before, a start quietly
  capped the resources and a restart ran them unchecked. Lower a running deployment's resources with an update, or upgrade. Deploy package 0.4.2.

* **Change the subdomain** of a deployment on its page, with an availability check. No rebuild and no restart; the old address keeps working for a while.
* **Build variables** in the dashboard: add, edit, delete, secrets, build status and log. With the source saved, a change builds and deploys a new image by itself.
* **Runtime variables**: import a `.env` file, values with several lines, empty values. After every change the new container is checked to have the saved values.

### Dashboard

* **Pricing** in the home page header, next to Docs: it scrolls to the plans, also from the docs and legal pages.
* **Buying a plan asks for confirmation in a dialog** that shows the plan, its price, the monthly billing and what it includes. The required
  acceptance of the Terms and Conditions and the Refund and cancellation policy is in the dialog (no longer a checkbox at the top of the page); nothing is
  requested until it is ticked, and the payment still happens in Paddle's checkout.

* **Home page: a three-minute video in the hero**, in place of the Tunnel and Deploy comparison table. It loads only when a visitor presses play.
* **Administration: activate and deactivate subscriptions.** Each user shows the plan, the subscription's state (active, past due, canceled, expired)
  and whether it is manual or managed by Paddle. Administrators activate Starter, Pro or Business, or deactivate after a confirmation, from the user
  list or the user page; it applies at once and is audited. Paddle subscriptions are never changed by these actions.
* The **notifications** panel opens beside the sidebar (a sheet under the top bar on phones) instead of inside it, where it
  was clipped and took the sidebar's colours. It has a heading, a close button and an empty state, and marks what is new.
* The **registry host and namespace are no longer shown.** The deployment's Configuration shows the image as
  `<name>@sha256:…`; the "Push your image" card shows only the command and the credential state; the create and update
  forms take `<name>@sha256:…` and add the platform's registry and the user's namespace themselves (a full reference still works).

## 0.2.7

Released 2026-12-24 (tag `v0.2.7`).

### Added

* **`awid deploy limits`** shows what your plan allows per deployment (memory, CPU, disk) and in all.

### Changed

* **`awid deploy push` and `awid deploy create` check awid.toml against your plan before anything is built, pushed or sent.** Above the plan,
  they stop and say what was asked and what the plan allows; the values are never reduced. A refusal by the platform is shown the same way.
  An account without AWID Deploy (Free, a payment due, a suspension) is told why before the build.
* `awid deploy init` writes 0.25 CPU for Java projects (was 0.5), which every paid plan allows, and its comments point to your plan's limits.

## 0.2.6

Released 2026-12-18 (tag `v0.2.6`). The first release published to package managers.

### Added

* **Package managers.** Scoop (`scoop bucket add awid https://github.com/B4drEddine0/AWID`, `scoop install awid`), Homebrew
  (`brew tap B4drEddine0/awid https://github.com/B4drEddine0/AWID`, `brew install B4drEddine0/awid/awid`), WinGet (`B4drEddine0.AWID`, once
  Microsoft has accepted it) and the .NET global tool (`dotnet tool install --global AWID`, needs .NET 10 or later). All install the same release files.

### Changed

* `awid update` recognises WinGet, Scoop and Homebrew installations and prints their update command instead of replacing their files.
* The .NET tool package is named `AWID` (it was `Awid.Cli`, never published) and runs on newer .NET versions too.
* The installers suggest `awid http` first: it needs no account.

## 0.2.5

Released 2026-12-17 (tag `v0.2.5`, commit `72abffc`), published to `https://awid.dev` by hand from the files of the GitHub
Release built by the Release workflow.

### Added

* **Tunnels without an account on awid.dev.** `awid http 3000` works right after installing: no login, a random HTTPS address, limits per network, two hours per tunnel.
  Accounts keep their own limits and reserved subdomains.
* **The platform's registry account is no longer shown.** Images are named `<name>@sha256:…`, the registry is `registry.awid.dev`.
  `awid deploy create --image <name>@sha256:…` is enough. Full references from before still work.
* **Build variables from the dashboard** are used by `awid deploy push`. Order: `--build-arg`, the dashboard, `awid.toml` `[build.args]`, the Dockerfile's default.
  The push says when one replaces another. Secrets are never sent back to your computer: the push reads them from your shell.
* **`awid deploy push --save-source`** saves the source (encrypted; what `.dockerignore` leaves in) so that the dashboard can build a new image when a build variable changes.

## 0.2.4

Released 2026-12-14 (tag `v0.2.4`, commit `d735ade`), published to `https://awid.dev` by hand from the files of the GitHub
Release built by the Release workflow.

### Added

* **`awid -v`** prints the version, exactly like `awid --version` and `awid version`.
* **`awid.toml` no longer needs `image`.** Without it, `awid deploy push` builds into the platform registry under your own
  namespace (`<registry>/<your-user-id>/<name>`), which it reads from the registry status it already fetches. A short
  `image = "other-name"` names only the repository. A full reference is still accepted and checked as before.
  `awid deploy init` no longer writes the registry host or a `YOUR_REGISTRY` placeholder; `--image` is still written as given.

## 0.2.3

Released 2026-12-11 (tag `v0.2.3`, commit `6e182c0`), published to `https://awid.dev` by hand from the files of the GitHub
Release built by the Release workflow.

### Fixed

* **Ctrl+C during `awid deploy list`, `status`, `create` and `delete` ends cleanly**, the way `awid deploy push` does since
  0.2.2, instead of an unhandled `TaskCanceledException` with its stack trace. All exit with status 1.
  * `list` and `status` only read: `Cancelled. Nothing was changed.`
  * `create` and `delete` say plainly when nothing was sent yet. Once the request has been sent they say that it may already
    have been sent (and may have succeeded), that it will not be sent again, and how to check (`awid deploy list`,
    `awid deploy status <id>`). Nothing is retried, created or deleted as part of the cancellation.

## 0.2.2

Released 2026-12-11 (tag `v0.2.2`, commit `c4e79d9`), published to `https://awid.dev` by hand from the files of the GitHub
Release built by the Release workflow.

### Fixed

* **Ctrl+C during `awid deploy push` ends cleanly.** Interrupting the build or the image upload printed "Stopping tunnel..."
  and then an unhandled `TaskCanceledException` with its stack trace. It now prints `Push cancelled. No deployment was created
  or changed.` and exits with status 1. The cleanup is unchanged: the temporary registry credential is revoked and its isolated
  Docker configuration directory is removed. Ctrl+C after the request to create the deployment has been sent says that the
  request may have succeeded and will not be sent again, and to check `awid deploy status` before pushing again.
* **"Stopping tunnel..."** is printed on the first Ctrl+C of `awid http` only.

Other commands are unchanged: Ctrl+C during `awid deploy list`, `status`, `create` or `delete` still ends the way it did in
0.2.1.

## 0.2.1

Released 2026-12-10.

### Fixed

* **The CLI no longer needs ICU (`libicu`).** On Linux systems without it (minimal containers, slim CI images) every command
  that touched culture-aware code, `awid login` among them, aborted with "Couldn't find a valid ICU package". The CLI now runs in
  .NET's invariant globalization mode. Nothing else changes: it already formatted and parsed numbers and dates with the invariant
  culture.

## 0.2.0

Released 2026-12-10 to `https://awid.dev` (built from commit `0f4d852`). It was published by hand while the release workflow
still pointed at the previous Azure subscription, so it has no Git tag and no GitHub Release; its archives, checksums and
manifest are under `https://awid.dev/releases/v/0.2.0/`.

The first CLI release with **AWID Deploy**. Tunnels, `awid login` and the tunnel protocol (version 1) are unchanged.

### Added

* **`awid deploy`**: manage container deployments on the AWID Deploy platform. `list`, `create`, `status`, `logs`,
  `restart`, `delete`, `init` and `push`; `awid deploy --help` lists every option.
* **`awid deploy push`** reads `awid.toml`, builds the image for linux/amd64, pushes it and deploys it: the first push
  creates the deployment, every later push updates the SAME deployment in place (same id, name and URL; a brief
  interruption, and the previous version is restored if the new one cannot be started). Environment variables
  are written once and never read back: an `awid.toml` with an `[env]` section replaces the deployment's whole set,
  one without leaves it as it is.
* **`awid deploy init`** recognises the project (Next.js, Node.js servers and NestJS, Vite, Create React App, Vue CLI, Angular, static sites,
  ASP.NET Core, Blazor, FastAPI, Flask, Django, Go, Spring Boot, Quarkus, Laravel, Symfony and Rails; other Java, PHP, Python and Ruby projects are recognised but have no generator) from its manifests, runs nothing from it, and creates
  `awid.toml`, a non-root `Dockerfile` and a `.dockerignore`. It only creates files, uses a Dockerfile you already have as it is, and
  never guesses between candidates (`--tech`). New configurations have no `[env]` section.
* **`awid deploy env list|set|remove`** manage runtime variables. Each is secret or plain (credential-looking and unrecognised names default to secret;
  `--secret` / `--plain`); secret values are never shown; values come from a hidden prompt, `--stdin`, `--from-env` or `--from-file`, never the
  command line. A save is one health-checked restart, rolled back with the previous variables if the new version is not healthy. Needs Deploy API with the environment API.
* **`awid.toml`**: `[build.args]` (build-time values such as `NEXT_PUBLIC_*`), `build_secrets` (BuildKit secrets), `dockerfile`. A push with an
  `[env]` section names the variables it would remove and needs a typed yes or `--allow-env-removal`.
* **Build-time variable names** (build arguments and build secrets) are reported with a push, names only, and shown in the dashboard apart from the runtime environment; the platform never receives a build-time value. Needs Deploy API with the build-variable column (additive migration).
* **`awid deploy restart`** replaces the container with a new one from the same image and settings.
* **`awid update`** updates the CLI itself from `https://awid.dev/releases`: `awid update` installs the newest stable release, `--check` only says whether
  one is available, `--version <v>` installs that release (also an older one). No account is needed. The archive must match the release manifest's SHA-256 and size AND the
  published `.sha256` file and contain exactly the executable; nothing downloaded runs before that. The new executable replaces the old one in the same folder by renaming (also
  while `awid` is running on Windows); the previous version is kept as `awid.old` / `awid.exe.old` and restored if the new one does not report the right version. A .NET tool
  install, a package manager's copy and a development build are told how to update instead. Earlier CLIs (0.1.x) update once more with the installer.
* **`awid deploy stop`** stops a deployment WITHOUT deleting it (it stops answering and uses no resources; its configuration, environment variables, address and history are kept) and **`awid deploy start`** runs it again from that configuration. Without an id, both use the deployment named in `awid.toml`. A stop or start whose answer was lost is never repeated; an older platform without them is said plainly. Needs the Deploy API with the stop/start endpoints.
* **`awid deploy domains list | add | verify | remove`:** serve a deployment at your own domain (`app.example.com`,
  `www.example.com` or `example.com`) as well as at its `https://<name>.awid.tech` address, which keeps working.
* **`awid deploy domains suspend | resume`:** choose which domains stay served after a downgrade.
* **`awid deploy registry status` / `revoke`**: the short-lived registry credential the platform issues for a push.
  Where the platform issues none, `awid deploy push` uses your own Docker login.
* Clear messages for a delete that is still pending, an update whose outcome is not yet known (the CLI waits and
  checks the deployment's status instead of sending the update twice) and a connection that drops.

### Compatibility

The CLI and the platform are versioned separately (the Gateway image and the Deploy package have their own numbers).

* `awid deploy` needs a gateway with the Deploy integration switched on. Updating an existing deployment in place (`push`) and `restart` need gateway 0.2.0 or later, which proxies those two routes.
* A failed update is rolled back automatically. With Deploy API and Runtime 0.2.1 or later this includes a new version that starts but does not answer its health path within 45 seconds; earlier platform versions only roll back a version that cannot be started.
* Release builds: Windows x64, Linux x64 and ARM64, macOS Intel and Apple Silicon. The tunnel protocol is unchanged (version 1).

### Note

The source of the CLI carried these commands under the version label 0.1.4 from 2026-11-18, but the published
0.1.4 release does not contain them. Published releases are never replaced, so the Deploy commands ship as 0.2.0.
`awid.dev/install.ps1` and `install.sh` install the latest release; re-running them upgrades an existing install.

## Unreleased

### Custom domains for AWID Deploy

* Ownership is proven with a TXT record `_awid-challenge.<domain>` holding a per-claim random token, checked by the
  platform; a subdomain points to AWID with a CNAME to `<name>.awid.tech`, an apex domain with an A record.
* HTTPS: a certificate is obtained per domain only after both checks pass; the domain is shown as HTTPS-ready only
  once a browser-trusted certificate is actually served.
* Plan allowance: Free 0, Starter 1, Pro 3, Business 10 custom domains; prices and resource limits are unchanged.
* The dashboard's deployment page has a Domains section with the exact DNS records, status and what to fix.
* A downgrade suspends the newest domains beyond the allowance, a lapsed plan suspends all of them (the deployment and its
  AWID address are not affected), and an upgrade or renewal resumes what the plan suspended; records are never deleted.
* A domain whose ownership TXT record disappears is taken off its deployment a day after it is first found missing and
  released after three; resolver failures never count.
* Requests to custom domains are logged without paths, query strings, headers, client addresses or TLS details, exactly
  like `<name>.awid.tech` (which now also drops client addresses and response headers).
* Off by default on the platform (`Deploy:CustomDomains:Enabled`); see `docs/custom-domains.md`.

### Plans, pricing and billing (Paddle sandbox)

These ship with the gateway and the dashboard, not with the CLI; the CLI is unchanged. Online payment runs against the
**Paddle sandbox only**: no real payment can be taken, and a production gateway refuses any Paddle setting.

* **Prices in US dollars:** Free $0, Starter $5, Pro $15 and Business $29 a month. Paid plans stay "coming soon" until an
  administrator offers them.
* **Plans sized for students and small budgets**, with two limits the platform enforces independently: **running
  deployments** (Free 1, Starter 1, Pro 2, Business 3) and **saved projects**, running or stopped (2, 3, 5, 10). A
  stopped deployment frees its running slot but keeps its saved one; nothing is ever stopped or deleted to make room.
  Per deployment: 256 MB / 0.1 vCPU / 512 MB disk on Free, 512 MB / 0.25 vCPU / 1 GB on Starter and Pro, 512 MB /
  0.5 vCPU / 2 GB on Business. A downgrade only limits new creations and starts. Subscriptions from before plans
  existed (marked once by a migration) keep their earlier limits until they end or are replaced; ordinary grants and
  paid plans get the new ones. Beta users are unchanged.
* **Global capacity stays separate from the plans:** plan numbers are ceilings, not reserved hardware; the platform
  refuses a new deployment or a start when the servers are full and never touches what already runs. A revised
  capacity proposal for the Deploy VM is in `docs/deploy-operations.md`.
* **Approximate amounts in Moroccan dirhams** on the pricing and billing pages, labelled as approximate, with the
  rate's source and date (a configurable fixed rate when no recent rate is known). Plans are never charged in MAD.
* **Paddle sandbox checkout:** a first paid plan opens Paddle's checkout on `/dashboard/checkout`, for a transaction the
  gateway created; card details are entered only in Paddle's frame. A plan becomes active only from Paddle's verified
  event, never from the browser's redirect; the billing page waits for that confirmation.
* **Webhooks:** `POST /api/billing/webhooks/paddle` verifies `Paddle-Signature` on the raw body, records each event
  once (a redelivery changes nothing), applies events received out of order safely, and refuses payments in another
  currency, at another price or plan, or for another customer.
* **Subscription lifecycle:** upgrades change the existing subscription (charged and applied only when the payment
  succeeds), downgrades take effect at the next renewal, Free stops the renewal at the end of the paid period, failed
  renewals keep access until the period ends, and full refunds or chargebacks end access. A replaced checkout that is
  paid late never runs as a second subscription.
* **Entitlements:** the active subscription decides the AWID Deploy limits; when several apply, the highest plan wins.
  A missed webhook is caught by a periodic reconciliation with Paddle.
* **Administration:** a billing log of every payment event, with the problems that need an administrator (marked
  resolved with a reason, audited).
* Two gateway database migrations: `ChargeInUsd` and `AddPaymentProviderEvents`.
* Setup and a local end-to-end test: [`docs/paddle-sandbox.md`](docs/paddle-sandbox.md); plans and rules:
  [`docs/pricing-and-billing.md`](docs/pricing-and-billing.md).

### Website and dashboard

These ship with the gateway, not with the CLI; the CLI is unchanged.

* A public landing page at `/` and user documentation at `/docs`: installation, login, tunnels, temporary
  tunnels, subdomains and projects, access tokens and CI, configuration, troubleshooting, security, and limits.
* The dashboard moved to `/dashboard`. Old addresses such as `/tokens` redirect there; `/activate` (browser
  login for `awid login`), `/login` and `/register` keep their paths.
* A redesigned dashboard: responsive navigation with a phone menu, inline confirmations instead of browser
  dialogs, the access token behind each tunnel, light, dark and system themes, and self-hosted fonts.
* The Tunnels page stops refreshing while the browser tab is hidden.
* The landing page is an interactive 3D demo (three.js, loaded after the page): type `awid http 3000` on a
  simulated laptop and open the address from a visitor's phone. It is a simulation; nothing connects to the
  visitor's machine. A scroll-through of five commands (install to CI) follows.
* One theme for the whole site: plum and apricot, Space Grotesk and IBM Plex Mono (both OFL, self-hosted),
  dark and warm-light variants.
* The sign-in page links to password reset ("Forgot password?"). Reset and email verification send email only when the
  gateway's operator has enabled email delivery (`docs/deployment.md`).
* Favicons for all platforms, a social preview image, a description, `robots.txt` and `sitemap.xml`.

## 0.1.4

Tagged 2026-11-06.

### Fixed

* **`install.sh`:** on an upgrade, and when `$SHELL` is generic, the `PATH` entry is written to the preferred shell startup file.

## 0.1.3

Tagged 2026-11-06.

### Fixed

* **`install.sh`:** the shell `PATH` is configured automatically.

## 0.1.2

Tagged 2026-11-06.

### Added

* **Cross-platform CLI distribution.** Release builds for Linux (x64, ARM64) and macOS (Intel, Apple Silicon) besides Windows, a
  new `install.sh` for them, and release publishing through Azure Blob Storage (`https://awid.dev/releases`); see `docs/distribution.md`.

### Fixed

* A stopped tunnel is unregistered before the gateway responds.

## 0.1.1

### Changed

* **The CLI now uses the AWID gateway at `https://awid.dev` by default.** Before, it fell back to a local
  development gateway at `http://localhost:5018`. New users can run `awid login` or `awid http 3000` without
  configuring a gateway first. Without logging in, `awid http` gets a temporary tunnel with a random name;
  run `awid login` first for a subdomain of your choice.

The gateway is chosen in this order, the same way for `awid login`, `awid status` and `awid http`:

1. `--gateway <url>`
2. `AWID_GATEWAY` (the older `MYTUNNEL_GATEWAY` still works; `AWID_GATEWAY` wins when both are set)
3. The gateway saved with `awid config set gateway <url>`
4. `https://awid.dev`

`awid config` shows which gateway is in use and where it comes from.

### Upgrading

* **A gateway saved with `awid config set gateway`, or set through `AWID_GATEWAY`, keeps working unchanged.**
* **Local development:** if you ran a local gateway and relied on the old default, point the CLI at it explicitly:

  ```powershell
  $env:AWID_GATEWAY = 'http://localhost:5018'          # this terminal only
  awid config set gateway http://localhost:5018        # saved
  awid http 5019 --gateway http://localhost:5018       # one command
  ```

  Plain `http://` is still accepted only for localhost and other loopback addresses.

No gateway, protocol or tunnel behaviour changed in this release.

## 0.1.0

First release of the Windows x64 CLI (`awid.exe`) and its installer, `install.ps1`.
