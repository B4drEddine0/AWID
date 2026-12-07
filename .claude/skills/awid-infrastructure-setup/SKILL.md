---
name: awid-infrastructure-setup
description: "Use when someone wants to provision, configure, deploy, verify, back up, restore or migrate the infrastructure AWID runs on: the Azure subscription and permissions, the Tunnel VM (gateway, dashboard, tunnels) and the Deploy VM (AWID Deploy), networking, NSGs, static IPs, DNS and TLS, Docker, Compose, Caddy, PostgreSQL, the Azure Container Registry, managed identities, secrets, backups and restores, health checks and troubleshooting, or moving AWID to another Azure subscription or account. Discovers before creating, shows a plan with costs, and changes nothing billable, destructive or production without explicit approval. Not for application code changes."
version: 1.0.0
user-invocable: true
argument-hint: "[preflight | plan | provision | tunnel-host | deploy-host | dns-tls | registry | backups | verify | migrate]"
license: Apache 2.0
---

# AWID infrastructure setup

This skill sets up and operates the infrastructure that the AWID repository describes, using the repository's own files and runbooks.
It is generic: every account, subscription, name, address and domain comes from the user's configuration file, never from this skill.

**Read the repository's runbook for every step you carry out.** This skill tells you the order, the guardrails and the tools; the
authoritative procedures are in `docs/` (each reference file below names them). If a runbook and this skill disagree, the runbook wins:
say so, and follow it.

## Non-negotiable rules

1. **Discover before creating.** Run `scripts/preflight.sh` and `scripts/plan.sh` first. Reuse what exists; never create a second copy of something.
2. **Explicit approval, every time.** Ask the user (with the plan, its costs and its hash in front of them) before any of these, and wait for a clear yes:
   * billable provisioning (`provision.sh --apply`), resource provider registration, role assignments;
   * any change on a production host (installing, restarting, firewall rules, Compose `up`, migrations, enabling a feature);
   * any data migration, restore over live data, DNS change, or certificate re-issuance;
   * anything destructive: deleting, overwriting, resizing, stopping, `docker compose down -v`, `--clean` restores, dropping databases.
   An approval covers the one action or plan it was given for. A plan hash approves exactly that plan; if it changes, ask again.
3. **Never expose a secret.** You must never print, `cat`, `grep` the value of, log, commit or copy a secret: database passwords, the
   Cloudflare token, registry credentials, service secrets, the Data Protection certificate and its password, private GPG keys, the key ring.
   * Do not run a command whose output contains a secret (for example `az ad sp create-for-rbac`, `az acr credential show`,
     `docker compose config` without a filter, `cat deploy/.env`). Give it to the user to run **in their own terminal, outside this session**
     (not with `!`, whose output enters the conversation), using the patterns in `reference/secrets.md` that write secrets straight into
     root-only files.
   * Check secret files with `scripts/secrets-audit.sh` (names, owners, modes and "empty or not" only).
   * The configuration file holds no secret; the scripts refuse secret-looking keys.
4. **Never invent infrastructure.** Only what the repository implements and documents. If something is missing, say what and stop.
5. **Never delete.** The scripts cannot delete. Deletion (for example the old subscription after a migration) is a separate, explicit request,
   done by the user or with their approval of each command, after `az resource list` shows exactly what goes.
6. **Masked identifiers.** Scripts mask subscription, tenant and object ids by default; do not reprint full ids unless the user asks.
7. **Keep the configuration and inventories outside the repository** (for example `~/.awid-infra/`). They contain the user's ids and addresses.

## Tools (in `scripts/`; run them with `bash`, from this skill's directory; the Azure ones need `az login`)

| Script | What it does | Changes Azure? |
|---|---|---|
| `preflight.sh --list-subscriptions` | Lists the subscriptions the login can see (masked ids). | No |
| `preflight.sh --config <file>` | Tools, sign-in, subscription state, the caller's roles, providers, region policy, VM sizes, vCPU quota, SSH key, Docker address plan, existing AWID resources. | No |
| `plan.sh --config <file>` | One line per resource (`create`, `update`, `register`, `reuse`, `drift`, `blocked`, `manual`), estimated monthly list prices, and a **plan hash**. | No |
| `provision.sh --config <file>` | Dry run: prints every `az` command it would run. | No |
| `provision.sh --config <file> --apply --approve <hash>` | Creates exactly the approved plan's missing resources; idempotent; never deletes, resizes or replaces. | **Yes, after approval** |
| `verify.sh --tunnel-domain <d> [--deploy-domain <d>]` | DNS, TLS (verification on) and health checks from outside. | No |
| `inventory.sh --config <file>` | Read-only record of an installation, for a migration (written outside Git). | No |
| `secrets-audit.sh --gateway <dir>` / `--deploy-vm` | Where secrets are kept: modes, owners, Git tracking. Never values. | No |

Configuration: copy `config.example.env` to a private place, fill it in with the user, and pass it with `--config`.
Tests of the scripts (fake `az`, no Azure): `bash tests/run-tests.sh`.

## Workflow

Work through the phases in order. Each phase lists the reference file to read before starting it.

1. **Understand what the user wants.** A new installation (both hosts or one), adding to an existing one, verifying, backing up or
   restoring, or migrating. Read `reference/architecture.md`. Ask which hosts (Tunnel, Deploy, both), the domains, the region, and whether
   the optional parts are wanted (managed registry issuer, off-host backups, custom domains).
2. **Configuration.** Fill in `config.example.env` with the user in a private file. Ask for values; never guess an id or a domain.
3. **Preflight** (`reference/azure-preflight.md`). Run `preflight.sh`. Resolve every FAIL with the user before going on: wrong tenant,
   missing role, policy-blocked region, quota.
4. **Plan and approval.** Run `plan.sh`. Show the user the whole output: what is created and what is reused, the `drift`, `blocked` and
   `manual` lines, and the estimated monthly cost (list prices; their credits and taxes are not included). Ask for approval, naming the
   plan hash. Do not continue without a clear yes.
5. **Provision.** Run `provision.sh --apply --approve <hash>`. Then run `plan.sh` again: it must show no `create` or `update` line.
6. **Tunnel host** (`reference/tunnel-host.md`): Docker, firewall, checkout, `deploy/.env`, the Cloudflare token, build, migrate, start.
7. **Deploy host** (`reference/deploy-host.md`): data disk, Docker, users and groups, firewall, Data Protection certificate, base stack,
   the release package, the registry credential, capacity, start order.
8. **DNS and TLS** (`reference/network-dns-tls.md`): records (DNS only, no proxy), wildcard certificates, NSG and host firewall.
9. **Registry and identities** (`reference/registry-and-identity.md`): pull credential, optional push-token issuer identity, least privilege.
10. **Backups** (`reference/backups-and-restore.md`): both databases, the key ring, Caddy data; a restore drill before real users.
11. **Verify** (`reference/deploy-and-verify.md`): `verify.sh`, the dashboard, a real tunnel from another network, Deploy diagnostics.
12. **Migration** (`reference/migration.md`) when moving to another subscription or account: inventory, plan the target, copy data,
    verify, cut DNS over, and only then, with separate approval, decommission the source.

Each host step runs on a production host: show the commands, get approval, run them (over SSH) or hand them to the user, and check the
runbook's verification after each one. Never skip a verification to save time.

## When something fails

Stop, read the error, and check the troubleshooting table of the relevant runbook (`docs/deployment.md` section 10,
`docs/custom-domains.md`, `docs/deploy-operations.md` section 6, `reference/deploy-and-verify.md`). Do not retry destructive or billable
steps in a loop; do not work around a guardrail. Report what failed, what was already done, and what the options are.

## Reference files

| File | Covers |
|---|---|
| `reference/architecture.md` | The two hosts, their components, ports, data and where each is configured |
| `reference/azure-preflight.md` | Account and subscription discovery, permissions, providers, policy, quota, costs and budgets |
| `reference/tunnel-host.md` | The Tunnel VM: gateway, dashboard and tunnels (`deploy/`) |
| `reference/deploy-host.md` | The Deploy VM: AWID Deploy (`deploy-vm/`) |
| `reference/network-dns-tls.md` | NSGs, static IPs, VNet ranges, DNS records, TLS certificates, custom domains |
| `reference/registry-and-identity.md` | Azure Container Registry, pull credential, managed identity, custom roles, least privilege |
| `reference/secrets.md` | Every secret, where it lives, how it is created without being exposed |
| `reference/backups-and-restore.md` | Database, key ring and certificate backups; restore and drills |
| `reference/deploy-and-verify.md` | Health checks, verification, troubleshooting |
| `reference/migration.md` | Moving AWID to another Azure subscription or account: the checklist |
