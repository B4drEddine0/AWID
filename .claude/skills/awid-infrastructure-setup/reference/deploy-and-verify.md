# Health checks, verification and troubleshooting

## From outside (read-only, any machine)

```bash
scripts/verify.sh --tunnel-domain <tunnel domain> --expect-ip <tunnel ip> \
                  --deploy-domain <deploy domain> --deploy-expect-ip <deploy ip>
```

It checks: apex and wildcard A records (and the IP, which catches a Cloudflare proxy), no AAAA, `https://<tunnel domain>/health` 200,
`/ready` reporting `Ready` (the database answers), a random subdomain answering 404 with `X-Awid-Error: tunnel_not_found` (wildcard DNS,
wildcard certificate and Gateway routing all work), and that the Deploy apex and a random Deploy subdomain present a valid certificate.
Certificate verification is always on.

Then, by hand: sign in to the dashboard; run a real tunnel from **another network** (`docs/deployment.md` section 7); on the Deploy side,
the diagnostics in `docs/deploy-operations.md` section 6 and, once admission is open, one deployment end to end.

## On the hosts (read-only; show the command, run it with approval over SSH)

| Check | Tunnel host | Deploy host |
|---|---|---|
| Containers | `$C ps` | `docker compose -f deploy-vm/docker-compose.yml ps` |
| Logs | `$C logs --tail 100 gateway caddy` | `journalctl -u awid-runtime -u awid-deploy-api -n 100 --no-pager` |
| Readiness | `curl -fsS https://<domain>/ready` | `install-package.sh check` (CHECK PASSED) |
| Firewall | `sudo ufw status` | `cat /run/awid-firewall/status.json` (the verifier's record) |
| Secrets in place | `scripts/secrets-audit.sh --gateway <checkout>` | `sudo scripts/secrets-audit.sh --deploy-vm` |
| Disk | `df -h /` | `df -h / /var/lib/docker`; `xfs_quota` checks in `docs/deploy-vm-setup.md` section 2 |
| Backups | the copy job's last run | `systemctl list-timers 'awid-*backup*'`; `journalctl -u awid-db-backup -n 5` |

Never use `$C config` (prints the connection string) or `docker inspect` on containers with secret environment variables.

## Troubleshooting

Start with the runbook tables: `docs/deployment.md` section 10 (Tunnel), `docs/deploy-operations.md` section 6 (Deploy),
`docs/custom-domains.md` "Troubleshooting". The infrastructure-side causes:

| Symptom | Likely cause | Check / fix |
|---|---|---|
| `verify.sh`: certificate does not verify | DNS not yet pointing at the VM, Cloudflare proxy on, token scope wrong, rate limit | `dig +short <domain>`; `$C logs caddy` for ACME errors; record must be DNS only |
| `verify.sh`: no answer (000) | NSG or UFW missing 443, VM stopped, IP changed | `plan.sh` (rules, static IP); `az vm get-instance-view`; `sudo ufw status` |
| `/ready` 503 `DatabaseUnavailable` | PostgreSQL down, or the password in `.env` differs from the volume's original | `$C ps`; the password is fixed at volume creation |
| Random subdomain does not answer 404 | wildcard record missing or not DNS-only | the `*.<domain>` A record |
| SSH times out | admin IP changed | update `ADMIN_SOURCE_CIDR`, re-run `plan.sh`, approve the rule update; or use the portal's serial console |
| `provision.sh` refuses the approval | something changed since the plan | re-run `plan.sh`, review the differences, ask again |
| `az` `AuthorizationFailed` | caller lacks a role (custom roles need Owner or User Access Administrator) | `preflight.sh` role check |
| `RequestDisallowedByPolicy` | region or SKU blocked by a subscription policy | `preflight.sh` allowed-regions check; pick an allowed region |
| `SkuNotAvailable` / quota errors | size restricted or regional vCPU quota exhausted | `preflight.sh`; another size or region, or a quota request |
| Deploy units fail with 226/NAMESPACE | a `ReadWritePaths` directory (for example `/var/backups/awid-deploy`) does not exist | create it with the documented owner and mode |
| Deploy API does not start: key ring | `/var/lib/awid-deploy/keys` missing, wrong owner or mode | restore or recreate per `docs/deploy-operations.md` section 4 |
| Tenant pulls fail | `/etc/awid/acr-credential` missing or expired, or the two `AcrHostname` values differ | `secrets-audit.sh --deploy-vm`; `install-package.sh check`; rotate the pull credential |
