#!/usr/bin/env bash
# The proposed Tunnel VM DOCKER-USER policy with ufw ACTIVE, as on the Tunnel VM of the 2026-12-10 subscription:
#   ufw active; default deny (incoming), allow (outgoing), deny (routed); 22, 80, 443/tcp allowed in; FORWARD policy DROP.
# Runs INSIDE the disposable systemd+Docker container started by run-tests.sh (see lib.sh guard).
#   1. ufw + Docker chain order before the rules   2. install with ufw active   3. ufw reload / disable+enable
#   4. Docker restart and a full ufw+Docker "boot" order   5. Docker's own forwarding still works under "deny (routed)"
set -u
# shellcheck source=lib.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
guard

SRC="${REPO}/deploy/imds-isolation"
cleanup() {
  docker rm -f gw cad bk web > /dev/null 2>&1
  docker network rm edge backend > /dev/null 2>&1
  stop_fake_azure
  ufw --force disable > /dev/null 2>&1
  systemctl disable --now awid-tunnel-firewall.service awid-tunnel-firewall-preload.service > /dev/null 2>&1
  rm -rf /etc/awid-tunnel /etc/systemd/system/awid-tunnel-firewall*.service /etc/systemd/system/docker.service.d/awid-tunnel-firewall.conf
  systemctl daemon-reload
}
trap cleanup EXIT
command -v ufw > /dev/null || refuse "ufw is not installed in the test VM (rebuild the image: docker rmi awid-imds-vm:docker-<version>)"

# FORWARD must reach DOCKER-USER before Docker's accept chain and before every ufw chain: otherwise ufw or Docker decides first.
order_ok() {
  local fwd n_user n_dock n_ufw
  fwd="$(iptables -S FORWARD)"
  n_user=$(printf '%s\n' "$fwd" | grep -n -- '-j DOCKER-USER$' | head -1 | cut -d: -f1)
  n_dock=$(printf '%s\n' "$fwd" | grep -n -- '-j DOCKER-FORWARD$' | head -1 | cut -d: -f1)
  n_ufw=$(printf '%s\n' "$fwd" | grep -n -- '-j ufw-' | head -1 | cut -d: -f1)
  [ -n "$n_user" ] && [ -n "$n_dock" ] && [ -n "$n_ufw" ] && [ "$n_user" -lt "$n_dock" ] && [ "$n_user" -lt "$n_ufw" ]
}
check_policy() { # $1 = label
  if order_ok; then pass "$1: FORWARD reaches DOCKER-USER first (before DOCKER-FORWARD and the ufw chains)"; else fail "$1: FORWARD order"; iptables -S FORWARD | sed 's/^/   /'; fi
  expect_reach   "$1: gateway -> IMDS:80" gw "$IMDS" 80
  expect_blocked "$1: caddy-like container -> IMDS:80" cad "$IMDS" 80
  expect_blocked "$1: caddy-like container -> other link-local" cad 169.254.1.1 80
  if probe cad "$WIRE" 53 udp | grep -q DNS-OK; then pass "$1: caddy-like container -> Wire Server DNS still works"; else fail "$1: DNS to the Wire Server blocked"; fi
  expect_reach   "$1: gateway general egress (Azure Resource Manager stand-in)" gw 10.9.0.2 8080
  expect_reach   "$1: caddy-like container general egress (ACME, Cloudflare stand-in)" cad 10.9.0.2 8080
  expect_blocked "$1: backend-only container (PostgreSQL) -> IMDS" bk "$IMDS" 80
}
wait_containers() { wait_for '[ "$(docker inspect -f "{{.State.Running}}" gw cad bk | sort -u)" = true ]' 40; }
# Docker and ufw stopped, every table empty: the netfilter state of a freshly booted kernel (also clears what earlier runs left).
empty_tables() {
  systemctl stop docker docker.socket awid-tunnel-firewall.service awid-tunnel-firewall-preload.service > /dev/null 2>&1
  ufw --force disable > /dev/null 2>&1
  for t in filter nat mangle raw; do iptables -t "$t" -F; iptables -t "$t" -X; done
  iptables -P FORWARD ACCEPT
}

say "== setup: ufw as on the live Tunnel VM, then the compose networks"
docker image inspect "$IMG" > /dev/null 2>&1 || docker pull -q "$IMG" > /dev/null || refuse "cannot get $IMG"
empty_tables
ufw --force reset > /dev/null
ufw default deny incoming > /dev/null; ufw default allow outgoing > /dev/null; ufw default deny routed > /dev/null
for p in 22 80 443; do ufw allow "${p}/tcp" > /dev/null; done
ufw --force enable > /dev/null && pass "ufw enabled: $(ufw status verbose | grep '^Default' | sed 's/^Default: //')"
systemctl start docker && wait_for 'docker info' 40      # on the VM Docker starts after ufw at boot
docker network create --subnet 172.30.0.0/24 edge > /dev/null
docker network create --internal backend > /dev/null
start_fake_azure
docker run -d --restart unless-stopped --name gw --network edge --ip "$GW_IP" "$IMG" sleep infinity > /dev/null; docker network connect backend gw
docker run -d --restart unless-stopped --name cad --network edge --cap-drop NET_RAW "$IMG" sleep infinity > /dev/null
docker run -d --restart unless-stopped --name bk --network backend "$IMG" sleep infinity > /dev/null
docker run -d --restart unless-stopped --name web --network edge -p 18443:8443 "$IMG" python3 -m http.server 8443 > /dev/null
iptables -F DOCKER-USER

say "== 1. before the rules (today's live state): with ufw active, every edge container still reaches IMDS"
if order_ok; then pass "FORWARD order with ufw active: DOCKER-USER first"; else fail "FORWARD order with ufw active"; fi
iptables -S FORWARD | sed 's/^/   /'
expect_reach "today: gateway -> IMDS" gw "$IMDS" 80
expect_reach "today: caddy-like container -> IMDS (the exposure the rules close)" cad "$IMDS" 80

say "== 2. tunnel-firewall.sh install with ufw active (no Docker restart, no container recreated)"
ids_before="$(docker ps -q --no-trunc | sort | tr '\n' ' ')"
bash "${SRC}/tunnel-firewall.sh" install > /tmp/ufw-install.log 2>&1 && pass "install succeeded" || { fail "install failed"; cat /tmp/ufw-install.log; }
[ "$(docker ps -q --no-trunc | sort | tr '\n' ' ')" = "$ids_before" ] && pass "no container was restarted or recreated by the install" || fail "containers changed during install"
check_policy "after install"

say "== 3. ufw reload, and ufw disable + enable"
ufw reload > /dev/null; check_policy "after ufw reload"
ufw --force disable > /dev/null; ufw --force enable > /dev/null; check_policy "after ufw disable+enable"
ufw allow 8443/tcp > /dev/null; ufw delete allow 8443/tcp > /dev/null; check_policy "after adding and deleting a ufw rule"

say "== 4. Docker restart, and a ufw+Docker boot order (ufw first, then the preload unit, Docker, the after-Docker unit)"
systemctl restart docker && wait_for 'docker info' 40 && wait_containers
wait_for 'systemctl is-active awid-tunnel-firewall.service' 20
check_policy "after systemctl restart docker"
empty_tables
ufw --force enable > /dev/null                                                # ufw.service starts before Docker at boot
systemctl start awid-tunnel-firewall-preload.service                           # Before=docker.service
[ "$(iptables-save -t filter | grep -c '^-A DOCKER-USER ')" -eq "$(grep -c '^-A DOCKER-USER ' "${SRC}/firewall/docker-user.v4.rules")" ] \
  && pass "boot: the preload unit fills DOCKER-USER before Docker starts, with ufw active" || fail "boot: preload did not fill DOCKER-USER"
systemctl start docker && wait_for 'docker info' 40 && wait_containers
wait_for 'systemctl is-active awid-tunnel-firewall.service' 20
check_policy "after the emulated boot"

say "== 5. Docker's own forwarding under ufw 'deny (routed)'"
HOST_IP=10.9.0.1                                 # a host address off-host traffic arrives on (the fake Azure side)
if ip netns exec imds python3 -c "import urllib.request,sys;urllib.request.urlopen('http://${HOST_IP}:18443',timeout=4)" 2> /dev/null; then
  pass "a published port (Caddy's 80/443 path) is reachable from off-host with ufw active and the rules loaded"
else
  ip route show | sed 's/^/   /'; fail "published port not reachable from off-host (${HOST_IP}:18443)"
fi
summary
