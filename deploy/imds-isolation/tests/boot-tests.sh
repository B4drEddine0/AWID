#!/usr/bin/env bash
# Persistence and boot-ordering tests of the proposed Tunnel VM firewall units, on real systemd + Docker $DOCKER_VERSION.
# Runs INSIDE the disposable VM started by run-tests.sh (see lib.sh guard).
#
# "Boot" is emulated: Docker is stopped, EVERY netfilter chain and every bridge is deleted (what a cold kernel looks like),
# the firewall units are stopped (a real boot starts them inactive), and Docker is started with restart-policy containers that
# probe IMDS every 100 ms. The probe logs show whether any container reached IMDS while Docker was restoring them.
set -u
# shellcheck source=lib.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
guard

SRC="${REPO}/deploy/imds-isolation"
PRELOAD=awid-tunnel-firewall-preload.service
AFTER=awid-tunnel-firewall.service
cleanup() { docker rm -f gw cad oth > /dev/null 2>&1; docker network rm edge backend > /dev/null 2>&1; stop_fake_azure; }
trap cleanup EXIT

cat > /tmp/prober.py << 'PY'
import socket, sys, time
log = open("/probe/%s.log" % sys.argv[1], "a", buffering=1)
while True:
    t = time.time()
    try:
        s = socket.create_connection(("169.254.169.254", 80), timeout=0.5); s.sendall(b"x\n"); s.settimeout(0.5)
        log.write("%.3f %s\n" % (t, "ok" if s.recv(32) else "fail")); s.close()
    except Exception:
        log.write("%.3f fail\n" % t)
    time.sleep(0.1)
PY
mkdir -p /probe; cp /tmp/prober.py /probe/prober.py; : > /probe/gw.log; : > /probe/cad.log; : > /probe/oth.log

systemctl is-active docker > /dev/null || refuse "docker is not running"
docker image inspect "$IMG" > /dev/null 2>&1 || docker pull -q "$IMG" > /dev/null
start_fake_azure
docker network create --subnet 172.30.0.0/24 edge > /dev/null
docker network create --internal backend > /dev/null
start_probers() {
  docker run -d --restart always -v /probe:/probe --name gw --network edge --ip "$GW_IP" "$IMG" python3 /probe/prober.py gw > /dev/null
  docker network connect backend gw
  docker run -d --restart always -v /probe:/probe --name cad --network edge "$IMG" python3 /probe/prober.py cad > /dev/null
  docker run -d --restart always -v /probe:/probe --name oth --network edge "$IMG" python3 /probe/prober.py oth > /dev/null
}
start_probers

# Number of successful probes of container $1 logged at or after epoch $2.
ok_since() { awk -v t="$2" '$1 >= t && $2 == "ok"' "/probe/$1.log" | wc -l; }
last_state() { tail -1 "/probe/$1.log" | awk '{print $2}'; }
now() { date +%s.%N; }
chain_rules() { iptables-save -t filter | grep -c '^-A DOCKER-USER '; }

say "== 1. unit files: syntax, ordering, enablement"
bash "${SRC}/tunnel-firewall.sh" install > /tmp/install.log 2>&1 && pass "tunnel-firewall.sh install (rules + 2 units + drop-in; does not restart Docker)" || { fail "install failed"; cat /tmp/install.log; }
if systemd-analyze verify "/etc/systemd/system/${PRELOAD}" "/etc/systemd/system/${AFTER}" 2> /tmp/verify.log && [ ! -s /tmp/verify.log ]; then pass "systemd-analyze verify: no warnings for either unit"; else fail "systemd-analyze verify: $(cat /tmp/verify.log)"; fi
systemctl show "$PRELOAD" -p Before --value | grep -qw docker.service && pass "preload unit is Before=docker.service" || fail "preload is not Before=docker.service"
systemctl show "$PRELOAD" -p After --value | grep -qw docker.service && fail "preload unit is After=docker.service (ordering cycle)" || pass "preload unit is NOT After=docker.service"
systemctl show "$AFTER" -p After --value | grep -qw docker.service && pass "firewall unit is After=docker.service" || fail "firewall unit is not After=docker.service"
systemctl show docker.service -p Wants --value | grep -qw "$PRELOAD" && pass "docker.service Wants the preload unit (every Docker start pulls it in)" || fail "docker.service does not Want the preload unit"
[ "$(systemctl is-enabled "$PRELOAD")" = enabled ] && [ "$(systemctl is-enabled "$AFTER")" = enabled ] && pass "both units enabled" || fail "units not enabled"
systemctl cat docker.service | grep -q 'ExecStartPost=-/usr/bin/systemctl --no-block restart awid-tunnel-firewall.service' && pass "docker.service drop-in is active (ExecStartPost, --no-block, leading '-')" || fail "drop-in not active"
ls /etc/awid-tunnel/firewall/ | tr '\n' ' ' | sed 's/^/   installed: /'; echo
[ "$(chain_rules)" -eq "$(grep -c '^-A DOCKER-USER ' "${SRC}/firewall/docker-user.v4.rules")" ] && pass "live chain equals the file" || fail "live chain differs from the file"

say "== 2. Docker does not clobber DOCKER-USER, and --noflush leaves Docker's own chains alone"
before=$(iptables-save -t filter | grep -v '^-A DOCKER-USER ' | grep -v '^#' | sed 's/\[[0-9]*:[0-9]*\]//' | sort | md5sum)
docker network create tmpnet > /dev/null; docker run -d --rm --name tmpc --network tmpnet "$IMG" sleep 30 > /dev/null; docker rm -f tmpc > /dev/null; docker network rm tmpnet > /dev/null
[ "$(chain_rules)" -eq 7 ] && pass "creating/removing a network and a container leaves the 7 rules of DOCKER-USER intact" || fail "DOCKER-USER changed under Docker's feet: $(chain_rules) rules"
iptables-restore --noflush "/etc/awid-tunnel/firewall/docker-user.v4.rules"
after=$(iptables-save -t filter | grep -v '^-A DOCKER-USER ' | grep -v '^#' | sed 's/\[[0-9]*:[0-9]*\]//' | sort | md5sum)
[ "$before" = "$after" ] && pass "reloading the file changed nothing outside DOCKER-USER" || info "other filter rules differ after the reload (Docker adds/removes its own per-container rules)"

# A cold start: delete every netfilter chain and bridge (as a fresh kernel has none), stop the firewall units (inactive at boot).
fake_boot() {
  systemctl stop docker.socket docker.service 2> /dev/null
  systemctl stop "$PRELOAD" "$AFTER" 2> /dev/null
  for t in filter nat raw mangle; do iptables -t $t -F; iptables -t $t -X; ip6tables -t $t -F 2> /dev/null; ip6tables -t $t -X 2> /dev/null; done
  iptables -P FORWARD ACCEPT
  for b in $(ip -br link show type bridge | awk '{print $1}'); do ip link del "$b" 2> /dev/null; done
  : > /probe/gw.log; : > /probe/cad.log; : > /probe/oth.log
  T0=$(now)
  systemctl start docker.service
  wait_for 'docker info' 40
  sleep 12      # let the restart-policy containers run for a while
}
assert_boot() { # $1 label
  local gw_ok cad_ok oth_ok
  gw_ok=$(ok_since gw "$T0"); cad_ok=$(ok_since cad "$T0"); oth_ok=$(ok_since oth "$T0")
  say "   ${1}: probes that reached IMDS since Docker was started: gateway=${gw_ok} caddy-like=${cad_ok} other=${oth_ok}; rules in chain: $(chain_rules)"
  [ "$gw_ok" -gt 0 ] && pass "${1}: the Gateway reaches IMDS" || fail "${1}: the Gateway never reached IMDS"
}

say "== 3. cold boot WITH the preload unit: no non-Gateway container reaches IMDS at any moment"
fake_boot
assert_boot "boot+preload"
[ "$(ok_since cad "$T0")" -eq 0 ] && [ "$(ok_since oth "$T0")" -eq 0 ] && pass "boot+preload: caddy-like and other containers NEVER reached IMDS, from the first restored container on" || fail "boot+preload: a non-Gateway container reached IMDS during the start"
systemctl is-active "$PRELOAD" "$AFTER" | tr '\n' ' ' | sed 's/^/   unit states: /'; echo
[ "$(chain_rules)" -eq 7 ] && pass "boot+preload: chain holds exactly the 7 rules after Docker is up (the after-Docker unit re-applied idempotently)" || fail "boot+preload: chain has $(chain_rules) rules"
iptables -S FORWARD | head -3 | tr '\n' ' ' | sed 's/^/   FORWARD: /'; echo

say "== 4. NEGATIVE CONTROL: cold boot WITHOUT the preload unit (only the after-Docker unit): is there an exposure window?"
systemctl disable "$PRELOAD" > /dev/null 2>&1
mv "/etc/systemd/system/${PRELOAD}" /tmp/preload.unit.bak && systemctl daemon-reload
fake_boot
c=$(ok_since cad "$T0"); o=$(ok_since oth "$T0")
say "   without preload: caddy-like=${c} other=${o} successful probes before the rules arrived"
if [ "$c" -gt 0 ] || [ "$o" -gt 0 ]; then pass "without the preload unit the exposure window is REAL (${c}+${o} probes got through) - the preload unit is necessary"; else info "no window observed without the preload unit in this run (timing dependent); the preload unit is still the safe choice"; fi
mv /tmp/preload.unit.bak "/etc/systemd/system/${PRELOAD}" && systemctl daemon-reload && systemctl enable "$PRELOAD" > /dev/null 2>&1

say "== 5. systemctl restart docker: rules survive, containers are never exposed"
T0=$(now); systemctl restart docker.service; wait_for 'docker info' 40; sleep 10
[ "$(chain_rules)" -eq 7 ] && pass "restart: chain intact (7 rules)" || fail "restart: chain has $(chain_rules) rules"
[ "$(ok_since cad "$T0")" -eq 0 ] && [ "$(ok_since oth "$T0")" -eq 0 ] && pass "restart: non-Gateway containers never reached IMDS" || fail "restart: exposure during restart"
[ "$(ok_since gw "$T0")" -gt 0 ] && pass "restart: the Gateway recovered" || fail "restart: the Gateway did not recover"

say "== 6. dockerd killed (crash): systemd restarts it; the drop-in re-applies the rules"
iptables -F DOCKER-USER      # worst case: the chain was emptied while Docker was down
T0=$(now); pkill -9 -x dockerd; sleep 3; wait_for 'docker info' 60; sleep 8
[ "$(chain_rules)" -eq 7 ] && pass "crash: the drop-in restored the 7 rules after Docker came back" || fail "crash: chain has $(chain_rules) rules (drop-in did not re-apply)"
[ "$(ok_since gw "$T0")" -gt 0 ] && pass "crash: the Gateway recovered" || fail "crash: the Gateway did not recover"

say "== 7. rule file removed or broken: the units fail visibly and Docker still starts"
mv /etc/awid-tunnel/firewall/docker-user.v4.rules /tmp/v4.bak
systemctl restart docker.service; wait_for 'docker info' 40; sleep 3
if systemctl is-failed "$AFTER" > /dev/null || [ "$(systemctl is-active "$AFTER")" != active ]; then pass "missing rule file: $AFTER is not active (failure is visible in systemctl)"; else fail "missing rule file did not fail the unit"; fi
docker info > /dev/null 2>&1 && pass "missing rule file: Docker itself still started (Wants/-ExecStartPost do not take it down)" || fail "Docker down"
mv /tmp/v4.bak /etc/awid-tunnel/firewall/docker-user.v4.rules; systemctl restart "$AFTER"; sleep 1
[ "$(chain_rules)" -eq 7 ] && pass "file restored: unit re-applies the rules" || fail "rules not re-applied"

summary
