# Azure account, subscription, permissions and costs

Run everything here read-only. `scripts/preflight.sh` automates the checks; this file explains them and what to do when one fails.

## 1. Which account and subscription

```bash
az login                                   # or: az login --tenant <tenant id or domain>, for another directory
scripts/preflight.sh --list-subscriptions  # name, state, masked id of every subscription this login sees
```

Ask the user which subscription AWID belongs in. Put its id in `AZ_SUBSCRIPTION_ID`. Every script passes `--subscription` explicitly, so the
CLI's default subscription cannot be hit by mistake. A subscription that is not `Enabled` (disabled, past due, expired credit) cannot be used.

## 2. Permissions the caller needs

| To do | Role on the subscription (or the resource groups) |
|---|---|
| Read everything (`preflight.sh`, `plan.sh`, `inventory.sh`) | Reader |
| Create resource groups, VMs, network, registry, storage (`provision.sh`) | Contributor |
| Create custom roles and role assignments (registry issuer, backup uploader) | Owner, or User Access Administrator in addition to Contributor |
| Register resource providers | Contributor (subscription scope) |

`preflight.sh` reads the caller's role assignments at the subscription scope. A role granted through a management group or PIM may not
show there: check in the portal before concluding that a permission is missing.

**Least privilege for the running system:** nothing on the hosts gets Contributor or Owner. The Deploy VM's identity gets only a
create-only data role on one storage container (backups) and, if used, `AcrPull`; the Gateway's identity gets only the token-issuer role
on one registry (`reference/registry-and-identity.md`).

## 3. Providers, regions and policy

* Resource providers: `Microsoft.Compute`, `Microsoft.Network`, `Microsoft.ContainerRegistry`, `Microsoft.ManagedIdentity`,
  `Microsoft.Storage`. `plan.sh` lists any that are not registered; registering is free but is part of the approved plan.
* Regions: some subscriptions (student and sponsored ones in particular) carry an **"allowed locations"** policy. `preflight.sh` reads it;
  pick a region it allows for the VMs **and** for the backups. A second allowed region for the backups keeps them away from a regional outage.
* VM sizes: a size can be missing or restricted in a region for a subscription. `preflight.sh` checks the configured sizes.

## 4. Quota

`preflight.sh` compares the regional vCPU usage and limit with what the plan needs (2 vCPU per documented VM). Raise a quota in the portal
(Subscriptions, Usage + quotas), or reuse existing VMs. Some subscriptions cannot raise quota; choose smaller sizes or another region then.

## 5. Costs and budget

`plan.sh` prints an estimate from the **public** Azure Retail Prices list (no account data is sent): VMs (Linux, pay-as-you-go, 730 h a
month), managed disks (by tier), Standard static public IPs, the registry (Basic). It excludes bandwidth, storage transactions and backup
volume, taxes, credits and reservations. Always show it to the user before asking for approval, and say what it excludes.

Things that keep costing money: **deallocating a VM stops compute charges only**; disks and static public IPs are billed until deleted
(`docs/staging.md`, Azure checklist). Ask the user to set a **budget alert** on the subscription (portal: Cost Management, Budgets) before
provisioning; it is not created by the scripts.

## 6. Existing installations

`preflight.sh` lists resources tagged `project=awid` and the configured resource groups that already exist. `plan.sh` then marks each
resource `reuse` (as required), `drift` (exists but differs: reported, never changed by the scripts), or `create`. For an installation
made by hand without tags, point the configuration's names (`TUNNEL_VM_NAME`, `DEPLOY_RESOURCE_GROUP`, ...) at the existing resources so
they are found and reused.
