# Release checklist

> **Dated checklist.** The marks below describe the situation on 2026-10-29. For the current status see "Project status" in the [README](../README.md#project-status) and [deployment.md](deployment.md#verification-status).

Status as of 2026-10-29. ✅ = done and verified, ⚠️ = done but not verified in the target environment, ❌ = not done.

## Definition of done (from the project brief)

| # | Requirement | Status | Evidence / gap |
|---|---|---|---|
| 1 | A user can authenticate | ✅ | Register, login, logout, lockout and session revocation are covered by PostgreSQL integration tests. Browser login (`awid login`) is tested end to end. |
| 2 | CLI connects to the deployed gateway using TLS | ⚠️ | The CLI derives `wss://` from `https://` and refuses non-loopback `http://`. No deployed gateway exists yet. |
| 3 | CLI registers a tunnel securely | ✅ | Token required. Revoked, expired and forged tokens are rejected (tests). |
| 4 | Gateway assigns or resolves a public URL | ✅ (local) / ⚠️ (public) | Random or reserved subdomains, Host routing (tests). Public DNS is not set up. |
| 5 | An external client can reach that URL | ❌ | Requires deployment (`docs/deployment.md` §7). |
| 6 | Routing through the correct WebSocket | ✅ | 50 concurrent out-of-order requests are correlated correctly. Responses for unknown request ids are dropped (tests). |
| 7–8 | CLI forwards to the local app; the real response returns | ✅ | End-to-end tests over real sockets. Also checked by hand with separate processes and curl. |
| 9 | Bodies, headers, paths and query strings | ✅ | Methods, JSON and form bodies, 6 MiB upload, 20 MiB download, chunked, cookies, gzip passthrough (tests). |
| 10 | Concurrent requests are safe | ✅ | Tests, plus per-stream flow control. |
| 11 | Disconnections and timeouts are predictable | ✅ | 502 on client disconnect, 504 on timeout, reconnect after gateway restart (tests and manual). |
| 12 | Users cannot claim or access others' tunnels | ✅ | Cross-user API isolation. Reserved subdomain protected while the owner is offline (tests). |
| 13 | Credentials can be revoked | ✅ | Revocation disconnects live tunnels and blocks reconnection (test). |
| 14 | Migrations and a clean install are documented | ✅ | The migration bundle was applied to an empty PostgreSQL 18 database and re-run idempotently. |
| 15 | Dashboard talks to the real backend | ✅ | Verified against a live gateway and PostgreSQL. Screenshots were taken in light and dark mode. |
| 16 | Automated tests pass | ✅ | 167 .NET tests (21 need PostgreSQL) and 9 dashboard tests, all passing locally on 2026-10-29. `.github/workflows/ci.yml` runs them on every push and pull request to `main`, including the PostgreSQL tests on Linux. It fails if any test is skipped. |
| 17 | Deployment guide followed and verified | ❌ | Docker was unavailable. No host, domain or DNS exists. |
| 18 | Known limitations documented | ✅ | `docs/architecture.md` |

## Before the first public deployment

- [ ] Choose a dedicated domain. Create the apex and wildcard DNS records.
- [x] Build the images (`docker compose ... --profile tools build`). Verified in CI only (run 40852273932, commit 3b1cbb9): all three images build, the Compose file and Caddyfile validate, migrations apply to an empty PostgreSQL 18 database and re-run cleanly, and the gateway container answers `/ready`, `/health`, the dashboard, `401` on `/api/me`, and a registration. Not yet built on the target host.
- [ ] Run `migrate`, start the stack, and complete every step in `docs/deployment.md` §7 from an external network.
- [ ] Confirm Caddy obtained the wildcard certificate and that WebSocket `wss://<domain>/tunnel` works through Caddy.
- [ ] Confirm client IPs in tunnelled `X-Forwarded-For` are real visitor IPs (trusted-network setting).
- [ ] Schedule database backups and test a restore.
- [ ] Set up an external uptime check on `/ready`.

## Before opening public sign-ups

- [ ] Email verification and password reset: implemented, but **off by default** (`EMAIL_ENABLED`). Enable email delivery (Azure Communication Services, `docs/deployment.md`) and test real delivery of both messages.
- [ ] Decide on open versus invite-only registration. Registration is currently open.
- [ ] Separate the tunnel domain from the dashboard domain and consider the Public Suffix List (`docs/deployment.md` §2).
- [ ] Terms of use and an abuse-report contact. Public tunnels will be used for phishing if unattended.
- [ ] Load test: tunnels per instance, and throughput per tunnel.
- [ ] Rotate the Cloudflare token to minimum scope. Keep `deploy/.env` at mode 600 on the host only.
- [ ] Move the production Cloudflare token to a Compose secret file as on staging (`docs/deployment.md`, section 3). Today production passes it as an environment variable, and it ends up in the autosaved Caddy config.
- [ ] Staging: the two CA variables (`SSLIP_ACME_CA`, `AWID_ACME_CA`) and the token in `deploy/secrets/cloudflare_api_token` are set on the VM. awid.dev was proven on Let's Encrypt staging before it was switched to production (`docs/staging.md`, "Sequence").

## Before enabling anonymous tunnels

- [ ] A real domain with the wildcard certificate is in place. Random anonymous hostnames have no certificate on the sslip.io staging names; on staging only `*.awid.dev` covers them.
- [ ] The gateway log shows real client addresses for tunnel registrations, not a Docker `172.x` address (see "How client networks are counted" in `docs/deployment.md`; watch out for IPv6/`AAAA`).
- [ ] `OPERATOR_TOKEN_SHA256` is set and the operator token is stored safely. You have tried `DELETE /api/operator/tunnels/<subdomain>` once.
- [ ] The limits in `docs/deployment.md` were reviewed for the expected traffic, especially `MaxDuration`, `MaxTunnels` and `CreationsPerHourPerIp`.
- [ ] The dashboard domain and the tunnel domain risks (`docs/architecture.md`, Known limitations) are accepted, or tunnels use a separate registrable domain.
- [ ] There is a way to receive abuse reports, for example an abuse contact for the domain.

## After renaming the GitHub repository to the AWID name

The repository is now `B4drEddine0/AWID` (renamed from `B4drEddine0/MyTunnel`).

- [x] Update `$Repository` in `install.ps1` and the repository URLs in `README.md` in the same commit. The installer only accepts downloads from the repository it names, so it refuses releases from the renamed repository until then.
- [ ] Update the `origin` remote of local clones (`git remote set-url origin <new URL>`).
- [x] Check that `irm https://awid.dev/install.ps1 | iex` installs the latest release (see `docs/distribution.md`).

## Dependency and secret hygiene (checked 2026-10-29, including the full Git history)

- `dotnet list package --vulnerable --include-transitive`: no known vulnerabilities.
- `npm audit`: 0 vulnerabilities.
- No real secrets are in the repository:
  * The test tokens are dummy strings.
  * `docker-compose.dev.yml` contains a development-only password, and its database is bound to loopback.
  * `deploy/.env.example` has empty values.
  * The gateway connection string belongs in user secrets or the environment.
