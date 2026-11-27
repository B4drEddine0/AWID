# Manual acceptance test: `awid deploy init`, environment variables and build-time variables

This is the checklist for testing the new Deploy features against **your own AWID environment** before release. Everything automated (unit, integration, Postgres and Docker tests under the AWID
Runtime's restrictions) has already been run locally; what only you can verify is the real platform: the Gateway, the Deploy API, the Runtime, the registry and the dashboard.

Use a **disposable test account and throw-away deployments** with names starting with `acc-` so that nothing of a real tenant is touched. Never run this against production data.

## 0. Prerequisites

| What | Why |
|---|---|
| The branch built locally and **not yet released**: Deploy API (with the two additive migrations `AddEnvironmentMetadata`, `AddBuildVariables`), Gateway (with the dashboard), Runtime 0.2.1 or later, all in your test environment | The CLI features need the environment API and `GET /api/deploy/registry` |
| The CLI built from this branch: `dotnet publish Awid.Cli -c Release -r win-x64 --self-contained false -o out/cli` (or run `dotnet run --project Awid.Cli --` in place of `awid` below) | The released 0.1.4 CLI has no `deploy` command |
| Docker Desktop (BuildKit on, Docker 23 or later) logged in to nothing special | The push builds locally; where the platform issues no registry credential, the push uses your own `docker login` for the registry |
| A verified, Deploy-enabled test account | Deploy is entitlement-gated |
| One scratch folder per sample project, outside the repository | `init` writes files into the current folder |

Set the gateway once (`awid config set gateway https://<your-test-gateway>`) and sign in: `awid login`.

**Record the platform versions you test** (Deploy API build, Gateway image tag, Runtime version) next to the results.

## 1. Order of the platform rollout in your test environment

1. Back up the test database.
2. Apply the migrations (the Deploy API applies them at start). Check: `\d deployments` shows the nullable columns `env_meta_json` and `build_vars_json`.
3. Start the new Deploy API. Existing deployments must still list, show and restart normally (they have no flags: every variable is secret).
4. Deploy the new Gateway image (it carries the dashboard and the update-budget rule for `POST .../env`).
5. Only then use the new CLI.

Compatibility checks before you start the tests below:

* The **old CLI** (0.1.4 has no `deploy`; use the previous local 0.2.0 build if you have one) can still `push` to an existing deployment: nothing breaks, and the dashboard says build-time variables were not reported.
* The new CLI against a platform **without** the new Deploy API: `awid deploy init` still works (placeholder image), `awid deploy env list` says the platform has no environment management, a `push` still works.

## 2. Project recognition and generation (`awid deploy init`)

For each sample below: create the folder, run `awid deploy init --name acc-<name>`, read the explanation it prints, and check the three files.

| Sample | How to create it | Expected |
|---|---|---|
| Next.js | `npx create-next-app@latest acc-next --ts --app --use-npm` and add `output: 'standalone'` to `next.config` | "Detected: Next.js", `Dockerfile` with a standalone runtime stage, `USER node`, `health check: /` |
| Express | any Express app reading `process.env.PORT` with a `/health` route | "Detected: Node.js server", the start file and `/health` found |
| Vite SPA | `npm create vite@latest acc-spa -- --template react` | non-root nginx on 8080, `try_files ... /index.html` |
| ASP.NET Core 8, 9, 10 | `dotnet new web` with `-f net8.0` / `net9.0` / `net10.0`, add `app.MapGet("/health", () => "ok");` | the matching `aspnet:<n>.0` image, `USER $APP_UID` |
| FastAPI, Flask, Django | minimal app + `requirements.txt` | uvicorn/gunicorn command, non-root `USER 10001` |
| Go | `go mod init` + a server reading `PORT` | distroless `nonroot` |
| Spring Boot, Quarkus | start.spring.io / code.quarkus.io with Maven (add Actuator / SmallRye Health) | JRE image, `/actuator/health` or `/q/health`, memory 512 |
| Laravel, Symfony | `composer create-project` (add a `/health` route) | Apache on 8080 as `www-data`, a warning about `APP_KEY` / `APP_SECRET` |
| Rails | `rails new` (7.1 or later) | `/up`, a warning about `SECRET_KEY_BASE`, migrations not run |

Also check:

* **Never overwrites**: run `awid deploy init` a second time. Expected: "awid.toml already exists ... Nothing was changed", exit code 1, no file touched.
* **`--print`** writes nothing; **`--regenerate`** after editing the generated Dockerfile leaves your edit and says so.
* **Existing Dockerfile**: put your own `Dockerfile` (with `EXPOSE 4000` and a non-root `USER`) in a project and run `init`. Expected: it is used as it is (byte for byte), `port = 4000`, no `.dockerignore` forced on you.
* **Unclear project**: a folder with both an Express server and a Vite client prints "will not guess" and creates nothing; `--tech vite` settles it. A monorepo root and a folder with projects only in sub-folders create nothing and say where to run it.
* **Placeholder image**: before `awid login`, `init` writes `YOUR_REGISTRY...` and says so; after login it writes `<registry>/<your-user-id>/<name>`.
* The generated `.dockerignore` excludes `.env*`, keys and credential files **at any depth**; `awid deploy push` warns about credential-looking files that are still in the build context.

## 3. First push and runtime variables

1. `awid deploy push`. Expected: "No deployment named ... yet: this push creates it", the build, the push, "Deployment created!".
2. Check the dashboard deployment page: status Running, the **Build-time variables** card (empty list, or the `[build.args]` names), the **Environment variables** card.
3. `awid deploy env list` shows no variables. Then:
   * `awid deploy env set DATABASE_URL` (typed at the hidden prompt). Expected: it says it is a **secret**, why, and that saving restarts the deployment **once**; answer `y`.
   * `awid deploy env set LOG_LEVEL=debug` — accepted on the command line because it is plain. `awid deploy env set API_TOKEN=abc` — **refused** (a secret value must not be on the command line).
   * `echo -n "value" | awid deploy env set STRIPE_KEY --stdin --yes`, `awid deploy env set --from-env HOME_VAR`, `awid deploy env set --from-file .env.production`.
4. `awid deploy env list` and the dashboard: secret values show as hidden; **no secret value appears anywhere** (CLI output, dashboard, browser network tab, `awid deploy logs`).
5. One command with several variables restarts **once** (watch `awid deploy status`: `updating` once, then `running`; `Last updated` moves once).
6. In the dashboard: add, change and remove variables; line several changes up and save once. Expected: one restart, the page shows "updating" and then the success message.

## 4. Failure, rollback and concurrency

1. **Unhealthy new version**: change a variable so the app fails its health check (for example a variable your app needs but you set to garbage). Expected after about 45 s: the change is reported as failed, the **previous version and the previous variables are restored** (`awid deploy env list` shows the old set; the app answers again).
2. **Concurrent saves**: run `awid deploy env set A_KEY --stdin --yes` in two terminals at once, or save in the dashboard and the CLI together. Expected: one is applied, the other says the environment changed and asks to repeat; no variable is lost.
3. **Lost answer**: not easy to provoke by hand; the automated tests cover it. If you can cut the connection during a save, the CLI says it "will NOT be sent again" and tells you to check `awid deploy status`.
4. **Update rate budget**: eleven saves in a minute are limited by the Gateway ("Deployment update rate limit exceeded"); reading (`env list`) is not limited.

## 5. `awid.toml` `[env]`, removals and build-time variables

1. Add `[env]` with one variable to `awid.toml`, with other variables already set on the platform, and run `awid deploy push`. Expected: **before building**, it names exactly the variables it would remove and stops (in a script) or asks you to type `yes`; `--yes` alone does not authorise it; `--allow-env-removal` does.
2. A push **without** `[env]` never touches the variables.
3. Add `[build.args]` with `NEXT_PUBLIC_API_URL = "https://example.test"` (the Next.js sample) and `build_secrets = ["NPM_TOKEN"]` with a Dockerfile that mounts it (`RUN --mount=type=secret,id=NPM_TOKEN ...`); run `NPM_TOKEN=... awid deploy push`.
   * Expected: the build uses the secret; `docker history --no-trunc <image>` and the build output show **no** token value; the dashboard **Build-time variables** card lists the argument and the secret **names only**, says the `NEXT_PUBLIC_*` value is embedded in the frontend assets, and that changing it needs a new push.
   * Missing `NPM_TOKEN` in the shell: the push stops before building and says only the name.
   * Put `NPM_TOKEN = "x"` in `[build.args]`: refused (credential-looking build argument).
4. Changing `NEXT_PUBLIC_API_URL` and pushing again rebuilds and updates the same deployment (same id and URL); saving an environment variable does **not** change what the browser receives.

## 6. Update, logs, status, deletion

* `awid deploy push` again after a code change: same id and URL, one replacement, the new version is health-checked, the previous one restored if it fails (break the health route on purpose to see it).
* `awid deploy logs <id>`, `awid deploy status`, the dashboard Logs card.
* `awid deploy restart` keeps the environment and its flags.
* `awid deploy delete <id>`: "Deployment deleted." only when the platform confirmed.
* Another account cannot see, read or change your deployment's environment (the API answers 404).

## 7. Cleanup

* `awid deploy list`, then `awid deploy delete <id>` for every `acc-*` deployment.
* Remove the scratch folders and local images (`docker image ls | grep acc-`, `docker rmi ...`); run `awid deploy registry revoke` if a push was interrupted.
* If you used a test database copy, drop it; otherwise leave the additive columns in place (they are harmless and nullable).

## 8. What to report

For each section: pass or fail, the platform versions, and for a failure the exact command, the output (redact secrets) and `awid deploy logs`. Release is approved only when sections 2 to 6 pass and section 1's compatibility checks hold.
