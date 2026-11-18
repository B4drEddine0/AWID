#!/usr/bin/env bash
# AWID Deploy package builder: publishes the Runtime Manager and the Deploy API as self-contained .NET 10 linux-x64 builds and assembles ONE package directory and tarball.
# It runs on Linux (CI, WSL, or the SDK container: deploy-vm/package/build-in-docker.sh). It touches nothing outside --out and builds from the working tree it lives in.
#
#   build-package.sh [--version <semver>] [--out <dir>] [--source-date-epoch <seconds>]
#                    [--prebuilt-runtime <dir> --prebuilt-deploy <dir>]     (skip "dotnet publish"; used by the package tests)
#
# Output (default --out artifacts/deploy-package, which is git-ignored):
#   awid-deploy-<version>-linux-x64/           the package directory (layout in docs/deploy-packaging.md)
#   awid-deploy-<version>-linux-x64.tar.gz     the same, as one reproducible file (sorted, fixed owner and times, gzip -n)
#   awid-deploy-<version>-linux-x64.tar.gz.sha256
#
# Reproducible: the same sources, SDK and --source-date-epoch give the same bytes (Deterministic build, fixed timestamps, sorted tar). The SDK version is recorded in manifest.json.
# NO SECRET is read or written: the package holds binaries, units and placeholder-only examples, and verify-package.sh fails the build if it finds anything secret-looking.
set -euo pipefail
export LC_ALL=C

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "${HERE}/../.." && pwd)"
VERSION=""   # default: the first line of deploy-vm/package/VERSION (the single source of the AWID Deploy package version)
OUT="${REPO}/artifacts/deploy-package"
EPOCH="${SOURCE_DATE_EPOCH:-}"
PREBUILT_RUNTIME=""
PREBUILT_DEPLOY=""

die() { printf 'build-package: %s\n' "$*" >&2; exit 1; }

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version) VERSION="${2:-}"; shift 2 ;;
    --out) OUT="${2:-}"; shift 2 ;;
    --source-date-epoch) EPOCH="${2:-}"; shift 2 ;;
    --prebuilt-runtime) PREBUILT_RUNTIME="${2:-}"; shift 2 ;;
    --prebuilt-deploy) PREBUILT_DEPLOY="${2:-}"; shift 2 ;;
    *) die "unknown argument: $1" ;;
  esac
done

[ -n "${VERSION}" ] || { [ -r "${HERE}/VERSION" ] && VERSION="$(head -n1 "${HERE}/VERSION" | tr -d '[:space:]')"; }
[[ "${VERSION}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || die "a version <major.minor.patch[-prerelease]> is required: pass --version or set deploy-vm/package/VERSION"
if [ -z "${EPOCH}" ] && command -v git > /dev/null 2>&1 && git -C "${REPO}" rev-parse --git-dir > /dev/null 2>&1; then EPOCH="$(git -C "${REPO}" log -1 --format=%ct HEAD 2> /dev/null || true)"; fi
[[ "${EPOCH}" =~ ^[0-9]+$ ]] || die "a source date is required for reproducible timestamps: pass --source-date-epoch <seconds> or set SOURCE_DATE_EPOCH (or build from a git checkout)"
[ -n "${OUT}" ] || die "--out is empty"
if [ -n "${PREBUILT_RUNTIME}${PREBUILT_DEPLOY}" ]; then
  [ -d "${PREBUILT_RUNTIME}" ] && [ -d "${PREBUILT_DEPLOY}" ] || die "--prebuilt-runtime and --prebuilt-deploy must both name existing directories"
fi

NAME="awid-deploy-${VERSION}-linux-x64"
mkdir -p -- "${OUT}"
OUT="$(cd "${OUT}" && pwd)"
STAGE="${OUT}/${NAME}"
rm -rf -- "${STAGE}" "${OUT}/${NAME}.tar.gz" "${OUT}/${NAME}.tar.gz.sha256"   # only the names this script owns
mkdir -p "${STAGE}/bin/runtime" "${STAGE}/bin/deploy-api" "${STAGE}/systemd" "${STAGE}/config" "${STAGE}/install"

# ---- 1. publish --------------------------------------------------------------------------------------------------------------------------------
SDK="prebuilt"
if [ -z "${PREBUILT_RUNTIME}" ]; then
  command -v dotnet > /dev/null 2>&1 || die "dotnet (the .NET 10 SDK) is required; on a machine without it use deploy-vm/package/build-in-docker.sh"
  SDK="$(dotnet --version)"
  publish() {
    # Self-contained (no .NET on the VM), linux-x64, not trimmed (EF Core and the configuration binder use reflection), workstation GC (the Web SDK default is server GC, which
    # reserves a heap per core: wasteful for two small control-plane services), invariant globalization (no ICU on a minimal VM; nothing here
    # is culture-sensitive), deterministic, no symbols, no source-control revision in the version (it would differ with the checkout).
    dotnet publish "${REPO}/$1" -c Release -r linux-x64 --self-contained true \
      -p:Version="${VERSION}" -p:InformationalVersion="${VERSION}" -p:IncludeSourceRevisionInInformationalVersion=false \
      -p:InvariantGlobalization=true -p:ServerGarbageCollector=false -p:PublishTrimmed=false -p:PublishSingleFile=false -p:UseAppHost=true \
      -p:Deterministic=true -p:ContinuousIntegrationBuild=true -p:DebugType=none -p:DebugSymbols=false \
      -o "$2" --nologo -v minimal
  }
  publish Awid.Runtime/Awid.Runtime.csproj "${STAGE}/bin/runtime"
  publish Awid.Deploy/Awid.Deploy.csproj "${STAGE}/bin/deploy-api"
else
  cp -a "${PREBUILT_RUNTIME}/." "${STAGE}/bin/runtime/"
  cp -a "${PREBUILT_DEPLOY}/." "${STAGE}/bin/deploy-api/"
fi

# ---- 2. units, configuration examples, installer ----------------------------------------------------------------------------------------------
cp "${REPO}/deploy-vm/awid-runtime.service" "${REPO}/deploy-vm/awid-deploy-api.service" "${REPO}/deploy-vm/awid-deploy.tmpfiles.conf" "${STAGE}/systemd/"
cp "${REPO}/deploy-vm/runtime.env.example" "${REPO}/deploy-vm/deploy-api.env.example" "${STAGE}/config/"
cp "${HERE}/install-package.sh" "${HERE}/verify-package.sh" "${STAGE}/install/"
chmod 0755 "${STAGE}/install/install-package.sh" "${STAGE}/install/verify-package.sh"

# ---- 3. manifest -------------------------------------------------------------------------------------------------------------------------------------
COMMIT="${AWID_PACKAGE_GIT_COMMIT:-}"
if [ -z "${COMMIT}" ] && command -v git > /dev/null 2>&1; then COMMIT="$(git -C "${REPO}" rev-parse HEAD 2> /dev/null || true)"; fi
DIRTY="${AWID_PACKAGE_GIT_DIRTY:-unknown}"   # build-in-docker.sh passes the host checkout's state (the container has no .git)
if [ "${DIRTY}" = "unknown" ] && command -v git > /dev/null 2>&1 && git -C "${REPO}" rev-parse --git-dir > /dev/null 2>&1; then if [ -n "$(git -C "${REPO}" status --porcelain 2> /dev/null)" ]; then DIRTY="true"; else DIRTY="false"; fi; fi
FILES="$(find "${STAGE}" -type f | wc -l | tr -d ' ')"
{
  printf '{\n'
  printf '  "schema": 1,\n'
  printf '  "name": "awid-deploy",\n'
  printf '  "version": "%s",\n' "${VERSION}"
  printf '  "runtimeIdentifier": "linux-x64",\n'
  printf '  "selfContained": true,\n'
  printf '  "dotnetSdk": "%s",\n' "${SDK}"
  printf '  "sourceDateEpoch": "%s",\n' "${EPOCH}"
  printf '  "gitCommit": "%s",\n' "${COMMIT:-unknown}"
  printf '  "gitWorkingTreeDirty": "%s",\n' "${DIRTY}"
  printf '  "runtimeEntrypoint": "bin/runtime/awid-runtime",\n'
  printf '  "deployApiEntrypoint": "bin/deploy-api/awid-deploy",\n'
  printf '  "fileCountExcludingManifestAndChecksums": "%s"\n' "${FILES}"
  printf '}\n'
} > "${STAGE}/manifest.json"

# ---- 4. normalise modes and times, then checksums ---------------------------------------------------------------------------------------------------
find "${STAGE}" -type d -exec chmod 0755 {} +
find "${STAGE}" -type f -perm /111 -exec chmod 0755 {} +
find "${STAGE}" -type f ! -perm /111 -exec chmod 0644 {} +
chmod 0755 "${STAGE}/bin/runtime/awid-runtime" "${STAGE}/bin/deploy-api/awid-deploy" 2> /dev/null || true
find "${STAGE}" -exec touch -h -d "@${EPOCH}" {} +
( cd "${STAGE}" && find . -type f ! -name SHA256SUMS -print0 | sed -z 's|^\./||' | sort -z | xargs -0 sha256sum -- > SHA256SUMS )
chmod 0644 "${STAGE}/SHA256SUMS"
touch -d "@${EPOCH}" "${STAGE}/SHA256SUMS" "${STAGE}"

# ---- 5. verify what was built, then pack ---------------------------------------------------------------------------------------------------------------
"${STAGE}/install/verify-package.sh" "${STAGE}" || die "the package did not pass its own verification; nothing was packed"

tar --sort=name --mtime="@${EPOCH}" --owner=0 --group=0 --numeric-owner -C "${OUT}" -cf - "${NAME}" | gzip -n -9 > "${OUT}/${NAME}.tar.gz"
( cd "${OUT}" && sha256sum -- "${NAME}.tar.gz" > "${NAME}.tar.gz.sha256" )
printf 'PACKAGE: %s\nTARBALL: %s\nSHA256:  %s\n' "${STAGE}" "${OUT}/${NAME}.tar.gz" "$(cut -d' ' -f1 "${OUT}/${NAME}.tar.gz.sha256")"
