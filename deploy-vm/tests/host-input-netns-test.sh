#!/usr/bin/env bash
# AWID M1 - REAL-TRAFFIC test of the host-input protection (deploy-vm/ufw/*.rules.awid) and of the firewall verifier.
#
# Builds a throw-away topology of Linux network namespaces INSIDE A DISPOSABLE LINUX CONTAINER and sends real TCP / ICMP traffic
# through a real iptables (nft backend) with a ufw-shaped INPUT chain, with and without the snippet:
#
#   awidtest-host   the "Deploy VM": bridges deploy-aaaa1111, deploy-bbbb2222 and awid-infra, a stand-in NIC "eth0", listeners
#   awidtest-ta/tb  tenant containers A and B on their own bridges     awidtest-ext  the internet
#   awidtest-caddy  Caddy on awid-infra, at its FIXED address 172.30.0.2     awidtest-infra  another infra container (PostgreSQL's address 172.30.0.3)
#
# SAFETY: every iptables / ip6tables command runs INSIDE awidtest-host (the 'hx' wrapper); nothing touches the namespace the script
# itself runs in. It refuses to run outside a container (override: AWID_ALLOW_NON_CONTAINER=1, for a disposable VM only), refuses
# the Deploy and Tunnel VM host names, needs root and CAP_SYS_ADMIN (docker run --privileged), installs no package (the caller
# installs iptables iproute2 socat iputils-ping), and removes every namespace it created on exit.
#
# Usage:  host-input-netns-test.sh [--repo DIR]      (DIR contains deploy-vm/; default: two levels up from this script)
# Exit:   0 all checks passed (SKIPs are listed), 1 a check failed, 2 cannot run here.
set -u
export LC_ALL=C

REPO="$(cd "$(dirname "${BASH_SOURCE[0]:-$0}")/../.." && pwd)"
if [ "${1:-}" = "--repo" ]; then REPO="${2:-}"; fi
W=/tmp/awidtest
PASS=0; FAIL=0; SKIPS=0
PIDS=()

say() { printf '%s\n' "$*"; }
pass() { PASS=$((PASS + 1)); say "PASS: $*"; }
fail() { FAIL=$((FAIL + 1)); say "FAIL: $*"; }
skip() { SKIPS=$((SKIPS + 1)); say "SKIP: $*"; }
refuse() { say "REFUSING: $*"; exit 2; }

# ---- guards ----------------------------------------------------------------------------------------------------------------------
case "$(hostname -s)" in awid-deploy-vm | awid-tunnel*) refuse "this is a real AWID VM" ;; esac
[ "$(id -u)" -eq 0 ] || refuse "needs root"
[ -e /.dockerenv ] || [ "${AWID_ALLOW_NON_CONTAINER:-}" = 1 ] || refuse "not inside a container (set AWID_ALLOW_NON_CONTAINER=1 only in a disposable VM)"
for tool in ip iptables iptables-restore iptables-save ip6tables ip6tables-restore ip6tables-save socat ping timeout awk; do
  command -v "${tool}" > /dev/null 2>&1 || refuse "'${tool}' not found (install iptables iproute2 socat iputils-ping in the container first)"
done
[ -r "${REPO}/deploy-vm/ufw/before.rules.awid" ] || refuse "no deploy-vm/ufw/before.rules.awid under ${REPO}"
ip netns list > /dev/null 2>&1 || refuse "ip netns is not usable (docker run --privileged?)"
ip netns list | grep -q '^awidtest-' && refuse "awidtest-* namespaces already exist; remove them first"

hx() { ip netns exec awidtest-host "$@"; }          # EVERY firewall command goes through here
ns() { local n="$1"; shift; ip netns exec "awidtest-${n}" "$@"; }

cleanup() {
  local p
  for p in ${PIDS[@]+"${PIDS[@]}"}; do kill "${p}" > /dev/null 2>&1 || true; done
  for n in host ta tb infra caddy ext; do ip netns pids "awidtest-${n}" 2> /dev/null | xargs -r kill > /dev/null 2>&1 || true; ip netns del "awidtest-${n}" > /dev/null 2>&1 || true; done
  rm -rf "${W}"
}
trap cleanup EXIT
mkdir -p "${W}"

# ---- topology ---------------------------------------------------------------------------------------------------------------------
for n in host ta tb infra caddy ext; do ip netns add "awidtest-${n}" || refuse "cannot create namespace awidtest-${n}"; ns "${n}" ip link set lo up; done

bridge_up() { # name v4/24 v6/64
  hx ip link add "$1" type bridge && hx ip addr add "$2" dev "$1" && hx ip -6 addr add "$3" dev "$1" nodad && hx ip link set "$1" up
}
bridge_up deploy-aaaa1111 172.31.1.1/24 fd00:31:1::1/64
bridge_up deploy-bbbb2222 172.31.2.1/24 fd00:31:2::1/64
bridge_up awid-infra 172.30.0.1/24 fd00:30::1/64

attach() { # <ns> <bridge> <host-side veth> <v4 addr/24> <v4 gw> <v6 addr/64> <v6 gw>
  hx ip link add "$3" type veth peer name eth0 netns "awidtest-$1" || return 1
  hx ip link set "$3" master "$2" up
  ns "$1" ip link set eth0 up
  ns "$1" ip addr add "$4" dev eth0
  ns "$1" ip route add default via "$5"
  ns "$1" ip -6 addr add "$6" dev eth0 nodad
  ns "$1" ip -6 route add default via "$7"
}
attach ta deploy-aaaa1111 va 172.31.1.3/24 172.31.1.1 fd00:31:1::3/64 fd00:31:1::1
attach tb deploy-bbbb2222 vb 172.31.2.3/24 172.31.2.1 fd00:31:2::3/64 fd00:31:2::1
attach infra awid-infra vi 172.30.0.3/24 172.30.0.1 fd00:30::3/64 fd00:30::1
attach caddy awid-infra vc 172.30.0.2/24 172.30.0.1 fd00:30::2/64 fd00:30::1

# the stand-in NIC: eth0 in the host namespace, the "internet" peer in awidtest-ext
hx ip link add eth0 type veth peer name eth0 netns awidtest-ext || refuse "cannot create the NIC veth"
hx ip addr add 10.200.0.1/24 dev eth0; hx ip -6 addr add fd00:200::1/64 dev eth0 nodad; hx ip link set eth0 up
ns ext ip addr add 10.200.0.2/24 dev eth0; ns ext ip -6 addr add fd00:200::2/64 dev eth0 nodad; ns ext ip link set eth0 up

# ---- listeners ---------------------------------------------------------------------------------------------------------------------
listen() { # <ns> <port>   answers "OK-<port>" to every connection, IPv4 and IPv6
  ip netns exec "awidtest-$1" socat "TCP6-LISTEN:$2,reuseaddr,fork,ipv6only=0" "SYSTEM:echo OK-$2" > /dev/null 2>&1 &
  PIDS+=("$!")
}
for port in 22 80 443 5432 9090; do listen host "${port}"; done
listen ta 8000
sleep 1

# try_tcp <ns> <4|6> <addr> <port> -> OPEN | CLOSED
try_tcp() {
  local target out
  if [ "$2" = 6 ]; then target="TCP6:[$3]:$4"; else target="TCP4:$3:$4"; fi
  out="$(ns "$1" timeout 5 socat -t1 - "${target},connect-timeout=2" 2> /dev/null < /dev/null || true)"
  case "${out}" in *"OK-$4"*) echo OPEN ;; *) echo CLOSED ;; esac
}
expect() { # <OPEN|CLOSED> <description> <ns> <4|6> <addr> <port>
  local got; got="$(try_tcp "$3" "$4" "$5" "$6")"
  if [ "${got}" = "$1" ]; then pass "$2 -> ${got}"; else fail "$2 -> ${got}, expected $1"; fi
}
ping_ok() { ns "$1" ping -c1 -W2 "$2" > /dev/null 2>&1 && echo OPEN || echo CLOSED; }
expect_ping() { local got; got="$(ping_ok "$3" "$4")"; if [ "${got}" = "$1" ]; then pass "$2 -> ${got}"; else fail "$2 -> ${got}, expected $1"; fi; }

# ---- a ufw-shaped input chain (layout of /etc/ufw/before.rules and before6.rules) ---------------------------------------------------
cat > "${W}/before.rules" <<'EOF'
*filter
:ufw-before-logging-input - [0:0]
:ufw-before-input - [0:0]
:ufw-user-input - [0:0]
# End required lines

# allow all on loopback
-A ufw-before-input -i lo -j ACCEPT
-A ufw-before-input -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT
-A ufw-before-input -m conntrack --ctstate INVALID -j DROP
-A ufw-before-input -p icmp --icmp-type echo-request -j ACCEPT
-A ufw-before-input -j ufw-user-input
-A ufw-user-input -p tcp --dport 22 -j ACCEPT
-A ufw-user-input -p tcp --dport 80 -j ACCEPT
-A ufw-user-input -p tcp --dport 443 -j ACCEPT
-A ufw-user-input -p tcp --dport 9000 -j ACCEPT
COMMIT
EOF
cat > "${W}/before6.rules" <<'EOF'
*filter
:ufw6-before-logging-input - [0:0]
:ufw6-before-input - [0:0]
:ufw6-user-input - [0:0]
# End required lines

# allow all on loopback
-A ufw6-before-input -i lo -j ACCEPT
-A ufw6-before-input -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT
-A ufw6-before-input -m conntrack --ctstate INVALID -j DROP
-A ufw6-before-input -p ipv6-icmp --icmpv6-type 128 -j ACCEPT
-A ufw6-before-input -p ipv6-icmp --icmpv6-type 135 -m hl --hl-eq 255 -j ACCEPT
-A ufw6-before-input -p ipv6-icmp --icmpv6-type 136 -m hl --hl-eq 255 -j ACCEPT
-A ufw6-before-input -j ufw6-user-input
-A ufw6-user-input -p tcp --dport 22 -j ACCEPT
-A ufw6-user-input -p tcp --dport 80 -j ACCEPT
-A ufw6-user-input -p tcp --dport 443 -j ACCEPT
-A ufw6-user-input -p tcp --dport 9000 -j ACCEPT
COMMIT
EOF

# The REAL compose tool (deploy-vm/m1-host-input-compose.sh) makes the files; it is the documented install path.
mkdir -p "${W}/skel"
cp "${W}/before.rules" "${W}/before6.rules" "${W}/skel/"
compose_tool() { # <ufw dir> <out dir>
  bash "${REPO}/deploy-vm/m1-host-input-compose.sh" --ufw-dir "$1" --snippet-dir "${REPO}/deploy-vm/ufw" --out "$2" > "${W}/compose.out" 2>&1 || { say "compose tool refused: $(tail -2 "${W}/compose.out" | tr '\n' ' ')"; return 1; }
}

load_ufw() { # <v4 file> <v6 file>: what "ufw reload" amounts to - rebuild ufw's chains from the files, in one transaction per family
  hx iptables -F ufw-before-input 2> /dev/null; hx iptables -F ufw-user-input 2> /dev/null
  hx ip6tables -F ufw6-before-input 2> /dev/null; hx ip6tables -F ufw6-user-input 2> /dev/null
  hx iptables-restore --noflush "$1" || return 1
  hx ip6tables-restore --noflush "$2" || return 1
}

cp "${W}/before.rules" "${W}/v4.base"; cp "${W}/before6.rules" "${W}/v6.base"
compose_tool "${W}/skel" "${W}/out1" || { say "cannot compose"; exit 2; }
cp "${W}/out1/before.rules" "${W}/v4.new"; cp "${W}/out1/before6.rules" "${W}/v6.new"
# CONTROL snippet: the same two rules but the reply rule accepts ANY direction (what --ctdir REPLY is there to prevent)
sed 's/ --ctdir REPLY//' "${W}/v4.new" > "${W}/v4.weak"

load_ufw "${W}/v4.base" "${W}/v6.base" || { say "cannot load the baseline ufw-shaped chains"; exit 2; }
hx iptables -P INPUT DROP; hx ip6tables -P INPUT DROP
hx iptables -A INPUT -j ufw-before-logging-input; hx iptables -A INPUT -j ufw-before-input
hx ip6tables -A INPUT -j ufw6-before-logging-input; hx ip6tables -A INPUT -j ufw6-before-input

H1=172.31.1.1; H2=172.31.2.1; NIC=10.200.0.1; HI=172.30.0.1
G1=fd00:31:1::1; G2=fd00:31:2::1; NIC6=fd00:200::1

say "=== BASELINE: no host-input rules (controls: the tenant reaches the host today) ==="
expect OPEN   "baseline v4 tenant A -> host gateway :22"   ta 4 "${H1}" 22
expect OPEN   "baseline v4 tenant A -> host gateway :80"   ta 4 "${H1}" 80
expect OPEN   "baseline v4 tenant A -> host gateway :443"  ta 4 "${H1}" 443
expect OPEN   "baseline v4 tenant A -> host NIC address :22" ta 4 "${NIC}" 22
expect CLOSED "baseline v4 tenant A -> host :5432 (no ufw rule)" ta 4 "${H1}" 5432
expect OPEN   "baseline v6 tenant A -> host gateway :22"   ta 6 "${G1}" 22
expect_ping OPEN "baseline v4 tenant A pings the host gateway" ta "${H1}"
expect CLOSED "baseline v4 Caddy -> the Deploy API listener 172.30.0.1:9090 (no rule yet: ufw's policy is deny)" caddy 4 "${HI}" 9090
expect CLOSED "baseline v4 PostgreSQL's address -> 172.30.0.1:9090" infra 4 "${HI}" 9090
expect CLOSED "baseline v4 tenant A -> 172.30.0.1:9090 (the infra gateway address)" ta 4 "${HI}" 9090

say "=== a tenant flow established BEFORE the rules exist (stale-conntrack control) ==="
: > "${W}/stale.log"
ip netns exec awidtest-host socat -u "TCP6-LISTEN:9000,reuseaddr,fork,ipv6only=0" "OPEN:${W}/stale.log,creat,append" > /dev/null 2>&1 &
PIDS+=("$!")
sleep 1
ip netns exec awidtest-ta bash -c 'exec 3<>/dev/tcp/172.31.1.1/9000; while true; do echo x >&3 || exit 1; sleep 0.2; done' > /dev/null 2>&1 &
SENDER=$!; PIDS+=("${SENDER}")
sleep 2
S0=$(stat -c %s "${W}/stale.log"); [ "${S0}" -gt 0 ] && pass "the stale-flow sender is delivering to the host (${S0} bytes)" || fail "the stale-flow sender is not delivering at baseline"

say "=== WEAKENED snippet (reply rule without --ctdir REPLY): the stale flow must SURVIVE (control) ==="
load_ufw "${W}/v4.weak" "${W}/v6.base" || fail "cannot load the weakened control"
sleep 1; A=$(stat -c %s "${W}/stale.log"); sleep 2; B=$(stat -c %s "${W}/stale.log")
[ "${B}" -gt "${A}" ] && pass "control: with an any-direction accept the established tenant flow keeps reaching the host (${A} -> ${B} bytes)" || fail "control: the weakened rule did not keep the stale flow alive, so this test cannot show the effect of --ctdir REPLY"

say "=== WITH the M1 snippet (documented insertion into before.rules / before6.rules, then 'ufw reload') ==="
load_ufw "${W}/v4.new" "${W}/v6.new" || { fail "the composed before.rules / before6.rules with the snippet were rejected by iptables-restore"; }
sleep 1; A=$(stat -c %s "${W}/stale.log"); sleep 3; B=$(stat -c %s "${W}/stale.log")
if [ "${B}" -eq "${A}" ] && kill -0 "${SENDER}" 2> /dev/null; then pass "the established tenant->host flow is cut (no growth: ${A} -> ${B} bytes) while the sender is still running"; else fail "the established tenant flow still reaches the host (${A} -> ${B} bytes) or the sender died"; fi


say "=== installing TWICE: composing the already-composed files and reloading must not duplicate anything ==="
mkdir -p "${W}/skel2" && cp "${W}/out1/before.rules" "${W}/out1/before6.rules" "${W}/skel2/"
if compose_tool "${W}/skel2" "${W}/out2" && cmp -s "${W}/out1/before.rules" "${W}/out2/before.rules" && cmp -s "${W}/out1/before6.rules" "${W}/out2/before6.rules"; then
  pass "second compose of the composed files is byte-identical to the first"
else fail "second compose differs from the first"; fi
load_ufw "${W}/out2/before.rules" "${W}/out2/before6.rules" || fail "second install was rejected by iptables-restore"
load_ufw "${W}/out2/before.rules" "${W}/out2/before6.rules" || fail "third reload was rejected by iptables-restore"
c4="$(hx iptables-save -t filter | grep -c -- '^-A ufw-before-input .*-i deploy+')"; c6="$(hx ip6tables-save -t filter | grep -c -- '^-A ufw6-before-input .*-i deploy+')"
if [ "${c4}" = 2 ] && [ "${c6}" = 2 ]; then pass "after the second install and a further reload there are exactly 2 host-input rules per family (v4=${c4}, v6=${c6})"; else fail "rule counts after reinstall: v4=${c4} v6=${c6}, expected 2 and 2"; fi
expect CLOSED "v4 tenant A -> host :22 after the second install" ta 4 "${H1}" 22

for t in "ta ${H1} ${G1}" "tb ${H2} ${G2}"; do
  set -- ${t}
  for port in 22 80 443 5432; do
    expect CLOSED "v4 tenant ${1} -> its gateway (host) :${port}" "${1}" 4 "$2" "${port}"
  done
  expect CLOSED "v4 tenant ${1} -> host NIC address :22" "${1}" 4 "${NIC}" 22
  expect CLOSED "v6 tenant ${1} -> its gateway (host) :22" "${1}" 6 "$3" 22
  expect CLOSED "v6 tenant ${1} -> its gateway (host) :443" "${1}" 6 "$3" 443
done
expect_ping CLOSED "v4 tenant A pings the host gateway" ta "${H1}"

say "=== replies to connections the HOST starts must still work (health checks) ==="
expect OPEN "v4 host -> tenant A :8000 (reply accepted)" host 4 172.31.1.3 8000
# The v6 check below is about the reply path of the CONNECTION (conntrack REPLY). IPv6 neighbour discovery is ICMPv6, which the host-input DROP also meets: with a cold
# neighbour cache the host cannot resolve the tenant's address. Tenant networks are IPv4-only and the health checks are IPv4 (ARP is not filtered by iptables), so nothing
# depends on that; but unpinned, this check passed or failed on the age (~60 s garbage collection) of the cache entries left by the baseline stage, on the host side (its entry for the
# tenant) and on the tenant side (its entry for the gateway: the SYN/ACK cannot be sent without it). Both entries are pinned.
hx ip -6 neigh replace fd00:31:1::3 lladdr "$(ns ta cat /sys/class/net/eth0/address)" dev deploy-aaaa1111 nud permanent
ns ta ip -6 neigh replace fd00:31:1::1 lladdr "$(hx cat /sys/class/net/deploy-aaaa1111/address)" dev eth0 nud permanent   # and the tenant's entry for the gateway (its reply must be sent too)
expect OPEN "v6 host -> tenant A :8000 (reply accepted)" host 6 fd00:31:1::3 8000
expect_ping OPEN "v4 host pings tenant A (echo reply accepted)" host 172.31.1.3

say "=== everything else is exactly as before ==="
expect OPEN   "v4 internet -> host :22"   ext 4 "${NIC}" 22
expect OPEN   "v4 internet -> host :443"  ext 4 "${NIC}" 443
expect CLOSED "v4 internet -> host :5432" ext 4 "${NIC}" 5432
expect OPEN   "v6 internet -> host :22"   ext 6 "${NIC6}" 22
expect CLOSED "v6 internet -> host :5432" ext 6 "${NIC6}" 5432
expect OPEN   "v4 infra container -> host :22 (documented gap: awid-infra is not covered)" infra 4 "${HI}" 22
expect_ping OPEN "v4 internet pings the host (ufw's echo rule intact)" ext "${NIC}"

say "=== Deploy API listener (deploy-vm/ufw/before.rules.deploy-api.awid): only Caddy reaches 172.30.0.1:9090, tenants never ==="
load_ufw "${W}/v4.new" "${W}/v6.new" || fail "cannot load the composed rules for the listener checks"
expect OPEN   "v4 Caddy (172.30.0.2, awid-infra) -> the Deploy API listener 172.30.0.1:9090" caddy 4 "${HI}" 9090
expect CLOSED "v4 another infra container (172.30.0.3, PostgreSQL's address) -> 172.30.0.1:9090" infra 4 "${HI}" 9090
expect CLOSED "v4 Caddy -> 172.30.0.1:5432 (only the one port is opened)" caddy 4 "${HI}" 5432
expect CLOSED "v4 tenant A -> 172.30.0.1:9090 (the infra gateway address, from a tenant bridge)" ta 4 "${HI}" 9090
expect CLOSED "v4 tenant B -> 172.30.0.1:9090" tb 4 "${HI}" 9090
expect CLOSED "v4 tenant A -> its own gateway :9090" ta 4 "${H1}" 9090
expect CLOSED "v4 tenant B -> its own gateway :9090" tb 4 "${H2}" 9090
expect CLOSED "v4 internet -> host NIC :9090" ext 4 "${NIC}" 9090
expect OPEN   "v4 Caddy still reaches the other documented host ports it could before (ufw :22 is unchanged: documented gap)" caddy 4 "${HI}" 22
c4="$(hx iptables-save -t filter | grep -c -- '^-A ufw-before-input .*-i awid-infra')"
[ "${c4}" = 2 ] && pass "exactly 2 deploy-api rules in ufw-before-input (${c4})" || fail "expected 2 deploy-api rules, found ${c4}"
first4="$(hx iptables-save -t filter | grep '^-A ufw-before-input ' | head -4 | awk '/ -i deploy\+ / {printf "T"} / -i awid-infra / {printf "I"}')"
[ "${first4}" = "TTII" ] && pass "the four AWID rules are the first four of ufw-before-input, tenant protection first (${first4})" || fail "unexpected order of the first four rules: ${first4}"

say "--- a sloppy 'ufw allow 9090' must not open the listener to anyone but Caddy (the explicit DROP does not depend on ufw's policy) ---"
awk '/^COMMIT/ && !done {print "-A ufw-user-input -p tcp --dport 9090 -j ACCEPT"; done = 1} {print}' "${W}/v4.new" > "${W}/v4.sloppy"
load_ufw "${W}/v4.sloppy" "${W}/v6.new" || fail "cannot load the sloppy control"
expect OPEN   "sloppy ufw allow: Caddy -> 172.30.0.1:9090" caddy 4 "${HI}" 9090
expect CLOSED "sloppy ufw allow: PostgreSQL's address -> 172.30.0.1:9090 stays closed" infra 4 "${HI}" 9090
expect CLOSED "sloppy ufw allow: tenant A -> 172.30.0.1:9090 stays closed" ta 4 "${HI}" 9090
expect OPEN   "sloppy ufw allow: the internet CAN reach the NIC :9090 (what the sloppy rule opens: the listener binds only 172.30.0.1, so nothing answers there in production)" ext 4 "${NIC}" 9090

say "--- control: WITHOUT the deploy-api block (host-input block only) nobody reaches the listener, Caddy included ---"
mkdir -p "${W}/snip1" "${W}/skel3" && cp "${REPO}/deploy-vm/ufw/before.rules.awid" "${REPO}/deploy-vm/ufw/before6.rules.awid" "${W}/snip1/" && cp "${W}/before.rules" "${W}/before6.rules" "${W}/skel3/"
if bash "${REPO}/deploy-vm/m1-host-input-compose.sh" --ufw-dir "${W}/skel3" --snippet-dir "${W}/snip1" --out "${W}/out3" > "${W}/compose3.out" 2>&1; then
  load_ufw "${W}/out3/before.rules" "${W}/out3/before6.rules" || fail "cannot load the host-input-only control"
  expect CLOSED "control without the deploy-api block: Caddy -> 172.30.0.1:9090" caddy 4 "${HI}" 9090
else fail "compose without the deploy-api snippet was refused: $(tail -1 "${W}/compose3.out")"; fi
load_ufw "${W}/v4.new" "${W}/v6.new" || fail "cannot restore the composed rules"

# ---- the firewall verifier against the real iptables-save ---------------------------------------------------------------------------
say "=== firewall verifier (deploy-vm/awid-firewall-verify.sh) against the real iptables-save ==="
mkdir -p "${W}/rules"
cp "${REPO}/deploy-vm/firewall/docker-user.v4.rules" "${REPO}/deploy-vm/firewall/docker-user.v6.rules" "${W}/rules/"
for t in iptables ip6tables; do hx "${t}" -N DOCKER-USER; hx "${t}" -N DOCKER-FORWARD; hx "${t}" -I FORWARD 1 -j DOCKER-FORWARD; hx "${t}" -I FORWARD 1 -j DOCKER-USER; done
if hx iptables-restore --noflush "${W}/rules/docker-user.v4.rules" 2> "${W}/restore.err" && hx ip6tables-restore --noflush "${W}/rules/docker-user.v6.rules" 2>> "${W}/restore.err"; then
  verify() { hx env AWID_VERIFY_TESTING=1 AWID_FIREWALL_DIR="${W}/rules" AWID_STATUS_FILE="${W}/status/status.json" bash "${REPO}/deploy-vm/awid-firewall-verify.sh" > "${W}/verify.out" 2>&1; }
  status_ok() { grep -q '"ok": true' "${W}/status/status.json"; }
  verify && status_ok && pass "verifier: ok on the live chains + host-input rules (real iptables-save format, --ctdir, -i deploy+)" || { fail "verifier did not report ok: $(cat "${W}/verify.out")"; }

  hx iptables -D ufw-before-input 2   # the DROP of the host-input pair
  verify; if [ $? -ne 0 ] && ! status_ok && grep -q 'host-input' "${W}/status/status.json"; then pass "verifier: fails when the v4 host-input drop is removed"; else fail "verifier did not fail without the host-input drop"; fi
  load_ufw "${W}/v4.new" "${W}/v6.new"
  verify && status_ok && pass "verifier: ok again once the rules are back" || fail "verifier did not recover: $(cat "${W}/verify.out")"

  hx iptables -D DOCKER-USER 3
  verify; if [ $? -ne 0 ] && ! status_ok && grep -q 'DOCKER-USER' "${W}/status/status.json"; then pass "verifier: fails when a DOCKER-USER rule is removed"; else fail "verifier did not fail without a DOCKER-USER rule"; fi
else
  skip "verifier test: the M0 rule files could not be loaded here ($(head -c 200 "${W}/restore.err" | tr '\n' ' '))"
fi

say "=== RESULT: ${PASS} passed, ${FAIL} failed, ${SKIPS} skipped ==="
[ "${FAIL}" -eq 0 ]
