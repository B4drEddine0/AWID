#!/usr/bin/env bash
# Shared helpers for deploy/imds-isolation/tests/*.sh. Sourced, never run directly.
#
# SAFETY: these tests flush iptables chains, create bridges, stop and start Docker and delete network namespaces. They
# therefore REFUSE to run anywhere except inside a disposable container started by run-tests.sh (the ".dockerenv" file and the
# marker file /etc/awid-imds-test-vm, which only run-tests.sh creates), and never on a host named like a real AWID VM.
set -u
export LC_ALL=C

PASS=0; FAIL=0; INFO=0
say()  { printf '%s\n' "$*"; }
pass() { PASS=$((PASS + 1)); say "PASS: $*"; }
fail() { FAIL=$((FAIL + 1)); say "FAIL: $*"; }
info() { INFO=$((INFO + 1)); say "INFO: $*"; }
refuse() { say "REFUSING: $*"; exit 2; }

guard() {
  case "$(hostname -s)" in awid-deploy-vm | mytunnel-staging-vm | awid-tunnel*) refuse "this host name is a real AWID VM" ;; esac
  [ "$(id -u)" -eq 0 ] || refuse "needs root"
  [ -e /.dockerenv ] || refuse "not inside a container"
  [ -e /etc/awid-imds-test-vm ] || refuse "not the disposable test VM created by run-tests.sh"
}

REPO="${REPO:-/repo}"
IMDS=169.254.169.254
WIRE=168.63.129.16
GW_IP=172.30.0.10
IMG=python:3.12-alpine

# Waits (up to $2 s) for a command to succeed.
wait_for() { local i; for i in $(seq 1 "${2:-30}"); do if eval "$1" > /dev/null 2>&1; then return 0; fi; sleep 1; done; return 1; }

# Off-host stand-in for Azure: namespace "imds" owns 169.254.169.254 and 168.63.129.16 and answers on every TCP port with
# "OK-<address that was dialled>" (line protocol: one reply per received line) and on UDP/53. Traffic from containers reaches
# it by being FORWARDed through the host - the same path as to the real IMDS - so DOCKER-USER sees it.
start_fake_azure() {
  ip netns add imds
  ip link add imds0 type veth peer name imds1
  ip link set imds1 netns imds
  ip addr add 10.9.0.1/24 dev imds0; ip link set imds0 up
  ip netns exec imds ip link set lo up
  ip netns exec imds ip addr add 10.9.0.2/24 dev imds1; ip netns exec imds ip link set imds1 up
  ip netns exec imds ip addr add "${IMDS}/32" dev lo
  ip netns exec imds ip addr add "${WIRE}/32" dev lo
  ip netns exec imds ip route add default via 10.9.0.1
  ip route add "${IMDS}/32" via 10.9.0.2
  ip route add "${WIRE}/32" via 10.9.0.2
  cat > /tmp/fake-azure.py << 'PY'
import socket, threading
def serve(port):
    s = socket.socket(); s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1); s.bind(("0.0.0.0", port)); s.listen(64)
    while True:
        c, _ = s.accept()
        threading.Thread(target=conn, args=(c,), daemon=True).start()
def conn(c):
    dst = c.getsockname()[0]
    try:
        f = c.makefile("rwb", buffering=0)
        for _ in f:
            c.sendall(("OK-%s\n" % dst).encode())
    except OSError:
        pass
    finally:
        c.close()
def udp53(addr):
    # One socket per address: the reply must leave with the address that was dialled as its source, or conntrack drops it.
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); u.bind((addr, 53))
    while True:
        _, a = u.recvfrom(512); u.sendto(b"DNS-OK", a)
for p in (80, 443, 8080):
    threading.Thread(target=serve, args=(p,), daemon=True).start()
threading.Thread(target=serve, args=(53,), daemon=True).start()
for a in ("168.63.129.16", "169.254.169.254", "10.9.0.2"):
    threading.Thread(target=udp53, args=(a,), daemon=True).start()
threading.Event().wait()
PY
  ip netns exec imds nohup python3 /tmp/fake-azure.py > /tmp/fake-azure.log 2>&1 &
  sleep 1
}
stop_fake_azure() { pkill -f fake-azure.py 2> /dev/null || true; ip netns del imds 2> /dev/null || true; ip link del imds0 2> /dev/null || true; }

# probe <container> <dst> <port> [tcp|udp]  ->  exit 0 and prints the reply when the destination answered within 3 s.
probe() {
  local c="$1" dst="$2" port="$3" proto="${4:-tcp}"
  timeout 12 docker exec -i "$c" python3 - "$dst" "$port" "$proto" << 'PY' 2> /dev/null
import socket, sys
dst, port, proto = sys.argv[1], int(sys.argv[2]), sys.argv[3]
try:
    if proto == "udp":
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.settimeout(3); s.sendto(b"q", (dst, port)); print(s.recvfrom(64)[0].decode()); sys.exit(0)
    s = socket.create_connection((dst, port), timeout=3); s.settimeout(3); s.sendall(b"hello\n"); print(s.recv(64).decode().strip()); sys.exit(0)
except Exception:
    sys.exit(1)
PY
}
reaches() { probe "$@" > /dev/null; }
expect_reach() { local what="$1"; shift; if reaches "$@"; then pass "$what: reached"; else fail "$what: NOT reached (expected reachable)"; fi; }
expect_blocked() { local what="$1"; shift; if reaches "$@"; then fail "$what: REACHED (expected blocked)"; else pass "$what: blocked"; fi; }

# Packet counter of rule number $1 of DOCKER-USER (IPv4).
du_pkts() { iptables -L DOCKER-USER -v -n -x --line-numbers | awk -v n="$1" '$1==n{print $2}'; }

summary() { say "RESULT pass=${PASS} fail=${FAIL} info=${INFO}"; [ "${FAIL}" -eq 0 ]; }
