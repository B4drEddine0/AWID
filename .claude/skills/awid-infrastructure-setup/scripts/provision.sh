#!/usr/bin/env bash
# Creates the Azure resources AWID needs, exactly as plan.sh shows them. DRY RUN unless --apply is given.
#
#   provision.sh --config <file>                                   # dry run: prints every az command it would run, changes nothing
#   provision.sh --config <file> --apply --approve <plan hash>     # applies, after the subscription owner approved that plan
#
# Safety:
#   * --apply needs the hash plan.sh printed. The plan is recomputed first; if the configuration or what exists in Azure changed since,
#     the hash differs and nothing is done. An approval is valid for one plan only.
#   * Only create / update / register lines are executed, and each resource is checked again just before it is created (idempotent:
#     running it twice creates nothing the second time). drift / blocked / manual lines are never executed.
#   * It never deletes, never resizes, never replaces a resource, and never creates or prints a secret.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SKILL_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
# shellcheck source=lib.sh
source "$SCRIPT_DIR/lib.sh"
# shellcheck source=planlib.sh
source "$SCRIPT_DIR/planlib.sh"

CONFIG="" APPLY=0 APPROVE=""
while (( $# > 0 )); do
  case "$1" in
    --config) CONFIG="${2:-}"; shift 2 ;;
    --apply) APPLY=1; shift ;;
    --approve) APPROVE="${2:-}"; shift 2 ;;
    --show-ids) AWID_INFRA_SHOW_IDS=1; shift ;;
    -h|--help) sed -n '2,15p' "$0"; exit 0 ;;
    *) die "unknown argument: $1 (see --help)" 2 ;;
  esac
done
[[ -n "$CONFIG" ]] || die "--config <file> is required" 2

require_tool az "Azure CLI"
load_config "$CONFIG"
[[ -f "$SSH_PUBLIC_KEY_PATH" ]] || die "SSH_PUBLIC_KEY_PATH does not exist: $SSH_PUBLIC_KEY_PATH"
grep -qE '^(ssh-ed25519|ssh-rsa|ecdsa-sha2-[a-z0-9]+) ' "$SSH_PUBLIC_KEY_PATH" || die "SSH_PUBLIC_KEY_PATH is not an OpenSSH public key"
az account show --query id -o tsv > /dev/null 2>&1 || die "not signed in to Azure: run 'az login'"

build_plan
HASH=$(plan_hash)

if (( APPLY == 1 )); then
  [[ -n "$APPROVE" ]] || die "--apply needs --approve <plan hash>: run plan.sh, get the plan approved, then pass its hash" 2
  [[ "$APPROVE" == "$HASH" ]] || die "the plan changed since it was approved (approved $APPROVE, now $HASH). Run plan.sh again and get the new plan approved." 3
  AWID_INFRA_DRY_RUN=0
  info "Applying plan $HASH to subscription $(mask "$AZ_SUBSCRIPTION_ID")."
else
  AWID_INFRA_DRY_RUN=1
  info "DRY RUN (plan $HASH): nothing is changed. These are the commands --apply would run:"
fi

mapfile -t TAG_ARGS < <(tags_args)
TMP_DIR=$(mktemp -d)
trap 'rm -rf "$TMP_DIR"' EXIT

# ---- helpers that need ids which exist only after an earlier step (shown as <...> in a dry run) --------------------------------------------

id_or_placeholder() { # description, az show args...
  local what="$1"; shift
  local id; id=$(az_read "$@" --query id -o tsv || true)
  if [[ -n "$id" ]]; then printf '%s' "$id"; else printf '<id of %s>' "$what"; fi
}
principal_or_placeholder() { # description, az args that print a principal id...
  local what="$1"; shift
  local id; id=$(az_read "$@" -o tsv || true)
  if [[ -n "$id" ]]; then printf '%s' "$id"; else printf '<principal of %s>' "$what"; fi
}
render_template() { # template, output, KEY=VALUE...
  local template="$SKILL_DIR/templates/$1" out="$2"; shift 2
  local text; text=$(< "$template")
  local pair; for pair in "$@"; do text="${text//__${pair%%=*}__/${pair#*=}}"; done
  printf '%s\n' "$text" > "$out"
}
assign_role() { # role name, principal, scope
  local role="$1" principal="$2" scope="$3" existing=""
  if [[ "$principal" != \<* && "$scope" != \<* ]]; then
    existing=$(az_read role assignment list --assignee-object-id "$principal" --role "$role" --scope "$scope" --query "[0].id" -o tsv || true)
  fi
  if [[ -n "$existing" ]]; then info "  role assignment '$role' exists: skipped"; return 0; fi
  az_change role assignment create --assignee-object-id "$principal" --assignee-principal-type ServicePrincipal --role "$role" --scope "$scope"
}

vm_rg() { [[ "$1" == "$DEPLOY_VM_NAME" ]] && printf '%s' "$DEPLOY_RESOURCE_GROUP" || printf '%s' "$TUNNEL_RESOURCE_GROUP"; }

# ---- one function per resource type ----------------------------------------------------------------------------------------------------

do_change() {
  local action="$1" type="$2" name="$3" rg res sub vm rule prio port src
  case "$type" in
    provider) az_change provider register -n "$name" --wait ;;
    resource-group)
      az_exists group show -n "$name" && { info "  $name exists: skipped"; return; }
      local loc="$AZ_LOCATION"; [[ "$name" == "$BACKUP_RESOURCE_GROUP" ]] && loc="$BACKUP_LOCATION"
      az_change group create -n "$name" -l "$loc" --tags "${TAG_ARGS[@]}" ;;
    nsg)
      rg="${name%%/*}"; res="${name#*/}"
      az_exists network nsg show -g "$rg" -n "$res" && { info "  $name exists: skipped"; return; }
      az_change network nsg create -g "$rg" -n "$res" -l "$AZ_LOCATION" --tags "${TAG_ARGS[@]}" ;;
    nsg-rule)
      IFS='/' read -r rg res rule <<< "$name"
      az_exists network nsg rule show -g "$rg" --nsg-name "$res" -n "$rule" && { info "  $name exists: skipped"; return; }
      local entry; for entry in "${NSG_RULES[@]}"; do [[ "$entry" == "$rule|"* ]] && IFS='|' read -r _ prio port <<< "$entry"; done
      src="Internet"; [[ "$port" == "22" ]] && src="$ADMIN_SOURCE_CIDR"
      az_change network nsg rule create -g "$rg" --nsg-name "$res" -n "$rule" --priority "$prio" --direction Inbound --access Allow --protocol Tcp \
        --source-address-prefixes "$src" --source-port-ranges '*' --destination-address-prefixes '*' --destination-port-ranges "$port" ;;
    public-ip)
      rg="${name%%/*}"; res="${name#*/}"
      if [[ "$action" == "update" ]]; then az_change network public-ip update -g "$rg" -n "$res" --allocation-method Static; return; fi
      az_exists network public-ip show -g "$rg" -n "$res" && { info "  $name exists: skipped"; return; }
      az_change network public-ip create -g "$rg" -n "$res" -l "$AZ_LOCATION" --sku Standard --allocation-method Static --version IPv4 --tags "${TAG_ARGS[@]}" ;;
    vnet)
      rg="${name%%/*}"; res="${name#*/}"
      az_exists network vnet show -g "$rg" -n "$res" && { info "  $name exists: skipped"; return; }
      az_change network vnet create -g "$rg" -n "$res" -l "$AZ_LOCATION" --address-prefixes "$VNET_ADDRESS_PREFIX" --subnet-name default --subnet-prefixes "$(subnet_prefix)" --tags "${TAG_ARGS[@]}" ;;
    vm)
      rg="${name%%/*}"; vm="${name#*/}"
      az_exists vm show -g "$rg" -n "$vm" && { info "  $name exists: skipped"; return; }
      local size="$TUNNEL_VM_SIZE" os="$TUNNEL_OS_DISK_GB" extra=()
      if [[ "$vm" == "$DEPLOY_VM_NAME" ]]; then size="$DEPLOY_VM_SIZE"; os="$DEPLOY_OS_DISK_GB"; extra=(--data-disk-sizes-gb "$DEPLOY_DATA_DISK_GB" --assign-identity "[system]"); fi
      az_change vm create -g "$rg" -n "$vm" -l "$AZ_LOCATION" --image Ubuntu2404 --size "$size" --admin-username "$ADMIN_USERNAME" \
        --ssh-key-values "$SSH_PUBLIC_KEY_PATH" --authentication-type ssh --public-ip-address "$vm-ip" --nsg "$vm-nsg" --vnet-name "$vm-vnet" --subnet default \
        --os-disk-size-gb "$os" --storage-sku "$OS_DISK_SKU" "${extra[@]}" --tags "${TAG_ARGS[@]}" ;;
    data-disk)
      IFS='/' read -r rg vm _ <<< "$name"
      az_change vm disk attach -g "$rg" --vm-name "$vm" --name "$vm-data" --new --size-gb "$DEPLOY_DATA_DISK_GB" --sku "$OS_DISK_SKU" ;;
    vm-identity)
      rg="${name%%/*}"; vm="${name#*/}"
      az_change vm identity assign -g "$rg" -n "$vm" ;;
    acr)
      rg="${name%%/*}"; res="${name#*/}"
      az_exists acr show -g "$rg" -n "$res" && { info "  $name exists: skipped"; return; }
      az_change acr create -g "$rg" -n "$res" -l "$AZ_LOCATION" --sku Basic --admin-enabled false --tags "${TAG_ARGS[@]}" ;;
    identity)
      rg="${name%%/*}"; res="${name#*/}"
      az_exists identity show -g "$rg" -n "$res" && { info "  $name exists: skipped"; return; }
      az_change identity create -g "$rg" -n "$res" -l "$AZ_LOCATION" --tags "${TAG_ARGS[@]}" ;;
    role-definition)
      if [[ -n "$(az_read role definition list --custom-role-only true --name "$name" --query "[0].id" -o tsv || true)" ]]; then info "  role '$name' exists: skipped"; return; fi
      local scope file="$TMP_DIR/role.json"
      if [[ "$name" == "$REGISTRY_ROLE_NAME" ]]; then
        scope=$(id_or_placeholder "the registry $ACR_NAME" acr show -g "$ACR_RESOURCE_GROUP" -n "$ACR_NAME")
        render_template registry-issuer-role.json "$file" "ASSIGNABLE_SCOPE=$scope"
      else
        scope="/subscriptions/$AZ_SUBSCRIPTION_ID/resourceGroups/$BACKUP_RESOURCE_GROUP"
        render_template backup-uploader-role.json "$file" "ASSIGNABLE_SCOPE=$scope"
      fi
      az_change role definition create --role-definition "@$file" ;;
    role-assignment)
      local role="${name%@*}" principal scope
      if [[ "$role" == "$REGISTRY_ROLE_NAME" ]]; then
        principal=$(principal_or_placeholder "$REGISTRY_IDENTITY_NAME" identity show -g "$ACR_RESOURCE_GROUP" -n "$REGISTRY_IDENTITY_NAME" --query principalId)
        scope=$(id_or_placeholder "the registry $ACR_NAME" acr show -g "$ACR_RESOURCE_GROUP" -n "$ACR_NAME")
      else
        principal=$(principal_or_placeholder "the Deploy VM's identity" vm show -g "$DEPLOY_RESOURCE_GROUP" -n "$DEPLOY_VM_NAME" --query identity.principalId)
        scope="/subscriptions/$AZ_SUBSCRIPTION_ID/resourceGroups/$BACKUP_RESOURCE_GROUP/providers/Microsoft.Storage/storageAccounts/$BACKUP_STORAGE_ACCOUNT/blobServices/default/containers/$BACKUP_CONTAINER"
      fi
      assign_role "$role" "$principal" "$scope" ;;
    vm-user-identity)
      rg="${name%%/*}"; vm="${name#*/}"
      az_change vm identity assign -g "$rg" -n "$vm" --identities "$(id_or_placeholder "$REGISTRY_IDENTITY_NAME" identity show -g "$ACR_RESOURCE_GROUP" -n "$REGISTRY_IDENTITY_NAME")" ;;
    lock)
      rg="${name%%/*}"; res="${name#*/}"
      az_change lock create -g "$rg" -n "$res" --lock-type CanNotDelete --notes "AWID backups: deleting needs this lock removed first" ;;
    storage-account)
      rg="${name%%/*}"; res="${name#*/}"
      az_exists storage account show -g "$rg" -n "$res" && { info "  $name exists: skipped"; return; }
      az_change storage account create -g "$rg" -n "$res" -l "$BACKUP_LOCATION" --sku Standard_LRS --kind StorageV2 --access-tier Hot --min-tls-version TLS1_2 \
        --https-only true --allow-blob-public-access false --allow-shared-key-access false --default-action Deny --bypass None --tags "${TAG_ARGS[@]}" ;;
    storage-ip-rule)
      local ip; ip=$(az_read network public-ip show -g "$DEPLOY_RESOURCE_GROUP" -n "$DEPLOY_VM_NAME-ip" --query ipAddress -o tsv || true)
      [[ -n "$ip" ]] || ip="<public IP of $DEPLOY_VM_NAME>"
      if [[ "$ip" != \<* ]] && [[ -n "$(az_read storage account network-rule list -g "$BACKUP_RESOURCE_GROUP" --account-name "$name" --query "ipRules[?ipAddressOrRange=='$ip'] | [0].ipAddressOrRange" -o tsv || true)" ]]; then
        info "  the storage firewall already allows the Deploy VM: skipped"; return
      fi
      az_change storage account network-rule add -g "$BACKUP_RESOURCE_GROUP" --account-name "$name" --ip-address "$ip" ;;
    container)
      res="${name#*/}"
      az_exists storage container-rm show -g "$BACKUP_RESOURCE_GROUP" --storage-account "$BACKUP_STORAGE_ACCOUNT" -n "$res" && { info "  $name exists: skipped"; return; }
      az_change storage container-rm create -g "$BACKUP_RESOURCE_GROUP" --storage-account "$BACKUP_STORAGE_ACCOUNT" -n "$res" --public-access off ;;
    lifecycle)
      render_template lifecycle-policy.json "$TMP_DIR/lifecycle.json" "DAYS=$BACKUP_RETENTION_DAYS" "CONTAINER=$BACKUP_CONTAINER"
      az_change storage account management-policy create -g "$BACKUP_RESOURCE_GROUP" --account-name "$name" --policy "@$TMP_DIR/lifecycle.json" ;;
    *) die "internal: no handler for $type" ;;
  esac
}

count=0
while IFS='|' read -r action type name detail; do
  [[ -n "$action" ]] || continue
  info "[$action] $type $name"
  do_change "$action" "$type" "$name"
  count=$((count + 1))
done < <(plan_changes)

if (( count == 0 )); then info "Nothing to change: every resource of the plan exists."; fi
if (( APPLY == 1 )); then
  info "Done: $count change(s) applied. Next: run plan.sh again (it must show no create/update line), then the manual steps it lists and reference/deploy-and-verify.md."
else
  info "Dry run complete: $count change(s) would be made. Show the plan (plan.sh) to the subscription owner; apply only with their approval."
fi
