# Development guide

How to build, run and test AWID on your own machine. For the design, read [architecture.md](architecture.md); for settings, [configuration.md](configuration.md); for contribution rules, [CONTRIBUTING.md](../CONTRIBUTING.md).

## Prerequisites

| Tool | Version | Needed for |
|---|---|---|
| .NET SDK | 10.0.302 or later | everything under `Awid.*` |
| Node.js | 24 or later | the dashboard in `dashboard/` |
| PostgreSQL | the tests and `docker-compose.dev.yml` use 18 | accounts, tokens, billing, the dashboard and the database tests (the tunnel itself needs none) |
| Docker | a current Docker Engine or Docker Desktop | the development database, the container tests and the deployment checks |

Windows, Linux and macOS all work for development. A few tests are specific to one platform (for example Windows DPAPI credential storage, or the Linux firewall and backup scripts); see [Tests](#tests).

## Get the code and build

```powershell
git clone https://github.com/B4drEddine0/AWID.git
cd AWID
dotnet restore Awid.slnx
dotnet build Awid.slnx -c Release
```

`Awid.slnx` contains the gateway, control plane, protocol contracts, Deploy API, runtime manager, CLI, sample local server, release tool and the tests. The dashboard is a separate npm project.

## Run the pieces

### Tunnels only (no database)

```powershell
dotnet run --project Awid.Gateway --launch-profile http        # gateway on :5018, anonymous tunnels allowed in Development
dotnet run --project Awid.LocalServer --launch-profile http    # sample app on :5019
$env:AWID_GATEWAY = 'http://localhost:5018'                    # the CLI's default gateway is https://awid.dev
dotnet run --project Awid.Cli -- http 5019
```

The tunnel URL printed by the CLI (`http://<random>.localhost:5018`) resolves to your machine in Chrome, Edge, Firefox and curl.

### Accounts, dashboard and browser login (with PostgreSQL)

```powershell
docker compose -f docker-compose.dev.yml up -d
dotnet user-secrets --project Awid.Gateway set "ConnectionStrings:Awid" "Host=127.0.0.1;Port=5432;Database=mytunnel;Username=mytunnel;Password=mytunnel-dev"
dotnet run --project Awid.Gateway --launch-profile http        # applies pending migrations on startup in Development
cd dashboard; npm ci; npm run dev                              # http://localhost:5173, proxies /api to the gateway
```

The database and role are called `mytunnel` because that was the project's name before the rename; the development password is for the local, loopback-only container only. Never put a real secret in a tracked file: use `dotnet user-secrets` for the gateway and the ignored `.env` files for Compose.

Register in the dashboard, then `awid login` approves a short code in the browser. Both are described in the [README](../README.md#full-local-stack-accounts-dashboard-browser-login).

**Creating access tokens and reserving subdomains need a verified email address.** A Development gateway does not send email and never logs the verification link, so mark your own account as verified in the development database (the exact command is step 5 of the README's local stack). Without that, the API answers `403` with code `EMAIL_NOT_VERIFIED`.

### The dashboard

```powershell
cd dashboard
npm ci
npm run dev       # Vite dev server on :5173; /api is proxied to AWID_GATEWAY (default http://localhost:5018)
npm test          # Vitest, once
npm run build     # tsc -b, then the production build into dashboard/dist
```

The website routes (`/`, `/docs`) and the dashboard (`/dashboard`) are one app. The Docker image builds it and the gateway serves it.

### The CLI

```powershell
dotnet run --project Awid.Cli -- --help
dotnet run --project Awid.Cli -- http 5019
dotnet pack Awid.Cli -c Release -o ./nupkg
dotnet tool install --global Awid.Cli --add-source ./nupkg     # then: awid --help
```

The CLI resolves its gateway from `--gateway`, then `AWID_GATEWAY`, then `config.json` (`awid config set gateway <url>`), then `https://awid.dev`. Release builds of the CLI are made by `.github/workflows/release.yml` from `v*` tags only; contributors do not create tags (see [README.md](../README.md#releasing-a-new-cli-version)).

### AWID Deploy components

The Deploy API (`Awid.Deploy`) and the runtime manager (`Awid.Runtime`) are designed for the Deploy VM (Linux, Docker, Caddy, a firewall, systemd), and their end-to-end behaviour is covered by tests with fakes and, in CI, a real Caddy. You normally do not run them on a development machine. Their layout and operation are in [deploy-vm-setup.md](deploy-vm-setup.md) and [deploy-operations.md](deploy-operations.md).

## Docker and Compose

```powershell
docker build -t awid-gateway .                           # gateway + API + dashboard
docker build --target migrations -t awid-migrate .       # self-contained migration bundle
docker compose -f docker-compose.dev.yml up -d           # PostgreSQL for development
```

The production stack is `deploy/docker-compose.yml` (Caddy, gateway, PostgreSQL, and a `migrate` job in the `tools` profile). To validate and build it the way CI does, set placeholder values for the variables Compose interpolates (`PUBLIC_DOMAIN`, `ACME_EMAIL`, `CLOUDFLARE_API_TOKEN`, `POSTGRES_PASSWORD`; see `deploy/.env.example`) and run:

```powershell
docker compose -f deploy/docker-compose.yml --profile tools config --quiet
docker compose -f deploy/docker-compose.yml --profile tools build
```

Do not start that stack with placeholder values: it asks Let's Encrypt for certificates.

## Tests

```powershell
dotnet test Awid.slnx                                     # PostgreSQL and host-specific tests are reported as skipped
$env:AWID_TEST_POSTGRES = "Host=127.0.0.1;Port=5432;Username=postgres;Password=<your local password>"
dotnet test Awid.slnx                                     # also the PostgreSQL tests; each uses a throwaway database
cd dashboard; npm test
```

Some tests need more than .NET and are skipped unless their environment variable is set:

| Variable | Enables |
|---|---|
| `AWID_TEST_POSTGRES` | the PostgreSQL integration tests (a connection string to a server where the test user may create databases) |
| `AWID_TEST_CADDY_ADMIN`, `AWID_TEST_CADDY_HTTPS`, `AWID_TEST_CADDY_CONTAINER` | the tests against a real Caddy: its admin API address, its HTTPS listener and the container name whose log is read. CI derives a test Caddyfile from `deploy-vm/Caddyfile` and starts Caddy in Docker (`.github/workflows/ci.yml`) |
| `AWID_TEST_UFW_DIR` | firewall tests that need the stock `ufw` rule files |
| `AWID_TEST_NETNS=1` | the host-firewall tests that run real traffic through real `iptables`; only inside a privileged, disposable Linux container with `iptables`, `iproute2`, `socat` and `ping` installed |
| `AWID_TEST_JQ` | path to `jq` for the publish-workflow tests (they also run when `jq` is simply on the `PATH`, as on GitHub's runners) |
| `AWID_DOCKER_SMOKE=1` | the Docker smoke tests (`Category=DockerSmoke`): real image builds of the generated Dockerfiles under the Runtime's restrictions; 25 minutes or more cold, so they run in their own workflow, `.github/workflows/docker-smoke.yml` |

Notes:

* Windows-only tests (DPAPI credential storage) skip on other systems; Linux script tests need their tools (`gpg`, `jq`, network namespaces) and skip without them.
* The main CI jobs run everything except the Docker smoke tests, and the Linux job fails on any skipped test that is not on its explicit allow-list, so a test cannot silently stop running. Run a category yourself with `dotnet test Awid.slnx --filter "Category=DockerSmoke"` (with `AWID_DOCKER_SMOKE=1`) or exclude it with `--filter "Category!=DockerSmoke"`.
* `ReleaseAlignmentTests` keep `ci.yml` and `release.yml` in step (the real-Caddy setup, the Docker smoke exclusion, action versions, the changelog entry for the CLI version). If you change one workflow's test setup, change the other.

## Continuous integration

`.github/workflows/ci.yml` runs on every push and pull request to `main`: .NET build and tests on Linux (with PostgreSQL 18 and a real Caddy) and on Windows; dashboard `npm ci`, tests, build and `npm audit`; and a deployment job that validates and builds the Compose stacks and Caddyfiles, applies the migrations to an empty database twice and smoke-tests the gateway container. `docker-smoke.yml` runs on pull requests to `main`, weekly and on demand. `release.yml` runs only for `v*` tags.

## Troubleshooting

* **`dotnet build` fails with a locked `.exe`.** The gateway or CLI is still running (often from Visual Studio). Stop it, or build elsewhere with `dotnet test --artifacts-path <dir>`.
* **Port 5018 or 5173 is in use.** Another gateway or dev server is running; stop it, or change the port in `Awid.Gateway/Properties/launchSettings.json` and set `AWID_GATEWAY` accordingly.
* **The CLI cannot reach `https://awid.dev`.** For local work set `AWID_GATEWAY=http://localhost:5018` (the CLI only allows plain `http://` for loopback gateways).
* **The gateway fails at startup with a database error.** `ConnectionStrings:Awid` is unset or the database is not running. Without it the gateway runs tunnels only; with it, in Development, it creates and migrates the schema.
* **"Please verify your email address" (HTTP 403, `EMAIL_NOT_VERIFIED`) when creating a token.** Expected on a local gateway until you mark the account as verified in the development database; see above.
* **PostgreSQL tests are all "skipped".** `AWID_TEST_POSTGRES` is not set in the shell that runs `dotnet test`.
* **`npm ci` complains about the Node version.** Use Node.js 24 or later.
* **A Compose command fails on a missing variable.** Export the placeholders listed above; `deploy/.env.example` documents every variable.
