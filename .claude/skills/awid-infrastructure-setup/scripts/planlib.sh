# shellcheck shell=bash
# Discovery and planning, shared by plan.sh and provision.sh. SOURCED after lib.sh; never executed.
#
# build_plan asks Azure (read-only) what exists and fills PLAN with one line per resource:
#   ACTION|TYPE|NAME|DETAIL
# ACTION is one of:
#   create   - missing; provision.sh creates it
#   update   - exists but needs a NON-destructive change (static IP allocation, a missing NSG rule, a system identity, a data disk)
#   register - a resource provider that is not registered yet (free)
#   reuse    - exists as required; nothing is done
#   drift    - exists but differs from what AWID needs; REPORTED only, never changed automatically (decide by hand)
#   blocked  - cannot be done yet (a prerequisite is missing); never executed
#   manual   - a step the operator does by hand (it involves a secret or a host); listed so it is not forgotten
# The plan hash covers the configuration and every line, so an approval given for one plan cannot apply another.

PLAN=()
plan_add() { PLAN+=("$1|$2|$3|${4:-}"); }

NSG_RULES=("AllowSshFromAdmin|100|22" "AllowHttp|110|80" "AllowHttps|120|443")
REGISTRY_ROLE_NAME="AWID Registry Token Issuer"
BACKUP_ROLE_NAME="AWID Backup Uploader"

# The first /24 of the VNet prefix: the subnet the VMs use.
subnet_prefix() { local base="${VNET_ADDRESS_PREFIX%/*}"; printf '%s.0/24' "${base%.*}"; }

plan_providers() {
  local ns state
  for ns in Microsoft.Compute Microsoft.Network Microsoft.ContainerRegistry Microsoft.ManagedIdentity Microsoft.Storage Microsoft.Authorization; do
    state=$(az_read provider show -n "$ns" --query registrationState -o tsv || true)
    if [[ "$state" == "Registered" ]]; then plan_add reuse provider "$ns" "registered"; else plan_add register provider "$ns" "${state:-unknown}"; fi
  done
}

plan_group() {
  local rg="$1" location="$2"
  if az_exists group show -n "$rg"; then plan_add reuse resource-group "$rg"; else plan_add create resource-group "$rg" "location=$location"; fi
}

# A VM, its network security group, its static public IP and its VNet. $1 = tunnel | deploy.
plan_vm() {
  local role="$1" rg vm size os_gb rule name prio port existing access range src alloc
  if [[ "$role" == "tunnel" ]]; then rg="$TUNNEL_RESOURCE_GROUP"; vm="$TUNNEL_VM_NAME"; size="$TUNNEL_VM_SIZE"; os_gb="$TUNNEL_OS_DISK_GB"
  else rg="$DEPLOY_RESOURCE_GROUP"; vm="$DEPLOY_VM_NAME"; size="$DEPLOY_VM_SIZE"; os_gb="$DEPLOY_OS_DISK_GB"; fi

  if az_exists network nsg show -g "$rg" -n "$vm-nsg"; then
    plan_add reuse nsg "$rg/$vm-nsg"
    for rule in "${NSG_RULES[@]}"; do
      IFS='|' read -r name prio port <<< "$rule"
      src="Internet"; [[ "$port" == "22" ]] && src="$ADMIN_SOURCE_CIDR"
      existing=$(az_read network nsg rule show -g "$rg" --nsg-name "$vm-nsg" -n "$name" --query "[access,destinationPortRange,sourceAddressPrefix]" -o tsv || true)
      if [[ -z "$existing" ]]; then plan_add update nsg-rule "$rg/$vm-nsg/$name" "allow tcp/$port from $src, priority $prio"
      else
        read -r access range existing_src <<< "$(printf '%s' "$existing" | tr '\t\n' '  ')"
        if [[ "$access" == "Allow" && "$range" == "$port" && "$existing_src" == "$src" ]]; then plan_add reuse nsg-rule "$rg/$vm-nsg/$name"
        else plan_add drift nsg-rule "$rg/$vm-nsg/$name" "is '$access $range from $existing_src', expected 'Allow $port from $src'"; fi
      fi
    done
  else
    plan_add create nsg "$rg/$vm-nsg" "deny by default"
    for rule in "${NSG_RULES[@]}"; do
      IFS='|' read -r name prio port <<< "$rule"
      src="Internet"; [[ "$port" == "22" ]] && src="$ADMIN_SOURCE_CIDR"
      plan_add create nsg-rule "$rg/$vm-nsg/$name" "allow tcp/$port from $src, priority $prio"
    done
  fi

  alloc=$(az_read network public-ip show -g "$rg" -n "$vm-ip" --query "[publicIPAllocationMethod,sku.name]" -o tsv | tr '\t\n' '  ' || true)
  if [[ -z "${alloc// /}" ]]; then plan_add create public-ip "$rg/$vm-ip" "Standard, static"
  elif [[ "$alloc" == Static* ]]; then plan_add reuse public-ip "$rg/$vm-ip" "static"
  else plan_add update public-ip "$rg/$vm-ip" "allocation -> Static (the address may change once, before DNS is set)"; fi

  local prefixes p overlap=""
  prefixes=$(az_read network vnet show -g "$rg" -n "$vm-vnet" --query "addressSpace.addressPrefixes" -o tsv || true)
  if [[ -z "$prefixes" ]]; then plan_add create vnet "$rg/$vm-vnet" "$VNET_ADDRESS_PREFIX, subnet default $(subnet_prefix)"
  else
    for p in $prefixes; do for r in $AWID_DOCKER_RANGES; do cidr_overlap "$p" "$r" && overlap+="$p overlaps $r; "; done; done
    if [[ -n "$overlap" ]]; then plan_add drift vnet "$rg/$vm-vnet" "${overlap}the Docker address plan forbids it (docs/deploy-vm-setup.md)"; else plan_add reuse vnet "$rg/$vm-vnet"; fi
  fi

  local current
  current=$(az_read vm show -g "$rg" -n "$vm" --query "[hardwareProfile.vmSize,length(storageProfile.dataDisks),identity.type]" -o tsv | tr '\t\n' '  ' || true)
  if [[ -z "${current// /}" ]]; then
    local detail="$size, Ubuntu 24.04, ${os_gb} GB $OS_DISK_SKU OS disk, ssh key only, admin $ADMIN_USERNAME"
    [[ "$role" == "deploy" ]] && detail+=", ${DEPLOY_DATA_DISK_GB} GB data disk (XFS pquota, mounted by hand), system-assigned identity"
    plan_add create vm "$rg/$vm" "$detail"
  else
    local cur_size cur_disks cur_identity
    read -r cur_size cur_disks cur_identity <<< "$current"
    if [[ "$cur_size" == "$size" ]]; then plan_add reuse vm "$rg/$vm" "$cur_size"; else plan_add drift vm "$rg/$vm" "size is $cur_size, the configuration says $size (resizing restarts the VM: decide by hand)"; fi
    if [[ "$role" == "deploy" ]]; then
      if [[ "${cur_disks:-0}" == "0" ]]; then plan_add update data-disk "$rg/$vm/data" "attach a new ${DEPLOY_DATA_DISK_GB} GB disk (format XFS with pquota by hand: docs/deploy-vm-setup.md section 2)"; fi
      if [[ "${cur_identity:-}" != *SystemAssigned* ]] && is_true "$BACKUP_ENABLED"; then plan_add update vm-identity "$rg/$vm" "enable the system-assigned identity (backup uploads)"; fi
    fi
  fi
}

plan_acr() {
  local state sku admin mode
  state=$(az_read acr show -g "$ACR_RESOURCE_GROUP" -n "$ACR_NAME" --query "[sku.name,adminUserEnabled,roleAssignmentMode]" -o tsv | tr '\t\n' '  ' || true)
  if [[ -z "${state// /}" ]]; then
    plan_add create acr "$ACR_RESOURCE_GROUP/$ACR_NAME" "Basic, admin user off"
  else
    read -r sku admin mode <<< "$state"
    # docs/registry-operations.md A1: the push-token issuer needs the legacy role-assignment mode (repository ABAC permissions break it)
    if [[ -n "$mode" && "$mode" != "LegacyRegistryPermissions" ]]; then plan_add drift acr "$ACR_RESOURCE_GROUP/$ACR_NAME" "role-assignment mode is $mode, docs/registry-operations.md requires LegacyRegistryPermissions"
    elif [[ "$admin" == "true" ]]; then plan_add drift acr "$ACR_RESOURCE_GROUP/$ACR_NAME" "the admin user is ON: after checking nothing uses it, turn it off with: az acr update --admin-enabled false"
    else plan_add reuse acr "$ACR_RESOURCE_GROUP/$ACR_NAME" "$sku"; fi
  fi
  plan_add manual acr-pull-credential "$DEPLOY_VM_NAME:/etc/awid/acr-credential" "pull-only (AcrPull) credential, created and installed by the operator outside Claude (reference/registry-and-identity.md)"
}

plan_registry_issuer() {
  if az_exists identity show -g "$ACR_RESOURCE_GROUP" -n "$REGISTRY_IDENTITY_NAME"; then plan_add reuse identity "$ACR_RESOURCE_GROUP/$REGISTRY_IDENTITY_NAME"
  else plan_add create identity "$ACR_RESOURCE_GROUP/$REGISTRY_IDENTITY_NAME" "user-assigned"; fi
  local role
  role=$(az_read role definition list --custom-role-only true --name "$REGISTRY_ROLE_NAME" --query "[0].id" -o tsv || true)
  if [[ -n "$role" ]]; then plan_add reuse role-definition "$REGISTRY_ROLE_NAME" "check its assignable scopes include the registry"
  else plan_add create role-definition "$REGISTRY_ROLE_NAME" "templates/registry-issuer-role.json, scoped to the registry only"; fi
  plan_add create role-assignment "$REGISTRY_ROLE_NAME@$ACR_NAME" "to $REGISTRY_IDENTITY_NAME, at the registry scope only (skipped when it exists)"
  if is_true "$IMDS_ISOLATION_CONFIRMED"; then plan_add update vm-user-identity "$TUNNEL_RESOURCE_GROUP/$TUNNEL_VM_NAME" "attach $REGISTRY_IDENTITY_NAME (Tunnel VM only)"
  else plan_add blocked vm-user-identity "$TUNNEL_RESOURCE_GROUP/$TUNNEL_VM_NAME" "apply deploy/imds-isolation on the Tunnel VM first, then set IMDS_ISOLATION_CONFIRMED=true"; fi
}

plan_backup() {
  plan_group "$BACKUP_RESOURCE_GROUP" "$BACKUP_LOCATION"
  local lock
  lock=$(az_read lock list -g "$BACKUP_RESOURCE_GROUP" --query "[?level=='CanNotDelete'] | [0].name" -o tsv || true)
  if [[ -n "$lock" ]]; then plan_add reuse lock "$BACKUP_RESOURCE_GROUP/$lock"; else plan_add create lock "$BACKUP_RESOURCE_GROUP/no-delete" "CanNotDelete, so deleting the Deploy group cannot take the backups"; fi
  local acct
  acct=$(az_read storage account show -g "$BACKUP_RESOURCE_GROUP" -n "$BACKUP_STORAGE_ACCOUNT" --query "[allowSharedKeyAccess,allowBlobPublicAccess,networkRuleSet.defaultAction]" -o tsv | tr '\t\n' '  ' || true)
  if [[ -z "${acct// /}" ]]; then plan_add create storage-account "$BACKUP_RESOURCE_GROUP/$BACKUP_STORAGE_ACCOUNT" "Standard_LRS, shared key off, public blob off, TLS 1.2, firewall Deny"
  else
    local shared public action
    read -r shared public action <<< "$acct"
    if [[ "$shared" == "false" && "$public" == "false" && "$action" == "Deny" ]]; then plan_add reuse storage-account "$BACKUP_RESOURCE_GROUP/$BACKUP_STORAGE_ACCOUNT"
    else plan_add drift storage-account "$BACKUP_RESOURCE_GROUP/$BACKUP_STORAGE_ACCOUNT" "sharedKey=$shared publicBlob=$public firewall=$action (expected false false Deny)"; fi
  fi
  plan_add create storage-ip-rule "$BACKUP_STORAGE_ACCOUNT" "allow the Deploy VM's public IP only (skipped when present)"
  if az_exists storage container-rm show -g "$BACKUP_RESOURCE_GROUP" --storage-account "$BACKUP_STORAGE_ACCOUNT" -n "$BACKUP_CONTAINER"; then plan_add reuse container "$BACKUP_STORAGE_ACCOUNT/$BACKUP_CONTAINER"
  else plan_add create container "$BACKUP_STORAGE_ACCOUNT/$BACKUP_CONTAINER" "private"; fi
  plan_add create lifecycle "$BACKUP_STORAGE_ACCOUNT" "delete blobs ${BACKUP_RETENTION_DAYS} days after their last modification (create-or-update)"
  local role
  role=$(az_read role definition list --custom-role-only true --name "$BACKUP_ROLE_NAME" --query "[0].id" -o tsv || true)
  if [[ -n "$role" ]]; then plan_add reuse role-definition "$BACKUP_ROLE_NAME"; else plan_add create role-definition "$BACKUP_ROLE_NAME" "templates/backup-uploader-role.json: blobs/add/action only"; fi
  plan_add create role-assignment "$BACKUP_ROLE_NAME@$BACKUP_CONTAINER" "to the Deploy VM's system identity, at the container scope only (skipped when it exists)"
  plan_add manual gpg-keys "backup encryption keys" "two OpenPGP key pairs generated OFFLINE by the operator; only the public keys go to the VM (reference/backups-and-restore.md)"
}

build_plan() {
  PLAN=()
  plan_providers
  is_true "$TUNNEL_ENABLED" && plan_group "$TUNNEL_RESOURCE_GROUP" "$AZ_LOCATION"
  is_true "$DEPLOY_ENABLED" && [[ "$DEPLOY_RESOURCE_GROUP" != "$TUNNEL_RESOURCE_GROUP" ]] && plan_group "$DEPLOY_RESOURCE_GROUP" "$AZ_LOCATION"
  if is_true "$ACR_ENABLED" && [[ "$ACR_RESOURCE_GROUP" != "$DEPLOY_RESOURCE_GROUP" && "$ACR_RESOURCE_GROUP" != "$TUNNEL_RESOURCE_GROUP" ]]; then plan_group "$ACR_RESOURCE_GROUP" "$AZ_LOCATION"; fi
  is_true "$TUNNEL_ENABLED" && plan_vm tunnel
  is_true "$DEPLOY_ENABLED" && plan_vm deploy
  is_true "$ACR_ENABLED" && plan_acr
  is_true "$REGISTRY_ISSUER_ENABLED" && plan_registry_issuer
  is_true "$BACKUP_ENABLED" && plan_backup
  return 0
}

# The configuration that matters for the plan, without anything secret (there is nothing secret in it).
config_fingerprint() {
  local k; for k in $(printf '%s\n' "${!AWID_CONFIG_DEFAULTS[@]}" | sort); do printf '%s=%s\n' "$k" "${!k}"; done
}

plan_hash() {
  { printf 'awid-infra-plan v%s\n' "$AWID_INFRA_SKILL_VERSION"; config_fingerprint; printf '%s\n' "${PLAN[@]}"; } | sha256sum | cut -c1-16
}

# Lines that provision.sh executes.
plan_changes() { local line; for line in "${PLAN[@]}"; do [[ "$line" == create\|* || "$line" == update\|* || "$line" == register\|* ]] && printf '%s\n' "$line"; done; return 0; }
