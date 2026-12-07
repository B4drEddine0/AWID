#!/usr/bin/env bash
# Shows what provision.sh would do, what it would cost, and the plan hash that approves it. READ-ONLY: it never changes Azure.
#
#   plan.sh --config <file> [--no-costs] [--show-ids]
#
# Output: one line per resource (create / update / register / reuse / drift / blocked / manual), the estimated monthly list
# price of the billable resources, and "PLAN HASH: <hash>". provision.sh --apply --approve <hash> applies exactly this plan;
# if anything changes (the configuration, or what exists in Azure), the hash changes and the approval no longer matches.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
source "$SCRIPT_DIR/lib.sh"
# shellcheck source=planlib.sh
source "$SCRIPT_DIR/planlib.sh"

CONFIG="" COSTS=1
while (( $# > 0 )); do
  case "$1" in
    --config) CONFIG="${2:-}"; shift 2 ;;
    --no-costs) COSTS=0; shift ;;
    --show-ids) AWID_INFRA_SHOW_IDS=1; shift ;;
    -h|--help) sed -n '2,9p' "$0"; exit 0 ;;
    *) die "unknown argument: $1 (see --help)" 2 ;;
  esac
done
[[ -n "$CONFIG" ]] || die "--config <file> is required" 2

require_tool az "Azure CLI: https://learn.microsoft.com/cli/azure/install-azure-cli"
load_config "$CONFIG"
current=$(az account show --query id -o tsv 2> /dev/null) || die "not signed in to Azure: run 'az login' (preflight.sh checks everything first)"
[[ "$current" == "$AZ_SUBSCRIPTION_ID" ]] || info "note: the CLI's default subscription is $(mask "$current"); every call below targets $(mask "$AZ_SUBSCRIPTION_ID")"

build_plan

# ---- costs (public list prices, USD) ----------------------------------------------------------------------------------------------------

RETAIL="https://prices.azure.com/api/retail/prices"
price_of() { # kind, OData filter
  local kind="$1" filter="$2" json
  command -v python3 > /dev/null 2>&1 || return 1
  json=$(curl -fsS --max-time 20 -G "$RETAIL" --data-urlencode "\$filter=$filter" 2> /dev/null) || return 1
  printf '%s' "$json" | python3 "$SCRIPT_DIR/price.py" "$kind"
}
# The managed disk tier that holds <size> GB for an SKU (pricing is per tier: docs.microsoft.com, managed disks pricing).
disk_tier() {
  local size="$1" sku="$2" letter t gb
  case "$sku" in Standard_LRS) letter=S ;; StandardSSD_LRS) letter=E ;; *) letter=P ;; esac
  for t in "1:4" "2:8" "3:16" "4:32" "6:64" "10:128" "15:256" "20:512" "30:1024" "40:2048" "50:4096"; do
    gb="${t#*:}"; if (( size <= gb )); then printf '%s%s' "$letter" "${t%%:*}"; return; fi
  done
  printf '%s60' "$letter"
}
disk_product() { case "$1" in Standard_LRS) printf 'Standard HDD Managed Disks' ;; StandardSSD_LRS) printf 'Standard SSD Managed Disks' ;; *) printf 'Premium SSD Managed Disks' ;; esac; }

COST_LINES=() TOTAL_NEW="0" TOTAL_ALL="0"
cost_add() { # action, label, monthly or empty
  local action="$1" label="$2" monthly="${3:-}"
  if [[ -z "$monthly" ]]; then COST_LINES+=("$(printf '  %-7s %-58s %s' "$action" "$label" "unknown (see the Azure pricing calculator)")"); return; fi
  COST_LINES+=("$(printf '  %-7s %-58s %8s USD/month' "$action" "$label" "$monthly")")
  TOTAL_ALL=$(awk -v a="$TOTAL_ALL" -v b="$monthly" 'BEGIN { printf "%.2f", a + b }')
  [[ "$action" == "create" || "$action" == "update" ]] && TOTAL_NEW=$(awk -v a="$TOTAL_NEW" -v b="$monthly" 'BEGIN { printf "%.2f", a + b }')
  return 0
}

if (( COSTS == 1 )); then
  for line in "${PLAN[@]}"; do
    IFS='|' read -r action type name detail <<< "$line"
    [[ "$action" =~ ^(create|reuse|update)$ ]] || continue
    case "$type" in
      vm)
        size="$TUNNEL_VM_SIZE"; os="$TUNNEL_OS_DISK_GB"; [[ "$name" == */"$DEPLOY_VM_NAME" ]] && { size="$DEPLOY_VM_SIZE"; os="$DEPLOY_OS_DISK_GB"; }
        cost_add "$action" "VM $name ($size, Linux)" "$(price_of vm "serviceName eq 'Virtual Machines' and armRegionName eq '$AZ_LOCATION' and armSkuName eq '$size' and priceType eq 'Consumption'" || true)"
        tier=$(disk_tier "$os" "$OS_DISK_SKU")
        cost_add "$action" "OS disk ($os GB $OS_DISK_SKU, tier $tier)" "$(price_of disk "serviceName eq 'Storage' and armRegionName eq '$AZ_LOCATION' and productName eq '$(disk_product "$OS_DISK_SKU")' and skuName eq '$tier LRS'" || true)"
        if [[ "$name" == */"$DEPLOY_VM_NAME" && "$action" == "create" ]]; then
          tier=$(disk_tier "$DEPLOY_DATA_DISK_GB" "$OS_DISK_SKU")
          cost_add create "Data disk ($DEPLOY_DATA_DISK_GB GB $OS_DISK_SKU, tier $tier)" "$(price_of disk "serviceName eq 'Storage' and armRegionName eq '$AZ_LOCATION' and productName eq '$(disk_product "$OS_DISK_SKU")' and skuName eq '$tier LRS'" || true)"
        fi ;;
      data-disk)
        tier=$(disk_tier "$DEPLOY_DATA_DISK_GB" "$OS_DISK_SKU")
        cost_add "$action" "Data disk ($DEPLOY_DATA_DISK_GB GB $OS_DISK_SKU, tier $tier)" "$(price_of disk "serviceName eq 'Storage' and armRegionName eq '$AZ_LOCATION' and productName eq '$(disk_product "$OS_DISK_SKU")' and skuName eq '$tier LRS'" || true)" ;;
      public-ip)
        cost_add "$action" "Static public IP $name (Standard)" "$(price_of ip "serviceName eq 'Virtual Network' and armRegionName eq '$AZ_LOCATION' and productName eq 'IP Addresses'" || true)" ;;
      acr)
        cost_add "$action" "Container registry $name (Basic)" "$(price_of acr "serviceName eq 'Container Registry' and armRegionName eq '$AZ_LOCATION' and skuName eq 'Basic'" || true)" ;;
      storage-account)
        COST_LINES+=("$(printf '  %-7s %-58s %s' "$action" "Backup storage $name" "usage-based: a few cents a month for daily dumps (reference/backups-and-restore.md)")") ;;
    esac
  done
fi

# ---- output ----------------------------------------------------------------------------------------------------------------------------

printf 'AWID infrastructure plan (subscription %s, region %s)\n\n' "$(mask "$AZ_SUBSCRIPTION_ID")" "$AZ_LOCATION"
printf '  %-8s %-20s %-55s %s\n' ACTION TYPE NAME DETAIL
for line in "${PLAN[@]}"; do
  IFS='|' read -r action type name detail <<< "$line"
  printf '  %-8s %-20s %-55s %s\n' "$action" "$type" "$name" "$detail"
done
changes=$(plan_changes | wc -l | tr -d ' ')
printf '\n%s change(s) to make. drift/blocked/manual lines are never executed by provision.sh.\n' "$changes"
if (( COSTS == 1 )); then
  printf '\nESTIMATED monthly cost: public list prices (USD, pay-as-you-go, 730 h/month), before taxes, credits, discounts and reservations.\nAn estimate, not a quote: actual charges depend on usage, region and your agreement with Microsoft.\n'
  printf '%s\n' "${COST_LINES[@]}"
  printf '  New monthly cost from this plan: about %s USD. All AWID resources listed: about %s USD.\n' "$TOTAL_NEW" "$TOTAL_ALL"
  printf '  Not included: bandwidth, storage transactions, backup volume, DNS (outside Azure). Set a budget alert (reference/azure-preflight.md).\n'
fi
printf '\nPLAN HASH: %s\n' "$(plan_hash)"
if (( changes > 0 )); then
  printf 'To apply exactly this plan, after the owner of the subscription approves it:\n  bash %s/provision.sh --config %s --apply --approve %s\n' "$SCRIPT_DIR" "$CONFIG" "$(plan_hash)"
fi
