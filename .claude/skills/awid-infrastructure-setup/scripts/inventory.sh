#!/usr/bin/env bash
# Records what an AWID installation consists of in Azure, READ-ONLY, as the starting point of a migration to another
# subscription or account (reference/migration.md). It never reads a secret: no keys, passwords, tokens, connection strings or
# registry credentials are requested, and nothing is changed.
#
#   inventory.sh --config <file> [--out <directory>]
#
# Writes one file per topic into <directory> (default: $HOME/.awid-infra/inventory-<UTC time>), mode 0700/0600. The directory must be
# OUTSIDE any Git working tree: the inventory contains resource ids and public IP addresses that belong to the operator, not to the repository.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "$SCRIPT_DIR/lib.sh"

CONFIG="" OUT=""
while (( $# > 0 )); do
  case "$1" in
    --config) CONFIG="${2:-}"; shift 2 ;;
    --out) OUT="${2:-}"; shift 2 ;;
    -h|--help) sed -n '2,10p' "$0"; exit 0 ;;
    *) die "unknown argument: $1 (see --help)" 2 ;;
  esac
done
[[ -n "$CONFIG" ]] || die "--config <file> is required" 2
require_tool az "Azure CLI"
load_config "$CONFIG"
az account show --query id -o tsv > /dev/null 2>&1 || die "not signed in to Azure: run 'az login'"

OUT="${OUT:-$HOME/.awid-infra/inventory-$(date -u +%Y%m%dT%H%M%SZ)}"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
if git -C "$OUT" rev-parse --is-inside-work-tree > /dev/null 2>&1; then rmdir "$OUT" 2> /dev/null; die "refusing to write the inventory inside a Git working tree ($OUT): choose a directory outside any repository" 2; fi
chmod 700 "$OUT"
umask 077

record() { # file, az args... (read-only)
  local file="$1"; shift
  az_read "$@" -o table > "$OUT/$file" 2> /dev/null || printf '(not available: %s)\n' "$*" > "$OUT/$file"
}

RGS=$(printf '%s\n' "$TUNNEL_RESOURCE_GROUP" "$DEPLOY_RESOURCE_GROUP" "$ACR_RESOURCE_GROUP" "$BACKUP_RESOURCE_GROUP" | sort -u)
{
  printf 'AWID inventory, %s (UTC)\nsubscription %s, region %s\nresource groups: %s\n' "$(date -u '+%Y-%m-%d %H:%M')" "$(mask "$AZ_SUBSCRIPTION_ID")" "$AZ_LOCATION" "$(tr '\n' ' ' <<< "$RGS")"
  printf 'Contains NO secret. The data and secrets to move are listed in reference/migration.md (database dumps, key ring, Caddy data, host files).\n'
} > "$OUT/README.txt"

for rg in $RGS; do
  az_exists group show -n "$rg" || { printf 'resource group %s: does not exist\n' "$rg" >> "$OUT/README.txt"; continue; }
  record "resources-$rg.txt" resource list -g "$rg" --query "[].{name:name,type:type,location:location,sku:sku.name,tags:tags}"
  record "vms-$rg.txt" vm list -g "$rg" -d --query "[].{name:name,size:hardwareProfile.vmSize,os:storageProfile.imageReference.sku,publicIp:publicIps,identity:identity.type,dataDisks:length(storageProfile.dataDisks)}"
  record "disks-$rg.txt" disk list -g "$rg" --query "[].{name:name,sizeGb:diskSizeGb,sku:sku.name,state:diskState}"
  record "public-ips-$rg.txt" network public-ip list -g "$rg" --query "[].{name:name,address:ipAddress,allocation:publicIPAllocationMethod,sku:sku.name}"
  record "nsg-rules-$rg.txt" network nsg list -g "$rg" --query "[].securityRules[].{nsg:id,name:name,priority:priority,access:access,port:destinationPortRange,source:sourceAddressPrefix}"
  record "vnets-$rg.txt" network vnet list -g "$rg" --query "[].{name:name,prefixes:addressSpace.addressPrefixes}"
  record "identities-$rg.txt" identity list -g "$rg" --query "[].{name:name,clientId:clientId}"
  record "locks-$rg.txt" lock list -g "$rg" --query "[].{name:name,level:level}"
  record "storage-$rg.txt" storage account list -g "$rg" --query "[].{name:name,location:location,sku:sku.name,sharedKey:allowSharedKeyAccess,publicBlob:allowBlobPublicAccess,firewall:networkRuleSet.defaultAction}"
  record "role-assignments-$rg.txt" role assignment list -g "$rg" --include-inherited --query "[].{role:roleDefinitionName,principalType:principalType,principalName:principalName,scope:scope}"
done
if is_true "$ACR_ENABLED"; then
  record "acr.txt" acr show -g "$ACR_RESOURCE_GROUP" -n "$ACR_NAME" --query "{name:name,sku:sku.name,loginServer:loginServer,adminUser:adminUserEnabled,location:location}"
  record "acr-repositories.txt" acr repository list -n "$ACR_NAME" --query "length(@)"
  record "acr-usage.txt" acr show-usage -n "$ACR_NAME"
fi
record "custom-roles.txt" role definition list --custom-role-only true --query "[?starts_with(roleName,'AWID')].{name:roleName,scopes:assignableScopes}"

chmod 600 "$OUT"/* 2> /dev/null || true
info "Inventory written to $OUT ($(ls "$OUT" | wc -l | tr -d ' ') files, no secrets). Keep it outside Git; it holds your resource ids and IP addresses."
