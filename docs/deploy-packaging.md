# AWID Deploy — Packaging and Installation (Runtime Manager and Deploy API)

**Status: repository work only.** Nothing here has been run on a VM. The package is built and exercised in isolated containers (section 8 says exactly what was and was not shown). Installing it on the Deploy VM
(`<deploy-vm-ip>` only; never the Tunnel VM) needs a separate infrastructure approval.

## 1. What is built, and why it is built this way

| Decision | Choice | Reason / consequence |
|---|---|---|
| Target | Linux x64 (`linux-x64`) | the Deploy VM is Ubuntu 24.04 x64 |
| Runtime | **self-contained .NET 10** (the runtime ships in the package) | no .NET to install, patch or version-match on the VM; the cost is that **.NET security updates arrive only by rebuilding and upgrading the package** |
| Layout | a publish **directory** per service, not a single file | no self-extraction to a home directory (service accounts have none); files can be checksummed one by one |
| Trimming | off | EF Core and the configuration binder use reflection |
| Globalization | invariant (`InvariantGlobalization=true`) | no ICU needed on a minimal VM; nothing in either service is culture-sensitive |
| GC | workstation (`ServerGarbageCollector=false`) | the Web SDK default (server GC) reserves a heap per core: wasteful for two small control-plane services |
| Build | deterministic, fixed timestamps, sorted `tar`, `gzip -n` | the same sources + SDK + `--source-date-epoch` give byte-identical tarballs |

Both services keep their existing architecture and accounts: the Runtime Manager runs as `awid-runtime` (Docker socket, Caddy admin socket), the Deploy API as its own unprivileged `awid-deploy-api`
(Runtime Manager socket group only; **no** Docker, **no** Caddy socket).

## 2. Package structure

`build-package.sh` writes `artifacts/deploy-package/` (git-ignored; no package file is ever committed):

```
awid-deploy-<version>-linux-x64.tar.gz           reproducible tarball
awid-deploy-<version>-linux-x64.tar.gz.sha256    its checksum (compare it through a separate channel before installing)
awid-deploy-<version>-linux-x64/
  manifest.json            name, version, linux-x64, selfContained, .NET SDK version, source date, git commit and whether the working tree was dirty, entry points
  SHA256SUMS               sha256 of every other file
  bin/runtime/             awid-runtime (apphost) + the self-contained runtime and libraries (~340 files)
  bin/deploy-api/          awid-deploy  (apphost) + the self-contained runtime and libraries
  systemd/                 awid-runtime.service  awid-deploy-api.service  awid-deploy.tmpfiles.conf
  config/                  runtime.env.example  deploy-api.env.example      (placeholders only)
  install/                 install-package.sh  verify-package.sh
```

On the VM (created by `install-package.sh`, nothing else):

| Path | What | Owner of the decision |
|---|---|---|
| `/opt/awid/releases/<version>/` | one verified, immutable copy of the package directory (never overwritten) | installer |
| `/opt/awid/current` → `releases/<version>` | the active release (atomic switch) | installer |
| `/opt/awid/previous` → `releases/<old>` | what `rollback` returns to | installer |
| `/usr/local/bin/awid-runtime` → `/opt/awid/current/bin/runtime/awid-runtime` | the path `awid-runtime.service` runs | installer (created once) |
| `/usr/local/bin/awid-deploy-api` → `/opt/awid/current/bin/deploy-api/awid-deploy` | the path `awid-deploy-api.service` runs | installer (created once) |
| `/etc/systemd/system/awid-runtime.service`, `awid-deploy-api.service` | copies of the packaged units, installed **only if absent or identical** | installer / operator |
| `/etc/tmpfiles.d/awid-deploy.conf` | creates `/run/awid-runtime` and `/run/caddy`; same rule | installer / operator |
| `/etc/awid/*.example` | refreshed on every stage (package-owned) | installer |
| `/etc/awid/runtime.env`, `/etc/awid/deploy-api.env` | **live configuration: never created, changed or deleted by the installer** | operator |
| `/etc/awid/credentials/` (0700) | the installer creates the empty directory; the files in it are the operator's | operator |
| `/etc/awid/acr-credential` | registry pull credential (existing procedure, `docs/deploy-vm-setup.md` section 9) | operator |

## 3. Build

On Linux with the .NET 10 SDK, or in any CI job:

```bash
deploy-vm/package/build-package.sh --source-date-epoch "$(git log -1 --format=%ct)"      # version from deploy-vm/package/VERSION
```

On Windows or anywhere without the SDK (isolated container, repository mounted read-only, nothing leaves except the output directory):

```bash
deploy-vm/package/build-in-docker.sh                               # version from deploy-vm/package/VERSION, SDK image from deploy-vm/package/SDK_IMAGE (pinned by digest)
```

* The package version has one source, `deploy-vm/package/VERSION` (`0.4.2`: 0.4.1 plus the check of a deployment's SAVED memory, CPU and disk against the owner's current plan before a start, a restart or an environment change (also an administrator's start or restart; 422 `PLAN_LIMIT_EXCEEDED` with `configuration: "saved"`) instead of reducing them on start; no migration, no change to the units or the environment; `0.4.1`: 0.4.0 plus the refusal (422 `PLAN_LIMIT_EXCEEDED`) of a creation or an update above the plan's memory, CPU or disk instead of reducing it, and `GET /api/deploy/limits`; no migration, no change to the units or the environment; `0.4.0`: 0.3.0 plus changing a deployment's address, build variables with automatic image builds (off until `Runtime__BuilderImage` is set), the public registry name (`Deploy__PublicRegistryHost`) and the check that a new container got its variables, with the migration `AddressesAndImageBuilds` and changed `awid-deploy-api.service` and tmpfiles files (`stage --replace-units`; the Deploy API and the Runtime must be activated together); `0.3.0`: 0.2.2 plus non-destructive stop and start (Runtime `POST /deployments/{id}/stop`; Deploy API `POST /api/deploy/deployments/{id}/stop|start`), the deployments' activity history, the administrators' routes `/api/operator/admin/*` and the Runtime's configured capacity in its diagnostics, with the migration `AddLifecycleAndEvents` (the Deploy API and the Runtime of 0.3.0 must be activated together); `0.2.2`: 0.2.1 plus the environment API (`GET`/`POST /api/deploy/deployments/{id}/env`, migration `AddEnvironmentMetadata`), build-variable names (migration `AddBuildVariables`) and `GET /api/deploy/registry` for `awid deploy init`; `0.2.1`: 0.2.0 plus the health-gated replacement: an update whose new container does not pass its health check within `Runtime:ReplaceHealthTimeout` (45 s) is rolled back to the previous version; `0.2.0`: the first release with in-place updates, restart, operator takedown, environment encryption and unique names; the `0.1.4` in `Awid.Cli.csproj` is the CLI's own). `--version` overrides it and must be
  `major.minor.patch[-prerelease]`. A release directory is never overwritten on a VM, so **changed code needs a new version**.
* The build image is pinned by digest in `deploy-vm/package/SDK_IMAGE` (`mcr.microsoft.com/dotnet/sdk@sha256:fe0fd4e9...ff4fb`, the multi-architecture manifest list of the `10.0` tag; the amd64 image inside it carried SDK 10.0.404 when pinned).
  **How it was verified:** the digest is the repo digest Docker recorded when pulling `mcr.microsoft.com/dotnet/sdk:10.0`, and `docker buildx imagetools inspect` against the registry returned the same manifest-list digest. **To update it:** pull the new tag,
  read the digest the same two ways, change the one line, rebuild, and record the SDK version from `manifest.json`. A newer SDK image is a deliberate change, never a silent one.
* `build-package.sh` runs `verify-package.sh` on what it built before it makes the tarball. A framework-dependent build, a missing binary or library, or a secret-looking file stops the build.
* `verify-package.sh <dir|tar.gz>` can be run again anywhere (CI, the VM before install): checksums of every file, no file outside `SHA256SUMS`, no symlinks, required binaries and runtime files present and executable,
  self-contained and invariant-globalization markers, the units run the linked paths and load the two Deploy API credentials, no key/certificate/credential/dump files, no password that is not a placeholder.
* Record the SDK version (it is in `manifest.json`); pin the SDK image by digest in CI for byte-for-byte reproducibility across machines.

## 4. Configuration and secrets

**Runtime Manager** — unchanged: `/etc/awid/runtime.env` (from `config/runtime.env.example`) and the systemd credential `acr-credential` (`LoadCredential=` in the existing unit).

**Deploy API** — new, and follows the same rule: nothing secret in files the package or an environment file carries.

| Setting | Where | Secret? |
|---|---|---|
| `ASPNETCORE_URLS` (one specific address, never a wildcard) | `/etc/awid/deploy-api.env` | no |
| `Deploy__CoreUrl` (https, no trailing `/`) | `/etc/awid/deploy-api.env` | no |
| `Deploy__GatewayDeployServiceTokenSha256` (hash of the token the Gateway sends) | `/etc/awid/deploy-api.env` | no (hash only) |
| `Deploy__AcrHostname` (same value as `Runtime__AcrHostname`) | `/etc/awid/deploy-api.env` | no |
| `Deploy__DeployCoreServiceSecret` | systemd credential from `/etc/awid/credentials/deploy-core-service-secret` | **yes** |
| `ConnectionStrings__AwidDeploy` (contains the database password) | systemd credential from `/etc/awid/credentials/deploy-db-connection-string` | **yes** |

Two independent service tokens meet at the Deploy API. The Deploy VM never holds the raw Gateway → Deploy token, and the Gateway never holds the raw Deploy → Core token:

| Token | Raw secret | Digest |
|---|---|---|
| Gateway → Deploy API | on the Gateway (`GATEWAY_DEPLOY_SERVICE_SECRET` in the Tunnel VM's `deploy/.env`) | this VM, `Deploy__GatewayDeployServiceTokenSha256` (table above); also in the Gateway's `deploy/.env` |
| Deploy API → Core | this VM, `Deploy__DeployCoreServiceSecret` (table above) | the Gateway's `deploy/.env` (`DEPLOY_SERVICE_TOKEN_SHA256`) |

`docs/deployment.md` ("AWID Deploy integration") describes the Gateway side and how to generate a token without showing it. `deploy-vm/.env.example` carries none of these values (it is only for the compose stack).

How credentials reach the application: `LoadCredential=<Name>:<file>` makes systemd read the file as root and show it to this service only as `$CREDENTIALS_DIRECTORY/<Name>`. `Awid.Deploy.SystemdCredentials` turns
each file into configuration (`__` becomes `:`), strips the trailing line break, adds them **last** so they win, and **fails closed** when systemd names a directory that does not exist. The check refuses a
`deploy-api.env` that contains either secret.

Creating the credential files **by the operator, on the VM, without the value entering a command line, shell history or a log** (root shell):

```bash
install -d -m 0700 /etc/awid/credentials
umask 077
read -r -s -p 'Core service secret: ' v; echo; printf '%s' "$v" > /etc/awid/credentials/deploy-core-service-secret; unset v
read -r -s -p 'Database connection string: ' v; echo; printf '%s' "$v" > /etc/awid/credentials/deploy-db-connection-string; unset v
chmod 0600 /etc/awid/credentials/*; chown root:root /etc/awid/credentials/*
```

The connection string has the form `Host=<database host>;Port=5432;Database=awid_deploy;Username=awid_deploy;Password=<password>`. No example in the repository contains a real value.

## 5. Network placement (decided; repository changes made, nothing applied to a host)

The Deploy API is a **host systemd service**. Decided topology:

```
Internet ──443──> Caddy (container, awid-infra, 172.30.0.2) ──http──> 172.30.0.1:9090  (host: Deploy API, bound to the awid-infra bridge gateway only)
Deploy API (host) ──────────────────────────────────────────────────> 127.0.0.1:5432   (PostgreSQL container, published on the host's loopback only)
Deploy API (host) ──unix socket──> /run/awid-runtime/awid-runtime.sock (Runtime Manager)
Tenant bridges (deploy-<8 hex>) ──X──> 172.30.0.1:9090, X──> 127.0.0.1:5432, X──> everything on the host
```

| Piece | Where | What it does |
|---|---|---|
| Fixed addresses | `deploy-vm/docker-compose.yml` | Caddy `172.30.0.2`, PostgreSQL `172.30.0.3`, bridge gateway `172.30.0.1` (the host; Docker's default for the subnet, so it is not written in the file). These are the addresses the firewall simulation tests already assumed and the ones the Deploy VM already has (read-only inspection 2026-11-17); compose now pins them. The `networks:` definition is deliberately unchanged (subnet only, no `ip_range`, no `gateway`), see below. |
| PostgreSQL | same file | `ports: ["127.0.0.1:5432:5432"]`: loopback only, never `0.0.0.0`. The Deploy API connects to `Host=127.0.0.1;Port=5432` (credential, section 4). |
| Listener | `deploy-vm/deploy-api.env.example`: `ASPNETCORE_URLS=http://172.30.0.1:9090` | one specific address; the installer's `check` rejects wildcards and warns on any other address. The bridge exists once the compose network is up; until then the service cannot bind and systemd retries it (`Restart=on-failure`, back-off). |
| Caddy upstream | `deploy-vm/Caddyfile`: `handle @deploy_api { reverse_proxy 172.30.0.1:9090 }` | the only `reverse_proxy` in the file, reachable only through the exact host `deploy.<domain>`. The Deploy API still authenticates every request itself (the Gateway's service token); TLS ends at Caddy. |
| Host firewall | `deploy-vm/ufw/before.rules.deploy-api.awid`, composed into `before.rules` by `m1-host-input-compose.sh` right after the tenant block | rule 3: ACCEPT from `172.30.0.2` on `awid-infra` to `172.30.0.1:9090`; rule 4: DROP every other packet to that port on `awid-infra`. Rules 1-2 (tenant protection, verified by the firewall verifier) stay first and untouched. |

**Applying the compose change to the existing infrastructure network (no network recreation).** `docker compose` recreates a network whose definition changed, and stops everything attached to it. The Deploy VM's
`awid-deploy_infra-net` was created from `driver: bridge`, bridge name `awid-infra` and `subnet: 172.30.0.0/24` only (read-only inspection 2026-11-17: no `IPAMConfig`, no `ip_range`, gateway = Docker's default `172.30.0.1`), so the `networks:` section of
`docker-compose.yml` is kept exactly that: no `ip_range`, no `gateway`, no other key. An isolated experiment with real Docker Compose (v5.1.1, Docker Desktop, nothing near the VM; script `compose-recreate-test.sh` in the session scratchpad) created
a network from the old definition and applied the new file: **the network kept its id and addresses; only the two containers were recreated** (for their pinned addresses and PostgreSQL's loopback port). The same experiment with the earlier
definition (`ip_range` + `gateway`) **removed and re-created the network**, which is why those keys are gone. `Awid.Tests.Deploy.DeployApiNetworkTests` pins the definition. Consequence at install time: `docker compose up -d` recreates Caddy
and PostgreSQL (a short outage of both; the `pgdata`, `caddy_data` and `caddy_config` volumes are kept), not the network. The Compose version on the VM was not checked; before applying, `docker compose up --dry-run` on the VM prints the plan
and must show the containers recreated and the network untouched.

**Why this does not weaken tenant isolation.** Caddy to the host listener is traffic to an address of the host, so it takes the INPUT chain, never DOCKER-USER: the M0 rule files are not involved and stay byte-identical
(their comment "Caddy -> Deploy API :9090 on the same bridge" now describes the old container design; it is a comment in a pinned file and is not edited). A tenant that sends anything to `172.30.0.1` or to any host address arrives on
its `deploy-<8 hex>` bridge, where the first two rules of `ufw-before-input` drop everything it starts, before the new rules are reached. Proven with real packets through a real iptables
(`deploy-vm/tests/host-input-netns-test.sh`): Caddy's address gets through; PostgreSQL's address, a tenant, the internet and a forged Caddy address from a tenant bridge or the NIC do not; a careless `ufw allow 9090`
does not open the listener to anyone but Caddy; without the new block nobody (Caddy included) reaches it.

**Residual and live items (not provable in the repository):**
* PostgreSQL shares `awid-infra` with Caddy. A *compromised* PostgreSQL container with raw-socket capability could forge Caddy's source address; both are infrastructure containers, not tenant containers.
* The Deploy API is reachable by the Gateway through the public `deploy.<domain>` name (that is the design); a tenant can also open that public URL, and is stopped by the service token. No source-address allow-list on `deploy.<domain>` exists: the Gateway's egress address is not recorded in the repository.
* **Live gate:** Docker 29's own handling of a loopback-published port: confirm with the real engine that `127.0.0.1:5432` is reachable from the host only, not from another host or from a tenant container (a container on a tenant network connecting to its gateway and to `127.0.0.1` must fail), and that no extra rule or `route_localnet` setting appears on a tenant bridge.
* **Live gate:** a request through Caddy (`https://deploy.<domain>/health`) reaches the listener, and the same request from a tenant container to `172.30.0.1:9090` times out.
* **Install:** the new block is installed together with the tenant block by the existing procedure (`docs/deploy-vm-setup.md` section 13); the compose, Caddy and UFW changes are applied only under a separate infrastructure approval.

## 6. Install (first time) — needs infrastructure approval; run as root on the Deploy VM

Prerequisites (already in `docs/deploy-vm-setup.md`): the accounts and groups of section 5, the M0/M1 firewall, Docker, the registry credential, the data directories.

```bash
sha256sum -c awid-deploy-<version>-linux-x64.tar.gz.sha256                    # and compare that sha256 with the one you were given out of band
tar -xzf awid-deploy-<version>-linux-x64.tar.gz && cd awid-deploy-<version>-linux-x64
install/install-package.sh stage .                  # verifies, copies to /opt/awid/releases/<version>, installs units/examples only where safe. Starts nothing.
#   exit 3 = a unit/tmpfiles file differs from the packaged one: review <file>.new, then `stage . --replace-units` (a backup is kept) or merge by hand.
systemd-tmpfiles --create /etc/tmpfiles.d/awid-deploy.conf                      # creates /run/awid-runtime and /run/caddy (only if you have not already)
# the firewall block for the Deploy API listener is composed with the tenant block (docs/deploy-vm-setup.md section 13, then ufw reload); the compose stack with the fixed addresses and the loopback PostgreSQL: docker compose up -d
cp /etc/awid/runtime.env.example /etc/awid/runtime.env                           # first time only; edit every REPLACE/capacity value; chmod 0640, root:root
cp /etc/awid/deploy-api.env.example /etc/awid/deploy-api.env                      # first time only; edit; chmod 0640, root:root
# create the credential files (section 4)
install/install-package.sh activate <version>       # links /usr/local/bin/*, switches /opt/awid/current. Starts nothing.
install/install-package.sh check                    # read-only: accounts, configuration, credentials (metadata only), directories, links. Must print CHECK PASSED.
systemctl enable --now awid-runtime                 # then watch: journalctl -u awid-runtime -f ; GET /diagnostics (docs/deploy-operations.md)
systemctl enable --now awid-deploy-api
```

`check` never prints a configuration value or reads a credential file: it reports key names and verdicts, and for credentials only owner, mode and "not empty". It fails on: a missing/placeholder value, a wildcard listen address,
`TestingUnlimited` capacity (unless `--allow-testing-capacity` in an isolated test), a secret inside `deploy-api.env`, a credential or env file readable by others, the Deploy API account in the `docker` or `awid-runtime` groups,
`Deploy__AcrHostname` differing from `Runtime__AcrHostname`, `awid-deploy-api` not having its own primary group `awid-deploy-api` (or `awid-runtime` being in that group), and `/var/lib/awid-deploy` (and `keys`, `cert`) not being owner-only mode 0700 owned by `awid-deploy-api`.

## 7. Upgrade and rollback

**Before a release can be packaged** (a package is only releasable from a clean commit):

1. The changes are **committed**, and `deploy-vm/package/VERSION` is raised to a version the VM does not hold yet (`ls /opt/awid/releases` on the VM; `stage` refuses the same version with different content). Build from that commit.
2. Build with `deploy-vm/package/build-in-docker.sh` (or CI), then **check `manifest.json`**: `gitWorkingTreeDirty` must be `"false"` and `gitCommit` the commit you mean to release. A package built from a dirty tree is for rehearsal only.
3. Run `verify-package.sh <tarball>` **on Linux** (it checks file modes; the execute bit does not survive an NTFS checkout, so run it on the tarball inside a Linux container or on the VM, never on a Windows-extracted copy).
4. Record the tarball's SHA-256 and give it to the operator out of band; the operator compares it before `stage`. A second build of the same commit must give the same SHA-256 (it did for the unreleased tree on 2026-11-24: byte-identical, 689 files).
5. The database backup is installed and **verified** (docs/deploy-operations.md section 4).

```bash
install/install-package.sh stage . && install/install-package.sh check --release <new>    # new release staged, old one untouched and still active
systemctl start awid-db-backup.service                                                 # if the release carries a database migration (docs/deploy-operations.md section 3); verify it before continuing
install/install-package.sh activate <new>                                              # atomic switch; previous release recorded
systemctl restart awid-runtime && systemctl is-active awid-runtime                      # Runtime Manager first: it recovers from Docker labels and adopts running tenants
systemctl restart awid-deploy-api && systemctl is-active awid-deploy-api              # the Deploy API applies its migrations at start
install/install-package.sh rollback && systemctl restart awid-runtime awid-deploy-api  # if anything is wrong; units and configuration are NOT rolled back; a database migration is rolled back only by restoring a backup
```

The installer never restarts a service: a restart is the operator's decision. A release is immutable: `stage` refuses the same version with different content, and `activate`/`rollback` re-verify the release first.

## 8. What was tested, and what was not

* **Tested (repository suite, `Awid.Tests/Deploy/PackagingTests.cs`):** unit settings (accounts, dependencies, credentials, sandbox), credential names landing on the options the application validates, the example holding only
  placeholders, the real scripts under bash against fake publish output and a throw-away root: package contents, reproducibility, every verifier defect, stage/activate/rollback behaviour (never overwrites, never starts, atomic),
  and 23 configuration/account defects caught by `check` with no secret printed.
* **Exercised by hand in isolated containers (this session):** a real `dotnet publish` of both services, the package built twice from the same sources (byte-identical), the installer run for real inside a bare .NET
  runtime-dependencies container (no .NET installed), both real binaries started through the installer's links (the Runtime Manager failed closed on the missing registry setting; the Deploy API failed closed without its secrets and
  with a missing credentials directory), and the Deploy API started as an unprivileged account with no capabilities against a throw-away PostgreSQL, its secrets supplied only as credential files: its migrations ran, `/health` answered 200, and a protected
  endpoint answered 401 without the Gateway token. The process environment I passed held no secret and the log held none.
* **NOT tested, needs the Deploy VM:** systemd itself (`LoadCredential=` with these names, `AssertFileIsExecutable=`, the sandbox directives against the .NET runtime, `Type=simple`, restart back-off), real Docker/socket permissions,
  the network placement of section 5, the `/run/awid-runtime` socket group between the two accounts, and everything in `docs/deploy-operations.md` section 9.
