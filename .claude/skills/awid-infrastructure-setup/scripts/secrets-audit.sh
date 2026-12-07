#!/usr/bin/env bash
# Checks where AWID's secrets are kept, WITHOUT reading or printing a single value: only names, owners, modes, "empty or not"
# and "still a placeholder or not". Run it on the host it is about.
#
#   secrets-audit.sh --gateway <checkout dir>     # the Tunnel VM: deploy/.env, deploy/secrets/, and that Git tracks none of them
#   secrets-audit.sh --deploy-vm [--root <dir>]   # the Deploy VM: /etc/awid, the credential files, the key ring and certificate directories
#                                                 # (--root prefixes every path; the tests use it)
# Exit 0 = no problem, 1 = at least one problem. The Deploy VM release package has a stricter check of its own: install-package.sh check.

set -o nounset -o pipefail

MODE="" DIR="" ROOT=""
while (( $# > 0 )); do
  case "$1" in
    --gateway) MODE=gateway; DIR="${2:-}"; shift 2 ;;
    --deploy-vm) MODE=deploy; shift ;;
    --root) ROOT="${2:-}"; shift 2 ;;
    -h|--help) sed -n '2,10p' "$0"; exit 0 ;;
    *) printf 'ERROR: unknown argument: %s\n' "$1" >&2; exit 2 ;;
  esac
done
[[ -n "$MODE" ]] || { printf 'ERROR: --gateway <dir> or --deploy-vm\n' >&2; exit 2; }

PROBLEMS=0
ok() { printf 'OK    %s\n' "$*"; }
bad() { printf 'FIX   %s\n' "$*"; PROBLEMS=$((PROBLEMS + 1)); }

meta() { stat -c '%a %U:%G' "$1" 2> /dev/null || stat -f '%Lp %Su:%Sg' "$1" 2> /dev/null; }

# file, allowed modes (space separated), expected owner (optional)
check_file() {
  local file="$1" modes="$2" owner="${3:-}" m o
  if [[ ! -e "$file" ]]; then bad "$file is missing"; return; fi
  read -r m o <<< "$(meta "$file")"
  if [[ " $modes " != *" $m "* ]]; then bad "$file has mode $m (expected $modes): chmod ${modes%% *} $file"; else ok "$file mode $m"; fi
  if [[ -n "$owner" && "$o" != "$owner" ]]; then bad "$file is owned by $o (expected $owner)"; fi
  if [[ -f "$file" && ! -s "$file" ]]; then bad "$file is empty"; fi
  if [[ -f "$file" ]] && grep -q 'REPLACE-WITH' "$file" 2> /dev/null; then bad "$file still has REPLACE-WITH placeholders ($(grep -c 'REPLACE-WITH' "$file") line(s))"; fi
}

# env file, required key names: present and non-empty, values never shown
check_keys() {
  local file="$1"; shift
  local key
  for key in "$@"; do
    if grep -qE "^${key}=.+" "$file" 2> /dev/null; then ok "$file defines $key"; else bad "$file does not define $key"; fi
  done
}

if [[ "$MODE" == gateway ]]; then
  [[ -d "$DIR/deploy" ]] || { printf 'ERROR: %s is not an AWID checkout (no deploy/)\n' "$DIR" >&2; exit 2; }
  check_file "$DIR/deploy/.env" "600"
  check_keys "$DIR/deploy/.env" PUBLIC_DOMAIN DASHBOARD_URL ACME_EMAIL POSTGRES_PASSWORD
  if [[ -d "$DIR/deploy/secrets" ]]; then
    check_file "$DIR/deploy/secrets" "700 750"
    for f in "$DIR"/deploy/secrets/*; do [[ -e "$f" ]] && check_file "$f" "600 400"; done
  fi
  if git -C "$DIR" rev-parse --is-inside-work-tree > /dev/null 2>&1; then
    tracked=$(git -C "$DIR" ls-files -- 'deploy/.env' 'deploy/.env.*' 'deploy/secrets' ':!deploy/.env.example' ':!deploy/.env.staging.example' | wc -l | tr -d ' ')
    if [[ "$tracked" == "0" ]]; then ok "Git tracks no secret file under deploy/"; else bad "Git TRACKS $tracked secret file(s) under deploy/: remove them from the index and rotate the secrets they held"; fi
    if git -C "$DIR" check-ignore -q "deploy/.env"; then ok "deploy/.env is ignored by Git"; else bad "deploy/.env is not ignored by Git"; fi
  fi
else
  E="$ROOT/etc/awid"
  check_file "$E" "755 750" "root:root"
  for f in runtime.env deploy-api.env; do check_file "$E/$f" "640 600" "root:root"; done
  check_file "$E/acr-credential" "600 400" "root:root"
  [[ -d "$E/credentials" ]] && for f in "$E"/credentials/*; do [[ -e "$f" ]] && check_file "$f" "600 400" "root:root"; done
  for d in "$ROOT/var/lib/awid-deploy" "$ROOT/var/lib/awid-deploy/keys" "$ROOT/var/lib/awid-deploy/cert"; do check_file "$d" "700" "awid-deploy-api:awid-deploy-api"; done
  if [[ -f "$E/deploy-api.env" ]] && grep -qiE '^[A-Za-z_]*(Password|Secret|ConnectionString)[A-Za-z_]*=.+' "$E/deploy-api.env"; then
    bad "$E/deploy-api.env holds a secret-looking value: secrets are systemd credentials (docs/deploy-packaging.md section 4)"
  fi
  for d in "$ROOT/etc/awid/backup-gpg" "$ROOT/etc/awid/backup-gpg-keyring"; do
    [[ -d "$d" ]] || continue
    check_file "$d" "700" "root:root"
    if ls "$d"/private-keys-v1.d/* > /dev/null 2>&1; then bad "$d holds a PRIVATE key: only the public backup keys belong on the VM"; fi
  done
fi

printf '\n%d problem(s).\n' "$PROBLEMS"
(( PROBLEMS == 0 ))
