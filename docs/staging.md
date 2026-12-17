# Staging (sslip.io and awid.dev)

**Staging only.** Use this to test AWID over the internet on a single VM. The production setup (`deploy/docker-compose.yml`, `deploy/Caddyfile`, `docs/deployment.md`) is unchanged.

Staging serves two hostname groups through the same Caddy and gateway. Each has its own certificate authority:

| Group | Names | Certificates | CA variable |
|---|---|---|---|
| sslip.io (`SSLIP_DOMAIN`) | `203-0-113-10.sslip.io`, `demo.` and `test.` of it | One per name, HTTP-01 / TLS-ALPN-01. No DNS credentials. Unchanged from before awid.dev was added. | `SSLIP_ACME_CA` |
| awid.dev (`PUBLIC_DOMAIN`) | `awid.dev` and `*.awid.dev` | Apex and wildcard, **DNS-01 only** through the Cloudflare API. The token is read from a Compose secret file. | `AWID_ACME_CA` |

Each group gets its certificates from exactly one explicit CA. Neither uses on-demand TLS, and neither can fall back to ZeroSSL.

**Why two CA variables:** Caddy only uses certificates stored for the CA it is configured with. With one shared variable, testing awid.dev against Let's Encrypt staging would also serve the sslip.io names with untrusted staging certificates, and every CLI using the sslip.io gateway would fail. With two, sslip.io stays on its production certificates while awid.dev is tested.

## What changes

| File | Role |
|---|---|
| `deploy/docker-compose.staging.yml` | Override layered on the production Compose file. It mounts `Caddyfile.staging` in place of `Caddyfile` (same mount target). It **requires** `SSLIP_ACME_CA`, `AWID_ACME_CA` and `SSLIP_DOMAIN`; none has a default. It mounts the secret `cloudflare_api_token` into Caddy only. It sets Caddy's `CLOUDFLARE_API_TOKEN` to a fixed non-secret value, so no token can reach the container's environment. |
| `deploy/Caddyfile.staging` | The two site blocks above. Both import one shared `(gateway)` snippet, so the proxy, body limit and log redaction are identical for both groups and the same as production. |
| `deploy/caddy.Dockerfile` | Shared with production. It pins Caddy 2.11.7 (builder and runtime images) and the Cloudflare DNS module `github.com/caddy-dns/cloudflare` v0.2.4. |
| `deploy/.env.staging.example` | Template for `deploy/.env.staging`, which is gitignored. A new VM starts both groups on the Let's Encrypt **staging** CA. It holds no token. |
| `deploy/caddy-preflight.sh` | Entrypoint of the staging Caddy container. It checks the token file's format without printing it, then runs Caddy (see [Token](#token)). |
| `deploy/secrets/cloudflare_api_token` | The Cloudflare token, on the VM only. `deploy/secrets/` is gitignored and excluded from both Docker build contexts (`.dockerignore`, `deploy/.dockerignore`). |

Unchanged from production:
* The Compose project is `mytunnel`, so the volumes are `mytunnel_pgdata`, `mytunnel_caddy_data` and `mytunnel_caddy_config`. These names are kept from before the AWID rename; changing them would start an empty database and request new certificates.
* PostgreSQL stays on the internal `backend` network with no published port.
* The gateway is not published either. Only Caddy publishes 80 and 443.
* The gateway runs as `Production`, so it still refuses `AllowAnonymousTunnels` and requires `https`.
* Session cookies are still `__Host-`/Secure, and the CLI still refuses plain `http://` for remote gateways.

The tests in `Awid.Tests/Gateway/StagingHostnameTests.cs` and the `deployment` CI job check these properties. The CI job checks:
* The merged configuration:
  * the project and volume names, ports, networks and the Caddyfile mount;
  * the two CA variables and that `ACME_CA` is gone;
  * that the secret is mounted into Caddy only, and Caddy's `CLOUDFLARE_API_TOKEN` is the fixed placeholder.
* That Compose refuses the configuration without `SSLIP_ACME_CA`, `AWID_ACME_CA` or `SSLIP_DOMAIN`.
* `caddy validate` on both `Caddyfile` and `Caddyfile.staging`, inside the pinned Caddy image.
* With a fake secret file:
  * its content is not in Caddy's environment or in the adapted config;
  * the token preflight is the entrypoint, and malformed files are stopped by it without being printed;
  * with the preflight bypassed, the Cloudflare module rejects a malformed file and its error shows the value, which proves the file content reaches the module;
  * a missing file stops the container, and nothing is created in its place.
* The preflight script itself, on Linux, against well-formed and malformed fake files (`StagingHostnameTests`).
* The adapted Caddy JSON, for all four combinations of Let's Encrypt staging and production across the two variables:
  * Every name has exactly one issuer: its own group's CA. There is no ZeroSSL and no on-demand TLS.
  * The sslip.io names keep HTTP-01 / TLS-ALPN-01, with no DNS provider.
  * The awid.dev names use only the Cloudflare DNS challenge, and the token appears only as the placeholder `{file./run/secrets/cloudflare_api_token}`.

## Hostnames

`SSLIP_DOMAIN` is the VM's public IPv4 address written with dashes, under sslip.io. For example, for 203.0.113.10 use `203-0-113-10.sslip.io`. sslip.io (also reachable as nip.io) answers DNS for any name that embeds an IP with that IP. Keep the value the existing staging VM already uses.

`PUBLIC_DOMAIN` is `awid.dev`. The gateway reads it as `Gateway:PublicDomain` and routes tunnels **only** as `<name>.awid.dev`. It accepts a single domain.

| Name | Certificate | Served by |
|---|---|---|
| `awid.dev` | yes (DNS-01) | gateway: dashboard, `/api`, `/tunnel`, `/health`, `/ready`. This is the CLI's gateway URL. |
| `<name>.awid.dev`, any name | yes (wildcard) | the tunnel registered as `<name>`, or a gateway `404 tunnel_not_found` if none is connected |
| `a.b.awid.dev` | **no** | the TLS handshake fails (a wildcard covers one label) |
| `203-0-113-10.sslip.io` | yes (HTTP-01) | the gateway's own endpoints, as before |
| `demo.` / `test.203-0-113-10.sslip.io` | yes (HTTP-01) | the gateway's own endpoints (the dashboard), **not** tunnels any more |
| any other `<name>.203-0-113-10.sslip.io` | **no** | the TLS handshake fails. Caddy has no certificate for it and never requests one on demand. |

### Old sslip.io CLIs and tunnel URLs

* **Old CLI gateway connections keep working.** A CLI configured with `https://<ip>.sslip.io` still logs in, connects to `/tunnel` and registers.
  * Its access token, account and reservations live in the database, which does not change.
  * The sslip.io apex keeps its trusted certificate, because `SSLIP_ACME_CA` stays on production.
  * The public URL it is given is now `https://<name>.awid.dev`.
* **Old sslip.io tunnel URLs stop working** once `PUBLIC_DOMAIN` is awid.dev. For example, `https://demo.<ip>.sslip.io/` now reaches the gateway's own pages, not the `demo` tunnel. The gateway routes one domain only, and this staging setup does not redirect old tunnel URLs: a redirect is not the same as proxying the tunnel.
  * Tell anyone who shared such a URL to use `https://<name>.awid.dev`.
  * Move CLIs to the new gateway URL with `awid config set gateway https://awid.dev`.

Consequences:
* Random subdomains (the default for `awid http <port>`) now work over HTTPS on awid.dev.
* **Anonymous tunnels** are on for awid.dev (`ANONYMOUS_TUNNELS_ENABLED=true`) and stay off on any other staging gateway: there, keep `ANONYMOUS_TUNNELS_ENABLED` unset, which is the default. The CLI then answers "This gateway requires an account". Enabling them is a separate decision. Before that, confirm that the gateway sees real client addresses (see `docs/deployment.md`).
* Reserved names (`demo`, …) are first come, first served like any unreserved subdomain. Reserve the ones you use in a dashboard project.
* Use the dashed form for sslip.io names. `demo.203.0.113.10.sslip.io` resolves to the same IP, but it is a different name and has no certificate.
* Use a **static** public IP. On Azure, a dynamic IP can change when the VM is deallocated. The sslip.io names and the awid.dev records then point at the wrong place.
* To add a fixed sslip.io name, add it to the sslip.io site line in `deploy/Caddyfile.staging` and to the expected list in `StagingHostnameTests`. It must be a valid subdomain (3–63 characters) and not in `Gateway:ReservedSubdomains`.

## Cloudflare DNS and token

### DNS records

In the `awid.dev` zone (the zone must be **active** on Cloudflare, with its nameservers delegated):

| Type | Name | Value | Proxy status |
|---|---|---|---|
| A | `awid.dev` | the VM's static IP | **DNS only** (grey cloud) |
| A | `*.awid.dev` | the VM's static IP | **DNS only** (grey cloud) |
| CAA (recommended) | `awid.dev` | `0 issue "letsencrypt.org"` | |

Keep the records **DNS only** for now. The Cloudflare proxy (orange cloud) is a separate, later step; see step 6 of the sequence below. Through the proxy:
* Caddy sees Cloudflare's addresses instead of the clients'. All clients then share the per-IP limits, unless Caddy is configured to trust Cloudflare's ranges and `CF-Connecting-IP`, and it is not.
* Responses that take longer than about 100 s fail with error 524.
* Cloudflare may cache tunnelled responses that have static file extensions.

DNS-01 does not need the records to be proxied; it creates a temporary `_acme-challenge` TXT record through the API.

### Token

The token must be a Cloudflare **API token**, never the Global API Key, created with:
* Permissions: **Zone → DNS → Edit** and **Zone → Zone → Read**
* Zone Resources: **Include → Specific zone → awid.dev**
* Recommended: **Client IP Address Filtering** limited to the VM's static IP, and a **TTL** (end date), so a leaked token is useless elsewhere and expires.

Nothing else. With this token, Caddy can only change DNS records of awid.dev.

#### How the token reaches Caddy

* The token is stored in `deploy/secrets/cloudflare_api_token` on the VM. The file holds only the token, is owned by you, and has mode 600 inside a mode-700 folder.
* Compose mounts that file **read-only into the Caddy container only**, at `/run/secrets/cloudflare_api_token`. The gateway, PostgreSQL and migrations never see it.
* `deploy/Caddyfile.staging` reads it as `{file./run/secrets/cloudflare_api_token}`.
  * That is resolved when Caddy starts, inside the Cloudflare module.
  * One trailing newline (LF or CRLF) is ignored; anything else in the file counts as part of the token.
* Caddy's `CLOUDFLARE_API_TOKEN` variable is the fixed value `unused-in-staging-see-cloudflare_api_token-secret`, set by the override. Production's `deploy/docker-compose.yml` requires the variable, which is why `deploy/.env.staging` keeps the placeholder `unused-in-staging`.
* The secret file assumes the default Docker setup, where root in the container can read the bind-mounted file. Step 3 checks this. Under rootless Docker or user-namespace remapping, the file would need different ownership.

#### Where the token does not appear

* The adapted configuration (`caddy adapt`, `/config/caddy/autosave.json` in `mytunnel_caddy_config`) and Caddy's admin API contain only the placeholder.
* It is not in the container's environment, so `docker inspect`, `docker exec caddy env` and `/proc/<pid>/environ` do not show it.
* It is not in `docker compose config`, which shows only the secret's file path.
* It is not in the image or in any build context.
* It is never on a command line or in shell history, if you create the file as in step 1.

**Still able to read it:** root and members of the `docker` group, for example with `docker exec caddy cat /run/secrets/cloudflare_api_token`. They control the host anyway.

#### The malformed-token leak is NOT fixed by the secret file

The Cloudflare module rejects a value that is not a well-formed token, and its error message **contains the whole value**: "API token '…' appears invalid". The file approach does not change this; it was verified with fake values.
* Rejected values: two trailing newlines, a trailing space, two lines, quotes, a truncated token, or any non-token text.
* Where the message goes: `caddy validate` output, and Caddy's log, which Docker stores on disk.
* An empty or missing file fails without exposing anything. The log names only the file path, and the message shows an empty value.

Two checks therefore stop a malformed file before the module sees it. Both print only a verdict, never the file:
* **On the host**, by hand, in step 2.
* **In the container, automatically**, before every start. `deploy/caddy-preflight.sh` is the Caddy container's entrypoint in the staging override, mounted read-only. It checks the token file, then runs the requested command (by default the image's unchanged `caddy run ...`).
  * The same applies to every `$C run ... caddy ...` command, including `caddy validate`.
  * A malformed or missing file stops the container with `caddy-preflight: ...` and exit code 64.

Both checks use the same rule, independent of the locale (`LC_ALL=C`):
* the token as a single line, with at most one trailing LF (no CR);
* either a `cfut_`/`cfat_` token, or a classic token of 35–50 letters, digits, `-` or `_`.

Every value they accept is accepted by the module too, so the module never gets to print one.

The preflight is bypassed only if you override the entrypoint (`$C run --entrypoint ...`), or if you start Caddy without the staging override. Do neither with a real token.

If Caddy ever logs "appears invalid", treat the token as exposed: roll it in Cloudflare, write the new one to the file, and run `$C up -d caddy`.

## Certificates and their limits

* **sslip.io group:** Caddy requests one certificate per name, three in total.
  * The CA connects to the VM on port 80 (HTTP-01) or 443 (TLS-ALPN-01) from its own servers. **Ports 80 and 443 must be open to the internet while certificates are issued and renewed.**
* **awid.dev group:** two certificates, `awid.dev` and `*.awid.dev`, through DNS-01.
  * The CA reads a TXT record that Caddy creates through the Cloudflare API, so it does not need ports 80 or 443.
  * The awid.dev names never fall back to HTTP-01 or TLS-ALPN-01.
* All certificates are kept in `mytunnel_caddy_data`, stored per CA, and renewed automatically.
  * Existing sslip.io certificates from the CA in `SSLIP_ACME_CA` are reused.
  * Certificates from another CA stay stored but unused, until a variable names that CA again.
* **sslip.io and nip.io are not on the Public Suffix List** (checked 2026-10-29). Let's Encrypt therefore counts every user of the service as one "registered domain".
  * The normal limit is 50 certificates per registered domain per 7 days.
  * The sslip.io operator states that Let's Encrypt raised their limit to 250,000 per week. That is their claim and has not been verified.
  * If the shared limit is reached, issuance fails until it refills. That is outside your control.
* awid.dev is your own registered domain, so its limit of 50 certificates per 7 days is yours alone.
* Your own Let's Encrypt production limits:
  * 5 certificates per identical set of names per 7 days.
  * 5 failed validations per name per hour.

  Prove issuance on the staging CA first, and do not delete `mytunnel_caddy_data` (`down -v`) or keep recreating Caddy.
* sslip.io is a free third-party DNS service without an SLA. If its DNS is unavailable, the sslip.io names do not resolve; awid.dev is not affected.
* The sslip.io names are not secret. Anyone who knows the IP can guess them.
* Because sslip.io is not a public suffix, sites of other sslip.io users can set cookies scoped to `.sslip.io`. The dashboard session uses a `__Host-` cookie, which sibling hosts cannot overwrite. This is acceptable for testing, not for real users.

### Which CA is used (and why there is no ZeroSSL fallback)

By default Caddy chooses its issuers itself: Let's Encrypt production, and, when an email is configured, ZeroSSL as a fallback. The global `acme_ca` option narrows that to one CA in current Caddy source (`caddyconfig/httpcaddyfile/tlsapp.go`, checked 2026-10-29). There is a catch, though. A policy that ends up with *no* issuers falls back at runtime to `DefaultIssuersProvisioned` (`modules/caddytls/automation.go`), which is Let's Encrypt **production**. Relying on that global option is therefore not a safe guarantee for a staging test.

`deploy/Caddyfile.staging` therefore sets the issuer explicitly in **each** site's `tls` block: `issuer acme { dir {$SSLIP_ACME_CA} ... }` for sslip.io, and `issuer acme { dir {$AWID_ACME_CA} ... }` for awid.dev. An automation policy with explicit issuers uses only those (`automation.go`: defaults apply only when the issuer list is empty).

* Both variables are required by the override (`${SSLIP_ACME_CA:?...}`, `${AWID_ACME_CA:?...}`). Forgetting either stops Compose with an error instead of silently choosing a CA. The same applies to `SSLIP_DOMAIN`. The old shared `ACME_CA` is no longer read; step 1 moves its value into `SSLIP_ACME_CA` and then removes it.
* Retries: the ACME issuer's `test_dir` is used when retrying failed challenges. It defaults to the Let's Encrypt staging directory. Retries therefore stay on the configured CA or Let's Encrypt staging and never go to ZeroSSL.
* CI evidence: the `deployment` job adapts `Caddyfile.staging` inside the built Caddy image for every combination of the staging and production URLs in the two variables. It fails unless:
  * every name of each group is covered by a policy whose only issuer is `acme` with exactly that group's `ca`;
  * each group has the expected challenges.

  This checks the configuration Caddy actually loads. Seeing which CA really issues the certificates still requires a live VM (step 4 below).

### The CLI cannot use staging certificates

Let's Encrypt staging certificates chain to roots that are deliberately untrusted. The `awid` CLI uses .NET's default certificate validation, for its WebSocket (`Awid.Cli/Tunnel/TunnelClient.cs`) and its HTTP calls (`Awid.Cli/CliApp.cs`). It has no option to skip validation. Against a staging certificate:
* `awid login` fails.
* `awid http` keeps reconnecting.

Browsers show a certificate warning. Test *issuance* on staging with the `openssl` checks below. Test the *CLI and dashboard* only after switching to production certificates.

## Sequence

On the existing staging VM, whose sslip.io names already have production certificates:

1. **Keep sslip.io on the production CA.** Step 1 below moves the existing `ACME_CA` value (production) into `SSLIP_ACME_CA`, then removes `ACME_CA`.
2. **Start AWID on Let's Encrypt staging.** Set `AWID_ACME_CA` to the staging directory and start (steps 1–3 below).
3. **Verify the apex and wildcard certificates** (step 4): staging issuer for awid.dev, unchanged production issuer for sslip.io.
4. **Switch only AWID to Let's Encrypt production** ([Switching awid.dev to production](#switching-awiddev-to-production)).
5. **Verify the dashboard, CLI and tunnel connectivity** on awid.dev, and that old CLIs still connect through the sslip.io gateway URL.
6. **Later, and separately:** turn on the Cloudflare proxy (orange cloud), together with trusted client-IP handling in Caddy and the gateway. This is not part of this setup. Until then, keep both records DNS only.

On a new VM, both groups start on staging (the example file's values). Switch each group to production on its own, after its checks pass.

Run these commands on the VM from the repository root. They deploy the stack; run them only when you intend to. Complete the [Azure checklist](#azure-checklist) and the [DNS records](#dns-records) first. No command below prints a secret.

### 1. Environment file and secret file

The same block works on a new VM and on the VM that already runs the sslip.io-only staging. On the existing VM, it keeps the file and leaves these alone:
* the ACME email, the database password and the sslip.io hostname;
* the CA your sslip.io certificates come from.

Do not copy the example over an existing file.

```bash
f=deploy/.env.staging
if [ ! -e "$f" ]; then
  # First start only. On the existing VM this whole block is skipped, so its ACME_EMAIL and
  # POSTGRES_PASSWORD (which must never change; see "Database password" in the checklist) stay as they are.
  ( umask 077; cp deploy/.env.staging.example "$f" )
  read -rp 'ACME contact email (a real address you read): ' EMAIL
  sed -i "s|^ACME_EMAIL=.*|ACME_EMAIL=$EMAIL|" "$f"
  read -rp 'Static public IPv4 of this VM: ' IP
  sed -i "s|^SSLIP_DOMAIN=.*|SSLIP_DOMAIN=${IP//./-}.sslip.io|" "$f"
  # Generated straight into the file, never displayed.
  sed -i "s/^POSTGRES_PASSWORD=$/POSTGRES_PASSWORD=$(openssl rand -hex 32)/" "$f"
fi
chmod 600 "$f"
for k in SSLIP_DOMAIN SSLIP_ACME_CA AWID_ACME_CA CLOUDFLARE_API_TOKEN; do
  grep -q "^$k=" "$f" || echo "$k=" >> "$f"
done

# Existing VM: the sslip.io name was PUBLIC_DOMAIN, and the sslip.io CA was the shared ACME_CA. Both move into
# their new variables, but only into empty ones, and ACME_CA is removed only once SSLIP_ACME_CA holds a value.
old_domain=$(sed -n 's/^PUBLIC_DOMAIN=//p' "$f" | tail -n 1)
old_ca=$(sed -n 's/^ACME_CA=//p' "$f" | tail -n 1)
if ! grep -q '^SSLIP_DOMAIN=.' "$f"; then
  case "$old_domain" in *.sslip.io) sed -i "s|^SSLIP_DOMAIN=.*|SSLIP_DOMAIN=$old_domain|" "$f" ;; esac
fi
if ! grep -q '^SSLIP_ACME_CA=.' "$f" && [ -n "$old_ca" ]; then
  sed -i "s|^SSLIP_ACME_CA=.*|SSLIP_ACME_CA=$old_ca|" "$f"     # sequence step 1: sslip.io keeps its CA
fi
grep -q '^SSLIP_ACME_CA=.' "$f" && sed -i '/^ACME_CA=/d; /^# *ACME_CA=/d' "$f"
sed -i "s|^PUBLIC_DOMAIN=.*|PUBLIC_DOMAIN=awid.dev|" "$f"
# Sequence step 2: awid.dev starts on Let's Encrypt staging, independently of SSLIP_ACME_CA.
sed -i "s|^AWID_ACME_CA=.*|AWID_ACME_CA=https://acme-staging-v02.api.letsencrypt.org/directory|" "$f"
# Not the token: production's Compose file requires the variable, staging ignores it (see "Token").
sed -i "s|^CLOUDFLARE_API_TOKEN=.*|CLOUDFLARE_API_TOKEN=unused-in-staging|" "$f"

# The Cloudflare token, into its own file: typed or pasted without echo, written by a shell builtin
# (never on a command line, never in history), with no trailing newline.
install -d -m 700 deploy/secrets
read -rsp 'Cloudflare API token: ' CF && echo
( umask 077; printf '%s' "$CF" > deploy/secrets/cloudflare_api_token )
unset CF
chmod 600 deploy/secrets/cloudflare_api_token

S=$(sed -n 's/^SSLIP_DOMAIN=//p' "$f")   # reads only this value; do not source the whole file
D=awid.dev
C="docker compose -f deploy/docker-compose.yml -f deploy/docker-compose.staging.yml --env-file deploy/.env.staging"
```

If `SSLIP_ACME_CA` is still empty afterwards (an existing file without `ACME_CA`), Compose refuses to start. Set it by hand to the directory your sslip.io certificates came from.

Always pass both `-f` files and `--env-file`, as `$C` does. Without the override, Caddy loads the production Caddyfile, and the gateway and Caddy no longer agree on the hostnames.

### 2. Check DNS, the token file and the effective configuration, before Caddy starts

```bash
getent hosts "$S" "demo.$S" "test.$S"                     # all three must print the VM's public IP
getent hosts "$D" "probe.$D"                              # both must print the VM's public IP (not Cloudflare's: DNS only)
# A real contact address: no placeholder (REPLACE, <...>, example.com), nothing but an address.
LC_ALL=C grep -qE '^ACME_EMAIL=[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}$' "$f" \
  && ! LC_ALL=C grep -qiE '^ACME_EMAIL=.*(replace|example\.(com|net|org)$)' "$f" && echo email-ok || echo email-BAD   # must print email-ok
grep -c '^POSTGRES_PASSWORD=.\+' "$f"                     # must print 1 (set, value not shown)
grep -c '^ANONYMOUS_TUNNELS_ENABLED=true' "$f"            # must print 0
grep -c '^ACME_CA=' "$f"                                  # must print 0 (moved into SSLIP_ACME_CA)
grep -c '^SSLIP_DOMAIN=203-0-113-10\.' "$f"               # must print 0 (the documentation address)
stat -c %a "$f" deploy/secrets deploy/secrets/cloudflare_api_token   # must print 600, 700, 600
git check-ignore -q deploy/secrets/cloudflare_api_token && echo ignored-by-git       # must print ignored-by-git
# Token format, judged without printing it, with the same rule as the container's preflight (deploy/caddy-preflight.sh).
# Must print token-format-ok; anything else: fix the file, do not start Caddy.
t=deploy/secrets/cloudflare_api_token
[ "$(grep -c '' "$t")" = 1 ] && LC_ALL=C grep -qE '^(cf(ut|at)_[A-Za-z0-9_-]{32,255}[A-Za-z0-9_-]?|[A-Za-z0-9_-]{35,50})$' "$t" \
  && echo token-format-ok || echo token-format-BAD
$C --profile tools config --quiet                         # merged config is valid (prints nothing)
# The next lines print single matching lines only; do not drop the grep (the full output is long and
# includes the database connection string).
$C config caddy | grep -B2 'target: /etc/caddy/Caddyfile' # source must end in deploy/Caddyfile.staging
$C config caddy | grep -E '^ +(SSLIP_ACME_CA|AWID_ACME_CA|SSLIP_DOMAIN|PUBLIC_DOMAIN|CLOUDFLARE_API_TOKEN):'
#   SSLIP_ACME_CA: the CA your sslip.io names already use (acme-v02, production, on the existing VM),
#   AWID_ACME_CA: acme-staging-v02, your existing sslip.io name, awid.dev,
#   CLOUDFLARE_API_TOKEN: unused-in-staging-see-cloudflare_api_token-secret
$C config | grep 'published'                              # only Caddy's 80 and 443 may appear
```

Do not continue unless every line matches.

Optional: check that Cloudflare accepts the token, without putting it on a command line. The header is passed through a file descriptor, and only the status is printed:

```bash
curl -sS -H @<(printf 'Authorization: Bearer %s\n' "$(cat deploy/secrets/cloudflare_api_token)") \
  https://api.cloudflare.com/client/v4/user/tokens/verify | grep -o '"status":"[a-z]*"'   # must print "status":"active"
```

### 3. Build, validate, start

```bash
$C --profile tools build
$C run --rm --no-deps caddy caddy list-modules | grep -c '^dns.providers.cloudflare$'   # must print 1
$C run --rm --no-deps caddy test -r /run/secrets/cloudflare_api_token && echo secret-readable   # must print secret-readable
$C run --rm --no-deps caddy env | grep -c '^CLOUDFLARE_API_TOKEN=unused-in-staging-see-cloudflare_api_token-secret$'   # must print 1
# Runs behind the token preflight like every command above; a malformed file stops here with "caddy-preflight: ...".
$C run --rm --no-deps caddy caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile 2>&1 | tail -1   # Valid configuration
$C up -d postgres
$C --profile tools run --rm migrate
$C up -d gateway caddy            # awid.dev certificates from AWID_ACME_CA (staging); sslip.io keeps its certificates
$C logs -f caddy                  # wait for "certificate obtained successfully" for awid.dev and *.awid.dev
```

`caddy validate` provisions the Cloudflare module with the real token, but it does not contact Cloudflare. That the token works is shown by the optional `tokens/verify` check and, finally, by issuance.

sslip.io names that already have a certificate from `SSLIP_ACME_CA` in `mytunnel_caddy_data` are not requested again.

### 4. Check the certificates (TLS verification stays on)

```bash
for h in "$S" "demo.$S" "test.$S" "$D" "probe.$D"; do
  echo | openssl s_client -connect "$h:443" -servername "$h" 2>/dev/null | openssl x509 -noout -subject -issuer -enddate -ext subjectAltName
done
# sslip.io: each subject/SAN is that exact hostname, and the issuer is NOT "(STAGING)" (still production).
# awid.dev: the SAN is awid.dev or *.awid.dev, and the issuer contains "(STAGING)" while AWID_ACME_CA is staging.
curl -fsS "https://$S/ready"                                # trusted: the sslip.io gateway keeps working for old CLIs
curl -sS -o /dev/null -w '%{http_code}\n' "http://$S/"      # 3xx: port 80 reaches Caddy, which redirects to https
curl -sS -o /dev/null "https://$D/"                         # expected to FAIL certificate verification: staging is untrusted
```

`openssl x509` only prints the certificate and does not trust it. Do not use `curl -k` or any other option that disables verification.

## Switching awid.dev to production

Only do this once every check in step 4 passes. Only `AWID_ACME_CA` changes; `SSLIP_ACME_CA` stays as it is.

```bash
sed -i 's|^AWID_ACME_CA=.*|AWID_ACME_CA=https://acme-v02.api.letsencrypt.org/directory|' deploy/.env.staging
$C config caddy | grep -E '^ +(SSLIP_ACME_CA|AWID_ACME_CA):'   # both must now show acme-v02.api.letsencrypt.org
$C up -d caddy                    # recreates Caddy with the new environment
$C logs -f caddy                  # wait for "certificate obtained successfully" for awid.dev and *.awid.dev
```

Use `up -d caddy`, not `docker compose restart`. `restart` reuses the existing container and its old environment, so Caddy would keep the staging CA.

On a new VM, switch `SSLIP_ACME_CA` the same way, as a separate step, once its own checks pass.

Then check with full verification:

```bash
curl -fsS "https://$D/ready"                          # {"status":"Ready"}: trusted certificate, gateway and database up
curl -fsS "https://$S/ready"                          # the sslip.io name still works
curl -sS -o /dev/null -w '%{http_code}\n' "https://probe.$D/"   # 404 (tunnel_not_found) with a trusted wildcard certificate
curl -sS -o /dev/null "https://nope.$S/"              # expected to FAIL with a TLS error (no certificate, by design)
```

Now test the dashboard, the CLI and a tunnel:
1. Open `https://awid.dev/` and sign in. Accounts from the sslip.io period carry over, but the dashboard cookie is per host, so you sign in again.
2. Create a project and reserve `demo`.
3. On your own machine, run the CLI:

```powershell
awid config set gateway https://awid.dev
awid login
awid http 5019 --subdomain demo
curl https://demo.awid.dev/
awid http 5019                        # a random name, e.g. https://k3j9x2m7q1z8.awid.dev
```

4. Old-CLI check: with a CLI still configured for `https://<ip>.sslip.io`, `awid http 5019 --subdomain demo` connects and prints `https://demo.awid.dev`. The old `https://demo.<ip>.sslip.io` URL no longer reaches the tunnel (see [Old sslip.io CLIs and tunnel URLs](#old-sslipio-clis-and-tunnel-urls)).

Until you have done this, it is unverified. CI validates the configuration and images but never obtains a certificate.

## If issuance fails or the hostname is wrong

Avoid repeated certificate requests:

1. Stop new attempts: `$C stop caddy`. Do not delete `mytunnel_caddy_data`, do not run `down -v`, and do not keep recreating Caddy. Each start makes fresh attempts.
2. Read the reason: `$C logs caddy | grep -iE 'error|challenge|rateLimited|urn:ietf:params:acme'`. Common causes:
   * sslip.io names: DNS does not point at the VM, port 80 or 443 is closed in the NSG.
   * awid.dev names:
     * the token lacks Zone → DNS → Edit or Zone → Zone → Read on awid.dev, or is restricted to another zone;
     * the token's IP filter excludes the VM;
     * the zone is not active on Cloudflare yet;
     * a CAA record excludes Let's Encrypt.
   * `ACME_EMAIL` is a placeholder.
   * A rate limit was hit.

   If the log says "placeholder: failed to read file", the secret file is missing or unreadable in the container. Rerun the checks in steps 2 and 3. If it says the API token "appears invalid", that line contains the file's content: treat the token as exposed (see [Token](#token)) and do not share the output.
3. DNS:
   * Run `getent hosts "demo.$S" "$D"` on the VM and resolve the same names from your own machine. They must match the static IP shown in the Azure portal.
   * If an sslip.io name differs, fix `SSLIP_DOMAIN` with the `sed` line from step 1, then run `$C up -d caddy`.
   * If awid.dev resolves to Cloudflare addresses, switch both records to DNS only.
   * Only the dashed form of the sslip.io names works.
4. Ports: from your own machine, `curl -sS -o /dev/null -w '%{http_code}\n' http://$S/` must give a 3xx.
5. Retry awid.dev on the **staging** CA: set `AWID_ACME_CA` back to the staging URL, run `$C up -d caddy`, and repeat step 4. Return to production only after it passes. `SSLIP_ACME_CA` is not affected.
6. Rate-limited: stop and wait for the limit to refill (see "Certificates and their limits"). The staging CA keeps working meanwhile.

## Azure checklist

The setup is one Ubuntu 24.04 x64 VM; see `docs/deployment.md` for sizing. Building the images needs about 4 GiB of RAM, or add swap.

| Item | Do this | Check |
|---|---|---|
| Resource group | Put **everything** in one dedicated group, e.g. `<staging-resource-group>`. | `az resource list -g <staging-resource-group> -o table` lists only staging resources |
| Static public IP | Use a Standard-SKU public IP with static allocation, attached to the VM's NIC. | The IP stays the same after the VM is stopped and deallocated |
| DNS | `SSLIP_DOMAIN` is that IP in dashed form under sslip.io. `awid.dev` and `*.awid.dev` are DNS-only A records to the same IP. | `getent hosts "$S" "demo.$S" "test.$S" "$D" "probe.$D"` returns the IP, on the VM and from your machine |
| NSG inbound | Allow 22/tcp from **your IP only**. Allow 80/tcp and 443/tcp from **Any**. Allow nothing else. The sslip.io names need both ports for issuance and renewal (awid.dev's DNS-01 needs neither). Visitors of awid.dev need 443. | `az network nsg rule list -g <staging-resource-group> --nsg-name <nsg> -o table` |
| Private PostgreSQL and gateway | Add no NSG rule or `ports:` entry for 5432 or 8080. Compose publishes only Caddy's 80 and 443. | `$C config \| grep published` shows only 80 and 443. CI checks the merged configuration too. |
| Database password | Generate it into `deploy/.env.staging` **before the first start** (step 1). PostgreSQL applies `POSTGRES_PASSWORD` only when it creates the `pgdata` volume. Changing it later does not change the database password; the gateway and migrations then fail to log in. | `grep -c '^POSTGRES_PASSWORD=.\+' deploy/.env.staging` prints 1 |
| Persistent volumes | `mytunnel_pgdata` (database) and `mytunnel_caddy_data` / `mytunnel_caddy_config` (certificates, ACME account) are named Docker volumes on the VM's OS disk. They survive container recreation and `down` (without `-v`). They are lost with the disk, and nothing backs them up. Back them up before changing the setup. | `docker volume ls` shows `mytunnel_pgdata`, `mytunnel_caddy_data`, `mytunnel_caddy_config` |
| Secrets | `deploy/.env.staging` (database password) and `deploy/secrets/cloudflare_api_token` (Cloudflare token) stay on the VM with mode 600. Both are gitignored; never commit them or copy them elsewhere. `docker compose config`, `docker inspect` and `docker exec … env` print environment values such as the database password in plain text: filter them with `grep` as this guide does, and never paste their output. See [Token](#token). | `stat -c %a deploy/.env.staging deploy/secrets/cloudflare_api_token` prints 600 twice |
| Open registration | Anyone who can reach 443 can create an account. Keep the test window short. Restricting 443 to your own IPs also blocks visitors of your tunnels. | |
| Cost | Set a budget alert. Note that **deallocating stops compute charges only**: the disk and the static IP are billed until deleted. | Cost Management |

### Cleanup

```bash
az group list -o table                                # find the staging group
az resource list -g <staging-resource-group> -o table      # check exactly what will be deleted
az group delete --name <staging-resource-group> --yes      # VM, OS disk (with all volumes), NIC, public IP, NSG, VNet
az group list -o table                                # confirm it is gone
```

* Also check for groups Azure created for you, such as `NetworkWatcherRG`, and anything you created outside the staging group.
* Check Cost Management a day later.
* In Cloudflare, delete the staging API token and point or remove the awid.dev records. On the VM, `shred -u deploy/secrets/cloudflare_api_token` if the VM is kept.
* On your machine, run `awid logout` to remove the stored token.
* sslip.io needs no cleanup, and the certificates simply expire.

## Moving to production

Stop using the override and `deploy/.env.staging`, then follow `docs/deployment.md` with `deploy/.env`. The production Caddyfile issues the wildcard certificate through its own default issuers. The staging certificates stay in `mytunnel_caddy_data`, unused. Both setups use the Compose project `mytunnel`, so the database volume `mytunnel_pgdata` is shared. Accounts created during staging carry over, unless you remove the volume first. `POSTGRES_PASSWORD` in `deploy/.env` must then equal the one the volume was created with.
