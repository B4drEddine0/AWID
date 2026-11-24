#!/usr/bin/env bash
# Real Docker 29 / iptables-nft packet-flow tests of the proposed Tunnel VM DOCKER-USER policy.
# Runs INSIDE the disposable systemd+Docker container started by run-tests.sh (see lib.sh guard).
#   1. chain order and packet flow   2. Gateway-only allowlist   3. established flow is cut for non-Gateway
#   4. source-address forgery (with and without NET_RAW)   5. idempotent reload, Gateway recreate
set -u
# shellcheck source=lib.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
guard

RULES="${REPO}/deploy/imds-isolation/firewall/docker-user.v4.rules"
cleanup() {
  docker rm -f gw cad oth dflt nocap bk forger forger2 > /dev/null 2>&1
  docker network rm edge backend > /dev/null 2>&1
  stop_fake_azure
}
trap cleanup EXIT

say "== setup: real networks as in deploy/docker-compose.yml (edge 172.30.0.0/24 normal bridge, backend internal)"
systemctl is-active docker > /dev/null || refuse "docker is not running"
docker image inspect "$IMG" > /dev/null 2>&1 || docker pull -q "$IMG" > /dev/null
docker network create --subnet 172.30.0.0/24 edge > /dev/null
docker network create --internal backend > /dev/null
start_fake_azure
run() { docker run -d --name "$@" "$IMG" sleep 3600 > /dev/null; }
docker run -d --name gw --network edge --ip "$GW_IP" "$IMG" sleep 3600 > /dev/null; docker network connect backend gw
run cad --network edge
run oth --network edge
run dflt                                   # default bridge docker0 (172.17.0.0/16)
run nocap --network edge --cap-drop NET_RAW
run bk --network backend                   # backend only, like PostgreSQL
iptables -F DOCKER-USER                    # a fresh Docker has an empty chain; make sure of it
BR_EDGE="br-$(docker network inspect edge -f '{{printf "%.12s" .Id}}')"
say "   edge bridge: ${BR_EDGE}; gateway $(docker inspect gw -f '{{(index .NetworkSettings.Networks "edge").IPAddress}}')"

say "== 1. Docker 29 chain order and packet flow (no rules yet: today's state on the VM)"
FWD="$(iptables -S FORWARD)"
printf '%s\n' "$FWD" | sed 's/^/   /'
n_user=$(printf '%s\n' "$FWD" | grep -n -- '-j DOCKER-USER$' | head -1 | cut -d: -f1)
n_dock=$(printf '%s\n' "$FWD" | grep -n -- '-j DOCKER-FORWARD$' | head -1 | cut -d: -f1)
if [ -n "$n_user" ] && [ -n "$n_dock" ] && [ "$n_user" -lt "$n_dock" ]; then pass "FORWARD reaches DOCKER-USER before DOCKER-FORWARD (Docker's own accept/isolation chain)"; else fail "FORWARD order: DOCKER-USER=${n_user:-none} DOCKER-FORWARD=${n_dock:-none}"; fi
for c in gw cad oth dflt nocap; do expect_reach "baseline $c -> IMDS" "$c" "$IMDS" 80; done
expect_blocked "baseline backend-only container -> IMDS (internal network)" bk "$IMDS" 80

say "== 2. load the proposed rules with the shipped installer path (check, then restore --noflush)"
bash "${REPO}/deploy/imds-isolation/tunnel-firewall.sh" check > /dev/null && pass "iptables-restore --test accepts both files"
bash "${REPO}/deploy/imds-isolation/tunnel-firewall.sh" apply > /dev/null && pass "apply loads and verifies the chain (rule counts match the files)"
iptables -S DOCKER-USER | sed 's/^/   /'
expect_reach   "gateway -> IMDS:80" gw "$IMDS" 80
for c in cad oth dflt nocap bk; do expect_blocked "$c -> IMDS:80" "$c" "$IMDS" 80; done
expect_blocked "gateway -> IMDS:443 (only TCP 80 is allowed)" gw "$IMDS" 443
expect_blocked "gateway -> Wire Server:80" gw "$WIRE" 80
for c in gw cad oth; do expect_blocked "$c -> Wire Server:80" "$c" "$WIRE" 80; done
for c in gw cad oth dflt; do
  if probe "$c" "$WIRE" 53 udp | grep -q DNS-OK; then pass "$c -> Wire Server UDP 53 (DNS) still works"; else fail "$c -> Wire Server UDP 53 blocked"; fi
  if probe "$c" "$WIRE" 53 tcp | grep -q OK; then pass "$c -> Wire Server TCP 53 (DNS) still works"; else fail "$c -> Wire Server TCP 53 blocked"; fi
done
for c in gw cad oth dflt; do expect_reach "$c -> other off-host address (general egress unaffected)" "$c" 10.9.0.2 8080; done
[ "$(du_pkts 1)" -gt 0 ] && pass "counter of rule 1 (Gateway allow) is non-zero: the packets took the intended path" || fail "rule 1 counter is zero"
[ "$(du_pkts 2)" -gt 0 ] && pass "counter of rule 2 (IMDS drop) is non-zero" || fail "rule 2 counter is zero"
# Docker's own published-port path must be untouched: DNAT'd inbound traffic is addressed to a container, not to link-local.
docker rm -f cad > /dev/null; docker run -d --name cad --network edge -p 18080:8080 "$IMG" python3 -m http.server 8080 > /dev/null; sleep 2
if python3 -c "import urllib.request;urllib.request.urlopen('http://127.0.0.1:18080',timeout=4)" 2> /dev/null; then pass "published port (Caddy's 80/443 path) still works with the rules loaded"; else fail "published port broken"; fi

say "== 3. an established flow of a NON-Gateway container is cut when the rules are loaded (stale conntrack)"
bash "${REPO}/deploy/imds-isolation/tunnel-firewall.sh" apply > /dev/null   # known-good state
iptables -F DOCKER-USER
cat > /tmp/flow.py << 'PY'
import socket, sys, time
log = open("/tmp/flow.log", "w", buffering=1)
s = socket.create_connection(("169.254.169.254", 80), timeout=3)
end = time.time() + 40
while time.time() < end:
    try:
        s.settimeout(1); s.sendall(b"ping\n"); r = s.recv(64)
        log.write("%.2f %s\n" % (time.time(), "ok" if r else "fail"))
    except Exception:
        log.write("%.2f fail\n" % time.time())
    time.sleep(0.4)
PY
for c in gw cad; do docker cp /tmp/flow.py "$c":/tmp/flow.py; docker exec -d "$c" python3 /tmp/flow.py; done
sleep 3
for c in gw cad; do [ "$(docker exec "$c" tail -1 /tmp/flow.log | awk '{print $2}')" = ok ] && pass "$c flow established before the rules (ok)" || fail "$c flow not established"; done
bash "${REPO}/deploy/imds-isolation/tunnel-firewall.sh" apply > /dev/null
sleep 9
[ "$(docker exec cad tail -3 /tmp/flow.log | grep -c fail)" -eq 3 ] && pass "caddy-like container: the already-established flow is cut on the next packets" || fail "caddy flow survived: $(docker exec cad tail -3 /tmp/flow.log | tr '\n' ' ')"
[ "$(docker exec gw tail -3 /tmp/flow.log | grep -c ok)" -eq 3 ] && pass "gateway: its established flow continues undisturbed" || fail "gateway flow disturbed: $(docker exec gw tail -3 /tmp/flow.log | tr '\n' ' ')"

say "== 4. source-address forgery: can a container pass itself off as the Gateway?"
docker rm -f cad > /dev/null; run cad --network edge
cat > /tmp/forge.py << 'PY'
import socket, struct, sys
def csum(b):
    if len(b) % 2: b += b"\0"
    s = sum(struct.unpack("!%dH" % (len(b) // 2), b)); s = (s >> 16) + (s & 0xffff); s += s >> 16
    return ~s & 0xffff
src, dst, n = sys.argv[1], sys.argv[2], int(sys.argv[3])
try:
    s = socket.socket(socket.AF_INET, socket.SOCK_RAW, socket.IPPROTO_RAW)
except PermissionError:
    print("EPERM"); sys.exit(3)
sa, da = socket.inet_aton(src), socket.inet_aton(dst)
for i in range(n):
    tcp = struct.pack("!HHLLBBHHH", 40000 + i, 80, 1000 + i, 0, 5 << 4, 2, 8192, 0, 0)
    ck = csum(sa + da + struct.pack("!BBH", 0, 6, len(tcp)) + tcp)
    tcp = tcp[:16] + struct.pack("!H", ck) + tcp[18:]
    ip = struct.pack("!BBHHHBBH4s4s", 0x45, 0, 20 + len(tcp), 5000 + i, 0, 64, 6, 0, sa, da)
    ip = ip[:10] + struct.pack("!H", csum(ip)) + ip[12:]
    s.sendto(ip + tcp, (dst, 0))
print("SENT")
PY
for c in cad nocap dflt; do docker cp /tmp/forge.py "$c":/tmp/forge.py; done
b1=$(du_pkts 1)
out=$(docker exec cad python3 /tmp/forge.py "$GW_IP" "$IMDS" 5); sleep 1; a1=$(du_pkts 1)
say "   default caps (NET_RAW) on the edge bridge: ${out}; rule-1 counter ${b1} -> ${a1}"
if [ "$a1" -gt "$b1" ]; then info "FORGERY WORKS: a container with NET_RAW on the same bridge passes the Gateway-source rule (hence cap_drop NET_RAW for Caddy)"; else info "forged packets did NOT reach rule 1 (Docker/kernel blocked them): source-IP rule is stronger than assumed"; fi
b1=$(du_pkts 1)
out=$(docker exec dflt python3 /tmp/forge.py "$GW_IP" "$IMDS" 5); sleep 1; a1=$(du_pkts 1)
say "   default caps on ANOTHER bridge (docker0): ${out}; rule-1 counter ${b1} -> ${a1}"
if [ "$a1" -gt "$b1" ]; then info "forgery from another bridge also passes (the allow rule matches the source address only, not the input interface)"; else info "forgery from another bridge was stopped before DOCKER-USER (reverse-path filtering?); rp_filter: all=$(sysctl -n net.ipv4.conf.all.rp_filter) default=$(sysctl -n net.ipv4.conf.default.rp_filter)"; fi
out=$(docker exec nocap python3 /tmp/forge.py "$GW_IP" "$IMDS" 5 2>&1 | tail -1)
[ "$out" = EPERM ] && pass "cap_drop NET_RAW: raw socket creation is refused (EPERM) - forgery is impossible" || fail "cap_drop NET_RAW did not stop raw sockets: ${out}"
# What a forged source address is FOR: replies go to the real Gateway's MAC unless the attacker also poisons ARP. Raw sockets allow that too.
cat > /tmp/arp.py << 'PY'
import socket, struct, sys
victim_ip, gw_bridge_ip, iface = sys.argv[1], sys.argv[2], sys.argv[3]
try:
    s = socket.socket(socket.AF_PACKET, socket.SOCK_RAW)
except PermissionError:
    print("EPERM"); sys.exit(3)
s.bind((iface, 0)); mac = s.getsockname()[4]
b = bytes([255]) * 6
# gratuitous ARP reply: "victim_ip is at my MAC", sent to the broadcast address so the bridge's host interface learns it
pkt = b + mac + struct.pack("!H", 0x0806) + struct.pack("!HHBBH", 1, 0x0800, 6, 4, 2) + mac + socket.inet_aton(victim_ip) + b + socket.inet_aton(gw_bridge_ip)
import time
for _ in range(3):
    s.send(pkt); time.sleep(1.5)     # the kernel ignores updates within neigh locktime (1 s) of the previous one
print("SENT " + ":".join("%02x" % x for x in mac))
PY
for c in cad nocap; do docker cp /tmp/arp.py "$c":/tmp/arp.py; done
docker rm -f gw > /dev/null 2>&1; docker run -d --name gw --network edge --ip "$GW_IP" "$IMG" sleep 3600 > /dev/null; docker network connect backend gw
docker exec gw python3 -c "import socket;socket.socket(socket.AF_INET,socket.SOCK_DGRAM).sendto(b'x',('172.30.0.1',9))"; sleep 2   # the host learns the Gateway's MAC
out=$(docker exec cad python3 /tmp/arp.py "$GW_IP" 172.30.0.1 eth0 2>&1 | tail -1); sleep 1
neigh=$(ip neigh show "$GW_IP" dev "$BR_EDGE" | awk '{print $3}')
cadmac=$(docker exec cad cat /sys/class/net/eth0/address)
say "   ARP poisoning by NET_RAW container: ${out}; host neighbour entry for the Gateway address -> ${neigh:-none} (attacker MAC ${cadmac})"
if [ "$neigh" = "$cadmac" ]; then info "ARP POISONING WORKS: with NET_RAW the host's replies for the Gateway's address can be redirected to the attacker (so a forged-source connection can complete)"; else info "ARP poisoning did not change the host's neighbour entry"; fi
out=$(docker exec nocap python3 /tmp/arp.py "$GW_IP" 172.30.0.1 eth0 2>&1 | tail -1)
[ "$out" = EPERM ] && pass "cap_drop NET_RAW: AF_PACKET (ARP forging) is refused (EPERM)" || fail "cap_drop NET_RAW did not stop AF_PACKET: ${out}"
# Ordinary application-level traffic cannot choose its source address (no NET_ADMIN): binding to the Gateway's address fails.
if docker exec cad python3 -c "import socket;s=socket.socket();s.bind(('172.30.0.10',0))" 2> /dev/null; then fail "a container could bind the Gateway's address"; else pass "binding the Gateway's source address from another container fails (needs the address or NET_ADMIN)"; fi

say "== 5. idempotent reload, Gateway recreated at its static address"
for _ in 1 2 3; do bash "${REPO}/deploy/imds-isolation/tunnel-firewall.sh" apply > /dev/null; done
want=$(grep -c '^-A DOCKER-USER ' "$RULES"); got=$(iptables-save -t filter | grep -c '^-A DOCKER-USER ')
[ "$want" = "$got" ] && pass "${got} rules after 4 loads (no accumulation)" || fail "rule count ${got}, expected ${want}"
docker rm -f gw > /dev/null; docker run -d --name gw --network edge --ip "$GW_IP" "$IMG" sleep 3600 > /dev/null
expect_reach "recreated gateway (same static address, new veth) -> IMDS" gw "$IMDS" 80
docker rm -f gw > /dev/null; docker run -d --name oth2 --network edge "$IMG" sleep 3600 > /dev/null
ip2=$(docker inspect oth2 -f '{{(index .NetworkSettings.Networks "edge").IPAddress}}')
info "with the Gateway stopped, a new dynamic container on edge received ${ip2} (not ${GW_IP})"
expect_blocked "a container that took the Gateway's place on a different address" oth2 "$IMDS" 80
docker rm -f oth2 > /dev/null

summary
