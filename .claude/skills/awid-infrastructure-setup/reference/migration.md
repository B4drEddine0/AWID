# Migrating AWID to another Azure subscription or account

The approach is **rebuild and copy, then cut over**: build a complete second installation in the target subscription, copy the data into
it, verify it, move DNS, and keep the source running and untouched until the target has proved itself. Azure's "move resources" between
subscriptions is not used: it cannot cross tenants, keeps public IPs and identities tied to the old setup, and moves the VMs with their
running state instead of proving that the installation can be rebuilt from the repository.

Every step marked **[approval]** is asked for separately. Nothing in the source is changed until the very last phase, and deleting
it is a separate request.

## Phase 0: record the source (read-only)

- [ ] `az login` to the **source**; `scripts/inventory.sh --config <source config>` → `~/.awid-infra/inventory-<UTC>/` (resources, VMs, disks, IPs, NSG rules, VNets, identities, locks, storage, role assignments, registry repositories and size, AWID custom roles; no secrets).
- [ ] Record on each host, without values: the AWID version (Git tag, Deploy package version), the list of env keys in use (`grep -o '^[A-Z_]*=' deploy/.env`), the enabled optional features, the DNS records and their TTL.
- [ ] Decide with the user: the target subscription and region (check its policy), the downtime window, whether domains stay the same (usually yes), whether the registry moves or is shared.
- [ ] Ask the user to lower the DNS TTL (for example to 300 s) a day before the cut-over **[approval]**.

## Phase 1: prepare the target (no data yet)

- [ ] `az login` to the **target** (another tenant: `az login --tenant ...`); `preflight.sh --list-subscriptions`, then a new configuration with the target `AZ_SUBSCRIPTION_ID` and region (same names are fine: names are per subscription, except the registry and the storage account, which are global: choose new ones).
- [ ] `preflight.sh` → every FAIL resolved (roles, policy, quota).
- [ ] `plan.sh` → review with the user: everything `create`; costs (the source keeps billing during the overlap) → **[approval]** → `provision.sh --apply --approve <hash>`.
- [ ] Hosts set up per `reference/tunnel-host.md` and `reference/deploy-host.md` **with new secrets** (new database passwords, new service secrets, a new pull credential), the same AWID version as the source, **not started for users yet**: no DNS points at them.
- [ ] Custom roles and role assignments recreated by `provision.sh` (custom roles and assignments do not move between subscriptions); the registry issuer stays `blocked` until the IMDS isolation is installed on the new Tunnel VM.
- [ ] Backup storage in the target (`BACKUP_ENABLED=true`); the **same** GPG public keys can be imported on the new VM (the private keys stay offline), or new pairs made.

## Phase 2: copy the registry

- [ ] If the target uses a new registry: `az acr import --name <target> --source <source>.azurecr.io/<repo>@sha256:<digest>` for each repository and digest in use **[approval]** (`--username/--password` only for a cross-tenant source; the user supplies them in their own terminal). Images keep their digests, which the Deploy database references.
- [ ] Set `Runtime__AcrHostname`/`Deploy__AcrHostname` on the target to the new registry. Stored deployments reference `<old host>/<user>/<repo>@sha256:...`: either keep the old registry reachable and readable during the overlap, or rewrite the hosts in the restored database as an explicit, reviewed SQL step **[approval]**. Ask the user which; do not improvise.

## Phase 3: copy the data (downtime window)

- [ ] Announce the window; stop writes on the source **[approval]**: Tunnel `$C stop gateway`; Deploy `systemctl stop awid-deploy-api` (tenant containers keep running on the source until the cut-over).
- [ ] Fresh backups: Tunnel `pg_dump -Fc`; Deploy `awid-db-backup` and `awid-keyring-backup`. Record SHA-256 checksums.
- [ ] Copy them to the target hosts over SSH (`scp`), never through a third-party service; verify the checksums on arrival.
- [ ] Restore into scratch databases, compare counts and the fingerprint query, then restore as the live databases on the target (`reference/backups-and-restore.md`) **[approval]**.
- [ ] Deploy: restore the **key ring** (and the Data Protection certificate with its password) **before** the target Deploy API first starts.
- [ ] Optional: copy `caddy_data` to keep certificates and the ACME account (else the target re-issues at cut-over; mind the rate limits).
- [ ] Start the target services; `install-package.sh check`; the Deploy API's recovery starts the wanted deployments (pulls from the registry).

## Phase 4: verify, then cut over

- [ ] Verify the target **before DNS moves**: `curl --resolve <domain>:443:<target ip> https://<domain>/ready`, a test sign-in, one deployment's page, with the user.
- [ ] Update the DNS A records (apex and wildcard, both domains) to the target IPs, DNS only **[approval]**.
- [ ] `verify.sh --expect-ip <target ip>` for both domains; a real tunnel from another network; the CLI and the dashboard; one Deploy end to end.
- [ ] External integrations that know the old installation: the payment provider's webhook destination (same URL if the domain is unchanged; check its logs for failures during the window), the GitHub Actions federated credential and any Azure application whose scope names the old subscription (`docs/distribution.md`), monitoring and budget alerts in the new subscription, the backup timers.
- [ ] Watch for a day: logs, backups run and upload in the target, costs.

## Phase 5: decommission the source (a separate request)

- [ ] Only when the user says the target is accepted: take a final backup of the source and keep it with the offline keys.
- [ ] Stop the source VMs **[approval]** (disks and static IPs still bill; that is the cost of keeping a rollback path).
- [ ] After the agreed overlap: delete the source resource groups **[approval of the exact list, shown with `az resource list -g ...`]**. The backup group has a delete lock on purpose: removing it is its own explicit decision, after the backups are copied elsewhere or no longer needed. Remove role assignments and custom roles that pointed at the old resources.
- [ ] Rotate any secret that was shared between source and target.

## Rollback

Until Phase 5, rollback is: DNS back to the source IPs, start the source's stopped services. Data written on the target after the cut-over
is not in the source; say so to the user before deciding.
