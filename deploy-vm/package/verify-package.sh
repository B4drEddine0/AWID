#!/usr/bin/env bash
# AWID Deploy package verifier. Read-only: it changes nothing. Used by build-package.sh (before the tarball is made), by install-package.sh (before anything is copied to a host)
# and by CI. It exists so that a missing binary, a truncated or altered file, a framework-dependent build or a stray secret is found BEFORE a service is started.
#
#   verify-package.sh <package directory | package .tar.gz>
#
# Exit 0 = every check passed, 1 = at least one failed (each failure is printed), 2 = usage error.
set -u -o pipefail
export LC_ALL=C

fail_count=0
say() { printf '%s\n' "$*"; }
ok() { say "OK:   $*"; }
bad() { say "FAIL: $*"; fail_count=$((fail_count + 1)); }

[ "$#" -eq 1 ] || { say "usage: verify-package.sh <package directory | package.tar.gz>" >&2; exit 2; }
SRC="$1"

TMP=""
cleanup() { [ -n "${TMP}" ] && rm -rf -- "${TMP}"; }
trap cleanup EXIT

if [ -f "${SRC}" ]; then
  case "${SRC}" in *.tar.gz) ;; *) say "FAIL: ${SRC} is a file but not a .tar.gz" >&2; exit 2 ;; esac
  if [ -f "${SRC}.sha256" ]; then
    if (cd "$(dirname -- "${SRC}")" && sha256sum --check --status -- "$(basename -- "${SRC}").sha256"); then ok "the tarball matches its .sha256"; else bad "the tarball does not match ${SRC}.sha256"; fi
  else
    say "NOTE: no ${SRC}.sha256 next to the tarball; only its inner checksums are verified"
  fi
  TMP="$(mktemp -d)" || exit 2
  tar -xzf "${SRC}" -C "${TMP}" || { say "FAIL: cannot extract ${SRC}" >&2; exit 1; }
  entries=("${TMP}"/*)
  [ "${#entries[@]}" -eq 1 ] && [ -d "${entries[0]}" ] || { say "FAIL: the tarball must contain exactly one top-level directory" >&2; exit 1; }
  DIR="${entries[0]}"
elif [ -d "${SRC}" ]; then
  DIR="$(cd "${SRC}" && pwd -P)"
else
  say "FAIL: ${SRC} is neither a directory nor a file" >&2
  exit 2
fi
NAME="$(basename -- "${DIR}")"

# ---- 1. the manifest ----------------------------------------------------------------------------------------------------------------------------
if [ -f "${DIR}/manifest.json" ]; then
  ok "manifest.json present"
  manifest_value() { sed -n "s/^  \"$1\": \"\\(.*\\)\",\\{0,1\\}\$/\\1/p" "${DIR}/manifest.json" | head -1; }
  version="$(manifest_value version)"
  [ -n "${version}" ] && ok "version ${version}" || bad "manifest.json has no version"
  [ "$(manifest_value runtimeIdentifier)" = "linux-x64" ] && ok "runtime identifier linux-x64" || bad "manifest.json: runtimeIdentifier is not linux-x64"
  grep -q '^  "selfContained": true,\{0,1\}$' "${DIR}/manifest.json" && ok "manifest says self-contained" || bad "manifest.json: selfContained is not true"
  # The directory name is checked only for a freshly built or extracted package (awid-deploy-*); a staged release is named after its version.
  if [ -n "${version}" ] && [[ "${NAME}" == awid-deploy-* ]] && [ "${NAME}" != "awid-deploy-${version}-linux-x64" ]; then bad "directory name '${NAME}' does not match the manifest version (expected awid-deploy-${version}-linux-x64)"; fi
else
  bad "manifest.json is missing"
  version=""
fi

# ---- 2. every file is exactly what was built -----------------------------------------------------------------------------------------------------------
if [ -f "${DIR}/SHA256SUMS" ]; then
  if out="$(cd "${DIR}" && sha256sum --check --quiet SHA256SUMS 2>&1)"; then ok "all files match SHA256SUMS"; else bad "files do not match SHA256SUMS:"; printf '%s\n' "${out}" | sed 's/^/      /' | head -20; fi
  # No file may exist that the checksum list does not know about (an added or planted file), and the list may not name a file that is not there.
  listed="$(cd "${DIR}" && sed 's/^[0-9a-f]\{64\}  //' SHA256SUMS | sort)"
  present="$(cd "${DIR}" && find . -type f ! -name SHA256SUMS | sed 's|^\./||' | sort)"
  extra="$(comm -13 <(printf '%s\n' "${listed}") <(printf '%s\n' "${present}"))"
  [ -z "${extra}" ] && ok "no file outside SHA256SUMS" || { bad "files not covered by SHA256SUMS:"; printf '%s\n' "${extra}" | sed 's/^/      /' | head -10; }
  find "${DIR}" -type l | grep -q . && bad "the package contains symbolic links (not allowed)" || ok "no symbolic links"
else
  bad "SHA256SUMS is missing"
fi

# ---- 3. required content ---------------------------------------------------------------------------------------------------------------------
need() { [ -f "${DIR}/$1" ] && ok "$1" || bad "missing: $1"; }
need_exec() { if [ -f "${DIR}/$1" ] && [ -x "${DIR}/$1" ]; then ok "$1 (executable)"; elif [ -f "${DIR}/$1" ]; then bad "not executable: $1"; else bad "missing: $1"; fi; }

need_exec bin/runtime/awid-runtime
need_exec bin/deploy-api/awid-deploy
for c in runtime:awid-runtime deploy-api:awid-deploy; do
  d="bin/${c%%:*}"; e="${c##*:}"
  need "${d}/${e}.dll"; need "${d}/${e}.deps.json"; need "${d}/${e}.runtimeconfig.json"
  # Self-contained means the .NET runtime itself is in the package: a framework-dependent build would need a runtime on the VM that is not there.
  need "${d}/libcoreclr.so"; need "${d}/libhostfxr.so"; need "${d}/libhostpolicy.so"; need "${d}/System.Private.CoreLib.dll"
  if [ -f "${DIR}/${d}/${e}.runtimeconfig.json" ]; then
    grep -q '"includedFrameworks"' "${DIR}/${d}/${e}.runtimeconfig.json" && ok "${d} is a self-contained build" || bad "${d}: runtimeconfig.json has no includedFrameworks (a framework-dependent build)"
    grep -Eq '"System.Globalization.Invariant": *true' "${DIR}/${d}/${e}.runtimeconfig.json" && ok "${d}: invariant globalization (no ICU needed on the VM)" || bad "${d}: invariant globalization is not enabled"
  fi
done
need bin/deploy-api/awid-runtime.dll   # the Runtime Manager library the Deploy API references (it shares the request/response contract)
need systemd/awid-runtime.service
need systemd/awid-deploy-api.service
need systemd/awid-deploy.tmpfiles.conf
need config/runtime.env.example
need config/deploy-api.env.example
need_exec install/install-package.sh
need_exec install/verify-package.sh

# The units must run the binaries the installer links, with the settings the application needs.
if [ -f "${DIR}/systemd/awid-runtime.service" ]; then
  grep -q '^ExecStart=/usr/local/bin/awid-runtime$' "${DIR}/systemd/awid-runtime.service" && ok "awid-runtime.service runs /usr/local/bin/awid-runtime" || bad "awid-runtime.service: ExecStart is not /usr/local/bin/awid-runtime"
fi
if [ -f "${DIR}/systemd/awid-deploy-api.service" ]; then
  grep -q '^ExecStart=/usr/local/bin/awid-deploy-api$' "${DIR}/systemd/awid-deploy-api.service" && ok "awid-deploy-api.service runs /usr/local/bin/awid-deploy-api" || bad "awid-deploy-api.service: ExecStart is not /usr/local/bin/awid-deploy-api"
  grep -q '^EnvironmentFile=/etc/awid/deploy-api.env$' "${DIR}/systemd/awid-deploy-api.service" && ok "awid-deploy-api.service has a required EnvironmentFile" || bad "awid-deploy-api.service: no required EnvironmentFile=/etc/awid/deploy-api.env"
  for k in Deploy__DeployCoreServiceSecret ConnectionStrings__AwidDeploy; do
    grep -q "^LoadCredential=${k}:/etc/awid/credentials/" "${DIR}/systemd/awid-deploy-api.service" && ok "awid-deploy-api.service loads credential ${k}" || bad "awid-deploy-api.service: no LoadCredential=${k}"
  done
fi

# ---- 4. nothing secret ---------------------------------------------------------------------------------------------------------------------------------
bad_names="$(find "${DIR}" -type f \( -name '*.pfx' -o -name '*.p12' -o -name '*.pem' -o -name '*.key' -o -name '.env' -o -name '.env.*' -o -name 'acr-credential*' -o -name '*.dump' \) | sed "s|^${DIR}/||")"
[ -z "${bad_names}" ] && ok "no key, certificate, credential, env or database-dump files" || { bad "files that must never be packaged:"; printf '%s\n' "${bad_names}" | sed 's/^/      /'; }

text_files="$(find "${DIR}/systemd" "${DIR}/config" "${DIR}/install" -type f 2> /dev/null; find "${DIR}/bin" -type f \( -name 'appsettings*.json' -o -name '*.env' \) 2> /dev/null)"
leak=""
while IFS= read -r f; do
  [ -n "${f}" ] || continue
  if grep -Eq -e '-----BEGIN [A-Z ]*PRIVATE KEY-----' "${f}"; then leak+="${f#"${DIR}"/}: a private key"$'\n'; fi
  # A password written into a connection string or setting must be a visible placeholder (REPLACE..., <...>), never a value.
  if grep -Ei -e 'password *[=:] *[^ ;<R"]' "${f}" | grep -Evi -e 'REPLACE' -e '^[[:space:]]*#' -e 'password *[=:] *"?"?$' > /dev/null 2>&1; then leak+="${f#"${DIR}"/}: a password that is not a placeholder"$'\n'; fi
  if grep -Eq -e '"[A-Za-z]*(Secret|Password|Token|ApiKey)[A-Za-z]*" *: *"[^"]+"' "${f}"; then leak+="${f#"${DIR}"/}: a non-empty secret-looking JSON value"$'\n'; fi
done <<< "${text_files}"
[ -z "${leak}" ] && ok "no secret-looking content in units, configuration and scripts" || { bad "secret-looking content:"; printf '%s' "${leak}" | sed 's/^/      /'; }

say "----"
if [ "${fail_count}" -eq 0 ]; then say "PACKAGE OK: ${NAME}"; exit 0; fi
say "PACKAGE NOT OK: ${fail_count} check(s) failed"
exit 1
