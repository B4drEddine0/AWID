# Tunnel VM: IMDS isolation for the registry issuer (PROPOSED, NOT INSTALLED)

Nothing in this directory is installed on any VM, referenced by `deploy/docker-compose.yml`, or part of a deployment. It is the
reviewed design plus the tests that prove it, so the change can be approved on evidence.

## Problem

The registry issuer lives in the Gateway container on the Tunnel VM and will use a user-assigned managed identity. IMDS
(`169.254.169.254`) hands a token for any identity assigned to the VM to **any** process that can reach it, and today every
container on the Tunnel VM can (measured 2026-11-22: Gateway and Caddy both get HTTP 200 from IMDS; `DOCKER-USER` is empty; the VM
has no identity yet, so there is nothing to steal yet). Only the Gateway may be able to reach IMDS once an identity is attached.

## Design

1. **`firewall/docker-user.v4.rules`**: `DOCKER-USER` allows `172.30.0.10` (the Gateway's static address in
   `deploy/docker-compose.yml`) to `169.254.169.254:80` with `RETURN`, drops everyone else to IMDS and link-local, and leaves DNS to
   the Wire Server as the only thing allowed to `168.63.129.16`.
2. **Persistence** (the Deploy VM pattern, `deploy-vm/`): `awid-tunnel-firewall-preload.service` (`Before=docker.service`),
   `awid-tunnel-firewall.service` (`After=docker.service`) and a `docker.service` drop-in. No `netfilter-persistent`.
3. **`cap_drop: [NET_RAW]` on every root container that shares a bridge with the Gateway** (today: Caddy; `deploy/docker-compose.yml` sets it and a static test requires it of every service on `edge`; applying that file to a running stack recreates Caddy). A source address is not an
   authenticator: with `NET_RAW` a container can forge the Gateway's source address and poison ARP (tests below).
4. Optional hardening: `ipam.config.ip_range` on `edge` so dynamic containers can never be given `172.30.0.10`.

`tunnel-firewall.sh check|apply|install|print` loads and verifies the files (same contract as `deploy-vm/iptables-setup.sh`).

## Tests

* `Awid.Tests/Deploy/TunnelImdsIsolationConfigTests.cs`: static. The rule file's Gateway address must equal compose's pinned address and
  lie in its subnet; rule order; unit ordering; LF files. Runs in the normal suite.
* `tests/run-tests.sh [flow] [boot] [ipam] [caddy] [ufw]`: real kernel. Builds a disposable VM (Ubuntu 24.04 + systemd + Docker CE
  `DOCKER_VERSION` (default 29.10.1) + iptables 1.8.10 nf_tables + ufw, the live Tunnel VM's versions) as a `--privileged` container with its own dockerd, then:
  * `flow`: Docker 29 chain order, allowlist, Wire Server DNS, published ports, established flows, forged source, ARP poisoning, recreate.
  * `boot`: unit ordering, cold-boot emulation with restart-policy containers probing IMDS every 100 ms, a negative control without the
    preload unit, `systemctl restart docker`, `kill -9 dockerd`, a missing rule file.
  * `ipam`: whether `172.30.0.10` is reserved, `ip_range`, what Compose does when `ip_range` or `cap_drop` is added.
  * `caddy`: the real production Caddy image, the real `Caddyfile.staging`/preflight, ACME against Pebble, HTTP/1.1, 2 and 3, all with
    `NET_RAW` dropped, plus an `strace` of every socket Caddy opens.
  * `ufw`: ufw ACTIVE as on the Tunnel VM of the 2026-12-10 subscription (deny incoming, allow outgoing, deny routed; 22, 80, 443/tcp):
    `DOCKER-USER` stays first in `FORWARD` and the policy holds after install, `ufw reload`, disable+enable, a rule change, a Docker
    restart and an emulated boot (ufw, then the preload unit, Docker, the after-Docker unit); published ports still work.

The tests never touch a real VM: they refuse unless they are inside the disposable container they create.

## Not covered (needs a real environment)

* DNS-01 through Cloudflare (needs a real zone and token). Argued from the `strace` result, not demonstrated.
* Boot on a real Azure VM (the cold boot is emulated by deleting every chain and bridge and stopping the units).
* `ufw` on a real VM: emulated in the `ufw` phase (ufw is active on the current Tunnel VM), not yet observed through a real reboot.
* The Azure side: a user-assigned identity, its role assignment and that IMDS really answers 200 for it.
