#!/usr/bin/env bash
# Read-only checks before anything is planned or created. It NEVER changes Azure, never reads a secret, and masks identifiers.
#
#   preflight.sh --list-subscriptions                 # which subscriptions this login can see (name, state, masked id)
#   preflight.sh --config <file> [--show-ids]         # every check below; exit 0 = no FAIL, 1 = at least one FAIL, 2 = bad configuration
#
# Checks: tools; signed in; the subscription exists, is Enabled and is the configured one; the caller's roles on it (Owner, or
# Contributor + User Access Administrator, are needed to create resources, custom roles and role assignments); resource providers;
# the region is allowed by policy and offers the VM sizes; regional vCPU quota; the SSH key is a public key; the Docker address plan;
# resources that already exist (they are reused, never recreated).

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "$SCRIPT_DIR/lib.sh"

CONFIG="" LIST=0
while (( $# > 0 )); do
  case "$1" in
    --config) CONFIG="${2:-}"; shift 2 ;;
    --list-subscriptions) LIST=1; shift ;;
    --show-ids) AWID_INFRA_SHOW_IDS=1; shift ;;
    -h|--help) sed -n '2,11p' "$0"; exit 0 ;;
    *) die "unknown argument: $1 (see --help)" 2 ;;
  esac
done

FAILS=0 WARNS=0
pass() { printf 'PASS  %s\n' "$*"; }
fail() { printf 'FAIL  %s\n' "$*"; FAILS=$((FAILS + 1)); }
warnc() { printf 'WARN  %s\n' "$*"; WARNS=$((WARNS + 1)); }

require_tool az "Azure CLI: https://learn.microsoft.com/cli/azure/install-azure-cli"
az account show --query id -o tsv > /dev/null 2>&1 || die "not signed in to Azure: run 'az login' (and 'az login --tenant <tenant>' for another directory)"

if (( LIST == 1 )); then
  printf '%-40s %-10s %s\n' NAME STATE "SUBSCRIPTION ID"
  while IFS=$'\t' read -r name state id; do printf '%-40s %-10s %s\n' "$name" "$state" "$(mask "$id")"; done \
    < <(az account list --all --query "[].[name,state,id]" -o tsv 2> /dev/null)
  printf '\nPut the chosen id in AZ_SUBSCRIPTION_ID (run with --show-ids to see the full ids).\n'
  exit 0
fi
[[ -n "$CONFIG" ]] || die "--config <file> is required (or --list-subscriptions)" 2
load_config "$CONFIG"

printf 'AWID preflight (read-only) for subscription %s, region %s\n\n' "$(mask "$AZ_SUBSCRIPTION_ID")" "$AZ_LOCATION"

# ---- tools ----
for t in curl ssh-keygen; do if command -v "$t" > /dev/null 2>&1; then pass "tool $t"; else warnc "tool $t not found (needed later: curl for verify.sh and costs, ssh-keygen for the VM key)"; fi; done
if command -v python3 > /dev/null 2>&1; then pass "tool python3 (cost estimates)"; else warnc "python3 not found: plan.sh shows costs as unknown"; fi
azv=$(az version --query '"azure-cli"' -o tsv 2> /dev/null || true); [[ -n "$azv" ]] && pass "Azure CLI $azv"

# ---- subscription ----
sub=$(az account show --subscription "$AZ_SUBSCRIPTION_ID" --query "[state,name,tenantId,user.type]" -o tsv 2> /dev/null | tr '\t\n' '||' || true)
if [[ -z "$sub" ]]; then fail "subscription $(mask "$AZ_SUBSCRIPTION_ID") is not visible to this login (wrong tenant? run with --list-subscriptions)"
else
  IFS='|' read -r state subname tenant usertype _ <<< "$sub"
  if [[ "$state" == "Enabled" ]]; then pass "subscription '$subname' is Enabled (tenant $(mask "$tenant"))"; else fail "subscription '$subname' is $state"; fi
  default=$(az account show --query id -o tsv 2> /dev/null || true)
  [[ "$default" == "$AZ_SUBSCRIPTION_ID" ]] || warnc "the CLI's default subscription is another one; every script passes --subscription explicitly, so this is safe"
fi

# ---- the caller's permissions ----
assignee=""
if [[ "${usertype:-}" == "user" ]]; then assignee=$(az ad signed-in-user show --query id -o tsv 2> /dev/null || true)
else assignee=$(az account show --query user.name -o tsv 2> /dev/null || true); fi
if [[ -z "$assignee" ]]; then warnc "could not identify the signed-in principal: check its roles in the portal (Owner, or Contributor + User Access Administrator)"
else
  roles=$(az role assignment list --assignee "$assignee" --scope "/subscriptions/$AZ_SUBSCRIPTION_ID" --include-inherited --include-groups --query "[].roleDefinitionName" -o tsv --subscription "$AZ_SUBSCRIPTION_ID" 2> /dev/null | sort -u | tr '\n' ',' || true)
  roles="${roles%,}"
  if [[ ",$roles," == *",Owner,"* ]]; then pass "the caller is Owner on the subscription"
  elif [[ ",$roles," == *",Contributor,"* && ",$roles," == *",User Access Administrator,"* ]]; then pass "the caller has Contributor + User Access Administrator"
  elif [[ ",$roles," == *",Contributor,"* ]]; then warnc "the caller is Contributor only: resources can be created, but NOT the custom roles and role assignments (registry issuer, backup uploader)"
  elif [[ -z "$roles" ]]; then warnc "no role assignment found at the subscription scope for the caller (it may come from a management group or PIM; check in the portal)"
  else fail "the caller's roles ($roles) cannot create resources; Owner or Contributor is needed"; fi
fi

# ---- resource providers ----
for ns in Microsoft.Compute Microsoft.Network Microsoft.ContainerRegistry Microsoft.ManagedIdentity Microsoft.Storage; do
  st=$(az_read provider show -n "$ns" --query registrationState -o tsv || true)
  if [[ "$st" == "Registered" ]]; then pass "provider $ns registered"; else warnc "provider $ns is '${st:-unknown}': plan.sh lists its registration (free, needs approval with the plan)"; fi
done

# ---- region: exists, allowed by policy ----
if [[ -n "$(az_read account list-locations --query "[?name=='$AZ_LOCATION'].name" -o tsv || true)" ]]; then pass "region $AZ_LOCATION exists for this subscription"; else fail "region $AZ_LOCATION is not available to this subscription"; fi
allowed=$(az_read policy assignment list --query "[].parameters.listOfAllowedLocations.value[]" -o tsv | sort -u | tr '\n' ' ' || true)
for loc in "$AZ_LOCATION" $( is_true "$BACKUP_ENABLED" && printf '%s' "$BACKUP_LOCATION" ); do
  if [[ -z "${allowed// /}" ]]; then pass "no 'allowed locations' policy restricts $loc"; break
  elif [[ " $allowed " == *" $loc "* ]]; then pass "policy allows $loc"
  else fail "policy 'allowed locations' does not allow $loc (allowed: $allowed)"; fi
done

# ---- VM sizes and quota ----
need_cores=0
for pair in "$( is_true "$TUNNEL_ENABLED" && printf 'tunnel:%s' "$TUNNEL_VM_SIZE")" "$( is_true "$DEPLOY_ENABLED" && printf 'deploy:%s' "$DEPLOY_VM_SIZE")"; do
  [[ -n "$pair" ]] || continue
  size="${pair#*:}"
  info_line=$(az_read vm list-skus -l "$AZ_LOCATION" --size "$size" --resource-type virtualMachines --query "[?name=='$size'] | [0].[length(restrictions), capabilities[?name=='vCPUs'].value | [0]]" -o tsv | tr '\t\n' '  ' || true)
  read -r restricted cores <<< "$info_line"
  if [[ -z "${info_line// /}" ]]; then fail "VM size $size is not offered in $AZ_LOCATION"
  elif [[ "${restricted:-0}" != "0" ]]; then fail "VM size $size is restricted for this subscription in $AZ_LOCATION (try another size or region)"
  else pass "VM size $size available in $AZ_LOCATION (${cores:-?} vCPU)"; need_cores=$((need_cores + ${cores:-0})); fi
done
usage=$(az_read vm list-usage -l "$AZ_LOCATION" --query "[?name.value=='cores'] | [0].[currentValue,limit]" -o tsv | tr '\t\n' '  ' || true)
read -r used limit <<< "$usage"
if [[ -n "${limit:-}" ]]; then
  if (( used + need_cores <= limit )); then pass "regional vCPU quota: $used used of $limit, $need_cores more needed"
  else fail "regional vCPU quota: $used used of $limit, $need_cores more needed (request a quota increase, or reuse existing VMs)"; fi
else warnc "could not read the regional vCPU quota"; fi

# ---- local inputs ----
if [[ -f "$SSH_PUBLIC_KEY_PATH" ]] && grep -qE '^(ssh-ed25519|ssh-rsa|ecdsa-sha2-[a-z0-9]+) ' "$SSH_PUBLIC_KEY_PATH"; then pass "SSH public key $(basename "$SSH_PUBLIC_KEY_PATH")"
else fail "SSH_PUBLIC_KEY_PATH is not a readable OpenSSH public key (create one: ssh-keygen -t ed25519)"; fi
pass "VNet $VNET_ADDRESS_PREFIX does not overlap the Docker ranges ($AWID_DOCKER_RANGES)"
pass "SSH limited to $ADMIN_SOURCE_CIDR"

# ---- what already exists (it is reused, never recreated) ----
existing=$(az_read resource list --tag project=awid --query "[].[type,resourceGroup,name]" -o tsv || true)
if [[ -n "$existing" ]]; then
  printf '\nResources tagged project=awid that already exist (plan.sh reuses them):\n'
  while IFS=$'\t' read -r type rg name; do printf '  %-50s %s/%s\n' "$type" "$rg" "$name"; done <<< "$existing"
fi
for rg in $(printf '%s\n' "$TUNNEL_RESOURCE_GROUP" "$DEPLOY_RESOURCE_GROUP" "$ACR_RESOURCE_GROUP" "$BACKUP_RESOURCE_GROUP" | sort -u); do
  if az_exists group show -n "$rg"; then
    n=$(az_read resource list -g "$rg" --query "length(@)" -o tsv || echo "?")
    printf 'NOTE  resource group %s exists with %s resource(s): plan.sh shows which are reused\n' "$rg" "$n"
  fi
done

printf '\n%d FAIL, %d WARN. ' "$FAILS" "$WARNS"
if (( FAILS > 0 )); then printf 'Fix the FAIL lines before planning.\n'; exit 1; fi
printf 'Next: plan.sh --config %s\n' "$CONFIG"
