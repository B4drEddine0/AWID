# Migrating from MyTunnel

AWID is the new name of MyTunnel. The product, the tunnel protocol and its behaviour are the same. Authenticated and anonymous tunnels, limits, security policies and the database schema are unchanged. Existing settings, tokens and deployments keep working. This page lists what was renamed and what deliberately kept its old name.

## CLI users

| Before | Now |
|---|---|
| `mytunnel` / `mytunnel.exe` | `awid` / `awid.exe` |
| `%LOCALAPPDATA%\MyTunnel\bin` (installer) | `%LOCALAPPDATA%\AWID\bin` |
| `%APPDATA%\MyTunnel` (settings and stored token) | `%APPDATA%\AWID` |
| `MYTUNNEL_GATEWAY`, `MYTUNNEL_TOKEN`, `MYTUNNEL_CONFIG_DIR` | `AWID_GATEWAY`, `AWID_TOKEN`, `AWID_CONFIG_DIR` |
| .NET tool `MyTunnel.Cli` | .NET tool `Awid.Cli` |

On Linux and macOS the settings folder moves from `~/.config/MyTunnel` to `~/.config/AWID`.

### Settings and sign-in are copied automatically

The first time you run `awid http`, `login`, `logout`, `status` or `config`, it does the following:

* If `%APPDATA%\AWID` does not exist yet and `%APPDATA%\MyTunnel` contains settings, `awid` copies `config.json` and the stored access token into a new `%APPDATA%\AWID`. It prints a line saying so, and you stay signed in to the same gateway.
* The copy is made only once, and only while the AWID folder does not exist. An existing AWID configuration is never overwritten. A token you removed with `awid logout` does not come back from the old folder.
* `%APPDATA%\MyTunnel` is never changed or deleted. Delete it yourself when you no longer need the old CLI. `awid logout` reminds you if a token is still stored there.
* The token stays encrypted. On Windows it is DPAPI-protected for your Windows account, and the copy remains readable by `awid`. On Linux and macOS the copy is readable only by you (mode 600).
* If the copy fails, for example because a file is locked, nothing is created and `awid` tries again the next time.
* With `AWID_CONFIG_DIR` or `MYTUNNEL_CONFIG_DIR` set, that folder is used as it is and nothing is copied.

`awid --version` and `awid --help` never copy anything.

### Environment variables

`AWID_*` variables are read first. The older `MYTUNNEL_*` names are still read when the `AWID_*` name is unset or empty, so existing CI configuration keeps working. When both are set, `AWID_*` wins. `awid status` and `awid config` show which variable was used. Renaming them to `AWID_*` is recommended.

### Installed CLI

`install.ps1` installs `awid.exe` into `%LOCALAPPDATA%\AWID\bin`. It does not touch an earlier `mytunnel.exe`. If it finds one in `%LOCALAPPDATA%\MyTunnel\bin`, it says so. When you no longer need it, delete that folder and remove it from your user `PATH`. With the .NET tool, run `dotnet tool uninstall --global MyTunnel.Cli`, then install `Awid.Cli`.

## Gateway operators

No action is needed to upgrade an existing deployment. The renamed configuration keys still accept their old names:

| Setting | Read as | Still accepted |
|---|---|---|
| Control-plane connection string | `ConnectionStrings:Awid` (`ConnectionStrings__Awid`) | `ConnectionStrings:MyTunnel`, when the new one is unset |
| CSRF header on dashboard API calls | `X-Awid-Csrf` | `X-MyTunnel-Csrf` |
| Test database for `dotnet test` | `AWID_TEST_POSTGRES` | `MYTUNNEL_TEST_POSTGRES` |
| Dashboard dev proxy target (`npm run dev`) | `AWID_GATEWAY` | `MYTUNNEL_GATEWAY` |

These outputs changed name, and nothing in AWID reads them:

* The error header on gateway-generated responses is now `X-Awid-Error` (was `X-MyTunnel-Error`), and the plain-text error bodies start with `AWID:`. Update any monitoring that matches on them.
* The metrics meter is `Awid.Gateway` with the instruments `awid.requests`, `awid.request.duration`, `awid.registrations`, `awid.tunnels.active` and `awid.tunnels.anonymous`. The `mytunnel.*` names are gone. No exporter is configured by default.
* `/health` reports `"service": "Awid.Gateway"`.
* Log categories start with `Awid.` instead of `MyTunnel.`. Update any `Logging__LogLevel__MyTunnel...` overrides.
* The gateway image runs `Awid.Gateway.dll`.
* The CLI's WebSocket `User-Agent` is `awid-cli/<version>`, and the proof-of-concept pong reads "Hello from AWID Gateway!". The protocol version is still 1, and older CLIs work against new gateways and the other way round.

### Kept on purpose

| Name | Where | Why it stays |
|---|---|---|
| Compose project `mytunnel` | `deploy/docker-compose.yml` | It prefixes the volumes (`mytunnel_pgdata`, `mytunnel_caddy_data`, `mytunnel_caddy_config`). A new project name would start with an empty database and request new certificates. |
| PostgreSQL database and role `mytunnel` | compose, `docker-compose.dev.yml`, `pg_dump` examples | PostgreSQL creates them only on first start; existing volumes contain them. |
| Cookie `__Host-mytunnel`, its scheme, and the `mytunnel:session` claim | gateway | Part of every issued dashboard cookie; renaming them signs everyone out. |
| Data Protection application name `MyTunnel` | gateway | It isolates the keys that protect cookies; changing it invalidates them. |
| DPAPI entropy `MyTunnel.Cli.Credential.v1` | CLI | Needed to decrypt tokens stored by earlier versions. |
| EF Core migration `20261028161009_InitialControlPlane` | control plane | Migration IDs are recorded in `__EFMigrationsHistory`. Only the C# namespace changed; the schema is identical. |

## Repository and external resources

* The GitHub repository was renamed from `B4drEddine0/MyTunnel` to `B4drEddine0/AWID`. `$Repository` in `install.ps1` and the URLs in `README.md` name `B4drEddine0/AWID`. GitHub redirects the old URLs, but the installer accepts downloads only from the repository it names, so an `install.ps1` from before the rename refuses releases of the renamed repository. Fetch the installer from the `B4drEddine0/AWID` URL. Local clones still need `git remote set-url origin https://github.com/B4drEddine0/AWID.git`.
* Azure staging resources, their IP addresses, the sslip.io hostnames and the certificates keep their names (for example the resource group `<staging-resource-group>` in `docs/staging.md`). Nothing about them needs to change for the rename.
* Staging adds `awid.dev` and `*.awid.dev` next to the sslip.io names (`docs/staging.md`). Production still takes its domain from `PUBLIC_DOMAIN` in `deploy/.env`.
