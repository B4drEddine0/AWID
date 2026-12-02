# AWID staging upgrade runbook (sslip.io-only staging → sslip.io + awid.dev)

> **A maintainer's runbook** for upgrading one particular staging VM from the MyTunnel-era stack to AWID. It is kept as a worked example; adapt the names, paths and addresses to your own environment.

Upgrades the existing Azure staging VM from the sslip.io-only MyTunnel staging stack to AWID with `awid.dev` and
`*.awid.dev`, following `docs/staging.md`. Source of truth: the committed AWID code (commit `1a664ba` or later on
`main`), in particular `deploy/docker-compose.yml`, `deploy/docker-compose.staging.yml`, `deploy/Caddyfile.staging`,
`deploy/caddy-preflight.sh`, `deploy/caddy.Dockerfile` and `deploy/.env.staging.example`.

## How to use this runbook

Every command block carries exactly one label:

| Label | Meaning |
|---|---|
| **INSPECT** | Reads only. Safe at any time. |
| **MODIFY** | Changes files, images or configuration on the VM. No effect on users. |
| **DOWNTIME** | Restarts something users depend on. Announce it first. |
| **DESTRUCTIVE** | Overwrites data. Rollback last resort only. |

Each block lists **Expect** (what a good result looks like) and **Stop if** (do not continue; see [Rollback](#rollback)).
Run every VM command with `bash` from the repository root, in a normal shell (never with `set -x` or `bash -x`:
tracing prints expanded arguments, which would include the Cloudflare token in Phase 3).

### Never run

* `docker compose down -v`, `docker volume rm`, `docker volume prune`, `docker system prune --volumes`
* any `docker compose up` that names `postgres`, or any `up` / `run` without `--no-deps`
* `docker compose run --entrypoint ...` while the real token is installed (it skips the token preflight)
* `cat`, `less`, `docker exec ... cat` or any other command that shows `deploy/secrets/cloudflare_api_token`
* `docker compose config` without a `grep` behind it (the full output contains the database connection string)

### What users notice

* **Phase 5** (seconds): the gateway and Caddy are recreated. Every connected tunnel drops; CLIs reconnect by
  themselves. From then on, the gateway gives out `https://<name>.awid.dev` tunnel URLs.
* **Old sslip.io tunnel URLs stop routing from Phase 5 on.** `https://demo.<ip>.sslip.io/` then serves the
  dashboard, not the tunnel: the gateway routes tunnels on its single `PublicDomain` (awid.dev) only. There is no
  redirect. The sslip.io **gateway** URL (`https://<ip>.sslip.io`) keeps working, with its trusted certificate, so
  old CLIs still connect through it; they are given awid.dev tunnel URLs.
* **Between Phase 5 and Phase 7**, awid.dev certificates come from Let's Encrypt **staging** (untrusted): visitors of
  awid.dev tunnel URLs get certificate errors. Keep that window short.
* **Phase 7** (1–2 seconds): Caddy is recreated once more, for every HTTPS name.

### Facts this runbook relies on (checked against the committed code)

* Compose project `name: mytunnel`; services `postgres`, `migrate` (profile `tools`), `gateway`, `caddy`; volumes
  `pgdata`, `caddy_data`, `caddy_config` → `mytunnel_pgdata`, `mytunnel_caddy_data`, `mytunnel_caddy_config`.
* The `postgres` service definition and the database schema are unchanged since commit `7bcb8ec`: the only EF Core
  migration, `20261028161009_InitialControlPlane`, differs in its C# namespace only, so `migrate` applies nothing.
* The dashboard cookie, its scheme and the Data Protection application name are unchanged, so sessions and access
  tokens stay valid.
* The Caddy image stores data under `/data/caddy` (`XDG_DATA_HOME=/data`) and config under `/config/caddy`.
  Certificates live in `/data/caddy/certificates/<ca-key>/<hostname>/`, ACME accounts in
  `/data/caddy/acme/<ca-key>/users/<email>/`. `<ca-key>` is the ACME directory URL without its scheme, with `/`
  replaced by `-` (certmagic `issuerKey`): `https://acme-v02.api.letsencrypt.org/directory` →
  `acme-v02.api.letsencrypt.org-directory`. Phase 0 verifies the directories on the VM instead of assuming them.
* Staging certificates for sslip.io exist only for the three fixed names (`<ip>.sslip.io`, `demo.` and `test.`).
  There is no sslip.io wildcard certificate.
* All staging Compose commands use both files and the staging environment file (the `$C` variable below). The
  relative paths in the staging override (`./Caddyfile.staging`, `./caddy-preflight.sh`,
  `./secrets/cloudflare_api_token`) resolve against `deploy/`, the directory of the first Compose file.

### Assumptions (Phase 0 checks each one)

* Ubuntu 24.04, Docker Engine with the Compose v2 plugin, your user in the `docker` group (else prefix `sudo`).
* The repository is cloned at `~/MyTunnel`, on branch `main`, at the sslip.io-only staging commit (`7bcb8ec` or
  older), running with `deploy/docker-compose.staging.yml` and `deploy/.env.staging`.
* `deploy/.env.staging` has `PUBLIC_DOMAIN=<ip>.sslip.io`, `ACME_CA=https://acme-v02.api.letsencrypt.org/directory`
  (production), and no `ANONYMOUS_TUNNELS_ENABLED=true`.
* The `awid.dev` zone is active on Cloudflare. DNS records and the API token (Phase 2) are created by you in the
  Cloudflare dashboard.

---

## Session setup

Run at the start of **every** SSH session. Phases 0 and 1 use the first block; from Phase 1 on, use the second.

**INSPECT** (before Phase 1 has created the backup folder):

```bash
cd ~/MyTunnel
C="docker compose -f deploy/docker-compose.yml -f deploy/docker-compose.staging.yml --env-file deploy/.env.staging"
S=$(sed -n 's/^PUBLIC_DOMAIN=//p' deploy/.env.staging | tail -n 1)
SSLIP_CA_KEY=$(sed -n 's/^ACME_CA=//p' deploy/.env.staging | tail -n 1 | sed -E 's#^[A-Za-z]+://##; s#/+#-#g; s#-+$##' | tr 'A-Z' 'a-z')
echo "sslip=$S ca-key=$SSLIP_CA_KEY"
```

* Expect: `sslip=<your-ip-with-dashes>.sslip.io ca-key=acme-v02.api.letsencrypt.org-directory`.
* Stop if: either value is empty, or `ca-key` contains `staging`.

**INSPECT** (from Phase 1 on; reads the values recorded in the backup folder):

```bash
cd ~/MyTunnel
C="docker compose -f deploy/docker-compose.yml -f deploy/docker-compose.staging.yml --env-file deploy/.env.staging"
B=$(ls -1d "$HOME"/awid-upgrade-backup-* | tail -n 1)
S=$(cat "$B/sslip-domain")
SSLIP_CA_KEY=$(cat "$B/sslip-ca-key")
D=awid.dev
echo "backup=$B sslip=$S ca-key=$SSLIP_CA_KEY"
```

* Expect: the backup folder from Phase 1 and the same two values as before.
* Stop if: `ls` reports no backup folder (Phase 1 has not run).

---

## Phase 0 — Inspect the VM

Uses the first session block. Nothing here changes the VM.

**INSPECT** — repository and Compose:

```bash
git remote -v
git branch --show-current
git rev-parse --short HEAD
git status --short
docker compose version
docker compose ls
$C ps
$C --profile tools config --images
docker volume ls --filter name=mytunnel_
docker inspect "$($C ps -q caddy)" | grep -E '"(Source|Destination)"'
```

* Expect: remote `.../B4drEddine0/MyTunnel.git` or `.../B4drEddine0/AWID.git`; branch `main`; `7bcb8ec` or older;
  `git status --short` prints nothing; `Docker Compose version v2.x`; project `mytunnel` running; `postgres`,
  `gateway` and `caddy` up; images `mytunnel-caddy`, `mytunnel-gateway`, `mytunnel-migrate`, `postgres:18`; volumes
  `mytunnel_caddy_config`, `mytunnel_caddy_data`, `mytunnel_pgdata`; a mount from `.../deploy/Caddyfile.staging` to
  `/etc/caddy/Caddyfile`.
* Stop if: uncommitted changes, another branch, Compose v1, other project/volume/image names, or no
  `Caddyfile.staging` mount (the stack was not started with the staging override).

**INSPECT** — configuration (prints only non-secret lines and a count):

```bash
grep -E '^(PUBLIC_DOMAIN|ACME_CA|ACME_EMAIL|ANONYMOUS_TUNNELS_ENABLED)=' deploy/.env.staging
grep -c '^POSTGRES_PASSWORD=.\+' deploy/.env.staging
```

* Expect: `PUBLIC_DOMAIN=<ip>.sslip.io`, `ACME_CA=https://acme-v02.api.letsencrypt.org/directory`, your real
  `ACME_EMAIL`, no `ANONYMOUS_TUNNELS_ENABLED=true`; the count prints `1`.
* Stop if: `ACME_CA` is missing or is the staging directory, or anonymous tunnels are enabled.

**INSPECT** — stored certificates and ACME account (verified, not assumed):

```bash
$C exec -T caddy ls /data/caddy/certificates /data/caddy/acme
$C exec -T caddy test -d "/data/caddy/acme/$SSLIP_CA_KEY/users" && echo acme-account-dir-found || echo ACME-ACCOUNT-DIR-MISSING
$C exec -T caddy ls "/data/caddy/acme/$SSLIP_CA_KEY/users"
for h in "$S" "demo.$S" "test.$S"; do $C exec -T caddy test -d "/data/caddy/certificates/$SSLIP_CA_KEY/$h" && echo "stored: $h" || echo "NOT STORED: $h"; done
```

* Expect: `acme-account-dir-found`; one folder named after your ACME email (lower case); `stored:` for all three
  names.
* Stop if: `ACME-ACCOUNT-DIR-MISSING` or any `NOT STORED`. Then the sslip.io certificates are not where the new
  configuration will look for them; find out why before continuing.

**INSPECT** — served certificates:

```bash
for h in "$S" "demo.$S" "test.$S"; do printf '%s ' "$h"; echo | openssl s_client -connect "$h:443" -servername "$h" 2>/dev/null | openssl x509 -noout -subject -issuer -enddate | tr '\n' ' '; echo; done
```

* Expect: three lines; each subject is that exact name; no issuer contains `(STAGING)`.
* Stop if: an issuer contains `(STAGING)` or a name has no certificate.

**INSPECT** — resources and listening ports:

```bash
free -h
df -h /
docker system df
sudo ss -tlnp | grep -E ':(80|443|5432|8080)\b'
```

* Expect: at least 4 GiB available memory or configured swap (the image build needs it); several GB free on `/`;
  listeners on 80 and 443 only.
* Stop if: anything listens on 5432 or 8080. If memory is short, add swap first: the build can push a small VM out
  of memory and kill the running gateway or PostgreSQL.

---

## Phase 1 — Back up and record a baseline

Uses the first session block. No downtime.

**MODIFY** — backup folder, previous commit and environment, recorded values:

```bash
B="$HOME/awid-upgrade-backup-$(date +%Y%m%d-%H%M)"
install -d -m 700 "$B"
git rev-parse HEAD > "$B/old-commit"
cp -p deploy/.env.staging "$B/env.staging.pre-awid"
chmod 600 "$B/env.staging.pre-awid"
printf '%s\n' "$S" > "$B/sslip-domain"
printf '%s\n' "$SSLIP_CA_KEY" > "$B/sslip-ca-key"
$C --profile tools config --images > "$B/images.txt"
$C ps -q postgres > "$B/postgres-container-id"
ls -l "$B"
```

* Expect: the folder lists `old-commit`, `env.staging.pre-awid`, `sslip-domain`, `sslip-ca-key`, `images.txt`,
  `postgres-container-id`.

**MODIFY** — PostgreSQL dump (online, consistent, no downtime) and validation:

```bash
$C exec -T postgres pg_dump -U mytunnel -d mytunnel -Fc > "$B/mytunnel.dump"
chmod 600 "$B/mytunnel.dump"
ls -l "$B/mytunnel.dump"
$C exec -T postgres pg_restore --list < "$B/mytunnel.dump" | grep -cE '^[0-9]+; [0-9]+ [0-9]+ TABLE public '
$C exec -T postgres psql -U mytunnel -d mytunnel -Atc "select count(*) from information_schema.tables where table_schema = 'public'"
```

* Expect: a non-empty file; the two counts are equal (this schema has tables only, no views) and greater than 0.
* Stop if: the file is empty, `pg_restore --list` fails, or the counts differ.

Optional, stronger validation: a trial restore into a scratch database inside the same container. **MODIFY**: it
creates and then drops a database named `awid_restore_check` only; double-check the name before running.

```bash
$C exec -T postgres createdb -U mytunnel awid_restore_check
$C exec -T postgres pg_restore -U mytunnel -d awid_restore_check --no-owner --exit-on-error < "$B/mytunnel.dump" && echo trial-restore-ok
$C exec -T postgres psql -U mytunnel -d awid_restore_check -Atc "select count(*) from information_schema.tables where table_schema = 'public'"
$C exec -T postgres dropdb -U mytunnel awid_restore_check
```

* Expect: `trial-restore-ok` and the same table count as above.

**MODIFY** — both Caddy volumes, archived read-only with the running Caddy image:

```bash
CADDY_IMG=$(docker inspect --format '{{.Image}}' "$($C ps -q caddy)")
docker run --rm --entrypoint tar -v mytunnel_caddy_data:/v:ro -v "$B":/backup "$CADDY_IMG" czf /backup/caddy_data.tgz -C /v .
docker run --rm --entrypoint tar -v mytunnel_caddy_config:/v:ro -v "$B":/backup "$CADDY_IMG" czf /backup/caddy_config.tgz -C /v .
ls -l "$B/caddy_data.tgz" "$B/caddy_config.tgz"
tar tzf "$B/caddy_data.tgz" | grep -c "^./caddy/certificates/$SSLIP_CA_KEY/"
tar tzf "$B/caddy_data.tgz" | grep "^./caddy/acme/$SSLIP_CA_KEY/users/"
tar tzf "$B/caddy_config.tgz" | head -n 5
```

* Expect: both archives exist; the certificate count is greater than 0; the account folder and its files are
  listed; the config archive lists `./caddy/autosave.json`.
* Stop if: an archive is missing or the certificate count is 0.

**MODIFY** — keep the running images for rollback (Phase 4 overwrites the `:latest` tags):

```bash
docker tag "$(docker inspect --format '{{.Image}}' "$($C ps -q gateway)")" mytunnel-gateway:pre-awid
docker tag "$(docker inspect --format '{{.Image}}' "$($C ps -q caddy)")" mytunnel-caddy:pre-awid
docker image inspect --format '{{.Id}}' mytunnel-gateway:pre-awid mytunnel-caddy:pre-awid
```

* Expect: two image IDs (`sha256:...`), no error.

**MODIFY** — baseline of the sslip.io certificates and ACME account, compared after each later phase:

```bash
for h in "$S" "demo.$S" "test.$S"; do printf '%s ' "$h"; echo | openssl s_client -connect "$h:443" -servername "$h" 2>/dev/null | openssl x509 -noout -serial -issuer | tr '\n' ' '; echo; done > "$B/sslip-certs.before"
cat "$B/sslip-certs.before"
$C exec -T caddy sh -c "find /data/caddy/acme/$SSLIP_CA_KEY -type f | sort | xargs sha256sum" > "$B/acme-sslip-ca.sha256"
cat "$B/acme-sslip-ca.sha256"
```

* Expect: three certificate lines with production issuers; account files with their hashes (hashes only, never key
  material).

The backup folder now holds the database dump, the database password and the ACME account keys. Keep it on the VM
(mode 700). If you copy it elsewhere, use `scp` to your own machine only.

---

## Phase 2 — Cloudflare DNS and token (in the Cloudflare dashboard)

No VM change. Do this yourself in the Cloudflare dashboard:

1. DNS in the `awid.dev` zone, both **DNS only** (grey cloud):
   * `A` `awid.dev` → the VM's static IP
   * `A` `*.awid.dev` → the VM's static IP
   * optional: `CAA` `awid.dev` `0 issue "letsencrypt.org"`
2. My Profile → API Tokens → Create Token → **Custom token**:
   * Permissions: **Zone → DNS → Edit** and **Zone → Zone → Read**
   * Zone Resources: **Include → Specific zone → awid.dev**
   * Client IP Address Filtering: the VM's static IP
   * TTL: an end date
   * Never the Global API Key. The token is shown once. Keep it in your password manager until Phase 3; paste it
     nowhere else (no chat, no issue, no file on your PC).

**INSPECT** — on the VM (first session block):

```bash
getent hosts awid.dev probe.awid.dev
```

* Expect: both print the VM's public IP.
* Stop if: no answer, or a Cloudflare address (proxied record). Issuing against wrong DNS uses up Let's Encrypt
  failed-validation attempts.

---

## Phase 3 — New code, configuration and token file

No downtime: running containers keep their configuration until Phase 5.

**MODIFY** — fetch the AWID code (fast-forward only):

```bash
cd ~/MyTunnel
git remote set-url origin https://github.com/B4drEddine0/AWID.git
git fetch origin
git log --oneline -1 origin/main
git merge --ff-only origin/main
git rev-parse --short HEAD
ls deploy/caddy-preflight.sh deploy/Caddyfile.staging deploy/docker-compose.staging.yml deploy/.env.staging.example
```

* Expect: `origin/main` at `1a664ba` or a later commit you reviewed; the merge fast-forwards; the four files exist.
* Stop if: `--ff-only` refuses (diverged history). See [R1](#r1--failure-before-phase-5-no-downtime).

**MODIFY** — environment and token file (the block from `docs/staging.md`, step 1, unchanged). On this VM,
`deploy/.env.staging` exists, so the first-start part is skipped: `ACME_EMAIL` and `POSTGRES_PASSWORD` stay. The
sslip.io hostname moves from `PUBLIC_DOMAIN` into `SSLIP_DOMAIN`, the production `ACME_CA` into `SSLIP_ACME_CA`
(and only then is `ACME_CA` removed), `PUBLIC_DOMAIN` becomes `awid.dev`, `AWID_ACME_CA` is set to Let's Encrypt
staging, and the only prompt is the hidden token prompt.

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

* Expect: one hidden prompt (`Cloudflare API token:`), then a new line; nothing else is printed.
* Stop if: the first-start prompts (`ACME contact email`, `Static public IPv4`) appear: `deploy/.env.staging` was
  missing, which it must not be on this VM. Press Ctrl-C and restore it with
  `cp -p "$B/env.staging.pre-awid" deploy/.env.staging`.

**INSPECT** — nothing existing changed (comparisons print only a verdict, never a value):

```bash
cmp -s <(sed -n 's/^ACME_CA=//p' "$B/env.staging.pre-awid" | tail -n 1) <(sed -n 's/^SSLIP_ACME_CA=//p' deploy/.env.staging) && echo sslip-ca-preserved || echo SSLIP-CA-CHANGED
cmp -s <(grep '^ACME_EMAIL=' "$B/env.staging.pre-awid") <(grep '^ACME_EMAIL=' deploy/.env.staging) && echo acme-email-preserved || echo ACME-EMAIL-CHANGED
cmp -s <(grep '^POSTGRES_PASSWORD=' "$B/env.staging.pre-awid") <(grep '^POSTGRES_PASSWORD=' deploy/.env.staging) && echo db-password-preserved || echo DB-PASSWORD-CHANGED
[ "$(sed -n 's/^SSLIP_DOMAIN=//p' deploy/.env.staging)" = "$(cat "$B/sslip-domain")" ] && echo sslip-domain-preserved || echo SSLIP-DOMAIN-CHANGED
grep -c '^ACME_CA=' deploy/.env.staging
grep -c '^ANONYMOUS_TUNNELS_ENABLED=true' deploy/.env.staging
```

* Expect: `sslip-ca-preserved`, `acme-email-preserved`, `db-password-preserved`, `sslip-domain-preserved`, `0`, `0`.
* Stop if: any `...-CHANGED` or a count other than `0`. Restore the file from `$B/env.staging.pre-awid` and find out
  why before running the block again.

**INSPECT** — email, file permissions and token format (the token check prints only a verdict):

```bash
LC_ALL=C grep -qE '^ACME_EMAIL=[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}$' deploy/.env.staging && ! LC_ALL=C grep -qiE '^ACME_EMAIL=.*(replace|example\.(com|net|org)$)' deploy/.env.staging && echo email-ok || echo email-BAD
stat -c '%a %n' deploy/.env.staging deploy/secrets deploy/secrets/cloudflare_api_token
git check-ignore -q deploy/secrets/cloudflare_api_token && echo ignored-by-git || echo NOT-IGNORED
t=deploy/secrets/cloudflare_api_token
[ "$(grep -c '' "$t")" = 1 ] && LC_ALL=C grep -qE '^(cf(ut|at)_[A-Za-z0-9_-]{32,255}[A-Za-z0-9_-]?|[A-Za-z0-9_-]{35,50})$' "$t" && echo token-format-ok || echo token-format-BAD
```

* Expect: `email-ok`; `600 deploy/.env.staging`, `700 deploy/secrets`, `600 deploy/secrets/cloudflare_api_token`;
  `ignored-by-git`; `token-format-ok`.
* Stop if: `token-format-BAD`: rewrite only the token file with the five token lines of the block above
  (`install -d` to `chmod 600`), then check again. Never start Caddy with a file that fails this check.

**INSPECT** — effective Compose configuration (single lines only):

```bash
$C --profile tools config --quiet && echo compose-config-ok
$C config caddy | grep -B2 'target: /etc/caddy/Caddyfile'
$C config caddy | grep -E '^ +(SSLIP_ACME_CA|AWID_ACME_CA|SSLIP_DOMAIN|PUBLIC_DOMAIN|ACME_EMAIL|CLOUDFLARE_API_TOKEN):'
$C config caddy | grep -A3 '^    secrets:'
$C config | grep 'published'
```

* Expect: `compose-config-ok`; the Caddyfile mount source ends in `deploy/Caddyfile.staging`;
  `SSLIP_ACME_CA: https://acme-v02.api.letsencrypt.org/directory`,
  `AWID_ACME_CA: https://acme-staging-v02.api.letsencrypt.org/directory`, `SSLIP_DOMAIN: <ip>.sslip.io`,
  `PUBLIC_DOMAIN: awid.dev`, your `ACME_EMAIL`,
  `CLOUDFLARE_API_TOKEN: unused-in-staging-see-cloudflare_api_token-secret`; `source: cloudflare_api_token` under
  `secrets:`; `published` only for `80` and `443`.
* Stop if: Compose reports a missing variable, `SSLIP_ACME_CA` is not the production directory, or any port other
  than 80 or 443 is published.

Optional **INSPECT** — Cloudflare accepts the token. The token goes through a file descriptor (never a command
line); only the status is printed. This sends one request to Cloudflare's API:

```bash
curl -sS -H @<(printf 'Authorization: Bearer %s\n' "$(cat deploy/secrets/cloudflare_api_token)") https://api.cloudflare.com/client/v4/user/tokens/verify | grep -o '"status":"[a-z]*"'
```

* Expect: `"status":"active"`.
* Stop if: anything else: the token is wrong, expired, or its IP filter excludes the VM.

---

## Phase 4 — Build and preflight

Use the second session block if you start a new session. No downtime, but the build is heavy on CPU and memory.

**MODIFY** — build the AWID images (running containers keep their old images):

```bash
$C --profile tools build
```

* Expect: the `gateway`, `migrate` and `caddy` images build successfully.
* Stop if: the build fails (nothing running is affected; see [R1](#r1--failure-before-phase-5-no-downtime)).

**INSPECT** — the new Caddy image and the token preflight (each `run` goes through the preflight entrypoint;
`--no-deps` keeps PostgreSQL untouched):

```bash
$C run --rm --no-deps caddy caddy list-modules | grep -c '^dns.providers.cloudflare$'
$C run --rm --no-deps caddy test -r /run/secrets/cloudflare_api_token && echo secret-readable
$C run --rm --no-deps caddy env | grep -c '^CLOUDFLARE_API_TOKEN=unused-in-staging-see-cloudflare_api_token-secret$'
$C run --rm --no-deps caddy caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile 2>&1 | tail -n 1
```

* Expect: `1`; `secret-readable`; `1`; `Valid configuration`.
* Stop if: a line starts with `caddy-preflight:` (malformed or unreadable token file; the message never contains
  the token): fix the file as in Phase 3. Stop on any other error too.

**MODIFY** — migrations (expected to apply nothing; `--no-deps` keeps PostgreSQL untouched):

```bash
$C --profile tools run --rm --no-deps migrate
```

* Expect: `No migrations were applied. The database is already up to date.`
* Stop if: it reports applying a migration, or fails. The schema should be unchanged; investigate before Phase 5.

---

## Phase 5 — Deploy

Use the second session block if you start a new session.

**DOWNTIME** (a few seconds) — recreate the gateway and Caddy with the AWID configuration. All tunnels drop and
reconnect; from now on tunnel URLs are on awid.dev, old sslip.io tunnel URLs stop routing, and awid.dev
certificates are untrusted (Let's Encrypt staging) until Phase 7. PostgreSQL is not touched (`--no-deps`).

```bash
T0=$(date -u +%Y-%m-%dT%H:%M:%SZ)
echo "$T0" > "$B/phase5-start"
$C up -d --no-deps gateway caddy
```

* Expect: `Container mytunnel-gateway-1 Recreated/Started`, `Container mytunnel-caddy-1 Recreated/Started` (exact
  wording depends on the Compose version).

**INSPECT** — containers, PostgreSQL untouched, certificate issuance:

```bash
$C ps
[ "$($C ps -q postgres)" = "$(cat "$B/postgres-container-id")" ] && echo postgres-untouched || echo POSTGRES-CONTAINER-CHANGED
T0=$(cat "$B/phase5-start")
$C logs --since "$T0" caddy 2>&1 | grep -qE 'caddy-preflight|placeholder: failed to read file|appears invalid' && echo TOKEN-ERRORS-IN-LOG || echo no-token-errors
for i in $(seq 1 60); do n=$($C logs --since "$T0" caddy 2>&1 | grep -cE 'certificate obtained successfully.*"identifier":"(\*\.)?awid\.dev"'); [ "$n" -ge 2 ] && break; sleep 5; done; echo "awid.dev certificates obtained: $n"
```

* Expect: `gateway` and `caddy` up (not restarting); `postgres-untouched`; `no-token-errors`; within 5 minutes
  `awid.dev certificates obtained: 2` (one for `awid.dev`, one for `*.awid.dev`).
* Stop if: `caddy` is restarting (a failing preflight takes all HTTPS down: go to
  [R2](#r2--failure-after-phase-5-downtime) at once), `POSTGRES-CONTAINER-CHANGED`, `TOKEN-ERRORS-IN-LOG`, or fewer
  than 2 certificates after 5 minutes. Read the reason without printing any token-related line:
  `$C logs --since "$T0" caddy 2>&1 | grep -iE 'error|challenge|rateLimited' | grep -v 'appears invalid'`.
* If `TOKEN-ERRORS-IN-LOG` came from `appears invalid` (check with
  `$C logs --since "$T0" caddy 2>&1 | grep -c 'appears invalid'`), the token was exposed in Caddy's log. Roll it in Cloudflare, write the new
  token to the file (Phase 3), and do not share the log.

---

## Phase 6 — Verify on the Let's Encrypt staging CA

Use the second session block if you start a new session. No tunnel tests yet: awid.dev is still untrusted.

**INSPECT** — sslip.io certificates and ACME account unchanged:

```bash
for h in "$S" "demo.$S" "test.$S"; do printf '%s ' "$h"; echo | openssl s_client -connect "$h:443" -servername "$h" 2>/dev/null | openssl x509 -noout -serial -issuer | tr '\n' ' '; echo; done > "$B/sslip-certs.after-phase5"
cmp -s "$B/sslip-certs.before" "$B/sslip-certs.after-phase5" && echo sslip-certs-unchanged || diff "$B/sslip-certs.before" "$B/sslip-certs.after-phase5"
$C exec -T caddy sh -c "find /data/caddy/acme/$SSLIP_CA_KEY -type f | sort | xargs sha256sum" | cmp -s - "$B/acme-sslip-ca.sha256" && echo acme-account-unchanged || echo ACME-ACCOUNT-FILES-DIFFER
```

* Expect: `sslip-certs-unchanged`; `acme-account-unchanged`.
* Stop if: an sslip.io issuer now contains `(STAGING)` (go to [R2](#r2--failure-after-phase-5-downtime)). A changed
  serial with the same production issuer only means Caddy renewed in between, which is fine. If
  `ACME-ACCOUNT-FILES-DIFFER`, compare with `cat "$B/acme-sslip-ca.sha256"` before continuing.

**INSPECT** — awid.dev staging certificates, gateway, token placement, ports:

```bash
for h in "$D" "probe.$D"; do echo | openssl s_client -connect "$h:443" -servername "$h" 2>/dev/null | openssl x509 -noout -issuer -ext subjectAltName; done
curl -fsS "https://$S/health"; echo
curl -fsS "https://$S/ready"; echo
docker inspect "$($C ps -q caddy)" | grep -c '"CLOUDFLARE_API_TOKEN=unused-in-staging-see-cloudflare_api_token-secret"'
$C ps --format '{{.Service}} {{.Ports}}'
$C logs --since 10m gateway | grep -ciE 'unhandled|exception|fail'
```

* Expect: the awid.dev issuer contains `(STAGING)` and the SAN is `awid.dev` or `*.awid.dev`;
  `{"status":"Healthy","service":"Awid.Gateway"}`; `{"status":"Ready"}`; `1`; ports only on `caddy`
  (`0.0.0.0:80->80/tcp`, `0.0.0.0:443->443/tcp` and their IPv6 forms); `0` (or hits you can explain).
* Stop if: `/health` or `/ready` fails, the Cloudflare placeholder count is not `1`, or `gateway` or `postgres`
  publishes a port.

---

## Phase 7 — Switch only awid.dev to Let's Encrypt production

Use the second session block if you start a new session.

**MODIFY** — change only `AWID_ACME_CA`; `SSLIP_ACME_CA` stays the production directory it already was:

```bash
sed -i 's|^AWID_ACME_CA=.*|AWID_ACME_CA=https://acme-v02.api.letsencrypt.org/directory|' deploy/.env.staging
cmp -s <(sed -n 's/^ACME_CA=//p' "$B/env.staging.pre-awid" | tail -n 1) <(sed -n 's/^SSLIP_ACME_CA=//p' deploy/.env.staging) && echo sslip-ca-preserved || echo SSLIP-CA-CHANGED
$C config caddy | grep -E '^ +(SSLIP_ACME_CA|AWID_ACME_CA):'
```

* Expect: `sslip-ca-preserved`; both lines show `https://acme-v02.api.letsencrypt.org/directory`.
* Stop if: `SSLIP-CA-CHANGED`.

In production, awid.dev uses the same ACME account as sslip.io (same CA, same email). Caddy only reuses it; the
account itself does not change. Do not use `docker compose restart` here: it keeps the old environment.

**DOWNTIME** (1–2 seconds, all HTTPS names) — recreate Caddy with the production CA for awid.dev:

```bash
T0=$(date -u +%Y-%m-%dT%H:%M:%SZ)
echo "$T0" > "$B/phase7-start"
$C up -d --no-deps caddy
```

**INSPECT** — production certificates for awid.dev, sslip.io unchanged:

```bash
T0=$(cat "$B/phase7-start")
for i in $(seq 1 60); do n=$($C logs --since "$T0" caddy 2>&1 | grep -cE 'certificate obtained successfully.*"identifier":"(\*\.)?awid\.dev"'); [ "$n" -ge 2 ] && break; sleep 5; done; echo "awid.dev certificates obtained: $n"
for h in "$D" "probe.$D"; do echo | openssl s_client -connect "$h:443" -servername "$h" 2>/dev/null | openssl x509 -noout -issuer -ext subjectAltName; done
for h in "$S" "demo.$S" "test.$S"; do printf '%s ' "$h"; echo | openssl s_client -connect "$h:443" -servername "$h" 2>/dev/null | openssl x509 -noout -serial -issuer | tr '\n' ' '; echo; done | cmp -s - "$B/sslip-certs.before" && echo sslip-certs-unchanged || echo SSLIP-CERTS-DIFFER
$C exec -T caddy sh -c "find /data/caddy/acme/$SSLIP_CA_KEY -type f | sort | xargs sha256sum" | cmp -s - "$B/acme-sslip-ca.sha256" && echo acme-account-unchanged || echo ACME-ACCOUNT-FILES-DIFFER
$C exec -T caddy ls "/data/caddy/certificates/$SSLIP_CA_KEY"
```

* Expect: `awid.dev certificates obtained: 2`; the awid.dev issuer without `(STAGING)`;
  `sslip-certs-unchanged`; `acme-account-unchanged`; the production certificate folder lists the three sslip.io
  names plus `awid.dev` and `wildcard_.awid.dev`.
* Stop if: no certificates after 5 minutes, or an sslip.io issuer changed (go to
  [R2](#r2--failure-after-phase-5-downtime)).

---

## Phase 8 — Final verification

### On the VM

**INSPECT**:

```bash
curl -fsS https://awid.dev/ready; echo
curl -fsS "https://$S/ready"; echo
curl -sS -o /dev/null -w '%{http_code}\n' https://probe.awid.dev/
curl -sSI https://probe.awid.dev/ | grep -i '^x-awid-error'
curl -sS -o /dev/null "https://nope.$S/" 2>/dev/null || echo tls-refused-as-designed
grep -c '^ANONYMOUS_TUNNELS_ENABLED=true' deploy/.env.staging
```

* Expect: `{"status":"Ready"}` twice (both with trusted certificates); `404`; `x-awid-error: tunnel_not_found`;
  `tls-refused-as-designed` (no certificate for other sslip.io names, by design); `0`.

### Dashboard (browser)

* Open `https://awid.dev/` and sign in with your **existing** account (the cookie is per host, so you sign in again
  here). Your projects, reservations and access tokens are listed: the database was preserved.
* Open `https://<ip>.sslip.io/`: the dashboard still works there too.
* Optional, **MODIFY** (adds one database row): register a throwaway account at `https://awid.dev/` to test sign-up.

### Local testing on Windows (PowerShell)

Run from your local clone, only now that awid.dev has production certificates. Replace `<sslip>` and `<VM-IP>` (inside the quotes) with your sslip.io
name (for example `203-0-113-10.sslip.io`) and `<VM-IP>` with the VM's IP. The first `awid` command copies your
`%APPDATA%\MyTunnel` settings and sign-in to `%APPDATA%\AWID` once; `%APPDATA%\MyTunnel` is not changed.

**Terminal 1** — sample local app on port 5019 (leave it running):

```powershell
Set-Location C:\path\to\your\AWID\checkout
dotnet run --project Awid.LocalServer --no-launch-profile -- --urls http://localhost:5019
```

* Expect: `Now listening on: http://localhost:5019`.

**Terminal 2** — new CLI, gateway awid.dev, reserved-style subdomain (leave `http` running):

```powershell
Set-Location C:\path\to\your\AWID\checkout
dotnet run --project Awid.Cli -- config set gateway https://awid.dev
dotnet run --project Awid.Cli -- status
dotnet run --project Awid.Cli -- http 5019 --subdomain demo
```

* Expect: `Gateway set to https://awid.dev.`; `status` shows `Gateway health: reachable` and
  `Credential: present (...)`; `http` prints `https://demo.awid.dev` and `Tunnel status: online`.
* If `status` shows `not logged in`, run `dotnet run --project Awid.Cli -- login` first (browser device login).
* Stop if: `demo` is reserved by another account; use another name.

**Terminal 3** — the tunnel, the old sslip.io tunnel URL, private ports:

```powershell
curl.exe -s https://demo.awid.dev/
curl.exe -s 'https://demo.<sslip>/' | Select-String -SimpleMatch 'Hello from my local application' -Quiet
Test-NetConnection -ComputerName '<VM-IP>' -Port 8080 -InformationLevel Quiet
Test-NetConnection -ComputerName '<VM-IP>' -Port 5432 -InformationLevel Quiet
```

* Expect: `Hello from my local application!`; `False` (the old sslip.io tunnel URL no longer routes to the tunnel;
  it serves the dashboard); `False`; `False`.
* Stop if: `True` for port 8080 or 5432 (a port is public).

**Terminal 2** — stop the running tunnel with Ctrl-C, then a random subdomain and the anonymous refusal:

```powershell
dotnet run --project Awid.Cli -- http 5019
```

* Expect: a random `https://<12 characters>.awid.dev`; in terminal 3, `curl.exe -s https://<that-name>.awid.dev/`
  returns `Hello from my local application!`. Stop it with Ctrl-C.

```powershell
dotnet run --project Awid.Cli -- http 5019 --anonymous
```

* Expect: `This gateway requires an account. Run 'awid login' first.` (anonymous tunnels remain disabled).

**Terminal 2** — old CLI (the pre-rebrand `MyTunnel.Cli` from the commit the VM ran) through the sslip.io gateway.
Use the commit printed by `cat "$B/old-commit"` on the VM if it is not `7bcb8ec`. This adds a local Git worktree on
your PC only:

```powershell
Set-Location C:\path\to\your\AWID\checkout
git worktree add ..\mytunnel-old 7bcb8ec
dotnet run --project ..\mytunnel-old\MyTunnel.Cli -- status --gateway 'https://<sslip>'
dotnet run --project ..\mytunnel-old\MyTunnel.Cli -- http 5019 --subdomain test --gateway 'https://<sslip>'
```

* Expect: `status` shows the gateway reachable and a stored credential (if not:
  `dotnet run --project ..\mytunnel-old\MyTunnel.Cli -- login --gateway 'https://<sslip>'`); `http` connects through
  the sslip.io gateway and prints `https://test.awid.dev`; in terminal 3, `curl.exe -s https://test.awid.dev/`
  returns `Hello from my local application!`.

Clean up when done (Ctrl-C the tunnel and the sample app first):

```powershell
Set-Location C:\path\to\your\AWID\checkout
git worktree remove ..\mytunnel-old
```

### After a successful upgrade

* Tell users: run `awid config set gateway https://awid.dev`; old sslip.io tunnel URLs no longer work.
* Keep `$B` and the `:pre-awid` images for a while. Later, **MODIFY**:
  `docker image rm mytunnel-gateway:pre-awid mytunnel-caddy:pre-awid`, and move `$B` off the VM or delete it with
  `shred` (it contains the database dump and the database password).
* Separate, later steps: the Cloudflare proxy with trusted client-IP handling, and the production file-based secret
  (`docs/release-checklist.md`).

---

## Rollback

Start with the second session block (`cd`, `C`, `B`, `S`, `SSLIP_CA_KEY`). The database schema is unchanged and the
original images are tagged `:pre-awid`, so a rollback does not touch the database.

| Situation | Procedure |
|---|---|
| Something failed in Phases 0–4 (running stack never changed) | [R1](#r1--failure-before-phase-5-no-downtime) |
| Something failed in Phases 5–8 | [R2](#r2--failure-after-phase-5-downtime) |
| The database itself is damaged (not just the gateway) | [R3](#r3--database-restore-destructive), after R2 |
| Certificate storage is damaged | [R4](#r4--caddy-volume-restore-destructive), after R2 |

### R1 — Failure before Phase 5 (no downtime)

**MODIFY** — back to the previous code and environment; keep the AWID attempt for a retry:

```bash
cp -p deploy/.env.staging "$B/env.staging.awid-attempt"
git checkout --detach "$(cat "$B/old-commit")"
cp -p "$B/env.staging.pre-awid" deploy/.env.staging
chmod 600 deploy/.env.staging
git rev-parse --short HEAD
grep -E '^(PUBLIC_DOMAIN|ACME_CA)=' deploy/.env.staging
```

* Expect: the commit from `$B/old-commit`; `PUBLIC_DOMAIN=<ip>.sslip.io` and the production `ACME_CA`.

If you abandon the upgrade entirely, also **MODIFY**: `shred -u deploy/secrets/cloudflare_api_token`, and delete the
token in the Cloudflare dashboard.

### R2 — Failure after Phase 5 (DOWNTIME)

**MODIFY** — previous code and environment; keep the AWID attempt for a retry:

```bash
cp -p deploy/.env.staging "$B/env.staging.awid-attempt"
git checkout --detach "$(cat "$B/old-commit")"
cp -p "$B/env.staging.pre-awid" deploy/.env.staging
chmod 600 deploy/.env.staging
grep -E '^(PUBLIC_DOMAIN|ACME_CA)=' deploy/.env.staging
```

* Expect: `PUBLIC_DOMAIN=<ip>.sslip.io` and the production `ACME_CA`.

**MODIFY** — point the image names the previous Compose files use back at the previous images:

```bash
grep -x 'mytunnel-gateway' "$B/images.txt" && grep -x 'mytunnel-caddy' "$B/images.txt"
docker tag mytunnel-gateway:pre-awid mytunnel-gateway:latest
docker tag mytunnel-caddy:pre-awid mytunnel-caddy:latest
```

* Expect: both names printed by `grep`.
* Stop if: `grep` prints nothing: `images.txt` lists other names; tag `:pre-awid` to those names instead.

**DOWNTIME** (a few seconds) — recreate the gateway and Caddy from the previous images and configuration, without
building and without touching PostgreSQL:

```bash
$C up -d --no-deps --no-build gateway caddy
```

**INSPECT** — the original staging setup is back:

```bash
$C ps
[ "$($C ps -q postgres)" = "$(cat "$B/postgres-container-id")" ] && echo postgres-untouched || echo POSTGRES-CONTAINER-CHANGED
docker inspect "$($C ps -q caddy)" | grep -E '"(Source|Destination)"'
curl -fsS "https://$S/health"; echo
curl -fsS "https://$S/ready"; echo
for h in "$S" "demo.$S" "test.$S"; do printf '%s ' "$h"; echo | openssl s_client -connect "$h:443" -servername "$h" 2>/dev/null | openssl x509 -noout -serial -issuer | tr '\n' ' '; echo; done | cmp -s - "$B/sslip-certs.before" && echo sslip-certs-unchanged || echo SSLIP-CERTS-DIFFER
```

* Expect: `gateway` and `caddy` up; `postgres-untouched`; the Caddyfile mount from `deploy/Caddyfile.staging` and
  no `/run/secrets` mount; `"service":"MyTunnel.Gateway"`; `{"status":"Ready"}`; `sslip-certs-unchanged` (or the
  same production issuers with renewed serials). Old sslip.io tunnel URLs (`https://demo.<ip>.sslip.io`) route
  again.
* The awid.dev certificates stay in `mytunnel_caddy_data`, unused. Accounts and tokens created during the attempt
  keep working (same schema).

To retry later, **MODIFY**: `git checkout main`, then `git merge --ff-only origin/main`, then
`cp -p "$B/env.staging.awid-attempt" deploy/.env.staging`, and continue from Phase 4.

### R3 — Database restore (DESTRUCTIVE)

Only if the database contents are damaged. Replaces the current contents of database `mytunnel` with the Phase 1
dump: **everything written after the dump is lost**. In one transaction: on any error, nothing is changed.

**DOWNTIME** — stop the gateway (PostgreSQL keeps running; the volume is not touched):

```bash
$C stop gateway
```

**DESTRUCTIVE** — restore the dump into the existing database:

```bash
$C exec -T postgres pg_restore -U mytunnel -d mytunnel --clean --if-exists --no-owner --single-transaction --exit-on-error < "$B/mytunnel.dump" && echo restore-ok
$C exec -T postgres psql -U mytunnel -d mytunnel -Atc "select count(*) from information_schema.tables where table_schema = 'public'"
```

* Expect: `restore-ok`; the table count from Phase 1.
* Stop if: an error is printed (the transaction rolled back, the database is as before).

**DOWNTIME** — start the gateway again:

```bash
$C start gateway
curl -fsS "https://$S/ready"; echo
```

* Expect: `{"status":"Ready"}`.

### R4 — Caddy volume restore (DESTRUCTIVE)

Only if certificate or account storage is damaged. Overwrites the stored files with the Phase 1 copies (files
created later, such as awid.dev certificates, stay).

**DOWNTIME** — stop Caddy (all HTTPS is down until it starts again):

```bash
$C stop caddy
```

**DESTRUCTIVE** — extract both archives into their volumes, with the previous Caddy image:

```bash
docker run --rm --entrypoint tar -v mytunnel_caddy_data:/v -v "$B":/backup:ro mytunnel-caddy:pre-awid xzf /backup/caddy_data.tgz -C /v
docker run --rm --entrypoint tar -v mytunnel_caddy_config:/v -v "$B":/backup:ro mytunnel-caddy:pre-awid xzf /backup/caddy_config.tgz -C /v
```

**DOWNTIME** — start Caddy again and check the sslip.io certificates:

```bash
$C start caddy
for h in "$S" "demo.$S" "test.$S"; do printf '%s ' "$h"; echo | openssl s_client -connect "$h:443" -servername "$h" 2>/dev/null | openssl x509 -noout -serial -issuer | tr '\n' ' '; echo; done | cmp -s - "$B/sslip-certs.before" && echo sslip-certs-unchanged || echo SSLIP-CERTS-DIFFER
```

* Expect: `sslip-certs-unchanged`.

---

## Token exposure: why no command above prints the Cloudflare token

* It is entered with `read -rs` and written by the `printf` shell builtin: never on a command line, in `ps`, or in
  shell history. Nothing in this runbook `cat`s the file, except inside the optional `tokens/verify` request, where
  it goes into a header through a file descriptor and only the status is printed.
* Checks on the file use `grep` exit codes and line counts only; comparisons of other values use `cmp -s`.
* Caddy reads it from the read-only secret mount through `{file./run/secrets/cloudflare_api_token}`; Caddy's
  environment, `docker inspect`, `$C config` and the adapted configuration show only the placeholder
  `unused-in-staging-see-cloudflare_api_token-secret` or the file path.
* The preflight (`deploy/caddy-preflight.sh`) stops the container before Caddy reads a malformed file, so the
  Cloudflare module's error (which would print the value) never happens; its own messages never contain the token.
* Exposure would require something this runbook forbids: `set -x`, `run --entrypoint ...`, printing the file, or
  starting Caddy without the staging override.

## Not verifiable before the real run

* The VM's actual layout and names (Phase 0 checks them; stop if they differ).
* Real certificate issuance, DNS propagation time, and the exact Caddy log wording (`certificate obtained
  successfully` with an `identifier` field is the Caddy 2.x format).
* Cloudflare accepting the token (optional `tokens/verify`, then issuance).
* Memory headroom of the VM during the build.
* The exact `migrate` output (EF Core prints `No migrations were applied. The database is already up to date.` when
  nothing is pending).
