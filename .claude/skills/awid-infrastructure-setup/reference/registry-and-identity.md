# Container registry, identities and least privilege

Runbooks: `docs/deploy-vm-setup.md` section 9 (registry and pull credential), `docs/registry-operations.md` (the push-token issuer),
`docs/deploy-operations.md` section 4 (backup identity and role).

## The registry

`provision.sh` creates (or reuses) an Azure Container Registry, **Basic**, **admin user off**. Requirements from the runbooks:

* Role-assignment mode **`LegacyRegistryPermissions`** (`docs/registry-operations.md` A1). `plan.sh` reports another mode as drift.
* Tenant images are `<registry host>/<user id>/<repository>@sha256:<digest>`: one namespace per user, enforced by the Runtime Manager.
* `Runtime__AcrHostname` and `Deploy__AcrHostname` on the Deploy VM must both equal the lower-case login server (`<name>.azurecr.io`).

## Pull credential (Deploy VM) — created by the operator, never by Claude

The Runtime Manager pulls with a **pull-only** login, held in `/etc/awid/acr-credential` (root, 0600, two lines: user name, secret), handed
to the service by systemd (`LoadCredential=`). Creating it prints a secret, so **the user runs it in their own terminal**, not in this session:

```bash
# On the user's machine (prints a password: run outside the Claude session)
az ad sp create-for-rbac --name <prefix>-runtime-pull --role AcrPull \
  --scopes "$(az acr show -n <registry> --query id -o tsv)" --query "{user:appId,secret:password}" -o tsv
# On the Deploy VM: docs/deploy-vm-setup.md section 9 (the secret is read with "read -rs", never on a command line)
```

Afterwards Claude may check the file's mode and owner with `scripts/secrets-audit.sh --deploy-vm` (it never reads the contents). The
service principal's secret expires (one year by default): record the date and rotate it with the same two steps and a restart of
`awid-runtime`.

## Push-token issuer identity (optional, Tunnel host)

`docs/registry-operations.md`: a user-assigned identity (`<prefix>-registry-issuer`), a custom role **AWID Registry Token Issuer** (exactly
the ten actions in `templates/registry-issuer-role.json`, no data actions), assigned **at the registry scope only**, attached to the
**Tunnel VM only**, and only after `deploy/imds-isolation/` is installed (`plan.sh` keeps that step `blocked` until
`IMDS_ISOLATION_CONFIRMED=true`). Then the non-secret `REGISTRY_*` settings in `deploy/.env`, the migration, alerts and the drills
(A7-A10). Turning it on is a separate approval.

## Backup identity (optional, Deploy VM)

The Deploy VM's **system-assigned** identity gets the custom role **AWID Backup Uploader** (`templates/backup-uploader-role.json`: one data
action, `blobs/add/action`; it can create a blob but not read, overwrite or delete one) at **the backup container scope only**. Created by
`provision.sh` when `BACKUP_ENABLED=true`.

## Least privilege: the checklist

* No identity on a host has Owner, Contributor, User Access Administrator, or any data-read role.
* The Deploy VM has no registry-management identity (`docs/registry-operations.md` A5): check `az vm show -g <rg> -n <deploy vm> --query identity`.
* Custom roles have `AssignableScopes` narrowed to the one registry or backup resource group (the templates render it; never `/subscriptions/<id>`).
* The registry's admin user stays off; anonymous pull stays off.
* Only the operator (with `Storage Blob Data Reader`, granted to themselves when needed) can read backups.
* Review role assignments during each migration (`inventory.sh` writes them) and remove ones nobody can explain, with approval.
