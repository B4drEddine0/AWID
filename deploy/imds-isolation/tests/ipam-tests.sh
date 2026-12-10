#!/usr/bin/env bash
# Docker $DOCKER_VERSION IPAM behaviour relevant to the Gateway's static address 172.30.0.10, tested on a THROWAWAY network that mirrors
# deploy/docker-compose.yml (edge 172.30.0.0/24) inside the disposable VM. Nothing here touches a production network.
#   1. is a static address reserved while its container is stopped / removed?  (the "squatter" scenario)
#   2. does ipam.ip_range keep the dynamic pool away from .10, and is a static address outside the range accepted?
#   3. what does Docker Compose do when ip_range is added to a network that has running containers?
#   4. does adding cap_drop to ONE service leave the network and the other services alone?
set -u
# shellcheck source=lib.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
guard
cleanup() { docker rm -f $(docker ps -aq) > /dev/null 2>&1; for n in sq rng; do docker network rm "$n" > /dev/null 2>&1; done; (cd /tmp/ipam 2> /dev/null && docker compose -p ipamtest down -v > /dev/null 2>&1); stop_fake_azure; }
trap cleanup EXIT
systemctl is-active docker > /dev/null || refuse "docker is not running"
docker image inspect "$IMG" > /dev/null 2>&1 || docker pull -q "$IMG" > /dev/null
ipof() { docker inspect "$1" -f '{{(index .NetworkSettings.Networks "'"$2"'").IPAddress}}'; }
dyn() { local i; for i in $(seq 1 "$3"); do docker run -d --name "$1$i" --network "$2" "$IMG" sleep 600 > /dev/null; printf '%s ' "$(ipof "$1$i" "$2")"; done; echo; }

say "== 1. no ip_range (the production network today): is .10 protected while the Gateway is stopped?"
docker network create --subnet 172.30.0.0/24 sq > /dev/null
docker run -d --name caddy --network sq "$IMG" sleep 600 > /dev/null; say "   caddy (dynamic) -> $(ipof caddy sq)"
docker run -d --name gw --network sq --ip "$GW_IP" "$IMG" sleep 600 > /dev/null; say "   gateway (static) -> $(ipof gw sq)"
docker stop gw > /dev/null            # "docker compose stop gateway": stopped, not removed
say "   with the Gateway STOPPED (container kept), 10 more dynamic containers get:"; got=$(dyn d sq 10); say "   ${got}"
case " ${got} " in *" ${GW_IP} "*) info "a dynamic container TOOK ${GW_IP} while the Gateway was stopped (address is NOT reserved)"; taken=1 ;; *) info "no dynamic container took ${GW_IP}; Docker kept it free for the stopped Gateway"; taken=0 ;; esac
if docker start gw > /tmp/gwstart.log 2>&1; then [ "$taken" = 0 ] && pass "stopped Gateway restarted on ${GW_IP}" || fail "Gateway restarted although its address was taken?"; else
  [ "$taken" = 1 ] && pass "Gateway can no longer start ($(tr -d '\n' < /tmp/gwstart.log | cut -c1-110)): fails closed for the Gateway, but the squatter holds the allowed address" || fail "Gateway failed to start: $(cat /tmp/gwstart.log)"; fi
docker rm -f $(docker ps -aq) > /dev/null 2>&1
say "   same, but the Gateway container is REMOVED (compose down / recreate):"
docker run -d --name caddy --network sq "$IMG" sleep 600 > /dev/null
docker run -d --name gw --network sq --ip "$GW_IP" "$IMG" sleep 600 > /dev/null; docker rm -f gw > /dev/null
got=$(dyn e sq 10); say "   10 dynamic containers: ${got}"
case " ${got} " in *" ${GW_IP} "*) info "a dynamic container took ${GW_IP} while the Gateway container was removed" ;; *) info "none took ${GW_IP}" ;; esac
docker rm -f $(docker ps -aq) > /dev/null 2>&1; docker network rm sq > /dev/null

say "== 2. with ip_range 172.30.0.128/25 (dynamic pool only), static .10 outside the pool"
docker network create --subnet 172.30.0.0/24 --ip-range 172.30.0.128/25 rng > /dev/null
if docker run -d --name gw --network rng --ip "$GW_IP" "$IMG" sleep 600 > /tmp/gwrng.log 2>&1; then pass "a static address OUTSIDE ip_range but inside the subnet is accepted: $(ipof gw rng)"; else fail "static address outside ip_range rejected: $(cat /tmp/gwrng.log)"; fi
docker run -d --name caddy --network rng "$IMG" sleep 600 > /dev/null; say "   caddy (dynamic) -> $(ipof caddy rng)"
docker stop gw > /dev/null; got=$(dyn f rng 12); say "   12 dynamic containers with the Gateway stopped: ${got}"
case " ${got} " in *" ${GW_IP} "*) fail "ip_range did not keep dynamic containers off ${GW_IP}" ;; *) pass "no dynamic container ever receives ${GW_IP}: nothing can squat the Gateway's address" ;; esac
docker start gw > /dev/null 2>&1 && [ "$(ipof gw rng)" = "$GW_IP" ] && pass "stopped Gateway restarts on ${GW_IP}" || fail "Gateway did not restart on its address"
docker rm -f $(docker ps -aq) > /dev/null 2>&1; docker network rm rng > /dev/null

say "== 3./4. Docker Compose (v$(docker compose version --short)): a stack shaped like deploy/docker-compose.yml"
mkdir -p /tmp/ipam; cd /tmp/ipam || exit 2
cat > compose.yml << EOF
services:
  postgres:
    image: ${IMG}
    command: sleep 3600
    networks: [backend]
  gateway:
    image: ${IMG}
    command: sleep 3600
    networks:
      backend: {}
      edge: { ipv4_address: ${GW_IP} }
  caddy:
    image: ${IMG}
    command: sleep 3600
    networks: [edge]
networks:
  backend: { internal: true }
  edge:
    ipam:
      config: [{ subnet: 172.30.0.0/24 }]
EOF
docker compose -p ipamtest up -d > /dev/null 2>&1 && pass "compose up: the production-shaped stack starts (gateway at $(ipof ipamtest-gateway-1 ipamtest_edge))" || fail "compose up failed"
net0=$(docker network inspect ipamtest_edge -f '{{.Id}}'); gw0=$(docker inspect ipamtest-gateway-1 -f '{{.Id}}'); pg0=$(docker inspect ipamtest-postgres-1 -f '{{.Id}}'); cad0=$(docker inspect ipamtest-caddy-1 -f '{{.Id}}')

# 4. cap_drop on caddy only
python3 - << 'PY'
s = open("compose.yml").read()
s = s.replace("  caddy:\n    image: python:3.12-alpine\n    command: sleep 3600\n", "  caddy:\n    image: python:3.12-alpine\n    command: sleep 3600\n    cap_drop: [NET_RAW]\n")
open("compose.yml", "w").write(s)
PY
docker compose -p ipamtest up -d > /tmp/up4.log 2>&1
[ "$(docker network inspect ipamtest_edge -f '{{.Id}}')" = "$net0" ] && pass "adding cap_drop: the edge network is untouched (same id)" || fail "network was recreated by cap_drop"
[ "$(docker inspect ipamtest-gateway-1 -f '{{.Id}}')" = "$gw0" ] && [ "$(docker inspect ipamtest-postgres-1 -f '{{.Id}}')" = "$pg0" ] && pass "adding cap_drop to caddy: gateway and postgres containers are NOT recreated" || fail "other services were recreated: $(grep -E 'Recreate|Running' /tmp/up4.log | tr '\n' ' ')"
[ "$(docker inspect ipamtest-caddy-1 -f '{{.Id}}')" != "$cad0" ] && pass "caddy alone is recreated (new container id)" || fail "caddy was not recreated"
docker exec ipamtest-caddy-1 python3 -c "import socket;socket.socket(socket.AF_PACKET, socket.SOCK_RAW)" 2> /dev/null && fail "caddy still has NET_RAW" || pass "recreated caddy refuses AF_PACKET sockets (cap_drop took effect)"

# 3. ip_range added to a network that has running containers
python3 - << 'PY'
s = open("compose.yml").read()
s = s.replace("config: [{ subnet: 172.30.0.0/24 }]", "config: [{ subnet: 172.30.0.0/24, ip_range: 172.30.0.128/25 }]")
open("compose.yml", "w").write(s)
PY
docker compose -p ipamtest up -d > /tmp/up3.log 2>&1; rc=$?
say "   compose up after adding ip_range: exit ${rc}"; sed 's/^/   | /' /tmp/up3.log | tail -8
net1=$(docker network inspect ipamtest_edge -f '{{.Id}}' 2> /dev/null)
if [ "$net1" = "$net0" ]; then
  rng=$(docker network inspect ipamtest_edge -f '{{range .IPAM.Config}}{{.IPRange}}{{end}}')
  info "Compose did NOT recreate the network (same id); live ip_range is now '${rng:-none}' => the ip_range change is silently ignored for an existing network"
else
  info "Compose recreated the network (id changed): the containers were stopped/recreated with it"
fi
docker compose -p ipamtest down > /tmp/down.log 2>&1; docker compose -p ipamtest up -d > /tmp/up5.log 2>&1
rng=$(docker network inspect ipamtest_edge -f '{{range .IPAM.Config}}{{.IPRange}}{{end}}')
[ "$rng" = "172.30.0.128/25" ] && pass "after down + up the network has ip_range ${rng}" || fail "ip_range not applied after down+up: '${rng}'"
[ "$(ipof ipamtest-gateway-1 ipamtest_edge)" = "$GW_IP" ] && pass "gateway is back on ${GW_IP}" || fail "gateway address changed: $(ipof ipamtest-gateway-1 ipamtest_edge)"
say "   caddy now: $(ipof ipamtest-caddy-1 ipamtest_edge) (inside the dynamic pool)"

say "== 5. network RECREATED (new bridge name, new id): the address-based rules still apply"
start_fake_azure
bash "${REPO}/deploy/imds-isolation/tunnel-firewall.sh" apply > /dev/null
docker exec ipamtest-gateway-1 sh -c 'true'
expect_reach   "gateway after network recreate -> IMDS" ipamtest-gateway-1 "$IMDS" 80
expect_blocked "caddy after network recreate -> IMDS" ipamtest-caddy-1 "$IMDS" 80

summary
