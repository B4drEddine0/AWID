#!/usr/bin/env bash
# AWID Tunnel VM - install / apply / check the DOCKER-USER container firewall.   *** PROPOSED - NOT RUN ON ANY VM ***
#
# Usage (as root):  tunnel-firewall.sh check | apply | install | print
#   check    validate both rule files with the kernel (iptables-restore --test); changes nothing.
#   apply    load the rules now (atomic, idempotent); no systemd changes.
#   install  copy rules + both units + the docker.service drop-in into place, enable, load, verify. Does NOT restart Docker.
#   print    print the rule files (no root needed).
# We deliberately do NOT use "netfilter-persistent save": it snapshots Docker's generated chains and restores that stale copy at boot.
set -euo pipefail
SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RULES_DIR="${AWID_TUNNEL_RULES_DIR:-/etc/awid-tunnel/firewall}"
UNIT_DIR="${AWID_TUNNEL_UNIT_DIR:-/etc/systemd/system}"
fail() { echo "Error: $*" >&2; exit 1; }
if [ "${1:-}" = print ]; then cat "${SRC}/firewall/docker-user.v4.rules" "${SRC}/firewall/docker-user.v6.rules"; exit 0; fi
[ "$(id -u)" -eq 0 ] || fail "run as root."
for t in iptables iptables-restore iptables-save ip6tables-restore ip6tables-save; do command -v "$t" > /dev/null || fail "'$t' not found."; done
validate() { iptables-restore --test --noflush "$1/docker-user.v4.rules" && ip6tables-restore --test --noflush "$1/docker-user.v6.rules"; }
need_chain() {
  iptables -n -L DOCKER-USER > /dev/null 2>&1 || fail "the DOCKER-USER chain does not exist. Is Docker running?"
  iptables -S FORWARD | grep -q -- '-j DOCKER-USER' || fail "FORWARD has no jump to DOCKER-USER, so the rules would have no effect."
}
verify() { # the live chain must hold exactly the rules of the file (nothing accumulated, nothing missing)
  local want got
  want=$(grep -c '^-A DOCKER-USER ' "$1/docker-user.v4.rules"); got=$(iptables-save -t filter | grep -c '^-A DOCKER-USER ' || true)
  [ "$want" -eq "$got" ] || fail "IPv4 DOCKER-USER has $got rules, expected $want."
  want=$(grep -c '^-A DOCKER-USER ' "$1/docker-user.v6.rules"); got=$(ip6tables-save -t filter | grep -c '^-A DOCKER-USER ' || true)
  [ "$want" -eq "$got" ] || fail "IPv6 DOCKER-USER has $got rules, expected $want."
  echo "[AWID] DOCKER-USER matches the rule files (IPv4 and IPv6)."
}
load() { validate "$1"; iptables-restore --noflush "$1/docker-user.v4.rules"; ip6tables-restore --noflush "$1/docker-user.v6.rules"; }
case "${1:-}" in
  check) validate "${SRC}/firewall"; echo "[AWID] Rule files accepted by the kernel (nothing changed)." ;;
  apply) need_chain; load "${SRC}/firewall"; verify "${SRC}/firewall" ;;
  install)
    need_chain; validate "${SRC}/firewall"
    install -d -m 0755 "${RULES_DIR}" "${UNIT_DIR}/docker.service.d"
    install -m 0644 "${SRC}/firewall/docker-user.v4.rules" "${SRC}/firewall/docker-user.v6.rules" "${RULES_DIR}/"
    install -m 0644 "${SRC}/awid-tunnel-firewall.service" "${SRC}/awid-tunnel-firewall-preload.service" "${UNIT_DIR}/"
    install -m 0644 "${SRC}/awid-tunnel-docker-dropin.conf" "${UNIT_DIR}/docker.service.d/awid-tunnel-firewall.conf"
    systemctl daemon-reload
    systemctl enable awid-tunnel-firewall-preload.service awid-tunnel-firewall.service
    systemctl restart awid-tunnel-firewall-preload.service
    systemctl restart awid-tunnel-firewall.service
    verify "${RULES_DIR}"
    echo "[AWID] Installed. The drop-in takes effect at the next Docker start; this script does not restart Docker." ;;
  *) echo "usage: tunnel-firewall.sh check|apply|install|print" >&2; exit 2 ;;
esac
