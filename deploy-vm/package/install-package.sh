#!/usr/bin/env bash
# AWID Deploy package installer, run ON the Deploy VM as root. NOT RUN BY ANYTHING IN THIS REPOSITORY. Stages a verified package, checks the host is ready to start the services,
# switches the active release atomically and rolls back. It never starts or restarts a service, never creates or edits live configuration or credentials, and never overwrites a
# unit or configuration file that differs from the package without being told to.
#
#   install-package.sh stage <package dir | .tar.gz> [--replace-units]   verify, copy to /opt/awid/releases/<version>, install units/examples only where safe
#   install-package.sh check [--release <version>] [--allow-testing-capacity]   read-only: is the host ready to START the services? (accounts, configuration, credentials, directories)
#   install-package.sh activate <version>                                verify the staged release, link /usr/local/bin/awid-runtime and awid-deploy-api, switch /opt/awid/current
#   install-package.sh rollback                                          switch /opt/awid/current back to /opt/awid/previous (after verifying it)
#   install-package.sh status                                            what is staged and active
#
# Exit codes: 0 done / all checks passed; 1 a check or step failed; 2 usage; 3 stage finished but a unit/tmpfiles file differs from the installed one and needs a human decision.
# Secrets: this script never reads a credential file (only its owner, mode and whether it is empty) and prints no configuration VALUE, only key names and verdicts.
#
# Testing only: AWID_ROOT=<dir> makes every host path relative to <dir>; AWID_ALLOW_NONROOT=1 (honoured only with AWID_ROOT) lets a non-root user run it; AWID_SYSTEMCTL, AWID_GETENT,
# AWID_ID and AWID_STAT (used for the data-directory owner check) replace the commands of the same name.
set -euo pipefail
export LC_ALL=C

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="${AWID_ROOT:-}"
OPT="${ROOT}/opt/awid"
RELEASES="${OPT}/releases"
CURRENT="${OPT}/current"
PREVIOUS="${OPT}/previous"
BINDIR="${ROOT}/usr/local/bin"
UNITDIR="${ROOT}/etc/systemd/system"
TMPFILESDIR="${ROOT}/etc/tmpfiles.d"
ETC="${ROOT}/etc/awid"
CREDDIR="${ETC}/credentials"
SYSTEMCTL="${AWID_SYSTEMCTL:-systemctl}"
GETENT="${AWID_GETENT:-getent}"
IDCMD="${AWID_ID:-id}"
STATCMD="${AWID_STAT:-stat}"

say() { printf '%s\n' "$*"; }
die() { printf 'install-package: %s\n' "$*" >&2; exit 1; }
usage() { sed -n '2,17p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//' >&2; exit 2; }

require_root() {
  if [ "${EUID}" -ne 0 ] && ! { [ "${AWID_ALLOW_NONROOT:-}" = "1" ] && [ -n "${ROOT}" ]; }; then die "run as root (sudo)"; fi
}
is_root() { [ "${EUID}" -eq 0 ]; }

VERIFY="${HERE}/verify-package.sh"
[ -x "${VERIFY}" ] || die "verify-package.sh is not next to this script (${VERIFY})"

manifest_version() { sed -n 's/^  "version": "\(.*\)",\{0,1\}$/\1/p' "$1/manifest.json" | head -1; }
valid_version() { [[ "$1" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; }

# Atomically (re)point a symlink: write a new link beside it, then rename over it.
atomic_link() { local target="$1" link="$2" tmp; tmp="${link}.new.$$"; ln -s -- "${target}" "${tmp}"; mv -T -- "${tmp}" "${link}"; }

# ---- stage ---------------------------------------------------------------------------------------------------------------------------------------------
cmd_stage() {
  local pkg="" replace_units=0
  while [ "$#" -gt 0 ]; do
    case "$1" in
      --replace-units) replace_units=1; shift ;;
      -*) usage ;;
      *) [ -z "${pkg}" ] && pkg="$1" || usage; shift ;;
    esac
  done
  [ -n "${pkg}" ] || usage
  require_root

  local dir
  WORK=""
  trap '[ -n "${WORK}" ] && rm -rf -- "${WORK}"; true' EXIT
  say "== verifying the package"
  "${VERIFY}" "${pkg}" || die "the package is not valid; nothing was installed"
  if [ -f "${pkg}" ]; then
    WORK="$(mktemp -d)"; tar -xzf "${pkg}" -C "${WORK}"; dir="$(echo "${WORK}"/*)"
  else
    dir="${pkg%/}"
  fi
  local version; version="$(manifest_version "${dir}")"
  valid_version "${version}" || die "the manifest has no valid version"

  say "== copying release ${version} to ${RELEASES}"
  mkdir -p -- "${RELEASES}" "${ETC}"
  chmod 0755 -- "${OPT}" "${RELEASES}" 2> /dev/null || true
  local target="${RELEASES}/${version}"
  if [ -e "${target}" ]; then
    cmp -s -- "${dir}/SHA256SUMS" "${target}/SHA256SUMS" || die "release ${version} is already staged with DIFFERENT content. A release is never overwritten: build the changed code as a new version."
    say "release ${version} is already staged with identical content; not copied again"
  else
    local tmp="${RELEASES}/.staging-${version}.$$"
    rm -rf -- "${tmp}"
    cp -a -- "${dir}" "${tmp}"
    "${VERIFY}" "${tmp}" > /dev/null || { rm -rf -- "${tmp}"; die "the copy did not verify; nothing was installed"; }
    if is_root; then chown -R root:root -- "${tmp}"; fi
    mv -T -- "${tmp}" "${target}"
    say "staged ${target}"
  fi

  say "== configuration examples (package-owned, always refreshed; live configuration is never touched)"
  for f in runtime.env.example deploy-api.env.example; do install -m 0644 -- "${target}/config/${f}" "${ETC}/${f}"; say "installed ${ETC}/${f}"; done
  mkdir -p -- "${CREDDIR}"; chmod 0700 -- "${CREDDIR}"

  say "== units and tmpfiles (installed only where absent or identical; otherwise written as .new for review)"
  local needs_review=0 changed=0 pair src dst
  for pair in "systemd/awid-runtime.service:${UNITDIR}/awid-runtime.service" \
              "systemd/awid-deploy-api.service:${UNITDIR}/awid-deploy-api.service" \
              "systemd/awid-deploy.tmpfiles.conf:${TMPFILESDIR}/awid-deploy.conf"; do
    src="${target}/${pair%%:*}"; dst="${pair#*:}"
    mkdir -p -- "$(dirname -- "${dst}")"
    if [ ! -e "${dst}" ]; then
      install -m 0644 -- "${src}" "${dst}"; say "installed ${dst}"; changed=1
    elif cmp -s -- "${src}" "${dst}"; then
      say "unchanged ${dst}"
    elif [ "${replace_units}" -eq 1 ]; then
      local backup; backup="${dst}.bak-$(date -u +%Y%m%dT%H%M%SZ)"
      cp -a -- "${dst}" "${backup}"; install -m 0644 -- "${src}" "${dst}"; say "REPLACED ${dst} (previous kept as ${backup})"; changed=1
    else
      install -m 0644 -- "${src}" "${dst}.new"
      say "DIFFERS: ${dst} is not the packaged file. The packaged one is ${dst}.new. Review the difference (diff ${dst} ${dst}.new), then re-run stage with --replace-units, or merge by hand."
      needs_review=1
    fi
  done
  [ "${changed}" -eq 1 ] && "${SYSTEMCTL}" daemon-reload

  say "== done: release ${version} is staged and NOT active, no service was started or restarted"
  say "next: install-package.sh check --release ${version}   (then, when it passes)   install-package.sh activate ${version}"
  [ "${needs_review}" -eq 0 ] || exit 3
}

# ---- check ---------------------------------------------------------------------------------------------------------------------------------------------
FAILS=0
ok() { say "OK:   $*"; }
fail() { say "FAIL: $*"; FAILS=$((FAILS + 1)); }
warn() { say "WARN: $*"; }

env_has() { grep -Eq "^$2=" "$1"; }
env_value() { local v; v="$(sed -n "s/^$2=\\(.*\\)\$/\\1/p" "$1" | tail -1)"; v="${v%\"}"; v="${v#\"}"; printf '%s' "${v}"; }
is_placeholder() { [[ "$1" == *REPLACE* || "$1" == *"<"* ]]; }
is_hex64() { [[ "$1" =~ ^[0-9a-f]{64}$ ]]; }
is_host() { [[ "$1" =~ ^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$ ]]; }

# A file that holds configuration or a secret must be root-owned and not readable by others (0640 or tighter, never group-writable).
file_private() {
  local f="$1" label="$2" mode owner
  [ -f "${f}" ] || { fail "${label}: ${f#"${ROOT}"} does not exist"; return 1; }
  mode="$(stat -c %a "${f}")"; owner="$(stat -c %u "${f}")"
  if [ "${AWID_ALLOW_NONROOT:-}" != "1" ] && [ "${owner}" != "0" ]; then fail "${label}: ${f#"${ROOT}"} is not owned by root"; return 1; fi
  if [ $((8#${mode} & 8#037)) -ne 0 ]; then fail "${label}: ${f#"${ROOT}"} has mode ${mode}; it must be 640 or tighter (no group write, no access for others)"; return 1; fi
  ok "${label}: ${f#"${ROOT}"} (mode ${mode})"
}

# A credential source file: exists, root-owned, 0600 or 0400, not empty. Its CONTENT is never read.
credential_file() {
  local f="$1" label="$2" mode owner
  [ -f "${f}" ] || { fail "${label}: ${f#"${ROOT}"} does not exist (the operator creates it; see docs/deploy-packaging.md)"; return 1; }
  mode="$(stat -c %a "${f}")"; owner="$(stat -c %u "${f}")"
  if [ "${AWID_ALLOW_NONROOT:-}" != "1" ] && [ "${owner}" != "0" ]; then fail "${label}: ${f#"${ROOT}"} is not owned by root"; return 1; fi
  case "${mode}" in 600 | 400) ;; *) fail "${label}: ${f#"${ROOT}"} has mode ${mode}; it must be 600 or 400"; return 1 ;; esac
  [ -s "${f}" ] || { fail "${label}: ${f#"${ROOT}"} is empty"; return 1; }
  ok "${label}: ${f#"${ROOT}"} (mode ${mode}, not empty; content not read)"
}

# A directory that only the Deploy API may enter: mode 0700, owned by awid-deploy-api with the group awid-deploy-api (tmpfiles creates and corrects it). "optional" = not an error when it does not exist.
private_dir() {
  local d="$1" label="$2" mode owner group
  if [ ! -d "${d}" ]; then
    if [ "${3:-}" = "optional" ]; then return 0; fi
    fail "${label} does not exist (systemd-tmpfiles --create creates it from /etc/tmpfiles.d/awid-deploy.conf)"; return 0
  fi
  mode="$("${STATCMD}" -c %a "${d}")"; owner="$("${STATCMD}" -c %U "${d}")"; group="$("${STATCMD}" -c %G "${d}")"
  if [ "${mode}" != "700" ]; then fail "${label} has mode ${mode}; it must be 700 (owner only)"; return 0; fi
  if { [ "${AWID_ALLOW_NONROOT:-}" != "1" ] || [ -n "${AWID_STAT:-}" ]; } && { [ "${owner}" != "awid-deploy-api" ] || [ "${group}" != "awid-deploy-api" ]; }; then fail "${label} is owned by ${owner}:${group}; it must be awid-deploy-api:awid-deploy-api"; return 0; fi
  ok "${label} (mode ${mode}, owner-only)"
}

groups_of() { "${IDCMD}" -nG "$1" 2> /dev/null || true; }
in_groups() { local g; for g in $2; do [ "${g}" = "$1" ] && return 0; done; return 1; }

cmd_check() {
  local release="" allow_testing=0 dir
  while [ "$#" -gt 0 ]; do
    case "$1" in
      --release) release="${2:-}"; shift 2 ;;
      --allow-testing-capacity) allow_testing=1; shift ;;
      *) usage ;;
    esac
  done
  if [ -n "${release}" ]; then dir="${RELEASES}/${release}"; else dir="${CURRENT}"; fi

  say "== release"
  if [ -d "${dir}" ]; then
    "${VERIFY}" "${dir}" > /dev/null && ok "release ${release:-current} verifies (every file matches its checksum, required files present)" || fail "release ${release:-current} does not verify: run ${VERIFY} ${dir#"${ROOT}"}"
  else
    fail "release ${release:-current} is not staged (${dir#"${ROOT}"})"
  fi

  say "== accounts and groups (docs/deploy-vm-setup.md section 5)"
  local g u
  for u in awid-runtime awid-deploy-api; do "${GETENT}" passwd "${u}" > /dev/null 2>&1 && ok "user ${u} exists" || fail "user ${u} does not exist"; done
  for g in docker awid-deploy awid-runtime awid-deploy-api; do "${GETENT}" group "${g}" > /dev/null 2>&1 && ok "group ${g} exists" || fail "group ${g} does not exist"; done
  local rg dg; rg="$(groups_of awid-runtime)"; dg="$(groups_of awid-deploy-api)"
  in_groups docker "${rg}" && ok "awid-runtime is in docker (Docker socket)" || fail "awid-runtime is not in the docker group"
  in_groups awid-deploy "${rg}" && ok "awid-runtime is in awid-deploy (socket group)" || fail "awid-runtime is not in the awid-deploy group"
  in_groups awid-deploy "${dg}" && ok "awid-deploy-api is in awid-deploy (can reach the Runtime Manager socket)" || fail "awid-deploy-api is not in the awid-deploy group"
  in_groups docker "${dg}" && fail "awid-deploy-api is in the docker group: it must not be (root-equivalent access to Docker)" || ok "awid-deploy-api is not in docker"
  in_groups awid-runtime "${dg}" && fail "awid-deploy-api is in the awid-runtime group: it must not be (Caddy admin socket)" || ok "awid-deploy-api is not in awid-runtime"
  in_groups awid-deploy-api "${rg}" && fail "awid-runtime is in the awid-deploy-api group: it must not be (the Deploy API's private data)" || ok "awid-runtime is not in awid-deploy-api"
  # PRIMARY groups: a primary group is a membership that "id -nG" cannot tell apart from a supplementary one. awid-deploy-api must have its OWN primary group (a VM where it was
  # created with awid-deploy as primary group has the service running in the group it shares with the Runtime Manager).
  local pg
  pg="$("${IDCMD}" -gn awid-deploy-api 2> /dev/null || true)"
  [ "${pg}" = "awid-deploy-api" ] && ok "awid-deploy-api's primary group is awid-deploy-api" || fail "awid-deploy-api's primary group is '${pg:-unknown}', not awid-deploy-api (docs/deploy-vm-setup.md section 5: usermod -g awid-deploy-api awid-deploy-api, and keep awid-deploy as a supplementary group)"
  pg="$("${IDCMD}" -gn awid-runtime 2> /dev/null || true)"
  [ "${pg}" = "awid-runtime" ] && ok "awid-runtime's primary group is awid-runtime" || fail "awid-runtime's primary group is '${pg:-unknown}', not awid-runtime (it owns the Caddy admin socket directory through that group)"

  say "== Runtime Manager configuration (${ETC#"${ROOT}"}/runtime.env)"
  local renv="${ETC}/runtime.env" acr=""
  if file_private "${renv}" "runtime.env"; then
    local k v
    for k in Runtime__FirewallExpectedV4Sha256 Runtime__FirewallExpectedV6Sha256; do
      v="$(env_value "${renv}" "${k}")"; is_hex64 "${v}" && ok "${k} is a SHA-256" || fail "${k} is missing or not 64 lower-case hex digits"
    done
    acr="$(env_value "${renv}" Runtime__AcrHostname)"
    if [ -n "${acr}" ] && ! is_placeholder "${acr}" && is_host "${acr}"; then ok "Runtime__AcrHostname is set"; else fail "Runtime__AcrHostname is missing, still the placeholder, or not a lower-case host name"; fi
    v="$(env_value "${renv}" Runtime__QuotaTestImage)"
    if [[ "${v}" =~ @sha256:[0-9a-f]{64}$ ]] && ! is_placeholder "${v}"; then ok "Runtime__QuotaTestImage is pinned by digest"; else fail "Runtime__QuotaTestImage is missing or not pinned by a sha256 digest (operator: pre-pull an official BusyBox by digest)"; fi
    if [ "$(env_value "${renv}" Runtime__CapacityMode)" = "TestingUnlimited" ]; then
      if [ "${allow_testing}" -eq 1 ]; then warn "Runtime__CapacityMode=TestingUnlimited (isolated testing only; never in production)"; else fail "Runtime__CapacityMode=TestingUnlimited: tenants would be admitted without capacity limits (use --allow-testing-capacity only in an isolated test)"; fi
    else
      for k in MaxTenants MaxTotalMemoryMb MaxTotalCpuCores MaxTotalDiskMb MaxImageSizeMb MaxTotalImageStorageMb; do
        v="$(env_value "${renv}" "Runtime__Capacity__${k}")"
        if [[ "${v}" =~ ^[0-9]+(\.[0-9]+)?$ ]] && [[ "${v}" =~ [1-9] ]]; then ok "Runtime__Capacity__${k} is set"; else fail "Runtime__Capacity__${k} is missing or not a positive number (Enforced mode admits no tenant without it; values come from measured VM capacity)"; fi
      done
    fi
  fi
  local builder; builder="$(env_value "${renv}" Runtime__BuilderImage)"
  if [ -n "${builder}" ]; then
    if [[ "${builder}" =~ @sha256:[0-9a-f]{64}$ ]]; then ok "Runtime__BuilderImage is pinned by digest"; else fail "Runtime__BuilderImage must be pinned by digest (…@sha256:<64 hex digits>)"; fi
  fi
  if [ -f "${UNITDIR}/awid-runtime.service" ] && grep -q '^LoadCredential=acr-credential:' "${UNITDIR}/awid-runtime.service"; then
    credential_file "${ETC}/acr-credential" "registry credential" || true
  fi

  say "== Deploy API configuration (${ETC#"${ROOT}"}/deploy-api.env and credentials)"
  local denv="${ETC}/deploy-api.env" v
  if file_private "${denv}" "deploy-api.env"; then
    v="$(env_value "${denv}" ASPNETCORE_URLS)"
    if [ -z "${v}" ] || is_placeholder "${v}"; then fail "ASPNETCORE_URLS is missing or still the placeholder (decide where the service listens: docs/deploy-packaging.md)"
    elif [[ "${v}" =~ ^https?://(0\.0\.0\.0|\+|\*|\[::\]|\[::0\])(:|/|$) ]]; then fail "ASPNETCORE_URLS listens on every address (${v%%:[0-9]*}): use one specific address"
    elif [[ "${v}" =~ ^https?://[^/]+$ ]]; then
      ok "ASPNETCORE_URLS names one specific address"
      [ "${v}" = "http://172.30.0.1:9090" ] || warn "ASPNETCORE_URLS is not http://172.30.0.1:9090: the ufw rule (before.rules.deploy-api.awid) and the Caddy upstream assume exactly that address"
    else fail "ASPNETCORE_URLS is not a plain http(s)://address:port"; fi
    v="$(env_value "${denv}" Deploy__CoreUrl)"
    if [ -z "${v}" ] || is_placeholder "${v}"; then fail "Deploy__CoreUrl is missing or still the placeholder"
    elif [[ "${v}" != https://* ]]; then fail "Deploy__CoreUrl must be an https:// URL"
    elif [[ "${v}" == */ ]]; then fail "Deploy__CoreUrl must not end with '/' (the paths are appended with a leading '/')"
    else ok "Deploy__CoreUrl is set"; fi
    v="$(env_value "${denv}" Deploy__GatewayDeployServiceTokenSha256)"; is_hex64 "${v}" && ok "Deploy__GatewayDeployServiceTokenSha256 is a SHA-256" || fail "Deploy__GatewayDeployServiceTokenSha256 is missing or not 64 lower-case hex digits"
    v="$(env_value "${denv}" Deploy__AcrHostname)"
    if [ -z "${v}" ] || is_placeholder "${v}" || ! is_host "${v}"; then fail "Deploy__AcrHostname is missing, still the placeholder, or not a lower-case host name"
    elif [ -n "${acr}" ] && [ "${v}" != "${acr}" ]; then fail "Deploy__AcrHostname differs from Runtime__AcrHostname (they must be the same registry)"
    else ok "Deploy__AcrHostname is set and equals the Runtime Manager's"; fi
    v="$(env_value "${denv}" Deploy__PublicRegistryHost)"
    if [ -z "${v}" ]; then warn "Deploy__PublicRegistryHost is not set: users are shown the registry's own name"
    elif is_placeholder "${v}" || ! is_host "${v}"; then fail "Deploy__PublicRegistryHost is still the placeholder or not a lower-case host name"
    else ok "Deploy__PublicRegistryHost is set"; fi
    for k in Deploy__DeployCoreServiceSecret ConnectionStrings__AwidDeploy; do
      env_has "${denv}" "${k}" && fail "${k} is in deploy-api.env: secrets are systemd credentials only (remove the line and create the credential file)" || ok "${k} is not in deploy-api.env"
    done
  fi
  credential_file "${CREDDIR}/deploy-core-service-secret" "Deploy API secret for the Core API" || true
  credential_file "${CREDDIR}/deploy-db-connection-string" "Deploy API database connection string" || true

  say "== the Deploy API's private data directory (owner-only: the Runtime Manager must not be able to read it)"
  private_dir "${ROOT}/var/lib/awid-deploy" "/var/lib/awid-deploy"
  private_dir "${ROOT}/var/lib/awid-deploy/keys" "/var/lib/awid-deploy/keys" optional
  private_dir "${ROOT}/var/lib/awid-deploy/cert" "/var/lib/awid-deploy/cert" optional
  private_dir "${ROOT}/var/lib/awid-deploy/sources" "/var/lib/awid-deploy/sources" optional

  say "== directories, units, binaries"
  [ -d "${ROOT}/run/awid-runtime" ] && ok "/run/awid-runtime exists" || fail "/run/awid-runtime does not exist (systemd-tmpfiles --create creates it from /etc/tmpfiles.d/awid-deploy.conf)"
  local pair src dst
  for pair in "awid-runtime.service:${UNITDIR}/awid-runtime.service" "awid-deploy-api.service:${UNITDIR}/awid-deploy-api.service" "awid-deploy.tmpfiles.conf:${TMPFILESDIR}/awid-deploy.conf"; do
    src="${dir}/systemd/${pair%%:*}"; dst="${pair#*:}"
    if [ ! -f "${dst}" ]; then fail "${dst#"${ROOT}"} is not installed (stage installs it)"
    elif [ -f "${src}" ] && ! cmp -s -- "${src}" "${dst}"; then warn "${dst#"${ROOT}"} differs from the packaged file"
    else ok "${dst#"${ROOT}"}"; fi
  done
  local l
  for l in "awid-runtime:/opt/awid/current/bin/runtime/awid-runtime" "awid-deploy-api:/opt/awid/current/bin/deploy-api/awid-deploy"; do
    if [ -L "${BINDIR}/${l%%:*}" ] && [ "$(readlink "${BINDIR}/${l%%:*}")" = "${l#*:}" ]; then ok "/usr/local/bin/${l%%:*} -> ${l#*:}"; else fail "/usr/local/bin/${l%%:*} is not the link to ${l#*:} (activate creates it)"; fi
  done
  [ -x "${CURRENT}/bin/runtime/awid-runtime" ] && [ -x "${CURRENT}/bin/deploy-api/awid-deploy" ] && ok "the active release has both executables" || fail "no active release with both executables (activate first)"

  say "----"
  if [ "${FAILS}" -eq 0 ]; then say "CHECK PASSED: the host is ready to start the services (this is not a live validation)"; exit 0; fi
  say "CHECK FAILED: ${FAILS} problem(s); the services would not start correctly"
  exit 1
}

# ---- activate / rollback / status ---------------------------------------------------------------------------------------------------------------------
current_version() { [ -L "${CURRENT}" ] && basename -- "$(readlink "${CURRENT}")" || true; }
previous_version() { [ -L "${PREVIOUS}" ] && basename -- "$(readlink "${PREVIOUS}")" || true; }

link_binaries() {
  local pair name want have
  for pair in "awid-runtime:/opt/awid/current/bin/runtime/awid-runtime" "awid-deploy-api:/opt/awid/current/bin/deploy-api/awid-deploy"; do
    name="${pair%%:*}"; want="${pair#*:}"
    mkdir -p -- "${BINDIR}"
    if [ -L "${BINDIR}/${name}" ]; then
      have="$(readlink "${BINDIR}/${name}")"
      if [ "${have}" = "${want}" ]; then continue; fi
      die "${BINDIR#"${ROOT}"}/${name} is a link to ${have}, not to ${want}. It was not created by this installer; remove or fix it yourself."
    elif [ -e "${BINDIR}/${name}" ]; then
      die "${BINDIR#"${ROOT}"}/${name} exists and is not a link: it is not overwritten. Move it away first."
    fi
    ln -s -- "${want}" "${BINDIR}/${name}"; say "linked /usr/local/bin/${name} -> ${want}"
  done
}

switch_to() {
  local version="$1" old
  old="$(current_version)"
  link_binaries
  if [ "${old}" = "${version}" ]; then say "release ${version} is already active"; return 0; fi
  [ -n "${old}" ] && atomic_link "${old:+releases/${old}}" "${PREVIOUS}"
  atomic_link "releases/${version}" "${CURRENT}"
  say "active release: ${version}${old:+ (previous: ${old})}"
}

cmd_activate() {
  [ "$#" -eq 1 ] || usage
  local version="$1"
  valid_version "${version}" || usage
  require_root
  [ -d "${RELEASES}/${version}" ] || die "release ${version} is not staged (run stage first)"
  "${VERIFY}" "${RELEASES}/${version}" > /dev/null || die "release ${version} no longer verifies; it was not activated"
  switch_to "${version}"
  "${SYSTEMCTL}" daemon-reload
  say "NOT restarted. When ready (Runtime Manager first, then the Deploy API):"
  say "  systemctl restart awid-runtime && systemctl is-active awid-runtime"
  say "  systemctl restart awid-deploy-api && systemctl is-active awid-deploy-api"
  say "rollback: install-package.sh rollback"
}

cmd_rollback() {
  [ "$#" -eq 0 ] || usage
  require_root
  local prev; prev="$(previous_version)"
  [ -n "${prev}" ] || die "there is no previous release to roll back to"
  [ -d "${RELEASES}/${prev}" ] || die "the previous release ${prev} is no longer on disk"
  "${VERIFY}" "${RELEASES}/${prev}" > /dev/null || die "the previous release ${prev} no longer verifies; not rolled back"
  local cur; cur="$(current_version)"
  atomic_link "releases/${cur}" "${PREVIOUS}"
  atomic_link "releases/${prev}" "${CURRENT}"
  say "active release: ${prev} (was ${cur}); the units and configuration are NOT rolled back"
  say "NOT restarted: systemctl restart awid-runtime awid-deploy-api"
}

cmd_status() {
  [ "$#" -eq 0 ] || usage
  say "current:  $(current_version || true)"
  say "previous: $(previous_version || true)"
  say "staged:   $(ls -1 -- "${RELEASES}" 2> /dev/null | grep -v '^\.' | tr '\n' ' ')"
}

[ "$#" -ge 1 ] || usage
command="$1"; shift
case "${command}" in
  stage) cmd_stage "$@" ;;
  check) cmd_check "$@" ;;
  activate) cmd_activate "$@" ;;
  rollback) cmd_rollback "$@" ;;
  status) cmd_status "$@" ;;
  *) usage ;;
esac
