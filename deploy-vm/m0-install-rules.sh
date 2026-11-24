#!/usr/bin/env bash
# AWID Deploy VM - M0 CONTROLLED INSTALL of the DOCKER-USER rule files (IPv4 and IPv6).
#
# Replaces ONLY the two rule files and the live DOCKER-USER chains. It never restarts Docker or any service, never reboots,
# never touches docker0 / Docker networking, never loads a kernel module, and never installs a package. The units and the
# docker.service drop-in are only COPIED into the backup and re-checked; they are not modified.
#
#   prepare   Validate, back up, generate rollback files from the LIVE chains, validate them. Changes nothing that exists
#             (it only creates a new directory under /var/backups). This is the dry run.
#   install   Verify the backup and the pinned hashes again, stage the files, load IPv4 then IPv6 (each ONE atomic
#             iptables-restore transaction), persist the files, run the full post-install verification and, on ANY failure,
#             roll back automatically. Safe to run detached: it ignores SIGHUP, so a dropped SSH session cannot interrupt it.
#   verify    Run the post-install verification only.
#   rollback  Put back the pre-install chains and files from the backup (also what 'install' does on failure).
#
# Usage (as root; the hashes are REQUIRED and must be the ones reviewed - the script refuses any other file):
#   m0-install-rules.sh prepare  --v4-sha256 <64 hex> --v6-sha256 <64 hex> [--src DIR]
#   m0-install-rules.sh install  --v4-sha256 <64 hex> --v6-sha256 <64 hex> --backup DIR [--src DIR] [--log FILE]
#   m0-install-rules.sh verify   --v4-sha256 <64 hex> --v6-sha256 <64 hex> --backup DIR [--src DIR]
#   m0-install-rules.sh rollback --backup DIR [--log FILE]
# --src defaults to ./firewall next to this script. The script prints "RESULT: SUCCESS", "RESULT: ROLLED_BACK" or
# "RESULT: ROLLBACK_FAILED" as its last line; exit codes 0 / 1 / 2. Refuses to run unless hostname is awid-deploy-vm.
set -Eeuo pipefail
export LC_ALL=C

EXPECT_HOST="${AWID_EXPECT_HOST:-awid-deploy-vm}"
CADDY="${AWID_CADDY:-awid-deploy-caddy-1}"
POSTGRES="${AWID_POSTGRES:-awid-deploy-postgres-1}"
INFRA_NETWORK="${AWID_INFRA_NETWORK:-awid-deploy_infra-net}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]:-$0}")" && pwd)"
RULES_DIR="/etc/awid/firewall"
V4F="docker-user.v4.rules"
V6F="docker-user.v6.rules"
STATE_FILES=(/etc/systemd/system/awid-docker-firewall.service /etc/systemd/system/awid-docker-firewall-preload.service /etc/systemd/system/docker.service.d/awid-firewall.conf)

STAGE=none        # none | staging | kernel_v4 | kernel_v6 | persisted | installed | verified   (rollback is automatic past 'none')
BACKUP=""
SRC="${SCRIPT_DIR}/firewall"
H4=""
H6=""
LOG=""
FAILN=0

say() { printf '%s %s\n' "$(date -u +%H:%M:%SZ)" "$*"; }
die() { say "ABORT: $*"; exit 1; }
check() { if [ "$1" = FAIL ]; then FAILN=$((FAILN + 1)); fi; say "[$1] $2"; }
usage() { awk '/^# Usage/{p=1} p && !/^#/{exit} p{sub(/^# ?/, ""); print}' "${BASH_SOURCE[0]:-$0}"; }

# ---- arguments --------------------------------------------------------------------------------------------------------
MODE="${1:-}"
[ $# -eq 0 ] || shift
while [ $# -gt 0 ]; do
  case "$1" in
    --v4-sha256) H4="${2:-}"; shift 2 ;;
    --v6-sha256) H6="${2:-}"; shift 2 ;;
    --backup) BACKUP="${2:-}"; shift 2 ;;
    --src) SRC="${2:-}"; shift 2 ;;
    --log) LOG="${2:-}"; shift 2 ;;
    *) usage >&2; exit 2 ;;
  esac
done
case "${MODE}" in prepare | install | verify | rollback) ;; *) usage >&2; exit 2 ;; esac

# ---- guard: right machine, root, tools (before anything else is looked at) -----------------------------------------------
HOSTNAME_NOW="$(hostname -s 2>/dev/null || hostname)"
if [ "${HOSTNAME_NOW}" != "${EXPECT_HOST}" ]; then
  echo "ABORT: hostname '${HOSTNAME_NOW}' is not '${EXPECT_HOST}': refusing to run" >&2
  exit 2
fi
[ "$(id -u)" -eq 0 ] || die "run as root (sudo -n)"
REQUIRED_TOOLS='iptables ip6tables iptables-restore ip6tables-restore iptables-save ip6tables-save sha256sum docker systemctl'
for tool in ${REQUIRED_TOOLS}; do
  command -v "${tool}" > /dev/null 2>&1 || die "'${tool}' not found"
done

trap '' HUP   # a dropped SSH session must not interrupt an install half way

# ---- helpers ----------------------------------------------------------------------------------------------------------------
norm() { sed -E 's/ -m (tcp|udp)//g; s/ESTABLISHED,RELATED/RELATED,ESTABLISHED/'; }                # iptables-save adds "-m tcp"/"-m udp" and prints conntrack states in kernel order
live_chain() { "$1"-save -t filter | { grep '^-A DOCKER-USER ' || true; } | norm; }               # $1 = iptables | ip6tables
file_chain() { { grep '^-A DOCKER-USER ' "$1" || true; } | norm; }
sha() { sha256sum "$1" | cut -d' ' -f1; }
val() { grep "^$1=" | head -1 | cut -d= -f2-; }                                                      # value of a key in a state snapshot on stdin

verify_src() {
  [[ "${H4}" =~ ^[0-9a-f]{64}$ && "${H6}" =~ ^[0-9a-f]{64}$ ]] || die "--v4-sha256 and --v6-sha256 are required (64 lowercase hex characters)"
  [ -r "${SRC}/${V4F}" ] && [ -r "${SRC}/${V6F}" ] || die "rule files not found in ${SRC}"
  [ "$(sha "${SRC}/${V4F}")" = "${H4}" ] || die "IPv4 rule file hash does not match the reviewed hash"
  [ "$(sha "${SRC}/${V6F}")" = "${H6}" ] || die "IPv6 rule file hash does not match the reviewed hash"
  iptables-restore --test --noflush "${SRC}/${V4F}" || die "IPv4 rule file rejected by iptables-restore --test"
  ip6tables-restore --test --noflush "${SRC}/${V6F}" || die "IPv6 rule file rejected by ip6tables-restore --test"
  say "source files match the reviewed hashes and pass restore --test"
}

preconditions() {
  iptables -n -L DOCKER-USER > /dev/null 2>&1 || die "no IPv4 DOCKER-USER chain"
  ip6tables -n -L DOCKER-USER > /dev/null 2>&1 || die "no IPv6 DOCKER-USER chain"
  iptables -S FORWARD | grep -q -- '-j DOCKER-USER' || die "FORWARD does not jump to DOCKER-USER"
  local present want networks
  present="$(docker ps -a --format '{{.Names}}' | sort | tr '\n' ' ')"
  want="$(printf '%s\n' "${CADDY}" "${POSTGRES}" | sort | tr '\n' ' ')"
  [ "${present}" = "${want}" ] || die "containers present (running or stopped) are [${present}], expected exactly [${want}]: other workloads exist, this procedure assumes none"
  if ip -br link | awk '{print $1}' | grep -q '^deploy-'; then die "deploy-* interfaces exist: tenant networks are present"; fi
  networks="$(docker network ls --format '{{.Name}}' | sort | tr '\n' ' ')"
  [ "${networks}" = "$(printf '%s\n' bridge host none "${INFRA_NETWORK}" | sort | tr '\n' ' ')" ] || die "unexpected Docker networks: [${networks}]"
  [ "$(live_chain iptables | wc -l)" -gt 0 ] || die "IPv4 DOCKER-USER is empty"
  say "preconditions hold: only Caddy and PostgreSQL exist, no tenant networks, DOCKER-USER present and reached from FORWARD"
}

probe() { # $1 = command (run inside the Caddy container); prints ok | fail | na
  local first="${1%% *}"
  if ! docker exec "${CADDY}" sh -c "command -v ${first} > /dev/null 2>&1" > /dev/null 2>&1; then echo na; return; fi
  if timeout 20 docker exec "${CADDY}" sh -c "$1" > /dev/null 2>&1; then echo ok; else echo fail; fi
}

snapshot() {
  local c n u
  echo "v4_count=$(live_chain iptables | wc -l)"
  echo "v6_count=$(live_chain ip6tables | wc -l)"
  echo "v4_outside=$(iptables -S | { grep -v DOCKER-USER || true; } | sha256sum | cut -c1-16)"
  echo "v6_outside=$(ip6tables -S | { grep -v DOCKER-USER || true; } | sha256sum | cut -c1-16)"
  for c in "${CADDY}" "${POSTGRES}"; do echo "container_${c}=$(docker inspect -f '{{.Id}} {{.State.Status}} {{.State.StartedAt}} restarts={{.RestartCount}}' "${c}")"; done
  echo "postgres_health=$(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' "${POSTGRES}")"
  echo "networks=$(for n in $(docker network ls --format '{{.Name}}' | sort); do docker network inspect -f '{{.Name}}:{{range .IPAM.Config}}{{.Subnet}} {{end}}' "${n}"; done | tr '\n' '|')"
  echo "docker_active_enter=$(systemctl show docker.service -p ActiveEnterTimestamp --value)"
  echo "docker_nrestarts=$(systemctl show docker.service -p NRestarts --value)"
  for u in "${STATE_FILES[@]}"; do echo "unit_$(basename "${u}")=$(sha256sum "${u}" | cut -c1-16)"; done
  echo "br_netfilter=$(lsmod | awk '$1=="br_netfilter"{f=1} END{print f ? "loaded" : "not-loaded"}')"
  echo "xt_physdev=$(lsmod | awk '$1=="xt_physdev"{f=1} END{print f ? "loaded" : "not-loaded"}')"
  echo "bridge_nf_call_iptables=$(cat /proc/sys/net/bridge/bridge-nf-call-iptables 2> /dev/null || echo n/a)"
  echo "probe_caddy_to_postgres=$(probe "nc -w 3 ${POSTGRES} 5432 < /dev/null")"
  echo "probe_dns=$(probe 'nslookup example.com')"
  echo "probe_egress_tcp=$(probe 'nc -w 5 1.1.1.1 443 < /dev/null')"
}

mk_rollback() { # $1 = iptables | ip6tables, $2 = output file: the LIVE chain as one flush+reload transaction
  { echo '*filter'; echo ':DOCKER-USER - [0:0]'; echo '-F DOCKER-USER'; "$1"-save -t filter | grep '^-A DOCKER-USER '; echo COMMIT; } > "$2"
}

# ---- rollback (also the automatic failure path; must not itself abort half way) ---------------------------------------------
do_rollback() {
  set +e
  local ok=0 f
  say "ROLLBACK from ${BACKUP}: restoring the pre-install DOCKER-USER chains (explicit flush + reload, one transaction each)"
  iptables-restore --noflush "${BACKUP}/rollback.v4" || ok=1
  ip6tables-restore --noflush "${BACKUP}/rollback.v6" || ok=1
  for f in "${V4F}" "${V6F}"; do
    if [ -f "${BACKUP}/etc-awid-firewall/${f}" ]; then
      install -m 0644 -o root -g root "${BACKUP}/etc-awid-firewall/${f}" "${RULES_DIR}/.${f}.rb" && mv -f "${RULES_DIR}/.${f}.rb" "${RULES_DIR}/${f}" || ok=1
    fi
    rm -f "${RULES_DIR}/.${f}.new"
  done
  [ "$(live_chain iptables)" = "$(file_chain "${BACKUP}/rollback.v4")" ] || { say "rollback check: IPv4 chain differs from the backup"; ok=1; }
  [ "$(live_chain ip6tables)" = "$(file_chain "${BACKUP}/rollback.v6")" ] || { say "rollback check: IPv6 chain differs from the backup"; ok=1; }
  return "${ok}"
}

on_exit() {
  local rc=$?
  trap - EXIT
  case "${STAGE}" in
    none | verified) ;;
    *)
      say "FAILURE at stage '${STAGE}' (exit code ${rc}): rolling back automatically"
      if do_rollback; then say "RESULT: ROLLED_BACK"; rc=1; else say "RESULT: ROLLBACK_FAILED - MANUAL ACTION REQUIRED, backup in ${BACKUP}"; rc=2; fi
      ;;
  esac
  exit "${rc}"
}
trap on_exit EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# ---- verification (post-install) --------------------------------------------------------------------------------------------
verify_all() {
  local before after k b a
  FAILN=0
  before="$(cat "${BACKUP}/state-before.txt")"
  after="$(snapshot)"

  # rules: exactly the reviewed files, in order, both families, on disk and in the kernel
  [ "$(live_chain iptables)" = "$(file_chain "${SRC}/${V4F}")" ] && check PASS "IPv4 DOCKER-USER equals the reviewed file, same rules in the same order ($(live_chain iptables | wc -l) rules)" || check FAIL "IPv4 DOCKER-USER differs from the reviewed file"
  [ "$(live_chain ip6tables)" = "$(file_chain "${SRC}/${V6F}")" ] && check PASS "IPv6 DOCKER-USER equals the reviewed file, same rules in the same order ($(live_chain ip6tables | wc -l) rules)" || check FAIL "IPv6 DOCKER-USER differs from the reviewed file"
  [ "$(sha "${RULES_DIR}/${V4F}")" = "${H4}" ] && [ "$(sha "${RULES_DIR}/${V6F}")" = "${H6}" ] && check PASS "files on disk in ${RULES_DIR} carry the reviewed hashes" || check FAIL "files on disk do not carry the reviewed hashes"
  iptables -S DOCKER-USER | sed -n '1,8p' | sed 's/^/      /'
  say "      physdev rules in the kernel: v4=$(iptables-save -t filter | grep -c 'physdev' || true) v6=$(ip6tables-save -t filter | grep -c 'physdev' || true) (the reviewed files each contain 1)"

  # nothing else moved
  for k in v4_outside v6_outside; do
    [ "$(printf '%s\n' "${before}" | val "${k}")" = "$(printf '%s\n' "${after}" | val "${k}")" ] && check PASS "${k}: no rule outside DOCKER-USER changed" || check FAIL "${k}: a rule outside DOCKER-USER changed"
  done
  for k in docker_active_enter docker_nrestarts; do
    [ "$(printf '%s\n' "${before}" | val "${k}")" = "$(printf '%s\n' "${after}" | val "${k}")" ] && check PASS "${k} unchanged: Docker was not restarted" || check FAIL "${k} changed: Docker restarted"
  done
  for k in "container_${CADDY}" "container_${POSTGRES}" networks unit_awid-docker-firewall.service unit_awid-docker-firewall-preload.service unit_awid-firewall.conf; do
    b="$(printf '%s\n' "${before}" | val "${k}")"; a="$(printf '%s\n' "${after}" | val "${k}")"
    [ "${b}" = "${a}" ] && check PASS "${k} unchanged" || check FAIL "${k} changed: before [${b}] after [${a}]"
  done
  [ "$(printf '%s\n' "${after}" | val postgres_health)" = "$(printf '%s\n' "${before}" | val postgres_health)" ] && check PASS "PostgreSQL health unchanged ($(printf '%s\n' "${after}" | val postgres_health))" || check FAIL "PostgreSQL health changed"
  docker ps --format '{{.Names}} {{.Status}}' | sed 's/^/      /'

  # connectivity: a probe that worked before must still work (a probe that was not usable before is only reported)
  for k in probe_caddy_to_postgres probe_dns probe_egress_tcp; do
    b="$(printf '%s\n' "${before}" | val "${k}")"; a="$(printf '%s\n' "${after}" | val "${k}")"
    if [ "${b}" = ok ] && [ "${a}" != ok ]; then check FAIL "${k}: worked before, now '${a}'"
    elif [ "${a}" = ok ]; then check PASS "${k}: ok"
    else say "[INFO] ${k}: before='${b}' after='${a}' (not usable before the change, so not a regression)"; fi
  done

  # informational: the two kernel pieces the physdev rule depends on
  say "[INFO] xt_physdev: before=$(printf '%s\n' "${before}" | val xt_physdev) after=$(printf '%s\n' "${after}" | val xt_physdev)"
  say "[INFO] br_netfilter: before=$(printf '%s\n' "${before}" | val br_netfilter) after=$(printf '%s\n' "${after}" | val br_netfilter); bridge-nf-call-iptables: before=$(printf '%s\n' "${before}" | val bridge_nf_call_iptables) after=$(printf '%s\n' "${after}" | val bridge_nf_call_iptables)"
  [ "${FAILN}" -eq 0 ]
}

use_log() { if [ -n "${LOG}" ]; then say "logging to ${LOG}"; exec >> "${LOG}" 2>&1; fi; }

# ---- modes -------------------------------------------------------------------------------------------------------------------
cmd_prepare() {
  local b
  verify_src
  preconditions
  b="/var/backups/awid-firewall-$(date -u +%Y%m%dT%H%M%SZ)"
  install -d -m 0700 "${b}"
  cp -a "${RULES_DIR}" "${b}/etc-awid-firewall"
  mkdir "${b}/systemd"
  for u in "${STATE_FILES[@]}"; do cp -a "${u}" "${b}/systemd/$(basename "${u}")"; done
  [ ! -f /etc/docker/daemon.json ] || cp -a /etc/docker/daemon.json "${b}/daemon.json"
  iptables-save > "${b}/iptables-all.save"
  ip6tables-save > "${b}/ip6tables-all.save"
  mk_rollback iptables "${b}/rollback.v4"
  mk_rollback ip6tables "${b}/rollback.v6"
  iptables-restore --test --noflush "${b}/rollback.v4" || die "rollback.v4 rejected by restore --test"
  ip6tables-restore --test --noflush "${b}/rollback.v6" || die "rollback.v6 rejected by restore --test"
  say "rollback files generated from the live chains and validated with restore --test"
  snapshot > "${b}/state-before.txt"
  printf '%s  %s\n%s  %s\n' "${H4}" "${V4F}" "${H6}" "${V6F}" > "${b}/proposed.sha256"
  (cd "${b}" && find . -type f ! -name SHA256SUMS -print0 | sort -z | xargs -0 sha256sum > SHA256SUMS)
  say "backup complete: $(find "${b}" -type f | wc -l) files, manifest ${b}/SHA256SUMS"
  say "pre-install state: $(grep -c . "${b}/state-before.txt") facts recorded in ${b}/state-before.txt"
  say "BACKUP=${b}"
  say "RESULT: PREPARED (nothing that exists was changed)"
}

cmd_install() {
  [ -d "${BACKUP}" ] || die "--backup DIR (from 'prepare') is required"
  use_log
  (cd "${BACKUP}" && sha256sum -c --quiet SHA256SUMS) || die "backup manifest verification failed"
  [ "$(grep -c . "${BACKUP}/proposed.sha256")" -eq 2 ] && grep -q "^${H4}  ${V4F}$" "${BACKUP}/proposed.sha256" && grep -q "^${H6}  ${V6F}$" "${BACKUP}/proposed.sha256" \
    || die "the hashes given now differ from those recorded by 'prepare'"
  verify_src
  preconditions
  iptables-restore --test --noflush "${BACKUP}/rollback.v4" || die "rollback.v4 rejected by restore --test"
  ip6tables-restore --test --noflush "${BACKUP}/rollback.v6" || die "rollback.v6 rejected by restore --test"
  [ "$(live_chain iptables)" = "$(file_chain "${BACKUP}/rollback.v4")" ] || die "IPv4 DOCKER-USER changed since 'prepare'"
  [ "$(live_chain ip6tables)" = "$(file_chain "${BACKUP}/rollback.v6")" ] || die "IPv6 DOCKER-USER changed since 'prepare'"
  [ "$(snapshot)" = "$(cat "${BACKUP}/state-before.txt")" ] || die "system state changed since 'prepare' (re-run prepare)"
  say "all validations passed: proceeding to install (any failure from here rolls back automatically)"

  STAGE=staging
  install -m 0644 -o root -g root "${SRC}/${V4F}" "${RULES_DIR}/.${V4F}.new"
  install -m 0644 -o root -g root "${SRC}/${V6F}" "${RULES_DIR}/.${V6F}.new"
  [ "$(sha "${RULES_DIR}/.${V4F}.new")" = "${H4}" ] && [ "$(sha "${RULES_DIR}/.${V6F}.new")" = "${H6}" ] || die "staged files do not carry the reviewed hashes"

  STAGE=kernel_v4
  iptables-restore --noflush "${RULES_DIR}/.${V4F}.new"         # one atomic transaction: flush + reload of DOCKER-USER only
  [ "$(live_chain iptables)" = "$(file_chain "${SRC}/${V4F}")" ] || die "IPv4 chain does not match the reviewed file after loading"
  say "IPv4 DOCKER-USER loaded and verified"

  STAGE=kernel_v6
  ip6tables-restore --noflush "${RULES_DIR}/.${V6F}.new"
  [ "$(live_chain ip6tables)" = "$(file_chain "${SRC}/${V6F}")" ] || die "IPv6 chain does not match the reviewed file after loading"
  say "IPv6 DOCKER-USER loaded and verified"

  STAGE=persisted
  mv -f "${RULES_DIR}/.${V4F}.new" "${RULES_DIR}/${V4F}"      # atomic rename: the boot-time units pick up the new files
  mv -f "${RULES_DIR}/.${V6F}.new" "${RULES_DIR}/${V6F}"

  STAGE=installed
  verify_all || die "post-install verification failed (${FAILN} check(s))"
  STAGE=verified
  say "RESULT: SUCCESS - backup and rollback files are in ${BACKUP}"
}

cmd_verify() { [ -d "${BACKUP}" ] || die "--backup DIR is required"; verify_src; verify_all && say "RESULT: VERIFIED" || { say "RESULT: VERIFICATION_FAILED (${FAILN})"; exit 1; }; }

cmd_rollback() {
  [ -d "${BACKUP}" ] || die "--backup DIR is required"
  use_log
  (cd "${BACKUP}" && sha256sum -c --quiet SHA256SUMS) || die "backup manifest verification failed: refusing to roll back from a damaged backup"
  iptables-restore --test --noflush "${BACKUP}/rollback.v4" || die "rollback.v4 rejected"
  ip6tables-restore --test --noflush "${BACKUP}/rollback.v6" || die "rollback.v6 rejected"
  if do_rollback; then say "RESULT: ROLLED_BACK"; else say "RESULT: ROLLBACK_FAILED"; exit 2; fi
}

case "${MODE}" in
  prepare) cmd_prepare ;;
  install) cmd_install ;;
  verify) cmd_verify ;;
  rollback) cmd_rollback ;;
esac
