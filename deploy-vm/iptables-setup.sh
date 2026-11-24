#!/usr/bin/env bash
# AWID Deploy VM - install / apply the DOCKER-USER container firewall.
#
# The rules live in deploy-vm/firewall/docker-user.v4.rules and docker-user.v6.rules (iptables-restore format) so the
# order is explicit, reviewable and unit-tested. This script only loads them. Loading is IDEMPOTENT and ATOMIC:
# "iptables-restore --noflush" with a ":DOCKER-USER - [0:0]" declaration replaces only that chain, in one transaction.
# There is no flush-then-append window, and a second run produces exactly the same chain.
#
# Persistence and lifecycle (three cooperating pieces, installed by "install"):
#   awid-docker-firewall-preload.service  Before=docker.service. Loads the rules at boot BEFORE Docker restores any
#                                         container, so there is no unfiltered window.
#   awid-docker-firewall.service          After=docker.service. Re-applies the same rules once Docker has (re)created its
#                                         chains. Pulled in by every start of Docker.
#   docker.service drop-in                ExecStartPost restarts the unit above after Docker reports ready, on every start
#                                         path including an automatic restart after a crash.
# We deliberately do NOT use "netfilter-persistent save": it snapshots the whole filter table, including the chains
# Docker generates for live containers, and restores that stale copy at boot before Docker runs.
#
# Usage (as root):
#   iptables-setup.sh install   copy rules, both units and the docker.service drop-in into place, enable, load, verify.
#   iptables-setup.sh apply     load the rules from this checkout now, without touching systemd.
#   iptables-setup.sh check     validate both rule files with the kernel (iptables-restore --test); changes nothing.
#   iptables-setup.sh print     print the rule files (no root needed).
#
# Docker must already be running: DOCKER-USER is created by Docker, and the rules only take effect through Docker's
# "FORWARD -j DOCKER-USER" jump.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RULES_SRC="${SCRIPT_DIR}/firewall"
RULES_DIR="/etc/awid/firewall"
UNIT="awid-docker-firewall.service"
PRELOAD_UNIT="awid-docker-firewall-preload.service"
DROPIN_SRC="awid-docker-service-dropin.conf"
DROPIN_DIR="/etc/systemd/system/docker.service.d"
DROPIN_DST="${DROPIN_DIR}/awid-firewall.conf"
V4="docker-user.v4.rules"
V6="docker-user.v6.rules"

fail() { echo "Error: $*" >&2; exit 1; }

usage() { awk '/^# Usage/{p=1} p && !/^#/{exit} p{sub(/^# ?/, ""); print}' "${BASH_SOURCE[0]}"; }

require_root() { [[ "$(id -u)" -eq 0 ]] || fail "this command must be run as root."; }

require_tools() {
    local tool
    for tool in iptables iptables-restore iptables-save ip6tables ip6tables-restore ip6tables-save; do
        command -v "${tool}" > /dev/null 2>&1 || fail "'${tool}' not found (install the iptables package)."
    done
}

require_rule_files() {
    [[ -r "$1/${V4}" && -r "$1/${V6}" ]] || fail "rule files not found in $1."
}

# DOCKER-USER exists only while Docker is installed and running, and is reached through Docker's FORWARD jump.
require_docker_chain() {
    iptables -n -L DOCKER-USER > /dev/null 2>&1 \
        || fail "the DOCKER-USER chain does not exist. Start Docker first (systemctl start docker)."
    iptables -S FORWARD | grep -q -- '-j DOCKER-USER' \
        || fail "FORWARD has no jump to DOCKER-USER, so the rules would have no effect. Is Docker running?"
}

rule_count_in_file() { grep -c '^-A DOCKER-USER ' "$1"; }

# After loading, the live chain must contain exactly the rules from the file. A mismatch means rules accumulated
# (not idempotent) or were not applied.
verify_loaded() {
    local dir="$1" want got
    want="$(rule_count_in_file "${dir}/${V4}")"
    got="$(iptables-save -t filter | grep -c '^-A DOCKER-USER ' || true)"
    [[ "${want}" -eq "${got}" ]] || fail "IPv4 DOCKER-USER has ${got} rules, expected ${want}."
    want="$(rule_count_in_file "${dir}/${V6}")"
    got="$(ip6tables-save -t filter | grep -c '^-A DOCKER-USER ' || true)"
    [[ "${want}" -eq "${got}" ]] || fail "IPv6 DOCKER-USER has ${got} rules, expected ${want}."
    echo "[AWID] DOCKER-USER chains match the rule files (IPv4 and IPv6)."
}

validate_files() {
    local dir="$1"
    iptables-restore --test --noflush "${dir}/${V4}" || fail "${V4} is rejected by iptables-restore."
    ip6tables-restore --test --noflush "${dir}/${V6}" || fail "${V6} is rejected by ip6tables-restore."
}

load_files() {
    local dir="$1"
    validate_files "${dir}"
    iptables-restore --noflush "${dir}/${V4}"
    ip6tables-restore --noflush "${dir}/${V6}"
}

show_rules() {
    echo "--- IPv4 ---"; iptables-save -t filter | grep DOCKER-USER
    echo "--- IPv6 ---"; ip6tables-save -t filter | grep DOCKER-USER
}

cmd_print() {
    require_rule_files "${RULES_SRC}"
    cat "${RULES_SRC}/${V4}" "${RULES_SRC}/${V6}"
}

cmd_check() {
    require_root; require_tools; require_rule_files "${RULES_SRC}"
    validate_files "${RULES_SRC}"
    echo "[AWID] Rule files are accepted by the kernel (nothing was changed)."
}

cmd_apply() {
    require_root; require_tools; require_rule_files "${RULES_SRC}"; require_docker_chain
    echo "[AWID] Loading DOCKER-USER rules from ${RULES_SRC} ..."
    load_files "${RULES_SRC}"
    verify_loaded "${RULES_SRC}"
    show_rules
}

cmd_install() {
    require_root; require_tools; require_rule_files "${RULES_SRC}"; require_docker_chain
    local file
    for file in "${UNIT}" "${PRELOAD_UNIT}" "${DROPIN_SRC}"; do
        [[ -r "${SCRIPT_DIR}/${file}" ]] || fail "${file} not found next to this script."
    done
    validate_files "${RULES_SRC}"

    echo "[AWID] Installing rule files to ${RULES_DIR}, the units and the docker.service drop-in ..."
    install -d -m 0755 "${RULES_DIR}"
    install -m 0644 "${RULES_SRC}/${V4}" "${RULES_SRC}/${V6}" "${RULES_DIR}/"
    install -m 0644 "${SCRIPT_DIR}/${UNIT}" "/etc/systemd/system/${UNIT}"
    install -m 0644 "${SCRIPT_DIR}/${PRELOAD_UNIT}" "/etc/systemd/system/${PRELOAD_UNIT}"
    install -d -m 0755 "${DROPIN_DIR}"
    install -m 0644 "${SCRIPT_DIR}/${DROPIN_SRC}" "${DROPIN_DST}"
    systemctl daemon-reload
    systemctl enable "${PRELOAD_UNIT}" "${UNIT}"
    systemctl restart "${PRELOAD_UNIT}"   # run both ExecStart now; each is an idempotent load of the installed files
    systemctl restart "${UNIT}"

    verify_loaded "${RULES_DIR}"
    show_rules
    echo "[AWID] Done. Boot: the pre-load unit runs before Docker, the unit re-applies after it."
    echo "[AWID] The docker.service drop-in takes effect at the NEXT Docker start (this script does not restart Docker,"
    echo "[AWID] which would restart the containers). Exercise it in a maintenance window: see"
    echo "[AWID] docs/deploy-vm-setup.md section 7, checks (g)-(j)."
}

case "${1:-}" in
    install) cmd_install ;;
    apply)   cmd_apply ;;
    check)   cmd_check ;;
    print)   cmd_print ;;
    -h|--help|help) usage ;;
    *) usage >&2; exit 2 ;;
esac
