#!/usr/bin/env bash
# AWID Deploy VM - M1 host-input protection: COMPOSE the ufw rule files with the AWID block in place. IDEMPOTENT and READ-ONLY on ufw.
#
# It reads /etc/ufw/before.rules and /etc/ufw/before6.rules (or --ufw-dir), puts the AWID block (deploy-vm/ufw/*.rules.awid, between its
# markers) right after "# End required lines", and writes the two result files into a NEW private directory. For IPv4 a SECOND, separate block
# (deploy-vm/ufw/before.rules.deploy-api.awid: the Deploy API listener rule, "only Caddy may reach it") is placed immediately after the first,
# when that file exists in --snippet-dir; it is not part of the tenant protection and has its own markers. It changes nothing under
# /etc, loads no rule, restarts nothing and installs nothing: applying the result (install + "ufw reload") is a separate, explicit step
# in docs/deploy-vm-setup.md section 13.
#
# Idempotent: any AWID block already in the input (the file was composed before, or an older procedure inserted it more than once) is
# removed first and exactly ONE fresh block is inserted, so composing the output again gives the identical file and a second install
# can never leave duplicate rules. It refuses (exit 1, writes nothing) when the input cannot be handled unambiguously.
#
# Usage:  m1-host-input-compose.sh [--ufw-dir DIR] [--snippet-dir DIR] [--out DIR] [--test]
#   --ufw-dir      directory holding before.rules and before6.rules        (default /etc/ufw)
#   --snippet-dir  directory holding before.rules.awid, before6.rules.awid (default: ufw/ next to this script)
#   --out          an EMPTY or new directory for the result                (default: a new "mktemp -d", mode 0700)
#   --test         also run iptables-restore --test --noflush / ip6tables-restore --test --noflush on the results (changes nothing)
# Last line: "RESULT: OK out=<dir>" or "RESULT: REFUSED <reason>". Exit 0 / 1 / 2 (usage).
set -u -o pipefail
export LC_ALL=C
umask 077

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]:-$0}")" && pwd)"
UFW_DIR=/etc/ufw
SNIPPET_DIR="${SCRIPT_DIR}/ufw"
OUT=""
RUN_TEST=0
START='# >>> AWID host-input >>>'
END='# <<< AWID host-input <<<'
START2='# >>> AWID deploy-api-input >>>'
END2='# <<< AWID deploy-api-input <<<'
ANCHOR='# End required lines'

say() { printf '%s\n' "$*"; }
CREATED_OUT=0
# A refusal leaves nothing behind: whatever this run wrote is removed, and the output directory too when this run created it.
refuse() {
  if [ "${CREATED_OUT}" = 1 ] && [ -n "${OUT}" ] && [ -d "${OUT}" ]; then
    rm -f -- "${OUT}/before.rules" "${OUT}/before6.rules" "${OUT}"/.before.rules.stripped "${OUT}"/.before6.rules.stripped "${OUT}"/.before.rules.block "${OUT}"/.before6.rules.block
    rmdir -- "${OUT}" 2> /dev/null || true
  fi
  say "RESULT: REFUSED $*"
  exit 1
}
usage() { sed -n '/^# Usage:/,/^# Last line/p' "${BASH_SOURCE[0]:-$0}" | sed 's/^# \{0,1\}//'; exit 2; }

while [ $# -gt 0 ]; do
  case "$1" in
    --ufw-dir) UFW_DIR="${2:-}"; shift 2 ;;
    --snippet-dir) SNIPPET_DIR="${2:-}"; shift 2 ;;
    --out) OUT="${2:-}"; shift 2 ;;
    --test) RUN_TEST=1; shift ;;
    -h | --help) usage ;;
    *) usage ;;
  esac
done

# The result must never be written into the live ufw directory or anywhere under /etc.
check_out_path() {
  local abs
  abs="$(cd "$(dirname "$1")" 2> /dev/null && pwd)/$(basename "$1")" || refuse "cannot resolve --out"
  case "${abs}" in /etc | /etc/*) refuse "--out must not be under /etc (this script never writes there)" ;; esac
  [ "${abs}" != "$(cd "${UFW_DIR}" 2> /dev/null && pwd)" ] || refuse "--out must not be the ufw directory"
}
if [ -z "${OUT}" ]; then
  OUT="$(mktemp -d "${TMPDIR:-/tmp}/awid-ufw.XXXXXX")" || refuse "cannot create a temporary directory"   # mode 0700, unpredictable name
  CREATED_OUT=1
else
  check_out_path "${OUT}"
  if [ -e "${OUT}" ]; then
    [ -d "${OUT}" ] || refuse "--out exists and is not a directory"
    [ -z "$(ls -A "${OUT}")" ] || refuse "--out is not empty"
  else
    mkdir -m 0700 "${OUT}" || refuse "cannot create --out"
    CREATED_OUT=1
  fi
fi

block_of() { awk -v s="${2:-${START}}" -v e="${3:-${END}}" '$0 == s {p = 1} p {print} $0 == e {p = 0}' "$1"; }
strip_block() { awk -v s="${2:-${START}}" -v e="${3:-${END}}" '$0 == s {skip = 1; next} $0 == e {skip = 0; next} !skip {print}' "$1"; }
strip_both() { strip_block "$1" "${START}" "${END}" | strip_block - "${START2}" "${END2}"; }   # any AWID block of either kind
count_line() { grep -c -x -F -- "$1" "$2" || true; }

compose_one() { # <file> <snippet> <chain> [<second snippet>]
  local file="$1" snippet="$2" chain="$3" in="${UFW_DIR}/$1" snip="${SNIPPET_DIR}/$2" out="${OUT}/$1" stripped rules snip2="" expected
  [ -r "${in}" ] || refuse "cannot read ${in}"
  [ -r "${snip}" ] || refuse "cannot read ${snip}"

  # The snippet itself: exactly one marker pair and exactly the two rules.
  [ "$(count_line "${START}" "${snip}")" = 1 ] && [ "$(count_line "${END}" "${snip}")" = 1 ] || refuse "${snip}: expected exactly one marker pair"
  [ "$(block_of "${snip}" | grep -c '^-A ')" = 2 ] || refuse "${snip}: the block must contain exactly two rules"

  # The optional second snippet (IPv4 only): exactly one marker pair of its own and exactly two rules, none of them for a tenant bridge.
  if [ -n "${4:-}" ] && [ -r "${SNIPPET_DIR}/$4" ]; then
    snip2="${SNIPPET_DIR}/$4"
    [ "$(count_line "${START2}" "${snip2}")" = 1 ] && [ "$(count_line "${END2}" "${snip2}")" = 1 ] || refuse "${snip2}: expected exactly one marker pair"
    [ "$(block_of "${snip2}" "${START2}" "${END2}" | grep -c '^-A ')" = 2 ] || refuse "${snip2}: the block must contain exactly two rules"
    if block_of "${snip2}" "${START2}" "${END2}" | grep '^-A ' | grep -q -- '-i deploy+'; then refuse "${snip2}: the deploy-api block must not contain tenant-bridge rules"; fi
  fi

  # The input: markers balanced (a half block cannot be removed safely), then the anchor must be unique once the old blocks are gone.
  [ "$(count_line "${START}" "${in}")" = "$(count_line "${END}" "${in}")" ] || refuse "${in}: unbalanced AWID markers (edit it by hand)"
  [ "$(count_line "${START2}" "${in}")" = "$(count_line "${END2}" "${in}")" ] || refuse "${in}: unbalanced AWID deploy-api markers (edit it by hand)"
  stripped="${OUT}/.${file}.stripped"
  strip_both "${in}" > "${stripped}"
  [ "$(count_line "${ANCHOR}" "${stripped}")" = 1 ] || refuse "${in}: expected exactly one '${ANCHOR}' line, found $(count_line "${ANCHOR}" "${stripped}"); cannot place the block unambiguously"
  # No tenant-bridge rule of any other origin may exist in the chain (it would make the count wrong and mean someone else owns them).
  if grep -q -- "^-A ${chain} .*-i deploy+" "${stripped}"; then refuse "${in}: a rule for '-i deploy+' exists outside the AWID block; remove it first"; fi

  block_of "${snip}" > "${OUT}/.${file}.block"
  if [ -n "${snip2}" ]; then block_of "${snip2}" "${START2}" "${END2}" >> "${OUT}/.${file}.block"; fi
  awk -v anchor="${ANCHOR}" -v blockfile="${OUT}/.${file}.block" 'BEGIN {while ((getline line < blockfile) > 0) block = block line "\n"} {print} $0 == anchor {printf "%s", block}' \
    "${stripped}" > "${out}"

  # Verification of the result, before anything is offered for installation.
  [ "$(count_line "${START}" "${out}")" = 1 ] && [ "$(count_line "${END}" "${out}")" = 1 ] || refuse "${file}: result does not contain exactly one block"
  [ "$(grep -c -- "^-A ${chain} .*-i deploy+" "${out}")" = 2 ] || refuse "${file}: result does not contain exactly two '-i deploy+' rules in ${chain}"
  rules="$(grep -- "^-A ${chain} " "${out}" | head -2)"
  [ "${rules}" = "$(block_of "${snip}" | grep '^-A ')" ] || refuse "${file}: the two AWID rules are not the first two rules of ${chain}"
  if [ -n "${snip2}" ]; then
    [ "$(count_line "${START2}" "${out}")" = 1 ] && [ "$(count_line "${END2}" "${out}")" = 1 ] || refuse "${file}: result does not contain exactly one deploy-api block"
    expected="$({ block_of "${snip}" | grep '^-A '; block_of "${snip2}" "${START2}" "${END2}" | grep '^-A '; })"
    [ "$(grep -- "^-A ${chain} " "${out}" | head -4)" = "${expected}" ] || refuse "${file}: the four AWID rules are not the first four rules of ${chain}, tenant rules first"
  else
    [ "$(count_line "${START2}" "${out}")" = 0 ] || refuse "${file}: result contains a deploy-api block that was not asked for"
  fi
  strip_both "${out}" | cmp -s - "${stripped}" || refuse "${file}: removing the blocks from the result does not give back the original (something else changed)"
  [ "$(strip_both "${in}" | sha256sum)" = "$(strip_both "${out}" | sha256sum)" ] || refuse "${file}: content outside the blocks differs from the input"

  rm -f "${stripped}" "${OUT}/.${file}.block"
  chmod 0600 "${out}"
  say "composed ${file}: $(sha256sum "${out}" | cut -d' ' -f1)  (block replaced or inserted once; 2 rules first in ${chain})"
}

compose_one before.rules before.rules.awid ufw-before-input before.rules.deploy-api.awid
compose_one before6.rules before6.rules.awid ufw6-before-input

if [ "${RUN_TEST}" = 1 ]; then
  command -v iptables-restore > /dev/null 2>&1 && command -v ip6tables-restore > /dev/null 2>&1 || refuse "--test needs iptables-restore and ip6tables-restore"
  iptables-restore --test --noflush "${OUT}/before.rules" || refuse "before.rules was rejected by iptables-restore --test"
  ip6tables-restore --test --noflush "${OUT}/before6.rules" || refuse "before6.rules was rejected by ip6tables-restore --test"
  say "iptables-restore --test: both files accepted (nothing was loaded)"
fi

say "RESULT: OK out=${OUT}"
