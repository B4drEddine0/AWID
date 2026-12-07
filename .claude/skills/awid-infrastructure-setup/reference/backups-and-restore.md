# Backups and restores

Runbooks: `docs/deployment.md` section 8 (Tunnel database), `docs/deploy-operations.md` sections 4, 4b and 5 (Deploy database, key ring,
off-host copies, restore, lost VM). Restores and anything that overwrites data need explicit approval, every time.

## What to back up

| Data | How | Frequency |
|---|---|---|
| Tunnel database (`mytunnel`) | `$C exec -T postgres pg_dump -U mytunnel -Fc mytunnel > backup-<date>.dump`, then copy off the host **encrypted** | daily, keep 14+ |
| Deploy database (`awid_deploy`) | `deploy-vm/awid-db-backup.sh` (`awid-db-backup.service`/`.timer`): dump, read back with `pg_restore --list`, GPG-encrypt to the public key, checksum, upload | daily |
| Deploy key ring | the same script with `AWID_BACKUP_KIND=keyring` (`awid-keyring-backup.*`), encrypted to a **second**, separate key pair | daily |
| Data Protection certificate and its password | by hand, once, at creation, to offline storage | on change |
| `caddy_data` on both hosts | optional; avoids re-issuing certificates after a rebuild | on change |
| The skill's configuration and an `inventory.sh` snapshot | outside Git, private | before each change |

A database dump and the key ring together open every tenant's environment variables: they go to different keys (and the private keys
never to the VM, Azure, e-mail or Git).

## Off-host storage (`BACKUP_ENABLED=true`)

`provision.sh` creates, after approval: a backup resource group with a `CanNotDelete` lock; a storage account with shared-key access
off, public blob access off, TLS 1.2, HTTPS only, firewall default **Deny** with only the Deploy VM's static IP; a private container; a
lifecycle rule deleting blobs `BACKUP_RETENTION_DAYS` (default 45) after creation; the custom role **AWID Backup Uploader** (create-only)
assigned to the Deploy VM's system identity at the container scope. The `manual gpg-keys` line in the plan is the user's job:

```bash
# On the user's own machine (docs/deploy-operations.md section 4); twice, with different names, for the database and the key ring
gpg --quick-generate-key "AWID Deploy DB backup <you@example.com>" ed25519 cert never
# ... add the cv25519 encryption subkey, export the PUBLIC key for the VM, export the PRIVATE key and a revocation certificate to offline storage
```

Then the host side is `docs/deploy-operations.md` section 4 steps 2-6 and 4b, each an approval: import the public key, compare the
fingerprint, create `/var/backups/awid-deploy` (and `/var/backups/awid-keyring`) **before** starting the unit, run the first backup by
hand, verify it **off the VM** (download, `sha256sum -c`, decrypt, `pg_restore --list`, restore into scratch), and only then enable the timer.
`scripts/secrets-audit.sh --deploy-vm` reports a private key left in a VM keyring.

The user needs `Storage Blob Data Reader` on the container to download (Owner has no data access); grant it to themselves only while restoring.
If the user's IP must reach the storage firewall, add it for the session and remove it afterwards (both approvals).

## Restore: always scratch first

1. Verify the checksum, decrypt with the offline key (on the user's machine).
2. Restore into a **scratch** database (`*_restore_check`), never over the live one; compare row counts and the fingerprint query of
   `docs/deploy-operations.md` section 4.
3. Only then replace the real database: stop the writer (Gateway or Deploy API), rename the old database, restore, start, verify;
   drop the old one only after the new one is verified (approval).
4. Deploy: restore the **key ring before the Deploy API's first start**, with owner `awid-deploy-api` and modes 700/600; read section 5's
   warning that an old backup can resurrect deleted deployments, and reconcile against the Gateway's audit first.
5. `pg_restore --clean` over a live database is a last resort (it discards everything since the backup); it needs its own approval.

## Drills

A backup that has never been restored is not a backup. Run one restore drill (from a machine that is not the VM, with the offline keys)
before tenants are admitted, then monthly, and record the result. During a migration, the restore into the new subscription **is** the drill.
