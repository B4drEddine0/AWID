# AWID documentation

Start with the [README](../README.md). The documents below are grouped by what they are for.

## Guides and reference

| Document | What it covers |
|---|---|
| [architecture.md](architecture.md) | System overview, components, flows, trust boundaries, threat model, known limitations |
| [development.md](development.md) | Building, running and testing AWID; troubleshooting |
| [configuration.md](configuration.md) | Settings and environment variables of the gateway, Deploy API and runtime manager |
| [protocol.md](protocol.md) | The tunnel wire protocol |
| [deployment.md](deployment.md) | Running the gateway stack; what is verified and what is only documented |
| [staging.md](staging.md) | A single-VM staging setup without a domain |
| [distribution.md](distribution.md) | How the CLI is built, published, installed and updated |
| [migrating-from-mytunnel.md](migrating-from-mytunnel.md) | AWID was called MyTunnel; what carries over |

## AWID Deploy and platform operations

| Document | What it covers |
|---|---|
| [deploy-vm-setup.md](deploy-vm-setup.md) | Provisioning the Deploy VM |
| [deploy-packaging.md](deploy-packaging.md) | The installable package of the Deploy API and runtime manager |
| [deploy-operations.md](deploy-operations.md) | Install, upgrade, rollback, backup, recovery and monitoring |
| [registry-operations.md](registry-operations.md) | The managed container registry (off by default) |
| [custom-domains.md](custom-domains.md) | Custom domains (off by default; on at awid.dev) |
| [pricing-and-billing.md](pricing-and-billing.md), [paddle-sandbox.md](paddle-sandbox.md) | Plans and billing; Paddle sandbox only |
| [admin-dashboard.md](admin-dashboard.md) | The administration dashboard |

## Infrastructure with Claude

The [`awid-infrastructure-setup`](../.claude/skills/awid-infrastructure-setup/SKILL.md) skill lets Claude Code set up and operate the
infrastructure these runbooks describe, in your own Azure subscription. Open Claude Code in a clone of the repository and ask, for
example, "set up AWID on Azure", "check my AWID installation", or "move AWID to another subscription" (or type
`/awid-infrastructure-setup`). It:

* discovers what already exists (`preflight.sh`, read-only) and reuses it;
* shows a plan with estimated monthly list prices and a plan hash (`plan.sh`, read-only), and creates nothing until you approve that
  exact plan (`provision.sh --apply --approve <hash>`; a dry run otherwise); it never deletes;
* follows these runbooks for the hosts, DNS and TLS, the registry, backups and restores, and asks before every production change;
* never handles secret values: you create them in your own terminal, and it checks only names, owners and modes (`secrets-audit.sh`);
* verifies an installation from outside (`verify.sh`) and records one for a migration (`inventory.sh`, written outside the repository).

Requirements: the Azure CLI (`az login`), bash, `curl`, `ssh-keygen`; `python3` for cost estimates. Configuration: copy
`config.example.env` from the skill to a private folder. The scripts are tested with fake `az`, `curl` and `dig`
(`bash .claude/skills/awid-infrastructure-setup/tests/run-tests.sh`, also run by `Awid.Tests/Release/InfrastructureSkillTests.cs`).

## Dated reports and design records

These are snapshots written at the time. Each starts with a note saying so; they can disagree with the code or with each other where the project moved on, and the guides above are the current description.

| Document | What it is |
|---|---|
| [deploy-architecture.md](deploy-architecture.md), [deploy-implementation-plan.md](deploy-implementation-plan.md) | The original design proposal and implementation plan for AWID Deploy |
| [deploy-production-readiness.md](deploy-production-readiness.md), [deploy-init-env-release-report.md](deploy-init-env-release-report.md), [launch-features-report.md](launch-features-report.md) | Reports from implementation stages |
| [deploy-init-env-manual-test.md](deploy-init-env-manual-test.md) | A manual acceptance checklist for `awid deploy init` and environment variables |
| [release-checklist.md](release-checklist.md), [security-audit.md](security-audit.md) | A dated release checklist and a security-assessment traceability report |
| [awid-staging-upgrade-runbook.md](awid-staging-upgrade-runbook.md) | A maintainer's runbook for one staging upgrade, kept as a worked example |
