# Security policy

AWID exposes local applications to the internet and runs other people's containers, so security reports are welcome
and taken seriously.

## Reporting a vulnerability

**Do not open a public issue, pull request or discussion for a vulnerability.**

Report it privately through GitHub: open the repository's **Security** tab and choose **Report a vulnerability**. The
report is visible only to you and the maintainer, Badr Eddine Massaalkhayr ([@B4drEddine0](https://github.com/B4drEddine0)).

If that button is not available, open an issue titled "Private contact request" that contains **no details** about the
problem, and the maintainer will arrange a private channel.

Please include:

* the affected component (CLI, gateway and tunnels, dashboard or website, AWID Deploy, billing, installers, release
  pipeline) and the version or commit;
* what an attacker can do, and the steps or a proof of concept to reproduce it;
* anything you know about a fix or a workaround.

Never include real credentials, tokens, personal data or other people's data in a report. Use your own test account,
and redact secrets from logs.

## What to expect

AWID is maintained by one person, so there is no guaranteed response time. Reports are acknowledged and handled as
quickly as possible, and you will be told when a fix is released. If you want to be credited in the release notes,
say so in the report. There is no bug bounty.

## Scope

In scope: the code in this repository, the release artifacts it produces (the `awid` CLI and its installers
`install.ps1` and `install.sh`), and the deployment configuration it contains.

Out of scope:

* content served through someone else's tunnel or deployment (report abuse of the service, not a vulnerability in it,
  through the same private channel);
* third-party services AWID uses (Paddle, Azure, Cloudflare and others): report those to their vendors;
* denial-of-service tests, spam, social engineering, and anything that degrades the service for other users.

When testing, use only accounts and deployments you own. Do not access, change or delete other users' data, and stop
and report as soon as you see that you could.

## Supported versions

There are no long-term support branches. Fixes are made on `main` and ship in the next release of the affected
component. The CLI is updated by running the installer again or, from CLI 0.2.0, with `awid update` (see `README.md`).
