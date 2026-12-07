# shellcheck shell=bash
# Shared helpers for the awid-infrastructure-setup scripts. SOURCED by them, never executed.
#
# Rules every script follows (the tests in ../tests check them):
#   * The configuration file is PARSED, never sourced: only KEY=VALUE lines with known keys are read, so a configuration
#     file cannot run code. Keys that look like secrets are refused: no password, token or key ever goes into it.
#   * Read-only Azure calls go through az_read; every call that changes Azure goes through az_change, which in dry-run
#     mode only prints the command and in apply mode runs it. Nothing else calls az.
#   * Output never contains a secret: the scripts never request one (no `az acr credential show`, no storage keys,
#     no `az ad sp create-for-rbac`), and identifiers are masked unless --show-ids is given.

set -o errexit -o nounset -o pipefail

AWID_INFRA_SKILL_VERSION="1"
AWID_INFRA_DRY_RUN=1   # never taken from the environment: only provision.sh --apply with the approved plan hash turns it off
AWID_INFRA_SHOW_IDS="${AWID_INFRA_SHOW_IDS:-0}"

# Docker address ranges the AWID hosts use (docs/deploy-vm-setup.md, "Docker address plan"). The Azure VNet must not overlap them.
AWID_DOCKER_RANGES="172.17.0.0/16 172.30.0.0/24 172.31.0.0/16"

info() { printf '%s\n' "$*" >&2; }
warn() { printf 'WARN: %s\n' "$*" >&2; }
die() { printf 'ERROR: %s\n' "$1" >&2; exit "${2:-1}"; }

# Masks an identifier (subscription, tenant, object id) to its last 4 characters unless --show-ids was given.
mask() {
  local value="${1:-}"
  if [[ "$AWID_INFRA_SHOW_IDS" == "1" || ${#value} -le 4 ]]; then printf '%s' "$value"; else printf '…%s' "${value: -4}"; fi
}

# ---- configuration -----------------------------------------------------------------------------------------------------------------------

# Every key the configuration may hold, with its default ("" = no default). Anything else is refused.
declare -A AWID_CONFIG_DEFAULTS=(
  [AZ_SUBSCRIPTION_ID]="" [AZ_LOCATION]="" [NAME_PREFIX]="awid" [TAGS]="project=awid managed-by=awid-infrastructure-setup"
  [ADMIN_USERNAME]="awid" [SSH_PUBLIC_KEY_PATH]="" [ADMIN_SOURCE_CIDR]="" [OS_DISK_SKU]="StandardSSD_LRS" [VNET_ADDRESS_PREFIX]="10.20.0.0/16"
  [TUNNEL_ENABLED]="true" [TUNNEL_RESOURCE_GROUP]="" [TUNNEL_VM_NAME]="" [TUNNEL_VM_SIZE]="Standard_B2s" [TUNNEL_OS_DISK_GB]="32" [TUNNEL_DOMAIN]=""
  [DEPLOY_ENABLED]="true" [DEPLOY_RESOURCE_GROUP]="" [DEPLOY_VM_NAME]="" [DEPLOY_VM_SIZE]="Standard_B2ms" [DEPLOY_OS_DISK_GB]="32" [DEPLOY_DATA_DISK_GB]="64" [DEPLOY_DOMAIN]=""
  [ACR_ENABLED]="true" [ACR_NAME]="" [ACR_RESOURCE_GROUP]=""
  [REGISTRY_ISSUER_ENABLED]="false" [REGISTRY_IDENTITY_NAME]="" [IMDS_ISOLATION_CONFIRMED]="false"
  [BACKUP_ENABLED]="false" [BACKUP_RESOURCE_GROUP]="" [BACKUP_LOCATION]="" [BACKUP_STORAGE_ACCOUNT]="" [BACKUP_CONTAINER]="awid-backups" [BACKUP_RETENTION_DAYS]="45"
)

# A key whose NAME suggests a secret. The configuration holds names and sizes only; secrets live on the hosts (docs/configuration.md, "Secrets management").
is_secret_like_key() { [[ "$1" =~ (PASSWORD|SECRET|TOKEN|PRIVATE|CREDENTIAL|CONNECTION|_KEY$|APIKEY) ]]; }

# Parses KEY=VALUE lines into variables. Comments (#) and blank lines are ignored; quotes around a value are removed.
load_config() {
  local file="$1" line key value n=0
  [[ -f "$file" ]] || die "configuration file not found: $file (copy config.example.env and fill it in)"
  for key in "${!AWID_CONFIG_DEFAULTS[@]}"; do printf -v "$key" '%s' "${AWID_CONFIG_DEFAULTS[$key]}"; done
  while IFS= read -r line || [[ -n "$line" ]]; do
    n=$((n + 1))
    line="${line%$'\r'}"
    [[ "$line" =~ ^[[:space:]]*(#|$) ]] && continue
    [[ "$line" =~ ^([A-Z][A-Z0-9_]*)=(.*)$ ]] || die "$file line $n: expected KEY=VALUE"
    key="${BASH_REMATCH[1]}"; value="${BASH_REMATCH[2]}"
    if is_secret_like_key "$key"; then die "$file line $n: '$key' looks like a secret; secrets never go in this file (see reference/secrets.md)"; fi
    [[ -v "AWID_CONFIG_DEFAULTS[$key]" ]] || die "$file line $n: unknown key '$key'"
    if [[ "$value" =~ ^\"(.*)\"$ || "$value" =~ ^\'(.*)\'$ ]]; then value="${BASH_REMATCH[1]}"; fi
    [[ "$value" == *'$('* || "$value" == *'`'* ]] && die "$file line $n: '$key' contains a command substitution"
    printf -v "$key" '%s' "$value"
  done < "$file"
  derive_defaults
  validate_config
}

# Names derived from NAME_PREFIX when not given, so that a minimal configuration is enough.
derive_defaults() {
  : "${TUNNEL_RESOURCE_GROUP:=${NAME_PREFIX}-tunnel-rg}" "${TUNNEL_VM_NAME:=${NAME_PREFIX}-tunnel-vm}"
  : "${DEPLOY_RESOURCE_GROUP:=${NAME_PREFIX}-deploy-rg}" "${DEPLOY_VM_NAME:=${NAME_PREFIX}-deploy-vm}"
  : "${ACR_RESOURCE_GROUP:=${DEPLOY_RESOURCE_GROUP}}" "${REGISTRY_IDENTITY_NAME:=${NAME_PREFIX}-registry-issuer}"
  : "${BACKUP_RESOURCE_GROUP:=${NAME_PREFIX}-backup-rg}" "${BACKUP_LOCATION:=${AZ_LOCATION}}"
}

is_true() { [[ "${1,,}" == "true" ]]; }

valid_cidr() {
  [[ "$1" =~ ^([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})/([0-9]{1,2})$ ]] || return 1
  local i; for i in 1 2 3 4; do (( 10#${BASH_REMATCH[i]} <= 255 )) || return 1; done
  (( 10#${BASH_REMATCH[5]} <= 32 ))
}

validate_config() {
  local problems=()
  [[ "$AZ_SUBSCRIPTION_ID" =~ ^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$ ]] || problems+=("AZ_SUBSCRIPTION_ID must be a subscription id (run preflight.sh --list-subscriptions)")
  [[ "$AZ_LOCATION" =~ ^[a-z0-9]+$ ]] || problems+=("AZ_LOCATION must be an Azure region name such as westeurope")
  [[ "$NAME_PREFIX" =~ ^[a-z][a-z0-9-]{1,20}$ ]] || problems+=("NAME_PREFIX must be 2-21 lower-case letters, digits or '-'")
  [[ "$ADMIN_USERNAME" =~ ^[a-z_][a-z0-9_-]{0,31}$ ]] || problems+=("ADMIN_USERNAME is not a valid Linux user name")
  if [[ -z "$SSH_PUBLIC_KEY_PATH" ]]; then problems+=("SSH_PUBLIC_KEY_PATH is required (a PUBLIC key, *.pub)")
  elif [[ "$SSH_PUBLIC_KEY_PATH" != *.pub ]]; then problems+=("SSH_PUBLIC_KEY_PATH must point to a public key (*.pub), never a private key")
  fi
  if ! valid_cidr "$ADMIN_SOURCE_CIDR"; then problems+=("ADMIN_SOURCE_CIDR must be your own address range, e.g. 203.0.113.7/32")
  elif [[ "$ADMIN_SOURCE_CIDR" == "0.0.0.0/0" || "${ADMIN_SOURCE_CIDR#*/}" -lt 16 ]]; then problems+=("ADMIN_SOURCE_CIDR must not open SSH to the internet (use your own /32, or at most a /16)")
  fi
  valid_cidr "$VNET_ADDRESS_PREFIX" || problems+=("VNET_ADDRESS_PREFIX must be a CIDR")
  local r; for r in $AWID_DOCKER_RANGES; do cidr_overlap "$VNET_ADDRESS_PREFIX" "$r" && problems+=("VNET_ADDRESS_PREFIX $VNET_ADDRESS_PREFIX overlaps the Docker range $r (docs/deploy-vm-setup.md, Docker address plan)"); done
  [[ "$OS_DISK_SKU" =~ ^(Standard_LRS|StandardSSD_LRS|Premium_LRS)$ ]] || problems+=("OS_DISK_SKU must be Standard_LRS, StandardSSD_LRS or Premium_LRS")
  local k; for k in TUNNEL_OS_DISK_GB DEPLOY_OS_DISK_GB DEPLOY_DATA_DISK_GB BACKUP_RETENTION_DAYS; do [[ "${!k}" =~ ^[1-9][0-9]{0,4}$ ]] || problems+=("$k must be a positive number"); done
  for k in TUNNEL_ENABLED DEPLOY_ENABLED ACR_ENABLED REGISTRY_ISSUER_ENABLED IMDS_ISOLATION_CONFIRMED BACKUP_ENABLED; do [[ "${!k,,}" =~ ^(true|false)$ ]] || problems+=("$k must be true or false"); done
  for k in TUNNEL_RESOURCE_GROUP DEPLOY_RESOURCE_GROUP ACR_RESOURCE_GROUP BACKUP_RESOURCE_GROUP; do [[ "${!k}" =~ ^[A-Za-z0-9._()-]{1,90}$ ]] || problems+=("$k is not a valid resource group name"); done
  for k in TUNNEL_VM_NAME DEPLOY_VM_NAME REGISTRY_IDENTITY_NAME; do [[ "${!k}" =~ ^[A-Za-z0-9][A-Za-z0-9-]{0,62}$ ]] || problems+=("$k is not a valid name"); done
  for k in TUNNEL_VM_SIZE DEPLOY_VM_SIZE; do [[ "${!k}" =~ ^Standard_[A-Za-z0-9_]+$ ]] || problems+=("$k must be an Azure VM size such as Standard_B2ms"); done
  is_true "$TUNNEL_ENABLED" && { [[ "$TUNNEL_DOMAIN" =~ ^[a-z0-9.-]+\.[a-z]{2,}$ ]] || problems+=("TUNNEL_DOMAIN must be the tunnel domain, e.g. tunnel.example.com"); }
  is_true "$DEPLOY_ENABLED" && { [[ "$DEPLOY_DOMAIN" =~ ^[a-z0-9.-]+\.[a-z]{2,}$ ]] || problems+=("DEPLOY_DOMAIN must be the Deploy domain, e.g. apps.example.com"); }
  is_true "$ACR_ENABLED" && { [[ "$ACR_NAME" =~ ^[a-z0-9]{5,50}$ ]] || problems+=("ACR_NAME must be 5-50 lower-case letters and digits, globally unique"); }
  if is_true "$BACKUP_ENABLED"; then
    [[ "$BACKUP_STORAGE_ACCOUNT" =~ ^[a-z0-9]{3,24}$ ]] || problems+=("BACKUP_STORAGE_ACCOUNT must be 3-24 lower-case letters and digits, globally unique")
    [[ "$BACKUP_CONTAINER" =~ ^[a-z0-9]([a-z0-9-]{1,61}[a-z0-9])$ ]] || problems+=("BACKUP_CONTAINER is not a valid container name")
    is_true "$DEPLOY_ENABLED" || problems+=("BACKUP_ENABLED needs the Deploy VM (it uploads the backups)")
  fi
  is_true "$REGISTRY_ISSUER_ENABLED" && ! is_true "$ACR_ENABLED" && problems+=("REGISTRY_ISSUER_ENABLED needs ACR_ENABLED")
  local text; for k in "${!AWID_CONFIG_DEFAULTS[@]}"; do text="${!k}"; [[ "$text" == *REPLACE* || "$text" == *"<"* ]] && problems+=("$k still holds a placeholder"); done
  if (( ${#problems[@]} > 0 )); then printf 'ERROR: configuration: %s\n' "${problems[@]}" >&2; exit 2; fi
}

# ---- CIDR arithmetic (no external tools) --------------------------------------------------------------------------------------------------

ip_to_int() { local IFS=.; read -r a b c d <<< "$1"; printf '%d' $(( (10#$a << 24) | (10#$b << 16) | (10#$c << 8) | 10#$d )); }

# True when the two CIDR ranges share at least one address.
cidr_overlap() {
  local a="$1" b="$2" an bn am bm as bs ae be
  an=$(ip_to_int "${a%/*}"); bn=$(ip_to_int "${b%/*}"); am="${a#*/}"; bm="${b#*/}"
  as=$(( an & ((0xFFFFFFFF << (32 - am)) & 0xFFFFFFFF) )); ae=$(( as + (1 << (32 - am)) - 1 ))
  bs=$(( bn & ((0xFFFFFFFF << (32 - bm)) & 0xFFFFFFFF) )); be=$(( bs + (1 << (32 - bm)) - 1 ))
  (( as <= be && bs <= ae ))
}

# ---- Azure calls ------------------------------------------------------------------------------------------------------------------------

require_tool() { command -v "$1" > /dev/null 2>&1 || die "$1 is required ($2)"; }

# A read-only az call. Output is the command's stdout; errors are returned, never printed with their arguments.
az_read() { az "$@" --subscription "$AZ_SUBSCRIPTION_ID" --only-show-errors 2> /dev/null; }

# Whether a resource exists: the show command succeeds and prints something.
az_exists() { local out; out=$(az_read "$@" --query id -o tsv) && [[ -n "$out" ]]; }

# A call that CHANGES Azure. Dry run: print it. Apply: print it, then run it.
az_change() {
  printf '+ az %s\n' "$*" >&2
  if [[ "$AWID_INFRA_DRY_RUN" == "1" ]]; then return 0; fi
  az "$@" --subscription "$AZ_SUBSCRIPTION_ID" --only-show-errors --output none
}

tags_args() { local t; for t in $TAGS; do printf '%s\n' "$t"; done; }
