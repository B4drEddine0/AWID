# AWID Deploy VM — Provisioning Runbook

**Last updated:** 2026-11-11  
**VM spec:** Ubuntu 24.04 LTS, B2ms (2 vCPU, 8 GB RAM), Standard_LRS OS disk + 64 GB XFS data disk  
**Products:** AWID Deploy (`*.awid.tech`)

This document is the step-by-step operator guide for provisioning the AWID Deploy VM from scratch.  
The Deploy VM is **completely independent** from the Tunnel VPS (`awid.dev`). If anything goes wrong, delete the VM and DNS records — zero impact on the Tunnel service.

---

## Prerequisites

- Azure subscription with an existing resource group
- Cloudflare account managing `awid.tech` DNS
- Azure Container Registry (Basic tier) created
- SSH key pair for VM access
- Local `az` CLI authenticated

---

## 1. Provision the Azure VM

```bash
az vm create \
  --resource-group <your-rg> \
  --name awid-deploy \
  --image Ubuntu2404 \
  --size Standard_B2ms \
  --admin-username awid \
  --ssh-key-values ~/.ssh/id_ed25519.pub \
  --public-ip-sku Standard \
  --os-disk-size-gb 32

# Assign a static public IP
az network public-ip update \
  --resource-group <your-rg> \
  --name awid-deployPublicIP \
  --allocation-method Static

# Note the public IP — you will need it for DNS
az vm show -d -g <your-rg> -n awid-deploy --query publicIps -o tsv
```

Disable password authentication — SSH key only:
```bash
# Verify on the VM:
grep "PasswordAuthentication" /etc/ssh/sshd_config
# Should show: PasswordAuthentication no
```

---

## 2. Attach and format the data disk (XFS + pquota)

Add a 64 GB data disk in the Azure portal (or CLI), then on the VM:

```bash
# Find the new disk (usually /dev/sdb or /dev/sdc)
lsblk

# Format as XFS
sudo mkfs.xfs -f /dev/sdb

# Mount at /var/lib/docker with pquota
sudo mkdir -p /var/lib/docker
echo "/dev/sdb /var/lib/docker xfs defaults,pquota 0 0" | sudo tee -a /etc/fstab
sudo mount -a

# Verify pquota is active
mount | grep pquota
```

---

## 3. Install Docker Engine CE

```bash
sudo apt-get update
sudo apt-get install -y ca-certificates curl gnupg

# Add Docker's official GPG key and repo
sudo install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/ubuntu/gpg | \
  sudo gpg --dearmor -o /etc/apt/keyrings/docker.gpg
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.gpg] \
  https://download.docker.com/linux/ubuntu $(lsb_release -cs) stable" | \
  sudo tee /etc/apt/sources.list.d/docker.list

sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
```

Install the Docker daemon configuration from the repository (`deploy-vm/docker-daemon.json` is the single source of
truth — do not hand-edit `/etc/docker/daemon.json`):
```bash
sudo install -m 0644 deploy-vm/docker-daemon.json /etc/docker/daemon.json
sudo systemctl restart docker
sudo docker info | grep -E "Storage Driver|Logging Driver"
# Expected: Storage Driver: overlay2, Logging Driver: json-file
```

**Docker address plan.** All ranges are inside `172.16.0.0/12` (which the container firewall blocks for tenant egress)
and must never overlap each other or your Azure VNet:

| Range | Used by | Configured in |
|-------|---------|---------------|
| `172.17.0.0/16` | `docker0` default bridge (no containers use it) | Docker default |
| `172.30.0.0/24` | `infra-net` — Caddy, Deploy API, PostgreSQL (bridge `awid-infra`) | `deploy-vm/docker-compose.yml` |
| `172.31.0.0/16` (`/24` per network) | per-deployment tenant bridges (`deploy-<8 hex>`) — up to 256 networks | `deploy-vm/docker-daemon.json` |

Before provisioning, confirm the VM's Azure VNet does not use `172.17.0.0/16`, `172.30.0.0/24` or `172.31.0.0/16`
(`az network vnet show ... --query addressSpace`). `Awid.Tests.Deploy.DeployVmConfigTests` fails if the three ranges
in the repository ever overlap.

---

## 4. Install and configure UFW

```bash
sudo apt-get install -y ufw
sudo ufw default deny incoming
sudo ufw default allow outgoing
sudo ufw allow 22/tcp comment "SSH"
sudo ufw allow 80/tcp comment "HTTP (ACME challenge)"
sudo ufw allow 443/tcp comment "HTTPS"
sudo ufw --force enable
sudo ufw status verbose
```

---

## 5. Create system users and groups

```bash
# awid-deploy:     shared group for the Runtime Manager's Unix socket (/run/awid-runtime/awid-runtime.sock)
# awid-runtime:    owns the Caddy admin socket directory (/run/caddy) — Runtime Manager ONLY
# awid-deploy-api: owns the Data Protection key and certificate directories — Deploy API ONLY
sudo groupadd --system awid-deploy
sudo groupadd --system awid-runtime
sudo groupadd --system awid-deploy-api

# Deploy API user: in awid-deploy (talks to the Runtime Manager socket); NOT in awid-runtime or docker,
# so it can reach neither the Caddy admin socket nor the Docker socket.
sudo useradd --system --no-create-home --shell /usr/sbin/nologin \
  --gid awid-deploy-api --groups awid-deploy awid-deploy-api

# Runtime Manager user: docker group (Docker socket, effectively root-equivalent) + awid-deploy.
# Its primary group awid-runtime gives it the Caddy admin socket. The docker group exists after step 3.
sudo useradd --system --no-create-home --shell /usr/sbin/nologin \
  --gid awid-runtime --groups docker,awid-deploy awid-runtime
```

**Requirement (checked by `install-package.sh check`): `awid-deploy-api` has its OWN primary group `awid-deploy-api`, and `awid-deploy` only as a supplementary group.** `awid-deploy` is the group the Runtime Manager is also in
(it shares the Runtime Manager's socket directory), so a Deploy API whose *primary* group is `awid-deploy` runs, and creates every file, in a group it shares with the Runtime Manager.
`awid-runtime` must not be in `awid-deploy-api`, and its primary group is `awid-runtime`.

**A VM that was set up with the wrong primary group** (the Deploy VM was found like this on 2026-11-17: no `awid-deploy-api` group, user `awid-deploy-api` with primary group `awid-deploy`, `/var/lib/awid-deploy` mode 0750 group
`awid-deploy`, i.e. readable by the Runtime Manager's account). One-time correction, as root, only while the Deploy API is not running; each line is safe to repeat. **Not run by anything in the repository; it is part of the install stage
and needs its own approval.**

```bash
getent group awid-deploy-api > /dev/null || groupadd --system awid-deploy-api
usermod -g awid-deploy-api awid-deploy-api          # primary group (the account is a system account; no running process of it exists before the install)
usermod -a -G awid-deploy awid-deploy-api            # keep the Runtime Manager's socket group as a supplementary group
chown -R awid-deploy-api:awid-deploy-api /var/lib/awid-deploy                # anything inside still carries the old group
chmod 0700 /var/lib/awid-deploy /var/lib/awid-deploy/keys /var/lib/awid-deploy/cert 2> /dev/null || true    # systemd-tmpfiles --create (awid-deploy.tmpfiles.conf) enforces the same at every boot
# read-only verification:
id -gn awid-deploy-api                                   # awid-deploy-api
id -nG awid-deploy-api                                   # awid-deploy-api awid-deploy
stat -c '%U:%G %a %n' /var/lib/awid-deploy /var/lib/awid-deploy/*   # awid-deploy-api:awid-deploy-api 700 ...
sudo -u awid-runtime ls /var/lib/awid-deploy             # must fail: Permission denied
```

---

## 6. Create key directory and Data Protection certificate

```bash
# The data directory itself is owner-only too (systemd-tmpfiles keeps it so: deploy-vm/awid-deploy.tmpfiles.conf); the Runtime Manager's account must not be able to enter it.
sudo install -d -m 0700 -o awid-deploy-api -g awid-deploy-api /var/lib/awid-deploy

# Key directory: Deploy API sole accessor
sudo mkdir -p /var/lib/awid-deploy/keys
sudo chown awid-deploy-api:awid-deploy-api /var/lib/awid-deploy/keys
sudo chmod 0700 /var/lib/awid-deploy/keys

# Certificate directory
sudo mkdir -p /var/lib/awid-deploy/cert
sudo chown awid-deploy-api:awid-deploy-api /var/lib/awid-deploy/cert
sudo chmod 0700 /var/lib/awid-deploy/cert

# Generate Data Protection certificate (RSA 4096, 2-year validity)
sudo openssl req -x509 -newkey rsa:4096 -sha256 -days 730 \
  -nodes -keyout /tmp/deploy-dp.key \
  -out /tmp/deploy-dp.crt \
  -subj "/CN=awid-deploy-dataprotection"

# Export as PFX. Read the password into an environment variable instead of the command line, where it would
# appear in the process list and shell history. Store the same password in deploy-vm/.env (Deploy__CertificatePassword).
read -rs -p "PFX password: " DP_PFX_PASSWORD; echo; export DP_PFX_PASSWORD
sudo --preserve-env=DP_PFX_PASSWORD openssl pkcs12 -export \
  -in /tmp/deploy-dp.crt \
  -inkey /tmp/deploy-dp.key \
  -out /var/lib/awid-deploy/cert/deploy-dp.pfx \
  -passout env:DP_PFX_PASSWORD
unset DP_PFX_PASSWORD

sudo chmod 0600 /var/lib/awid-deploy/cert/deploy-dp.pfx
sudo chown awid-deploy-api:awid-deploy-api /var/lib/awid-deploy/cert/deploy-dp.pfx

# Clean up temporary files
sudo rm /tmp/deploy-dp.key /tmp/deploy-dp.crt

echo "IMPORTANT: Back up /var/lib/awid-deploy/cert/deploy-dp.pfx and the PFX password."
echo "Without the PFX, all encrypted environment variables are irrecoverable."
```

---

## 7. Apply firewall rules

The rules are declarative files (`deploy-vm/firewall/docker-user.v4.rules` / `.v6.rules`); `iptables-setup.sh` only
loads them. Loading is **idempotent and atomic**: `iptables-restore --noflush` keeps every other chain, and each file
declares, flushes (`-F DOCKER-USER`) and refills only `DOCKER-USER` inside one `*filter … COMMIT` transaction. Do **not**
use `netfilter-persistent save`: it snapshots Docker's generated chains too.

**Lifecycle — three pieces installed by `iptables-setup.sh install`:**

| Piece | Ordering | Purpose |
|-------|----------|---------|
| `awid-docker-firewall-preload.service` | `Before=docker.service`; `WantedBy=docker.service` | At boot, loads the rules **before Docker restores any container**, so no container (e.g. one with a restart policy) ever runs unfiltered. Docker then adds its `FORWARD → DOCKER-USER` jump into an already-filtered chain. |
| `awid-docker-firewall.service` | `After=`/`Requires=`/`PartOf=docker.service`; `Before=awid-runtime.service`; `WantedBy=docker.service multi-user.target` | Re-applies the identical policy once Docker is up (`docker.service` is `Type=notify`, so "started" means dockerd finished creating its chains). The Runtime Manager `Requires=` it. |
| `docker.service` drop-in (`/etc/systemd/system/docker.service.d/awid-firewall.conf`) | `ExecStartPost=-/usr/bin/systemctl --no-block restart awid-docker-firewall.service` | Runs after dockerd reports ready on **every** start path — boot, `systemctl restart docker`, package upgrade, and the automatic restart after a crash — so re-application does not depend on how systemd propagates restarts. `--no-block` avoids a deadlock (the unit is ordered after Docker); the leading `-` keeps a failure here from taking Docker down. |

The pre-load and the re-apply load the **same files with the same flags**, so the second run only re-asserts the first.
A failing firewall unit does not stop Docker, but it does stop the Runtime Manager from starting (fail closed).

```bash
# Docker must be running (DOCKER-USER is created by Docker). From the repository checkout, as root:
sudo bash deploy-vm/iptables-setup.sh check     # kernel-validate both rule files, change nothing
sudo bash deploy-vm/iptables-setup.sh install   # install rules + awid-docker-firewall.service, enable, load, verify

# Safe to repeat: the chain is replaced, never appended to. The rule count must not change:
sudo bash deploy-vm/iptables-setup.sh apply
iptables-save -t filter | grep -c '^-A DOCKER-USER '
```

**Rule order matters** (first match wins). The intended order is pinned by `Awid.Tests.Deploy.DeployVmConfigTests`:
return traffic → infra-net internal → tenant↔infra DROP → public ingress to Caddy → IMDS → private ranges →
Wire Server DNS ACCEPT then Wire Server DROP → SMTP/management ports → default RETURN.

**Tenant bridge naming contract (Runtime Manager, M2).** The `172.16.0.0/12 ! -o deploy-+` exception and the
tenant↔infra rules match *kernel interface names*. Every tenant network must be created with the option
`com.docker.network.bridge.name=deploy-<8 hex chars>` (≤15 characters). The infra bridge is already fixed as
`awid-infra` in `docker-compose.yml`. Until the Runtime Manager sets the tenant bridge names, tenant networks are
named `br-<id>` and Caddy→tenant traffic would be dropped by the private-range rule.

**Verify rules on the host (all checks must pass before continuing).** *These are the Linux-host verification steps;
the repository's automated tests are static and do not replace them.*

```bash
# (a) Dump rules and compare the order against deploy-vm/firewall/docker-user.v4.rules
iptables-save -t filter | grep DOCKER-USER
ip6tables-save -t filter | grep DOCKER-USER

# (b) Test IMDS block (must time out — ≈2s)
docker run --rm alpine sh -c "apk add --no-cache curl -q && curl -m 2 http://169.254.169.254/metadata/instance 2>&1" || echo "PASS: IMDS blocked"

# (c) Test private range block
docker run --rm alpine sh -c "apk add --no-cache curl -q && curl -m 2 http://10.0.0.1/ 2>&1" || echo "PASS: Private range blocked"

# (d) Test IPv6 rules present
ip6tables-save -t filter | grep -E "fe80|fc00"

# (e) Test SMTP blocks
docker run --rm alpine sh -c "apk add --no-cache netcat-openbsd -q && nc -z -w 2 smtp.gmail.com 25 2>&1" || echo "PASS: SMTP port 25 blocked"
docker run --rm alpine sh -c "apk add --no-cache netcat-openbsd -q && nc -z -w 2 smtp.gmail.com 465 2>&1" || echo "PASS: SMTP port 465 blocked"
docker run --rm alpine sh -c "apk add --no-cache netcat-openbsd -q && nc -z -w 2 smtp.gmail.com 587 2>&1" || echo "PASS: SMTP port 587 blocked"

# (f) Container DNS must still work (Wire Server port-53 ACCEPT is evaluated before its DROP)
docker run --rm alpine nslookup example.com && echo "PASS: container DNS works"

# (g) BOOT ORDER. After `sudo reboot`: the pre-load must finish before Docker starts and the firewall unit after Docker.
systemctl is-active awid-docker-firewall-preload awid-docker-firewall docker
systemctl show -p ActiveEnterTimestampMonotonic awid-docker-firewall-preload.service docker.service awid-docker-firewall.service
#   expected: preload < docker < awid-docker-firewall (monotonic microseconds). Also read the journal in order:
journalctl -b -o short-monotonic --no-pager -u awid-docker-firewall-preload -u docker -u awid-docker-firewall | grep -E "Starting|Started|Finished"
iptables -S FORWARD | head -3        # the first rule must be "-j DOCKER-USER" (Docker's jump)
iptables -S DOCKER-USER | grep -c '^-A DOCKER-USER '   # = rule count in docker-user.v4.rules, not 0 and not double

# (h) DOCKER RESTART re-applies the policy AFTER Docker is ready.
sudo systemctl restart docker; sleep 5
systemctl show -p ActiveEnterTimestampMonotonic --value docker.service awid-docker-firewall.service
#   expected: the firewall unit's timestamp is GREATER than docker's (it re-ran after Docker became active)

# (i) CRASH + AUTOMATIC RESTART (the path restart propagation alone may not cover; this exercises the drop-in).
sudo kill -9 "$(systemctl show -p MainPID --value docker.service)"; sleep 10
systemctl is-active docker awid-docker-firewall
systemctl show -p ActiveEnterTimestampMonotonic --value docker.service awid-docker-firewall.service   # firewall > docker again

# (j) REPEATED APPLICATION: replaces only DOCKER-USER, no duplicates, nothing else disturbed.
iptables -S | grep -v 'DOCKER-USER' > /tmp/fw-before.txt; ip6tables -S | grep -v 'DOCKER-USER' > /tmp/fw6-before.txt
n=$(iptables -S DOCKER-USER | grep -c '^-A DOCKER-USER ')
for i in 1 2 3 4 5; do sudo systemctl restart awid-docker-firewall; done
sudo bash deploy-vm/iptables-setup.sh apply
iptables -S | grep -v 'DOCKER-USER' > /tmp/fw-after.txt; ip6tables -S | grep -v 'DOCKER-USER' > /tmp/fw6-after.txt
diff /tmp/fw-before.txt /tmp/fw-after.txt && diff /tmp/fw6-before.txt /tmp/fw6-after.txt && echo "PASS: no other chain or rule changed"
[ "$n" = "$(iptables -S DOCKER-USER | grep -c '^-A DOCKER-USER ')" ] && echo "PASS: no duplicated rules"

# (j2) NO EXPOSURE WINDOW while the policy is re-loaded. The probe must NEVER reach IMDS, even mid-reload.
docker run -d --name fw-probe alpine sleep 3600
docker exec fw-probe wget -q -T 3 -O /dev/null http://example.com && echo "control OK: probe has internet"
docker exec -d fw-probe sh -c 'while true; do wget -q -T 1 -O /dev/null http://169.254.169.254/ && echo LEAK; sleep 0.05; done >> /tmp/leaks 2>&1'
for i in $(seq 30); do sudo systemctl restart awid-docker-firewall; done
docker exec fw-probe sh -c 'test -s /tmp/leaks && echo "FAIL: IMDS reachable during reload" || echo "PASS: no leak during 30 reloads"'
docker rm -f fw-probe

# (j3) Does Docker itself leave an existing DOCKER-USER chain alone? (Justifies the pre-load; informational.)
#      Disable the drop-in and units, add a marker, restart Docker, see whether the marker survived, then restore.
sudo mv /etc/systemd/system/docker.service.d/awid-firewall.conf /root/ && sudo systemctl daemon-reload
sudo systemctl stop awid-docker-firewall awid-docker-firewall-preload      # no ExecStop: rules stay in the kernel
sudo iptables -I DOCKER-USER 1 -s 203.0.113.77 -j DROP
sudo systemctl restart docker; sleep 5
iptables -S DOCKER-USER | grep 203.0.113.77 && echo "Docker preserved DOCKER-USER" || echo "Docker flushed DOCKER-USER (the post-start re-apply is essential)"
sudo mv /root/awid-firewall.conf /etc/systemd/system/docker.service.d/ && sudo systemctl daemon-reload
sudo bash deploy-vm/iptables-setup.sh install                                # removes the marker, restores everything

# (k) Host Wire Server access unaffected (from host, not a container)
curl -s http://168.63.129.16/ > /dev/null && echo "PASS: Host Wire Server access OK"
```

### Read-only preflight before the first install of the updated policy

`deploy-vm/m0-preflight-readonly.sh` collects, on the Deploy VM and **without changing anything**, the facts the install
decision needs: both rule files under `iptables-restore --test --noflush`, `xt_physdev` and `br_netfilter` state, Docker 29's
forwarding chains and backend, every Docker network and subnet, conntrack entries that cross a tenant/tenant or
tenant/infra boundary (those are cut by rules 0/0b on their next packet), the current rule order and counters, the systemd
lifecycle units and Docker restart configuration, and which workloads a reload could touch. It refuses to run unless the
hostname is `awid-deploy-vm`, uses only `sudo -n`, runs `iptables-restore` only with `--test`, and never prints the
environment, secrets or external client addresses. `PreflightScriptTests` scans it for mutating commands. `--test` is a userland parse: it does not prove the kernel module loads (the script reports module state
separately) and it does not replace checks (g)–(o).

```bash
cd /opt/awid-deploy && bash deploy-vm/m0-preflight-readonly.sh | tee ~/m0-preflight-$(date +%F).txt
```

### Controlled install of updated rule files (M0, no service restarts)

`deploy-vm/m0-install-rules.sh` replaces **only** the two rule files and the live `DOCKER-USER` chains. It never restarts
Docker or a service, never reboots, never touches `docker0`/Docker networking, never loads a module or installs a package; the
systemd units and drop-in are only copied into the backup and re-checked. It needs the reviewed SHA-256 of both files as
arguments and refuses anything else. Modes: `prepare` (dry run: validates, backs up, generates rollback files **from the live
chains**, validates them with `restore --test`; creates only a new directory under `/var/backups`), `install` (re-verifies,
stages, loads IPv4 then IPv6 — **one atomic `iptables-restore` transaction per family**, persists with atomic renames, then
runs the full verification and **rolls back automatically on any failure or signal**), `verify`, and `rollback`.

It aborts *before* any change if: the hostname is not `awid-deploy-vm`; a hash differs; `restore --test` rejects a file;
any container other than Caddy and PostgreSQL exists (even stopped); a `deploy-*` interface or an unexpected Docker network
exists; the backup manifest does not verify; or the chains/state differ from what `prepare` recorded. After the first change
any failed check, `SIGTERM`, or error rolls back; `SIGHUP` is ignored so a dropped SSH session cannot interrupt a run. The last
log line is `RESULT: SUCCESS`, `RESULT: ROLLED_BACK` or `RESULT: ROLLBACK_FAILED` (exit 0 / 1 / 2).

```bash
cd ~/awid-preflight.<id>                       # holds m0-install-rules.sh and firewall/*.rules, hashes verified
V4=d4343e7f5d2efc15c5baa06a62299fe5b79e83a8cd76816432c65629937d4beb
V6=69fa6641d375bb9d08fcaa72721f1968e85ff79b69939125366e7fb5191d8918
sudo -n bash m0-install-rules.sh prepare --v4-sha256 $V4 --v6-sha256 $V6        # dry run; prints BACKUP=/var/backups/awid-firewall-<ts>
B=/var/backups/awid-firewall-<ts>
sudo -n setsid nohup bash m0-install-rules.sh install --v4-sha256 $V4 --v6-sha256 $V6 --backup $B --log $B/install.log >/dev/null 2>&1 </dev/null &
sudo -n tail -f $B/install.log                 # until a RESULT line; safe to close the terminal, the run continues
sudo -n bash m0-install-rules.sh rollback --backup $B                           # manual rollback, any time
```

What the static tests (`InstallRulesScriptTests`) prove: the script contains no restart/reboot/module/package/Docker-mutation
command, loads rules only with `--noflush` from the staged hash-pinned files or the rollback files, has one restore per family
in the install path in the order kernel v4 → kernel v6 → persist → verify, and requires the pinned hashes. The script was also
exercised against a real nft-backed `iptables` in a throwaway container with `docker`/`systemctl` stubbed (success, rollback,
injected failures, abort-before-change cases, `SIGHUP`, `SIGTERM`). Neither proves behaviour on the Deploy VM: `prepare` and
the script's own verification do that, and external 80/443 reachability must still be checked from outside the VM.

### Tenant isolation checks on the host (Docker Engine 29, iptables-nft)

The static tests (`DeployVmConfigTests`, `DockerUserPolicySimulationTests`) prove the rule *file*: order, the verdict of
each modelled packet, and that `-m physdev ! --physdev-is-bridged` is the only qualifier separating cross-tenant from
same-network traffic. They do **not** prove that the kernel matches it that way, which chains Docker 29 actually
created, or which rule dropped a packet. These checks do. They create two throwaway networks and containers and
remove them; they change no firewall rule and do not restart Docker.

```bash
# (l) Syntax and module check WITHOUT touching the live rules (--test never commits). Must succeed before any install/apply.
sudo iptables-restore  --test --noflush deploy-vm/firewall/docker-user.v4.rules && echo "PASS v4 loads (xt_physdev OK)"
sudo ip6tables-restore --test --noflush deploy-vm/firewall/docker-user.v6.rules && echo "PASS v6 loads"
iptables -V        # must say (nf_tables)

# (m) WHICH mechanism drops cross-network traffic. Record Docker's real chain layout, then the counters before/after.
sudo iptables -S FORWARD DOCKER-FORWARD DOCKER-BRIDGE DOCKER-CT DOCKER-INTERNAL > /tmp/docker-chains.txt
sudo iptables -S DOCKER | grep -- '-j DROP'          # expect one "! -i deploy-XXXX -o deploy-XXXX -j DROP" per tenant bridge
sudo iptables -t raw -S PREROUTING                   # Docker's direct-access protection, if present
lsmod | grep -E 'br_netfilter|xt_physdev'            # is br_netfilter loaded? (decides whether same-bridge traffic reaches the chain)
sysctl net.bridge.bridge-nf-call-iptables 2>/dev/null

docker network create -d bridge -o com.docker.network.bridge.name=deploy-t0000001 --subnet 172.31.250.0/24 t-a
docker network create -d bridge -o com.docker.network.bridge.name=deploy-t0000002 --subnet 172.31.251.0/24 t-b
docker run -d --rm --name t-a1 --network t-a  python:3-alpine python -m http.server 8080
docker run -d --rm --name t-a2 --network t-a  alpine sleep 600
docker run -d --rm --name t-b1 --network t-b  python:3-alpine python -m http.server 8080
sleep 2; B=$(docker inspect -f '{{(index .NetworkSettings.Networks "t-b").IPAddress}}' t-b1)

# Positive control: same network works (proves the physdev qualifier did not break within-deployment traffic).
docker exec t-a2 wget -q -T 3 -O /dev/null http://t-a1:8080/ && echo "PASS: same-network HTTP works"
# Negative: cross network times out ...
docker exec t-a2 wget -q -T 3 -O /dev/null "http://$B:8080/" && echo "FAIL: cross-tenant reachable" || echo "PASS: cross-tenant blocked"
# ... and the DOCKER-USER rule, not only Docker's, is what counted it (look at the packet counter of rule 0, the first physdev rule).
sudo iptables -L DOCKER-USER -nv --line-numbers | grep physdev      # pkts must be > 0 after the attempt above
# Evidence of the mechanism: counters of Docker's own drop (expected to stay 0 because DOCKER-USER drops first):
sudo iptables -L DOCKER -nv | grep -- 'DROP'

# (n) Same checks with the explicit rule temporarily absent are NOT run on the live VM. To learn what Docker alone does, use a
#     scratch VM / network namespace; do not delete rule 0 from the production chain.
#     Established-flow check (needs a scratch VM, or accept a brief window): conntrack entries survive a reload, so on a host
#     that already ran tenants, `sudo conntrack -L | grep 172.31` before and after install must show no flow whose source and
#     destination are in DIFFERENT /24s still counting packets after the reload (rule 0 is above the ESTABLISHED accept).

# (o) Gap check: no other Docker network may exist on the Deploy VM (traffic from one into a tenant bridge relies on Docker alone).
docker network ls --format '{{.Name}} {{.Driver}}' | grep -vE '^(bridge|host|none|awid-deploy_infra-net|t-a|t-b) '   # expect empty

docker rm -f t-a1 t-a2 t-b1; docker network rm t-a t-b
```

After the base stack is up (section 8) also verify the connectivity the rules must preserve, and the isolation they
must keep — see the architecture's required tests (§5): Caddy → Deploy API and PostgreSQL work; a throwaway container on
a `deploy-*` bridge cannot reach `awid-infra` addresses or another tenant; inbound 80/443 reach Caddy from the internet.

---

## 8. Deploy the base stack

**Create the Caddy admin-socket directory first.** `/run` is a tmpfs, so systemd-tmpfiles recreates `/run/caddy` at boot
as `root:awid-runtime`, mode `2750` (setgid, nothing for other users). It must exist with those permissions *before*
Docker bind-mounts it — a missing source directory is auto-created `root:root 0755`, which locks the Runtime Manager out.
The Deploy API user is not in `awid-runtime`, and the directory is mounted into no container except Caddy.

```bash
sudo install -m 0644 deploy-vm/awid-deploy.tmpfiles.conf /etc/tmpfiles.d/awid-deploy.conf
sudo systemd-tmpfiles --create /etc/tmpfiles.d/awid-deploy.conf
stat -c '%U:%G %a' /run/caddy        # expected: root:awid-runtime 2750
```

```bash
cd /opt/awid-deploy  # or wherever you clone the repo

# Copy the deploy-vm directory to the VM
# Edit .env with real values (see deploy-vm/.env.example)
cp deploy-vm/.env.example deploy-vm/.env
# Fill in POSTGRES_PASSWORD, CLOUDFLARE_API_TOKEN, etc.
nano deploy-vm/.env

# Build and start
cd deploy-vm
docker compose --env-file .env build
docker compose --env-file .env up -d

# Verify Caddy and PostgreSQL are healthy
docker compose ps
docker compose logs caddy
```

**Verify TLS:**
```bash
# Should get a valid Let's Encrypt wildcard certificate
curl -v https://awid.tech 2>&1 | grep "subject:\|issuer:"
curl -v https://test.awid.tech 2>&1 | grep "subject:\|issuer:"
```

**Verify the Caddy admin socket (one location, host and container):**
```bash
ls -l /run/caddy/admin.sock                      # expected: srw-rw---- root awid-runtime
sudo -u awid-runtime curl -s --unix-socket /run/caddy/admin.sock http://localhost/config/ | head -c 200   # works
sudo -u awid-deploy-api curl -s --unix-socket /run/caddy/admin.sock http://localhost/config/              # must FAIL (permission denied)
curl -m 2 -s http://127.0.0.1:2019/config/       # must FAIL: the admin API is not on any TCP port
docker compose port caddy 2019                   # must print nothing
```
If the `|0660` socket-mode suffix or the Host-header handling over the Unix socket is rejected by Caddy 2.11.7, fix the
Caddyfile and update this section — the architecture (§11) lists this syntax as requiring verification.

---

## 9. Set up ACR Basic

> **This VM only PULLS.** The credential created below is pull-only (`AcrPull`) and is the only registry credential the Deploy VM holds. Push credentials are issued per push by the Gateway on the Tunnel VM (`docs/registry-operations.md`); the Deploy VM must have **no** registry-management identity or role. Keep the registry in the legacy role-assignment mode (`az acr show -n <registry> --query roleAssignmentMode`): in `rbac-abac` mode `AcrPull` is not honored and switching modes invalidates issued credentials.

```bash
# Create ACR (do this in Azure portal or CLI)
az acr create --resource-group <your-rg> --name <your-registry> --sku Basic

# Create a service principal that may only PULL
az ad sp create-for-rbac --name awid-runtime-pull \
  --role AcrPull \
  --scope $(az acr show --name <your-registry> --query id -o tsv)

# Note the appId (user name) and the password. They go ONLY into the root-owned credential file below.
```

**The Runtime Manager's registry login (Stage 1.2).** The Runtime Manager pulls every tenant image from this registry with a login, which systemd hands to the service as a
credential (`LoadCredential=acr-credential:/etc/awid/acr-credential` in `awid-runtime.service`). **You create the file on the VM yourself**; the secret must never be typed
into this repository, `runtime.env`, a command line, the shell history or a log. Two lines: the user name, then the secret.

```bash
sudo install -d -m 0755 -o root -g root /etc/awid
sudo bash -c 'umask 077; printf "%s\n" "<appId>" > /etc/awid/acr-credential'
# the secret is read from the terminal (not echoed, not in the history) and appended:
sudo bash -c 'umask 077; read -rsp "ACR secret: " s; echo; printf "%s\n" "$s" >> /etc/awid/acr-credential; unset s'
sudo stat -c '%a %U:%G' /etc/awid/acr-credential        # expected: 600 root:root
```

Rotating the secret is the same two commands, followed by a restart of `awid-runtime` (systemd copies the credential into the service's private credentials directory when the service
starts; the Runtime Manager then re-reads that copy on every pull). If the registry allows anonymous pull and no login is wanted, remove the `LoadCredential=` line instead of leaving
it dangling: a missing source file stops the unit from starting.

**One registry, one namespace per user.** Set the registry host in `/etc/awid/runtime.env` (`Runtime__AcrHostname`) **and** in the Deploy API's configuration
(`Deploy__AcrHostname`): the same value, a lower-case DNS name such as `myregistry.azurecr.io`. A tenant image must be `<host>/<user-id>/<repository>@sha256:<digest>`, where
`<user-id>` is the deploying user's own ID (lower-case, hyphenated); users push under that prefix. A pull-only login for the whole registry is enough because the Runtime
Manager, not the registry, enforces the namespace.

---

## 10. Configure DNS

In Cloudflare DNS for `awid.tech`:

```
Type  Name    Content          TTL    Proxy
A     @       <VM public IPv4>  3600   DNS only
A     *       <VM public IPv4>  3600   DNS only
```

**Do NOT add AAAA records** unless IPv6 is explicitly provisioned and firewall rules are verified for both IPv4 and IPv6 container egress. An AAAA record without working IPv6 causes connection failures for dual-stack clients that prefer IPv6.

Verify DNS:
```bash
dig +short awid.tech
dig +short test.awid.tech
# Both should return the VM's public IPv4
```

---

## 11. Validate XFS quota

```bash
# Test that pquota enforces disk limits on containers
docker run --rm --storage-opt size=1m alpine sh -c \
  "dd if=/dev/zero of=/testfile bs=1M count=2 2>&1" || echo "PASS: XFS quota enforced"
```


**The Runtime Manager's own start-up check needs a BusyBox image on the host (Stage 1.2; you do this, once, before the first start).** At start-up the Runtime Manager runs the
same test itself (a container with a 1 MB limit tries to write 2 MB) and refuses to start if the write succeeds. The image is `Runtime__QuotaTestImage` in
`/etc/awid/runtime.env`: the **official BusyBox image, pinned by digest** (`docker.io/library/busybox@sha256:<digest>`), never a tag such as `latest`. The Runtime Manager never
pulls it, so a missing image is a failed check, not a silent download. You choose and vet the digest (check it against the official image's page on Docker Hub); nothing in this
repository contains one.

```bash
docker pull docker.io/library/busybox@sha256:<the digest you vetted>
docker image inspect docker.io/library/busybox@sha256:<the same digest> --format '{{.Id}} {{.RepoDigests}}'
# then, in /etc/awid/runtime.env:
#   Runtime__QuotaTestImage=docker.io/library/busybox@sha256:<the same digest>
```

The check only works with the classic overlay2 storage driver on XFS with `pquota`. Docker 29 defaults to the containerd image store, where `--storage-opt size` is not available;
`deploy-vm/docker-daemon.json` therefore sets `"features": {"containerd-snapshotter": false}` (the live host already has it). If the check fails after an install, look there first.

---

## 12. Write Runtime Manager systemd unit

The `deploy-vm/awid-runtime.service` file is a placeholder until the M2 binary is built.  
After M2: copy the binary to `/usr/local/bin/awid-runtime`, then:

```bash
sudo cp deploy-vm/awid-runtime.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable awid-runtime
# Start after M2 binary is deployed:
# sudo systemctl start awid-runtime
```

The unit `Requires=` and is ordered `After=` `docker.service` and `awid-docker-firewall.service` (installed in section 7), so a missing or failed M0 firewall blocks the Runtime
Manager from starting. The firewall **verifier** (section 14) is ordered `After=` and **wanted** (`Wants=`), not required: the Runtime Manager's own check of the verifier's status is
the authoritative gate. At start-up it exits non-zero while the verdict is bad and `Restart=on-failure` retries it with back-off, so a verifier that failed once at boot (for example
because ufw had not built its chains yet) cannot leave the unit "dependency failed" and never retried. `TimeoutStartSec=180s` is deliberately longer than the Runtime Manager's own
start-up budget (`Runtime:StartupTimeout`, 120 s): systemd's default 90 s would kill the process inside a legitimate firewall, quota or reconciliation check. Neither
behaviour has run under real systemd yet (Stage 2).

**M2 prerequisites found by M0, resolved in the repository by M1 Stage 1 (nothing below is installed on the VM yet):**
- The Runtime Manager's socket was directly in `/run`, which only root can write to. It is now
  `/run/awid-runtime/awid-runtime.sock`, in a directory created at boot by `awid-deploy.tmpfiles.conf`
  (`awid-runtime:awid-deploy`, mode `2750`) — section 14.
- `FirewallVerifier` ran `iptables-save`, which needs `CAP_NET_ADMIN`, and matched `ESTABLISHED,RELATED` where
  iptables prints `RELATED,ESTABLISHED`. The Runtime Manager now only reads a status written by a root-owned oneshot
  (`awid-firewall-verify.service`, section 14); the unit still grants it no capability.
- Tenant bridge naming, ICC and the Caddy attachment (`NetworkManager`) and the Caddy route path (`CaddyClient`) are fixed in
  code; see `docs/deploy-architecture.md` ("Docker 29 ICC behaviour", "Caddy access boundary").

---

## 13. Host-input protection (M1)

**Status: designed, tested, NOT installed. Do not run these steps without a separate, explicit approval.**

`DOCKER-USER` filters forwarded traffic only. A packet from a tenant container to the *host itself* — the tenant bridge's
gateway address, or any address the host owns — takes the `INPUT` chain, where `ufw` accepts tcp 22, 80 and 443 from every
interface. Two rules placed first in ufw's input chain close that for tenant bridges (`deploy+`): accept only the **reply**
direction of connections the host started (the Runtime Manager's health checks), drop everything else. IPv4 and IPv6.
Files: `deploy-vm/ufw/before.rules.awid`, `deploy-vm/ufw/before6.rules.awid`. Why `before.rules`: ufw applies it on every
start and reload, so the rules survive `ufw reload`, `ufw disable`/`enable` and a reboot; Docker does not touch `INPUT`.
Why `--ctdir REPLY`: a flow a tenant started before the rules existed is `ESTABLISHED` in conntrack, and a plain
`ESTABLISHED` accept would keep it alive for days; the reply-only accept cuts it on its next packet (shown with real
traffic by `deploy-vm/tests/host-input-netns-test.sh`).

**The files are produced by a tool, not by hand.** `deploy-vm/m1-host-input-compose.sh` reads `/etc/ufw/before.rules` and
`before6.rules`, puts the AWID block right after `# End required lines` (for IPv4 also the **Deploy API listener block**, `deploy-vm/ufw/before.rules.deploy-api.awid`, immediately after it: rule 3 accepts Caddy `172.30.0.2` on `awid-infra` to `172.30.0.1:9090`, rule 4 drops everything else to that port; the first two rules are unchanged), and writes the result into a NEW private directory
(`mktemp -d`, mode 0700). It is **idempotent** (an AWID block already present — composed before, or inserted more than once by an
older procedure — is removed first and exactly one is inserted, so a second install can never leave duplicate rules) and it
**verifies before it offers the result**: exactly one marker pair, exactly two `-i deploy+` rules per family, those two being the
first two rules of ufw's input chain, and content outside the block byte-identical to the input. It refuses (writes nothing, exit 1)
on unbalanced markers, a missing or repeated anchor line, a tenant-bridge rule of any other origin, an unreadable input, or an
`--out` that is not empty or lies under `/etc`. It never changes `/etc`, loads no rule and restarts nothing.

**Preconditions to check first (read-only):** `grep MANAGE_BUILTINS /etc/default/ufw` (the documented default is `no`; with
`yes` ufw flushes the built-in chains on stop and reload, which would also remove Docker's `FORWARD` jumps — stop and
report); `grep '^IPV6=' /etc/default/ufw` is `yes` (otherwise `before6.rules` is not loaded and the verifier fails by design);
`sudo ufw status verbose` is active; no tenant networks exist.

**Install** (the compose step changes nothing; only the two `install` lines and `ufw reload` change the host):

```bash
set -eu
B=/var/backups/awid-ufw-$(date -u +%Y%m%dT%H%M%SZ); sudo install -d -m 0700 "$B"
sudo cp -a /etc/ufw/before.rules /etc/ufw/before6.rules "$B/"
sudo iptables-save > "$B/iptables.save"; sudo ip6tables-save > "$B/ip6tables.save"

# Compose + verify counts and position + parse-test both files (iptables-restore --test changes nothing). Output: a new 0700 mktemp -d.
OUT="$(sudo bash deploy-vm/m1-host-input-compose.sh --ufw-dir /etc/ufw --snippet-dir deploy-vm/ufw --test | sed -n 's/^RESULT: OK out=//p')"
[ -n "$OUT" ] || { echo "ABORT: compose refused (see its output)"; exit 1; }

# Apply: replace the two files, then reload ufw (it rebuilds its own chains; no Docker or service restart, no reboot).
sudo install -m 0640 -o root -g root "$OUT/before.rules" /etc/ufw/before.rules
sudo install -m 0640 -o root -g root "$OUT/before6.rules" /etc/ufw/before6.rules
sudo ufw reload
```

`ufw reload` rebuilds ufw's chains, so there is a short moment while they are rebuilt (the same for the existing ssh rule); run it
from a session that can tolerate that and keep the backup path in the SSH output. `before.rules` is a package conffile: a future
`ufw` upgrade will ask whether to keep the local version — keep it. **Running the procedure again is safe**: the compose step
removes the old block and inserts one, and the check below must still count exactly 2.

**Verify (read-only), all must hold:**
(0) the four IPv4 AWID rules are the first four of `ufw-before-input` (`sudo iptables -S ufw-before-input | head -5`: two `-i deploy+`, then two `-i awid-infra ... --dport 9090`);
(1) exactly 2 host-input rules per family:
`[ "$(sudo iptables-save -t filter | grep -c '^-A ufw-before-input .*-i deploy+')" = 2 ] && [ "$(sudo ip6tables-save -t filter | grep -c '^-A ufw6-before-input .*-i deploy+')" = 2 ]`,
and they are the first two rules of the chain (`sudo iptables -S ufw-before-input | head -3`);
(2) `sudo systemctl start awid-firewall-verify.service` ends `OK` and `/run/awid-firewall/status.json` has `"ok": true` and
`"hostInput": true` (section 14) — the verifier fails by itself when the count is not exactly 2;
(3) SSH from outside still works, and `curl -sI http://<vm>/` and `https` still answer;
(4) PostgreSQL and Caddy are still up (`docker ps`) and unrestarted.

**Abort and rollback.** Abort before applying if any precondition fails or the compose step refuses. After applying, any failed check means:

```bash
sudo install -m 0640 -o root -g root "$B/before.rules" /etc/ufw/before.rules
sudo install -m 0640 -o root -g root "$B/before6.rules" /etc/ufw/before6.rules
sudo ufw reload      # the rollback is the same operation in reverse; then re-run the checks above
```

What it does not cover: containers on `awid-infra` (Caddy, PostgreSQL, the Deploy API) are trusted infrastructure and are not
subject to these rules; IPv6 neighbour discovery from a tenant bridge to the host is dropped, which is intended while tenants
have no IPv6 (enabling IPv6 on a tenant network needs a reviewed ICMPv6 exception).

---

## 14. Firewall verifier, the Runtime environment file and the Runtime socket directory (M1)

**Status: in the repository, NOT installed. Do not run these steps without a separate, explicit approval.**

The Runtime Manager holds no `CAP_NET_ADMIN`. A root-owned oneshot, `deploy-vm/awid-firewall-verify.sh`
(`awid-firewall-verify.service`, re-run every **30 seconds** by `awid-firewall-verify.timer`), compares the live `DOCKER-USER`
chains with the installed rule files in order, checks ufw's host-input rules (the first two rules of the chain **and exactly two in
total**, so a duplicated install is caught) and `xt_physdev`, and writes `/run/awid-firewall/status.json` atomically: timestamped,
bound to the SHA-256 of the installed files and of the live chains, and the kernel boot ID. It writes `"ok": false` **before** it
starts (so a crash or kill leaves a failed record, never the last good one), on any failed check, and — new — it **removes** the
previous record when it cannot write a new one at all (disk, inode or tmpfs exhaustion, a failing `mktemp`), because a missing file is a
failure for the reader. The one case it cannot repair is a directory root cannot write: the unit then fails and the reader stops trusting
the old record when it is older than `Runtime:FirewallStatusMaxAge` (**90 s**, three runs).

**Alerting and health.** A failed run starts `awid-firewall-verify-failed.service` (`OnFailure=`), which writes one **CRITICAL**
journal entry tagged `awid-firewall-ALERT` (alert on that identifier and priority); the script logs each failed check at `err` and the
summary at `crit`. While the Runtime Manager runs, `FirewallMonitor` logs `FIREWALL NOT VERIFIED` at critical on the change, repeats it
every 20 checks, and logs the recovery; `GET /health` on the Runtime socket answers **503** with the reason while the verdict is not good.
This makes the failure visible; it does not re-protect running tenants.

**Order of installation** (each step is separate and reversible; none restarts Docker, Caddy or PostgreSQL or reboots the VM):

```bash
# 1. the verifier, its timer and its alert unit
sudo install -m 0755 -o root -g root deploy-vm/awid-firewall-verify.sh /usr/local/sbin/awid-firewall-verify.sh
sudo install -m 0644 deploy-vm/awid-firewall-verify.service deploy-vm/awid-firewall-verify-failed.service deploy-vm/awid-firewall-verify.timer /etc/systemd/system/
# 2. the socket directories (least privilege: 2750; /run/awid-runtime is new)
sudo install -m 0644 deploy-vm/awid-deploy.tmpfiles.conf /etc/tmpfiles.d/awid-deploy.conf
sudo systemd-tmpfiles --create /etc/tmpfiles.d/awid-deploy.conf
# 3. the Runtime Manager's environment file: pins the SHA-256 of the INSTALLED rule files (the M0 values in the example)
sudo install -m 0640 -o root -g root deploy-vm/runtime.env.example /etc/awid/runtime.env
sudo systemctl daemon-reload && sudo systemctl enable --now awid-firewall-verify.timer
```

`awid-runtime.service` reads `/etc/awid/runtime.env` through a **required** `EnvironmentFile=` (no leading `-`): systemd reads it as
root before the service drops privileges, and without it the unit does not start. The names use ASP.NET's `__` section separator
(`Runtime__FirewallExpectedV4Sha256` = `Runtime:FirewallExpectedV4Sha256`); the repository tests parse the example with systemd's
syntax, bind it through the same configuration pipeline as `Program.cs`, and check that a status bound to those hashes verifies and any
other does not — they do **not** run systemd.

**Socket permissions.** `/run/caddy` and `/run/awid-runtime` are `2750`: the group may enter and connect but not create, delete or
replace files; others have no access. The Runtime Manager sets its socket to `0660` in-process and **refuses to start** when the
directory is not `2750`-shaped (others have access, the group can write, the setgid bit is missing) or the mode cannot be set. The Deploy
API's container must bind-mount the **directory** `/run/awid-runtime`, not the socket file: the Runtime Manager deletes and recreates the
socket at every start, so a bind-mounted file would go stale.

Verify: `sudo systemctl start awid-firewall-verify.service` prints `OK: ...`; `cat /run/awid-firewall/status.json` shows
`"ok": true`, a recent `generatedAt` and `"failures": []`; `stat -c '%a %U:%G' /run/awid-runtime /run/caddy` shows `2750` and the
owners above; stop the timer and wait 100 seconds: the verifier unit's last status stays good but the Runtime Manager must then report
the firewall as not verified (stale, `/health` 503). `awid-runtime.service` is not started in M1; its unit is only updated.


### What `runtime.env` and the Deploy API configuration must now contain (Stage 1.2)

`deploy-vm/runtime.env.example` carries only what is not a decision: the two M0 hashes and a registry placeholder that is **deliberately invalid** (upper case), so that installing the
file unchanged makes the Runtime Manager refuse to start rather than pull from an unintended registry. Everything below is the operator's to set; none of it has a repository default.

| Setting | Where | Meaning |
|---------|-------|---------|
| `Runtime__AcrHostname` | `/etc/awid/runtime.env` | the only registry a tenant image may come from (section 9); required |
| `Deploy__AcrHostname` | the Deploy API's configuration | the same value; the Deploy API refuses to start without it and rejects other images with a 400 before any record exists |
| `Runtime__QuotaTestImage` | `/etc/awid/runtime.env` | the digest-pinned BusyBox image for the quota check, pre-pulled (section 11); required |
| `Runtime__Capacity__MaxTenants`, `MaxTotalMemoryMb`, `MaxTotalCpuCores`, `MaxTotalDiskMb`, `MaxImageSizeMb`, `MaxTotalImageStorageMb` | `/etc/awid/runtime.env` | the VM's global capacity: the number of deployments and the **sum** of their memory, CPU and disk limits. **All six are required** (the last two bound the image layers, which are outside every container quota): in the default `Enforced` mode the Runtime Manager admits no tenant until they are set |
| `Runtime__CapacityMode=TestingUnlimited` | `/etc/awid/runtime.env` | isolated testing only: unset limits are not enforced and a warning is logged; limits that are set are still enforced. Never in production |
| `/etc/awid/acr-credential` | root-owned file (section 9) | the registry login, loaded by systemd |

Choosing the capacity numbers is a decision about this VM, not a default: start from what the VM really has (the "Capacity Budget" table below is an estimate, not a setting), leave room for
the infrastructure and for bursts, and remember that the sums are of **limits**, not of use. A stopped container still reserves its limits until it is deleted. Until you decide, `Enforced`
mode refuses every deployment, which is the intended failure.

The timing values need no configuration (all are options with these defaults): a `starting` deployment that the Runtime Manager does not know is left alone for 10 minutes
(`Deploy:StartGrace`); a start request may take 5 minutes (`Deploy:RuntimeStartTimeout`), other Runtime Manager requests 60 s; an unconfirmed deletion is retried every 30 s with
exponential back-off up to 5 minutes; the Runtime Manager's start-up budget is 120 s and the unit's `TimeoutStartSec` is 180 s.

**What an operator sees.** `DELETE` answers 202 (`deleting`) while the Runtime Manager has not confirmed; the row stays `deleting` and the retry loop keeps asking (journal: `Runtime Manager did
not confirm the deletion of <id>`), and logs `Deletion of <id> confirmed by the Runtime Manager` when it is done. A start refused because an image declares `VOLUME`, is in another namespace
or has the wrong digest is a 4xx with the reason; a pull the registry rejects is a 502; the VM at capacity or without configured capacity is a 503.

---

## Capacity Budget (B2ms)

| Component | Reserved memory |
|-----------|----------------|
| OS + kernel | 512 MB |
| Caddy | 128 MB |
| Deploy API (M3) | 256 MB |
| Runtime Manager (M2) | 128 MB |
| PostgreSQL | 256 MB |
| Docker Engine | 128 MB |
| **Total infrastructure** | **~1.4 GB** |
| **Available for containers** | **~6.6 GB** |

**Practical limit:** 8–10 deployments on B2ms (burstable CPU is the binding constraint).  
**Upgrade:** Resize to B4ms (4 vCPU, 16 GB) when approaching 10 deployments.

---

## Post-Provisioning Checklist

- [ ] VM reachable on port 443
- [ ] Wildcard TLS working (`curl https://test.awid.tech`)
- [ ] PostgreSQL running on `infra-net`, not externally accessible
- [ ] All DOCKER-USER firewall rules verified and persisted (section 7 checks (a)-(k): boot order preload → docker → firewall, re-applied after `systemctl restart docker` and after a `kill -9` crash, idempotent with no other chain changed, no leak during repeated reloads)
- [ ] Container DNS works with the firewall loaded
- [ ] Caddy → Deploy API / PostgreSQL work; tenant bridge cannot reach `awid-infra`; inbound 80/443 reach Caddy
- [ ] `/run/caddy/admin.sock` is `root:awid-runtime` `0660`; unreachable by the Deploy API user, from containers and over TCP
- [ ] `docker network ls` / `docker network inspect` show `infra-net` = `172.30.0.0/24` on bridge `awid-infra`; no overlap with the VNet
- [ ] XFS pquota enforced on container writes
- [ ] ACR Basic provisioned; the pull-only login is in the root-owned `/etc/awid/acr-credential` (created on the VM, never in the repository); `Runtime__AcrHostname` and `Deploy__AcrHostname` are the same registry
- [ ] The digest-pinned official BusyBox image is pulled and `Runtime__QuotaTestImage` names it
- [ ] The capacity limits (`Runtime__Capacity__*`) are decided and set (default `Enforced` mode admits nobody without them); `Runtime__CapacityMode=TestingUnlimited` is NOT set in production
- [ ] `docker.service` runs with `containerd-snapshotter` off and `docker0` on 172.17.0.0/16 (`bip`), the VNet does not overlap it (checked on the VM, not in the repository)
- [ ] DNS resolving `*.awid.tech` to the Deploy VM
- [ ] Data Protection PFX backed up (encrypted backup archive)
- [ ] `awid-runtime.service` unit installed (pending M2 binary)
