#!/usr/bin/env bash
# AWID Deploy VM - firewall verifier (root-owned oneshot; see awid-firewall-verify.service / .timer).
#
# READ-ONLY with respect to the firewall: it runs iptables-save / ip6tables-save, hashes files and reads /proc, and writes ONE
# file: the status record the Runtime Manager reads (default /run/awid-firewall/status.json). The Runtime Manager therefore
# needs no CAP_NET_ADMIN. It never loads rules, never restarts anything, never loads a module.
#
# The status is:
#   atomic        written to a temporary file in the same directory and renamed over the old one;
#   timestamped   "generatedAt" (UTC) and the kernel "bootId"; the reader rejects stale and previous-boot records;
#   hash-bound    carries the SHA-256 of the installed rule files and of the live, normalised DOCKER-USER chains;
#   invalidated   the previous record is replaced by "ok": false BEFORE any check runs, so a crash, a kill or a hung
#                 iptables-save leaves a failed record, never the last good one. Any failed check writes "ok": false.
#
# What "ok" means (every item must hold):
#   1. the live IPv4 and IPv6 DOCKER-USER chains equal the installed files, rule for rule in order (normalised the way
#      iptables-save prints them), and each family's FORWARD chain jumps to DOCKER-USER as its FIRST rule;
#   2. the host-input rules are the FIRST two rules of ufw's input chain, IPv4 and IPv6, and nothing but the ufw logging jump
#      precedes the jump into that chain in INPUT (tenant bridges may not talk to the host; see deploy-vm/ufw/);
#   3. xt_physdev is loaded or available (the physdev rule needs it).
# br_netfilter is recorded for information only.
#
# If the record cannot be written at all (disk, inode or tmpfs exhaustion, a failing mktemp), the previous record is REMOVED: a missing
# file is a failure for the reader. A write that fails and a removal that also fails (a directory root cannot write) cannot be repaired
# here; the unit then fails (OnFailure= raises the alert) and the reader stops trusting the old record when it goes stale.
#
# Exit code 0 when ok, 1 otherwise. The AWID_* environment overrides exist for the tests and are IGNORED unless AWID_VERIFY_TESTING=1.
set -u -o pipefail
export LC_ALL=C
umask 022

# Overrides are for the tests only: in production nothing from the environment can redirect what is checked or where it is written.
if [ "${AWID_VERIFY_TESTING:-}" != 1 ]; then
  unset AWID_FIREWALL_DIR AWID_STATUS_FILE AWID_BOOT_ID_FILE AWID_PROC_MODULES AWID_IPTABLES_SAVE AWID_IP6TABLES_SAVE AWID_MODINFO AWID_UFW_DEFAULTS
fi

RULES_DIR="${AWID_FIREWALL_DIR:-/etc/awid/firewall}"
STATUS_FILE="${AWID_STATUS_FILE:-/run/awid-firewall/status.json}"
BOOT_ID_FILE="${AWID_BOOT_ID_FILE:-/proc/sys/kernel/random/boot_id}"
PROC_MODULES="${AWID_PROC_MODULES:-/proc/modules}"
IPT_SAVE="${AWID_IPTABLES_SAVE:-iptables-save}"
IP6T_SAVE="${AWID_IP6TABLES_SAVE:-ip6tables-save}"
MODINFO="${AWID_MODINFO:-modinfo}"
UFW_DEFAULTS="${AWID_UFW_DEFAULTS:-/etc/default/ufw}"
V4F="docker-user.v4.rules"
V6F="docker-user.v6.rules"
STATUS_DIR="$(dirname "${STATUS_FILE}")"

FAILURES=()
COMPLETED=0
V4_SHA=""
V6_SHA=""
V4_CHAIN_SHA=""
V6_CHAIN_SHA=""
HOST_INPUT=false
XT_PHYSDEV="missing"
BR_NETFILTER="not-loaded"
BOOT_ID=""

fail() { FAILURES+=("$1"); }

# iptables-save adds "-m tcp" / "-m udp" and prints conntrack states in kernel order (RELATED before ESTABLISHED).
norm() { sed -E 's/ -m (tcp|udp)//g; s/ESTABLISHED,RELATED/RELATED,ESTABLISHED/'; }

json_escape() { printf '%s' "$1" | tr -d '\000-\037' | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'; }

# Atomic replace: temporary file in the SAME directory, then rename. $1 = true | false
write_status() {
  local ok="$1" tmp failures="" f
  for f in ${FAILURES[@]+"${FAILURES[@]}"}; do
    failures="${failures:+${failures},}\"$(json_escape "${f}")\""
  done
  tmp="$(mktemp "${STATUS_DIR}/.status.XXXXXX")" || return 1
  {
    printf '{\n'
    printf '  "schema": 1,\n'
    printf '  "ok": %s,\n' "${ok}"
    printf '  "generatedAt": "%s",\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    printf '  "bootId": "%s",\n' "$(json_escape "${BOOT_ID}")"
    printf '  "v4FileSha256": "%s",\n' "${V4_SHA}"
    printf '  "v6FileSha256": "%s",\n' "${V6_SHA}"
    printf '  "v4ChainSha256": "%s",\n' "${V4_CHAIN_SHA}"
    printf '  "v6ChainSha256": "%s",\n' "${V6_CHAIN_SHA}"
    printf '  "hostInput": %s,\n' "${HOST_INPUT}"
    printf '  "xtPhysdev": "%s",\n' "${XT_PHYSDEV}"
    printf '  "brNetfilter": "%s",\n' "${BR_NETFILTER}"
    printf '  "failures": [%s]\n' "${failures}"
    printf '}\n'
  } > "${tmp}" || { rm -f "${tmp}"; return 1; }
  chmod 0644 "${tmp}" || { rm -f "${tmp}"; return 1; }
  sync "${tmp}" 2> /dev/null || true
  mv -f "${tmp}" "${STATUS_FILE}" || { rm -f "${tmp}"; return 1; }
}

# Last resort when a record cannot be written: remove the old one so the reader sees "missing" (a failure), not the last good verdict.
invalidate_hard() { rm -f -- "${STATUS_FILE}" 2> /dev/null || true; }

on_exit() {
  local rc=$?
  trap - EXIT
  if [ "${COMPLETED}" -ne 1 ]; then
    FAILURES+=("verifier did not complete (exit code ${rc})")
    write_status false || invalidate_hard
    exit 1
  fi
  exit "${rc}"
}
trap on_exit EXIT
trap 'exit 143' TERM
trap 'exit 130' INT

[ -d "${STATUS_DIR}" ] || install -d -m 0755 "${STATUS_DIR}"
BOOT_ID="$(tr -d '[:space:]' < "${BOOT_ID_FILE}" 2> /dev/null || true)"

# 0. INVALIDATE first: whatever happens next, the previous verdict is gone.
FAILURES=("verification in progress")
write_status false || { invalidate_hard; echo "<2>cannot write ${STATUS_FILE}: previous verdict removed" >&2; COMPLETED=1; exit 1; }
FAILURES=()

[ -n "${BOOT_ID}" ] || fail "kernel boot ID is unavailable"

# 1. rule files and live DOCKER-USER chains ---------------------------------------------------------------------------------
check_family() { # $1 = v4 | v6, $2 = file name, $3 = save command, $4 = FORWARD jump family label
  local fam="$1" file="${RULES_DIR}/$2" save="$3" dump live want sha first
  if [ ! -r "${file}" ]; then fail "${fam}: rule file ${file} is not readable"; return; fi
  sha="$(sha256sum "${file}" | cut -d' ' -f1)"
  if ! dump="$("${save}" -t filter 2> /dev/null)"; then fail "${fam}: ${save} failed"; return; fi
  live="$(printf '%s\n' "${dump}" | { grep '^-A DOCKER-USER ' || true; } | norm)"
  want="$({ grep '^-A DOCKER-USER ' "${file}" || true; } | norm)"
  if [ "${fam}" = v4 ]; then V4_SHA="${sha}"; V4_CHAIN_SHA="$(printf '%s\n' "${live}" | sha256sum | cut -d' ' -f1)"
  else V6_SHA="${sha}"; V6_CHAIN_SHA="$(printf '%s\n' "${live}" | sha256sum | cut -d' ' -f1)"; fi
  [ -n "${live}" ] || fail "${fam}: live DOCKER-USER chain is empty or missing"
  [ "${live}" = "${want}" ] || fail "${fam}: live DOCKER-USER chain differs from $2 (rules or order)"
  first="$(printf '%s\n' "${dump}" | { grep '^-A FORWARD ' || true; } | head -1)"
  [ "${first}" = "-A FORWARD -j DOCKER-USER" ] || fail "${fam}: FORWARD does not jump to DOCKER-USER as its first rule"
}
check_family v4 "${V4F}" "${IPT_SAVE}"
check_family v6 "${V6F}" "${IP6T_SAVE}"

# 2. host-input rules: first two rules of ufw's input chain, and the jump into it is reached before anything else -------------
check_host_input() { # $1 = v4 | v6, $2 = save command, $3 = ufw input chain
  local fam="$1" save="$2" chain="$3" dump first_two want1 want2 verdict count
  want1="-A ${chain} -i deploy+ -m conntrack --ctstate RELATED,ESTABLISHED --ctdir REPLY -j ACCEPT"
  want2="-A ${chain} -i deploy+ -j DROP"
  if ! dump="$("${save}" -t filter 2> /dev/null)"; then fail "${fam}: ${save} failed (host-input check)"; return 1; fi
  first_two="$(printf '%s\n' "${dump}" | { grep "^-A ${chain} " || true; } | norm | head -2)"
  if [ "${first_two}" != "$(printf '%s\n%s' "${want1}" "${want2}")" ]; then
    if [ "${fam}" = v6 ] && ! printf '%s\n' "${dump}" | grep -q "^:${chain} " && grep -qi '^IPV6=no' "${UFW_DEFAULTS}" 2> /dev/null; then
      fail "${fam}: ufw has IPV6=no (${UFW_DEFAULTS}), so ${chain} does not exist; set IPV6=yes and reload ufw"; return 1
    fi
    fail "${fam}: host-input rules are not the first two rules of ${chain}"; return 1
  fi
  # Exactly two tenant-bridge rules in the chain: a repeated insertion (the old install procedure) would leave extra copies that the
  # first-two check above cannot see.
  count="$(printf '%s\n' "${dump}" | { grep -c -- "^-A ${chain} .*-i deploy+" || true; })"
  if [ "${count}" != 2 ]; then
    fail "${fam}: expected exactly 2 host-input rules in ${chain}, found ${count} (duplicated or partial install)"; return 1
  fi
  # In INPUT only the ufw logging jump may precede the jump into the ufw input chain.
  verdict="$(printf '%s\n' "${dump}" | { grep '^-A INPUT ' || true; } | awk -v chain="${chain}" '
    $0 == "-A INPUT -j " chain { found = 1; exit }
    $0 == "-A INPUT -j ufw-before-logging-input" || $0 == "-A INPUT -j ufw6-before-logging-input" { next }
    { bad = 1; exit }
    END { print (found && !bad) ? "ok" : "bad" }')"
  [ "${verdict}" = ok ] || { fail "${fam}: INPUT does not jump to ${chain} before other rules"; return 1; }
  return 0
}
HI4=0; HI6=0
check_host_input v4 "${IPT_SAVE}" ufw-before-input && HI4=1
check_host_input v6 "${IP6T_SAVE}" ufw6-before-input && HI6=1
if [ "${HI4}" -eq 1 ] && [ "${HI6}" -eq 1 ]; then HOST_INPUT=true; fi

# 3. kernel pieces ------------------------------------------------------------------------------------------------------------
if grep -q '^xt_physdev ' "${PROC_MODULES}" 2> /dev/null; then XT_PHYSDEV=loaded
elif "${MODINFO}" -n xt_physdev > /dev/null 2>&1; then XT_PHYSDEV=available
else XT_PHYSDEV=missing; fail "xt_physdev is neither loaded nor available"; fi
if grep -q '^br_netfilter ' "${PROC_MODULES}" 2> /dev/null; then BR_NETFILTER=loaded; fi

# verdict ------------------------------------------------------------------------------------------------------------------------
if [ "${#FAILURES[@]}" -eq 0 ]; then
  write_status true || { invalidate_hard; COMPLETED=0; exit 1; }
  COMPLETED=1
  echo "OK: DOCKER-USER chains match the installed files, host-input rules in place, xt_physdev ${XT_PHYSDEV}, br_netfilter ${BR_NETFILTER}"
  exit 0
fi

write_status false || invalidate_hard
COMPLETED=1
for f in "${FAILURES[@]}"; do echo "<3>FAIL: ${f}" >&2; done
echo "<2>awid-firewall-verify: FIREWALL NOT VERIFIED (${#FAILURES[@]} failure(s)); new deployments are refused" >&2
exit 1
