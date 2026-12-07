#!/usr/bin/env bash
# Tests for the awid-infrastructure-setup scripts. Uses fake az / curl / dig (tests/mocks): no Azure, no network, nothing billable.
# Run: bash .claude/skills/awid-infrastructure-setup/tests/run-tests.sh      (exit 0 = all passed)
# Awid.Tests/Infrastructure/InfrastructureSkillTests runs it in the .NET suite.

set -o nounset -o pipefail
TESTS_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPTS="$(cd "$TESTS_DIR/../scripts" && pwd)"
SKILL="$(cd "$TESTS_DIR/.." && pwd)"

PASSED=0 FAILED=0
ok() { PASSED=$((PASSED + 1)); printf 'ok    %s\n' "$1"; }
no() { FAILED=$((FAILED + 1)); printf 'FAIL  %s\n' "$1"; [[ -n "${2:-}" ]] && printf '      %s\n' "${2:0:600}"; }
expect() { local name="$1"; shift; if "$@"; then ok "$name"; else no "$name"; fi; }

# The fakes are copied and made executable here, so the tests work from a checkout without executable bits (or a read-only one).
MOCKS=$(mktemp -d)
cp "$TESTS_DIR"/mocks/* "$MOCKS"/ && chmod +x "$MOCKS"/*
export MOCK_FIXTURES="$TESTS_DIR/fixtures"
trap 'rm -rf "$MOCKS" "${WORK:-}"' EXIT

SUB="00000000-1111-2222-3333-444455556666"
WORK=""
setup() { # fresh fake subscription for one test
  [[ -n "$WORK" ]] && rm -rf "$WORK"
  WORK=$(mktemp -d)
  export MOCK_STATE="$WORK/state" MOCK_LOG="$WORK/az.log" MOCK_CHANGES="$WORK/changes.log" MOCK_SUB="$SUB"
  mkdir -p "$MOCK_STATE"; : > "$MOCK_LOG"; : > "$MOCK_CHANGES"
  unset MOCK_ALLOWED MOCK_ROLES MOCK_LOCATION_MISSING MOCK_CURL_MODE MOCK_CORES_USED MOCK_CORES_LIMIT
  export PATH="$MOCKS:$ORIGINAL_PATH"
  export HOME="$WORK/home"; mkdir -p "$HOME"
  printf 'ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIMockKeyForTestsOnlyNotARealKey test@example\n' > "$WORK/id_test.pub"
  config > "$WORK/awid.env"
}
config() {
  cat <<EOF
AZ_SUBSCRIPTION_ID=$SUB
AZ_LOCATION=testregion
NAME_PREFIX=awidtest
SSH_PUBLIC_KEY_PATH=$WORK/id_test.pub
ADMIN_SOURCE_CIDR=198.51.100.7/32
TUNNEL_DOMAIN=tunnel.example.test
DEPLOY_DOMAIN=apps.example.test
ACR_NAME=awidtestregistry
EOF
}
changes() { grep -c . "$MOCK_CHANGES" 2> /dev/null || true; }
ORIGINAL_PATH="$PATH"

# ---- configuration ----------------------------------------------------------------------------------------------------------------------

setup
out=$(bash "$SCRIPTS/plan.sh" --config "$SKILL/config.example.env" 2>&1); rc=$?
expect "the example configuration is refused until its placeholders are replaced" test "$rc" = 2
[[ "$out" == *"placeholder"* ]] && ok "the refusal names the placeholders" || no "the refusal names the placeholders" "$out"

setup; printf 'POSTGRES_PASSWORD=hunter2\n' >> "$WORK/awid.env"
out=$(bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" 2>&1); rc=$?
expect "a secret-looking key is refused" test "$rc" = 1
[[ "$out" == *"looks like a secret"* && "$out" != *hunter2* ]] && ok "the refusal never repeats the secret's value" || no "secret refusal" "$out"

setup; printf 'TAGS=$(touch %s/pwned)\n' "$WORK" >> "$WORK/awid.env"
bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" > /dev/null 2>&1; rc=$?
expect "a command substitution in the configuration is refused" test "$rc" = 1
expect "and the configuration is never executed" test ! -e "$WORK/pwned"

setup; printf 'SOMETHING_ELSE=1\n' >> "$WORK/awid.env"
bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" > /dev/null 2>&1; expect "an unknown key is refused" test $? = 1

for bad in "ADMIN_SOURCE_CIDR=0.0.0.0/0" "VNET_ADDRESS_PREFIX=172.30.0.0/16" "SSH_PUBLIC_KEY_PATH=$HOME/.ssh/id_ed25519" "ACR_NAME=Bad_Name" "AZ_SUBSCRIPTION_ID=my-subscription"; do
  setup; printf '%s\n' "$bad" >> "$WORK/awid.env"
  bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" > /dev/null 2>&1; expect "refused: ${bad%%=*}=${bad#*=}" test $? = 2
done

# ---- preflight ----------------------------------------------------------------------------------------------------------------------------

setup; touch "$MOCK_STATE/logged-out"
out=$(bash "$SCRIPTS/preflight.sh" --config "$WORK/awid.env" 2>&1); rc=$?
expect "preflight stops when nobody is signed in" test "$rc" = 1
[[ "$out" == *"az login"* ]] && ok "and says how to sign in" || no "sign-in hint" "$out"

setup
out=$(bash "$SCRIPTS/preflight.sh" --config "$WORK/awid.env" 2>&1); rc=$?
expect "preflight passes on a ready subscription" test "$rc" = 0
[[ "$out" == *"PASS  the caller is Owner"* && "$out" == *"regional vCPU quota"* ]] && ok "it checks the caller's role and the quota" || no "role and quota" "$out"
[[ "$out" != *"$SUB"* && "$out" == *"…6666"* ]] && ok "identifiers are masked" || no "masking" "$out"
expect "preflight changed nothing" test "$(changes)" = 0

setup; export MOCK_ALLOWED="northpole southpole"
out=$(bash "$SCRIPTS/preflight.sh" --config "$WORK/awid.env" 2>&1); rc=$?
expect "a region that policy does not allow is a FAIL" test "$rc" = 1
[[ "$out" == *"does not allow testregion"* ]] && ok "and the allowed regions are named" || no "allowed regions" "$out"

setup; export MOCK_ROLES="Contributor"
out=$(bash "$SCRIPTS/preflight.sh" --config "$WORK/awid.env" 2>&1)
[[ "$out" == *"Contributor only"* ]] && ok "Contributor without User Access Administrator is warned about" || no "contributor warning" "$out"

setup; export MOCK_CORES_USED=9 MOCK_CORES_LIMIT=10
bash "$SCRIPTS/preflight.sh" --config "$WORK/awid.env" > "$WORK/out" 2>&1; rc=$?
expect "insufficient vCPU quota is a FAIL" test "$rc" = 1

setup
out=$(bash "$SCRIPTS/preflight.sh" --list-subscriptions 2>&1)
[[ "$out" == *"Mock subscription"* && "$out" != *"$SUB"* ]] && ok "subscriptions are listed with masked ids" || no "list subscriptions" "$out"

# ---- plan ---------------------------------------------------------------------------------------------------------------------------------

setup
out=$(bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" 2>&1); rc=$?
expect "plan succeeds on an empty subscription" test "$rc" = 0
expect "plan changed nothing" test "$(changes)" = 0
for want in "create   resource-group" "create   vm                   awidtest-tunnel-rg/awidtest-tunnel-vm" "create   vm                   awidtest-deploy-rg/awidtest-deploy-vm" \
            "create   public-ip" "create   acr" "allow tcp/22 from 198.51.100.7/32" "manual   acr-pull-credential" "PLAN HASH: "; do
  [[ "$out" == *"$want"* ]] && ok "plan shows: $want" || no "plan shows: $want" "$out"
done
if command -v python3 > /dev/null 2>&1; then
  [[ "$out" == *"ESTIMATED monthly cost"* && "$out" == *"not a quote"* ]] && ok "costs are labelled as estimates, not actual charges" || no "estimate wording" "$out"
  [[ "$out" == *"36.50 USD/month"* ]] && ok "the VM price is the Linux pay-as-you-go one (0.05 x 730), not Windows, Spot or Dev/Test" || no "vm price" "$out"
  [[ "$out" == *"3.65 USD/month"* && "$out" == *"5.06 USD/month"* && "$out" == *"2.40 USD/month"* ]] && ok "IP, registry and disk prices come from the price list" || no "other prices" "$out"
else
  [[ "$out" == *"unknown"* ]] && ok "without python3 the costs are shown as unknown" || no "unknown costs" "$out"
fi
hash1=$(sed -n 's/^PLAN HASH: //p' <<< "$out")
hash2=$(bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" --no-costs 2> /dev/null | sed -n 's/^PLAN HASH: //p')
expect "the plan hash is stable while nothing changes" test -n "$hash1" -a "$hash1" = "$hash2"

# ---- provision: dry run, approval, apply, idempotence ---------------------------------------------------------------------------------------

setup
out=$(bash "$SCRIPTS/provision.sh" --config "$WORK/awid.env" 2>&1); rc=$?
expect "a dry run succeeds" test "$rc" = 0
expect "a dry run changes nothing" test "$(changes)" = 0
AWID_INFRA_DRY_RUN=0 bash "$SCRIPTS/provision.sh" --config "$WORK/awid.env" > /dev/null 2>&1
expect "AWID_INFRA_DRY_RUN=0 in the environment cannot turn a dry run into an apply" test "$(changes)" = 0
[[ "$out" == *"+ az vm create"* && "$out" == *"--authentication-type ssh"* && "$out" == *"DRY RUN"* ]] && ok "a dry run prints the commands it would run" || no "dry-run commands" "$out"

out=$(bash "$SCRIPTS/provision.sh" --config "$WORK/awid.env" --apply 2>&1); rc=$?
expect "apply without an approval is refused" test "$rc" = 2
out=$(bash "$SCRIPTS/provision.sh" --config "$WORK/awid.env" --apply --approve 0123456789abcdef 2>&1); rc=$?
expect "apply with an approval for another plan is refused" test "$rc" = 3
expect "and changes nothing" test "$(changes)" = 0

hash=$(bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" --no-costs 2> /dev/null | sed -n 's/^PLAN HASH: //p')
out=$(bash "$SCRIPTS/provision.sh" --config "$WORK/awid.env" --apply --approve "$hash" 2>&1); rc=$?
expect "apply with the approved plan's hash succeeds" test "$rc" = 0
first_vm=$(grep -n '^vm create' "$MOCK_CHANGES" | head -1 | cut -d: -f1); first_group=$(grep -n '^group create' "$MOCK_CHANGES" | head -1 | cut -d: -f1)
first_nsg=$(grep -n '^network nsg create' "$MOCK_CHANGES" | head -1 | cut -d: -f1)
expect "groups and network security groups are created before the VMs" test -n "$first_vm" -a "$first_group" -lt "$first_vm" -a "$first_nsg" -lt "$first_vm"
expect "two VMs, one registry, six NSG rules were created" test "$(grep -c '^vm create' "$MOCK_CHANGES")" = 2 -a "$(grep -c '^acr create' "$MOCK_CHANGES")" = 1 -a "$(grep -c '^network nsg rule create' "$MOCK_CHANGES")" = 6
expect "nothing was deleted, resized or replaced" test "$(grep -cE 'delete|resize|redeploy|reimage' "$MOCK_CHANGES")" = 0
expect "no unexpected Azure command was used" test "$(grep -c '^UNHANDLED' "$MOCK_CHANGES")" = 0
expect "no secret-producing command was ever called" test "$(grep -cE 'credential|keys list|create-for-rbac|show-connection-string|generate-sas' "$MOCK_LOG")" = 0

before=$(changes)
out=$(bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" --no-costs 2>&1)
[[ "$out" == *"0 change(s) to make"* ]] && ok "after apply, the plan has nothing left to do" || no "idempotent plan" "$out"
hash=$(sed -n 's/^PLAN HASH: //p' <<< "$out")
bash "$SCRIPTS/provision.sh" --config "$WORK/awid.env" --apply --approve "$hash" > /dev/null 2>&1
expect "a second apply creates nothing (idempotent)" test "$(changes)" = "$before"

# ---- reuse and drift: an existing VM of another size is reported, never resized ------------------------------------------------------------

setup
printf 'Standard_B1s\t1\tSystemAssigned\n' > "$MOCK_STATE/vm|awidtest-deploy-rg|||awidtest-deploy-vm"
printf 'Dynamic\tBasic\n' > "$MOCK_STATE/pip|awidtest-deploy-rg|||awidtest-deploy-vm-ip"
out=$(bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" --no-costs 2>&1)
[[ "$out" == *"drift    vm"*"size is Standard_B1s"* ]] && ok "an existing VM of another size is reported as drift" || no "vm drift" "$out"
[[ "$out" == *"update   public-ip"*"allocation -> Static"* ]] && ok "a dynamic public IP is planned to become static" || no "ip update" "$out"
hash=$(sed -n 's/^PLAN HASH: //p' <<< "$out")
bash "$SCRIPTS/provision.sh" --config "$WORK/awid.env" --apply --approve "$hash" > /dev/null 2>&1
expect "the existing VM was not recreated" test "$(grep -c '^vm create.*awidtest-deploy-vm' "$MOCK_CHANGES")" = 0

# ---- optional parts: the registry issuer waits for the IMDS isolation; backups get least-privilege roles -----------------------------------

setup; printf 'REGISTRY_ISSUER_ENABLED=true\nBACKUP_ENABLED=true\nBACKUP_STORAGE_ACCOUNT=awidtestbackups\n' >> "$WORK/awid.env"
out=$(bash "$SCRIPTS/plan.sh" --config "$WORK/awid.env" --no-costs 2>&1)
[[ "$out" == *"blocked  vm-user-identity"*"imds-isolation"* ]] && ok "the issuer identity is not attached before the IMDS isolation" || no "imds block" "$out"
[[ "$out" == *"create   lock"* && "$out" == *"create   storage-account"* && "$out" == *"manual   gpg-keys"* ]] && ok "backups: lock, storage account and the offline keys are planned" || no "backup plan" "$out"
hash=$(sed -n 's/^PLAN HASH: //p' <<< "$out")
bash "$SCRIPTS/provision.sh" --config "$WORK/awid.env" --apply --approve "$hash" > "$WORK/out" 2>&1
expect "the identity was never attached to a VM" test "$(grep -c 'vm identity assign.*--identities' "$MOCK_LOG")" = 0
grep -q -- '--allow-shared-key-access false' "$MOCK_LOG" && grep -q -- '--default-action Deny' "$MOCK_LOG" && ok "the storage account has shared keys off and a closed firewall" || no "storage settings" "$(grep 'storage account create' "$MOCK_LOG")"
role=$(cat "$MOCK_STATE/last-role-definition.json" 2> /dev/null || true)
[[ "$role" == *'"AssignableScopes": ["/subscriptions/'* && "$role" != *"__"* ]] && ok "custom roles are rendered with a real, narrow assignable scope" || no "role template" "$role"
grep -q 'role assignment create.*--role AWID Backup Uploader.*containers/awid-backups' "$MOCK_LOG" && ok "the backup role is assigned at the container scope only" || no "backup scope" "$(grep 'role assignment create' "$MOCK_LOG")"
grep -q 'role assignment create.*--role AWID Registry Token Issuer.*--scope /subscriptions/.*/awidtestregistry' "$MOCK_LOG" && ok "the issuer role is assigned at the registry scope only" || no "issuer scope" "$(grep 'role assignment create' "$MOCK_LOG")"

# ---- verify.sh ----------------------------------------------------------------------------------------------------------------------------

setup
out=$(bash "$SCRIPTS/verify.sh" --tunnel-domain tunnel.example.test --deploy-domain apps.example.test --expect-ip 203.0.113.10 2>&1); rc=$?
expect "verify passes against a healthy installation" test "$rc" = 0
[[ "$out" == *"Ready (the database answers)"* && "$out" == *"404 tunnel_not_found"* ]] && ok "verify checks /ready and the wildcard routing" || no "verify checks" "$out"
export MOCK_CURL_MODE=badcert
out=$(bash "$SCRIPTS/verify.sh" --tunnel-domain tunnel.example.test 2>&1); rc=$?
expect "a certificate that does not verify fails verify" test "$rc" = 1
[[ "$out" == *"does not verify"* ]] && ok "and is named as a certificate problem" || no "cert failure" "$out"
unset MOCK_CURL_MODE
out=$(bash "$SCRIPTS/verify.sh" --tunnel-domain tunnel.example.test --expect-ip 192.0.2.99 2>&1); rc=$?
expect "DNS pointing elsewhere (a proxy) fails verify" test "$rc" = 1

# ---- secrets-audit.sh -------------------------------------------------------------------------------------------------------------------

setup
mkdir -p "$WORK/checkout/deploy" && printf 'PUBLIC_DOMAIN=tunnel.example.test\nPOSTGRES_PASSWORD=sentinel-value-never-printed\n' > "$WORK/checkout/deploy/.env"
chmod 644 "$WORK/checkout/deploy/.env"
out=$(bash "$SCRIPTS/secrets-audit.sh" --gateway "$WORK/checkout" 2>&1); rc=$?
expect "secrets-audit reports problems" test "$rc" = 1
[[ "$out" != *sentinel-value-never-printed* ]] && ok "secrets-audit never prints a value" || no "value printed" "$out"
[[ "$out" == *"does not define ACME_EMAIL"* ]] && ok "missing keys are named, not their values" || no "missing key" "$out"
if [[ "$(uname -s)" == Linux ]]; then
  [[ "$out" == *"mode 644 (expected 600)"* ]] && ok "a readable .env file is reported" || no "mode check" "$out"
fi

# ---- inventory.sh ---------------------------------------------------------------------------------------------------------------------------

setup; mkdir -p "$WORK/repo" && git -C "$WORK/repo" init -q
bash "$SCRIPTS/inventory.sh" --config "$WORK/awid.env" --out "$WORK/repo/inv" > /dev/null 2>&1; rc=$?
expect "the inventory refuses to write inside a Git working tree" test "$rc" = 2
out=$(bash "$SCRIPTS/inventory.sh" --config "$WORK/awid.env" --out "$WORK/inventory" 2>&1); rc=$?
expect "the inventory is written outside Git" test "$rc" = 0 -a -f "$WORK/inventory/README.txt"
expect "the inventory changed nothing" test "$(changes)" = 0
expect "the inventory never asks Azure for a secret" test "$(grep -cE 'credential|keys list|connection-string|generate-sas' "$MOCK_LOG")" = 0

# ---- static rules -----------------------------------------------------------------------------------------------------------------------------

# Every az COMMAND (at the start of a command, not in a comment or a message) is in lib.sh's wrappers, or a read-only account check.
direct=$(grep -nE '(^|[;&|(]|'"'"'\$\('"'"')[[:space:]]*az [a-z]' "$SCRIPTS"/*.sh | grep -vE '^[^:]+:[0-9]+:[[:space:]]*#'   | grep -vE 'lib\.sh:[0-9]+:.*az "\$@"|az (account show|account list|version|ad signed-in-user show|role assignment list --assignee "\$assignee")' || true)
[[ -z "$direct" ]] && ok "every Azure call goes through az_read / az_change (except read-only account checks)" || no "direct az calls" "$direct"
forbidden=$(grep -nE 'az (acr credential|storage account keys)|create-for-rbac|group delete|vm delete|--yes' "$SCRIPTS"/*.sh | grep -v '^\S*:\s*#' || true)
[[ -z "$forbidden" ]] && ok "no script can delete, or read a credential" || no "forbidden commands" "$forbidden"

rm -rf "$WORK"
printf '\n%d passed, %d failed\n' "$PASSED" "$FAILED"
(( FAILED == 0 ))
