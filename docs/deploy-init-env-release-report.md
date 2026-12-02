# Release report: `awid deploy init`, environment variables and build-time variables

> **Dated report.** A snapshot taken when `awid deploy init` and environment variables were implemented. Statements such as "nothing is committed" describe that moment; for what shipped see the [changelog](../CHANGELOG.md).

Status: implemented and verified **locally**. Nothing is committed, pushed, tagged, released or deployed; no Azure resource, VM or production database was touched. The real-platform acceptance test
is yours: see [deploy-init-env-manual-test.md](deploy-init-env-manual-test.md).

## 1. What was built

### `awid deploy init` (CLI)
Recognises the project from its manifests (it runs nothing from the project), says what it found and why, and **creates** `awid.toml`, a `Dockerfile` and a `.dockerignore`. It never overwrites a file, uses
an existing Dockerfile as it is, creates nothing when it cannot tell two technologies apart (`--tech` decides), and writes no `[env]` section. Options: `--name`, `--image`, `--tech`, `--print`, `--regenerate`
(only replaces an unedited generated file), `--toml-only`. With a login it fills `image` from the new `GET /api/deploy/registry`; without one it writes a placeholder and says so.

### Supported technologies (each generated image was built and started under the Runtime's restrictions)

| Technology | Generated image | Health path | Notes |
|---|---|---|---|
| Next.js | standalone or `next start`, `USER node` | `/` or a found route | `NEXT_PUBLIC_*` become `ARG`s |
| Node servers (Express, Fastify, Koa, NestJS), plain Node | build stage + production deps, `USER node` | found route or `/health` | npm, pnpm, yarn classic/berry; Node 20, 22, 24 |
| Vite, Create React App, Vue CLI, Angular, static | non-root nginx on 8080, SPA routing | `/` | |
| ASP.NET Core 8, 9, 10; Blazor server and WebAssembly | `dotnet publish`, `USER $APP_UID` | found route / `/health` | WebAssembly served by nginx |
| FastAPI, Flask, Django | venv build stage, slim runtime, uvicorn / gunicorn, `USER 10001` | found route (FastAPI: `/openapi.json`) | `requirements.txt` or PEP 621 `pyproject.toml` |
| Go | static binary, distroless `nonroot` | found route | CGO disabled |
| Spring Boot, Quarkus (Maven or Gradle) | JDK build, JRE runtime, `USER 10001`, container-aware heap | `/actuator/health`, `/q/health` or found | declares 512 MB, 0.5 CPU |
| Laravel, Symfony | composer build stage; Apache as `www-data` on 8080 | `/up` or found | needs `APP_KEY` / `APP_SECRET` at run time |
| Ruby on Rails | bundler deployment build, assets precompiled, `USER 10001` | `/up` | needs `SECRET_KEY_BASE`; migrations are not run |

Recognised but **not generated** (an explanation, and a custom Dockerfile is used as it is): Nuxt, SvelteKit, Astro, Remix, Angular server rendering, and Java, PHP, Python or Ruby projects without one of the frameworks above.

### Runtime environment variables
* Deploy API: `GET` / `POST /api/deploy/deployments/{id}/env`. Every variable is secret or plain; a secret's value is never returned by anything. One save is **one** update through the existing machinery: one recorded
  transition, one health-checked replacement, previous container **and previous variables** restored on failure; two concurrent saves cannot overwrite each other (compare-and-swap under the row lock).
* CLI: `awid deploy env list|set|remove` (hidden prompt, `--stdin`, `--from-env`, `--from-file`, `--secret` / `--plain`, `--yes`). `awid.toml` `[env]` still works; a push that would remove variables names them and
  needs a typed yes or `--allow-env-removal`.
* Dashboard: an Environment card (line changes up, save once, restart impact stated, secrets masked, build-time names called out).
* Gateway: an environment save counts against the update rate budget and is audited as an update.

### Build-time variables
* `awid.toml` `[build.args]` (non-secret, e.g. `NEXT_PUBLIC_*`, `VITE_*`), `build_secrets` / `--build-secret` (BuildKit secrets read from your shell, never in the image, its history or the output), `dockerfile`.
* A push reports the **names** (never values) of both kinds; the dashboard shows them in a separate "Build-time variables" card that explains they are baked in at build time and need a new push.

### Schema (both additive, nullable, no rewrite of existing rows)
`env_meta_json` (names of plain variables) and `build_vars_json` (build-time variable names). The previous Deploy API ignores both columns.

## 2. Changed files
All uncommitted. New: `Awid.Cli/Deploy/Init/**`, `Awid.Cli/Deploy/Env/**`, `Awid.Deploy/EnvironmentApi.cs`, two migrations, `dashboard/src/envNames.ts`, `environment.ts`,
`components/Environment.tsx`, `components/BuildVariables.tsx`, `secret-names-cases.json`, test files under `Awid.Tests/Cli/Init`, `Awid.Tests/Deploy`, and the two documents in `docs/`.
Modified: `DeployCommand.cs`, `AwidToml.cs`, `CliApp.cs`, `DeployApiClient.cs`, Deploy API endpoints / repository / updater / entity / snapshot, `DeployProxy.cs` (Gateway),
`DeploymentPage.tsx`, `api.ts`, `docs/pages.tsx`, `README.md`, `CHANGELOG.md`, and a few existing tests (fakes now list variable names; docs allow-list; two test assumptions, below).
The five diagnostics-only files and the five local commits are untouched.

## 3. Test results (local)

| Suite | Result |
|---|---|
| Full .NET suite (`dotnet test Awid.slnx`, PostgreSQL 18) | **3339 passed, 0 failed**, 152 skipped (Linux-only scripts and the opt-in Docker tests) |
| Dashboard (`vitest`, `tsc -b`, `vite build`) | **334 passed**, typecheck and build clean |
| Docker smoke tests under Runtime restrictions (`AWID_DOCKER_SMOKE=1`) | see section 3.1 |

### 3.1 Docker smoke tests
Each image is built from the generated Dockerfile and started with all capabilities dropped, `no-new-privileges`, the memory and CPU its generated `awid.toml` declares (at most 512 MB / 1 CPU), 128 processes,
and it must run non-root, declare no `VOLUME`, and answer its health path with a 2xx: Next.js, Express (npm, pnpm, yarn classic; Node 20, 24), Vite (npm, pnpm), static, ASP.NET Core 8, 9, 10, FastAPI, Flask, Django, Go,
Spring Boot, Quarkus, Laravel, Symfony, Rails. A separate test builds with a real BuildKit secret and proves the value is **not** in the build output, `docker history`, or any layer of the saved image
(while the build could use it). **Final sequential run on the finished code: 22 of 22 passed** (every image above plus the build-secret test; the first run of each framework, with cold caches, took 1 to 7 minutes each).

### 3.2 What the real containers found (all fixed)
* `.dockerignore` patterns like `*.key` and `.env` matched only the project root: nested credentials would have entered the image. Now `**/`-anchored, tested at depth.
* Rails with `force_ssl` redirected its own health check to https behind AWID's TLS-terminating proxy (every update would have rolled back): the image now sets `assume_ssl`.
* Symfony returned 404 for everything without an Apache rewrite rule: `FallbackResource` added. Symfony also needs its committed `.env` at run time: only `.env.local*` is kept out for it.
* Laravel: the host's cached `bootstrap/cache/*.php` listed development packages the image does not install and crashed `artisan`: now ignored.
* A real Laravel 12 project (package.json + vite.config.js at its root) was reported as ambiguous with a Vite app: Node asset tooling beside Laravel, Symfony or Rails is now part of the app.
* A CLI-wide policy test caught a `ghcr.io` reference in the PHP template: the installer image now comes from Docker Hub.

### 3.3 The two failures from the earlier report
* `RegistryCredentialStoreTests.A_user_with_credential_rows_cannot_be_deleted_out_from_under_the_janitor`: reproduced on a **clean checkout of HEAD** with PostgreSQL 16 (fails) and 18 (passes). The project runs on PostgreSQL 18; 16 reports the
  foreign-key code (23503) where 18 reports restrict_violation (23001) for the same refused delete. A test assumption, not a regression: the test now accepts either code and passes on both.
* Dashboard `auth.test.tsx` "clears the token and shows an error on failed login": could not be reproduced in repeated runs including under CPU load; the assertion ran before the widget's re-mount effect, so it now waits for it.

## 4. Security review
Reviewed by reading the code paths and testing them; this is not an independent audit or a penetration test.

| Area | Finding |
|---|---|
| API authorization | Every environment, registry and build-variable endpoint is owner-only (another user, a deleted deployment and a missing one are all 404), requires the Gateway service token, a verified email for changes, and the entitlement check. Tested, including identity headers missing. |
| Secret storage | Values stay in `env_vars_json` under the existing Data Protection key ring (`dp1:`); the new columns hold **names only**. A missing, null or damaged flag record means "all secret". A key ring that cannot protect stores nothing (never clear text). |
| Secret exposure | `GET .../env` never returns a secret value (and sends `Cache-Control: no-store`); making a secret plain requires entering its value again, so flipping a flag cannot reveal it. The dashboard masks secrets even if a server sent a value (tested). Error messages and logs carry counts and ids, never names or values. |
| Concurrency and rollback | Saves compare the environment they were computed from with the row **under its lock**; of N concurrent saves exactly one begins (Postgres test). A failed health check restores the previous container, variables, flags and build-variable names. |
| CLI input | Secret values never go on the command line (refused, and never echoed); hidden prompt / stdin / environment / file only; `.env` parse problems name line numbers, not text; NUL and size limits; dockerfile paths must stay inside the project; credential-looking build arguments are refused. `--env` on a push still works and now warns. |
| Generated `.dockerignore` | Keeps `.env*`, keys and credential files out **at any depth**; push warns about credential-looking files still in the build context. |
| Build configuration | Build secrets travel as `--secret id=NAME,env=NAME`; verified absent from output, history and layers. Build-time values are never sent to the platform, only names. |
| Gateway | A save is rate limited with updates and restarts and audited (path and status only, never the body). |
| Generated containers | Non-root, no `VOLUME`, no privilege-drop binaries, no setcap; Apache runs as `www-data` from `/tmp`; verified with all capabilities dropped. |

**Residual risks and notes**
* Plain values are visible to their owner by design; the name rule defaults anything uncertain to secret, and an owner who marks a secret plain exposes it to anyone with dashboard access.
* The Data Protection key ring is the single point of failure for stored values (already backed up by the key-ring backup).
* Base images are pinned by tag (for example `php:8.3-apache`, `node:22-bookworm-slim`), not by digest: a rebuild may pick up a newer patch release.
* Pasting a value into the dashboard's value box holds it in the page's memory until saved (a password field; never rendered back).
* A value placed in `awid.toml` `[env]` or `[build.args]` is in a file that is often committed: `init` no longer writes `[env]`, and a build argument that looks like a credential is refused.

## 5. Compatibility
* **Old `awid.toml`** (every 0.2.0 key, `[env]`, unknown keys): reads the same; a configuration without the new keys builds with exactly the same `docker build` arguments (tested).
* **Custom Dockerfiles**: used byte for byte; `init` never writes a `.dockerignore` over one; a Dockerfile with `VOLUME`, no `EXPOSE` or root is warned about, not edited.
* **Deploy API**: existing rows (no flags, no build names) list, restart, update and show variables as secret; request bodies from older and newer CLIs are accepted (unknown fields are ignored; absent new fields mean "keep").
* **Rollback of the platform** needs no schema change: both columns are nullable and ignored by the previous API.
* **New CLI against an old platform**: `init` uses the placeholder image, `env` says the platform has no environment management, `push` works.
* **Old CLI against the new platform** works; the dashboard says its build-time variables were not reported.

## 6. Known limitations
* Python: Poetry, uv and Pipenv projects are refused with the way out (export `requirements.txt`, or a custom Dockerfile). Django static files need WhiteNoise or similar; Django and Flask need a health route you add.
* Go: cgo and go-sqlite3 are not supported by the static image (warned). Several `main` packages are refused, not guessed.
* Java: no native-image builds; Java 8 to 25 mapped to the nearest image; Java declares the full 512 MB.
* PHP/Rails: frontend asset builds that need Node are not run (warned); Rails migrations are not run; Laravel needs `APP_KEY`, Symfony `APP_SECRET`, Rails `SECRET_KEY_BASE` before the home page works (health routes `/up` do not need them).
* Node: Bun lockfiles refused; Next.js without `output: 'standalone'` works but is large (warned).
* Monorepos and projects only in sub-folders: `init` creates nothing and says where to run it.
* Not tested: Windows-only .NET targets (refused), ARM images, a registry other than the platform's, anything against a real Runtime VM, Gateway and Caddy (that is your acceptance test).
* A Docker-capable CI job is needed to run the smoke tests; they take about 25 minutes.

## 7. Production rollout plan (do not execute without approval)
1. **Before anything**: back up the database and confirm the key-ring backup is current. Choose a quiet window.
2. **Deploy API package** (the new build): the start applies the two additive migrations (`env_meta_json`, `build_vars_json`); expect a few seconds. Verify: the service is healthy, existing deployments list and show, `GET /api/deploy/registry` answers.
3. **Gateway image** (carries the dashboard and the update-budget rule): roll it as for 0.2.0. Verify: the dashboard deployment page shows the new cards, an environment save on a throw-away deployment works end to end.
4. **Runtime**: unchanged (0.2.1 or later is already required for the health-gated replacement).
5. **Smoke on production with a throw-away deployment** (owned by you): `awid deploy init`, `push`, `env set`, a rollback, delete, as in the manual guide.
6. **CLI 0.2.0** last (published through the existing release workflow after your tag decision), then update the website install pages.
7. **Rollback**: redeploy the previous Gateway image and Deploy API package; the columns stay (harmless, nullable); environment changes made meanwhile remain valid because the stored form of the environment did not change.
8. Out of scope here and unchanged: BYOR, billing, subscriptions, the managed registry (still disabled).
