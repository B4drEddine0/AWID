#!/usr/bin/env bash
# Builds the AWID Deploy package inside the official .NET 10 SDK container, for a machine that is not Linux with the SDK (a Windows developer machine, for example).
# It mounts the repository READ-ONLY, copies the sources (without bin/obj/artifacts/.git) into the container, runs build-package.sh there and writes the result to --out.
# It does not touch any VM or Azure resource and reads no secret.
#
#   build-in-docker.sh [--version <semver>] [--out <dir>] [--image <sdk image>]
#
# --version defaults to deploy-vm/package/VERSION. --image defaults to the SDK image PINNED BY DIGEST in deploy-vm/package/SDK_IMAGE (the .NET 10 SDK on linux/amd64;
# see docs/deploy-packaging.md for how that digest was verified and how to update it). The SDK version used is recorded in manifest.json. The commit time and id are
# taken from the git checkout on the host.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "${HERE}/../.." && pwd)"
VERSION=""
OUT="${REPO}/artifacts/deploy-package"
IMAGE="$(head -n1 "${HERE}/SDK_IMAGE" | tr -d '[:space:]')"
die() { printf 'build-in-docker: %s\n' "$*" >&2; exit 1; }

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version) VERSION="${2:-}"; shift 2 ;;
    --out) OUT="${2:-}"; shift 2 ;;
    --image) IMAGE="${2:-}"; shift 2 ;;
    *) die "unknown argument: $1" ;;
  esac
done
[ -n "${VERSION}" ] || VERSION="$(head -n1 "${HERE}/VERSION" | tr -d '[:space:]')"
[[ "${IMAGE}" =~ ^[^[:space:]]+@sha256:[0-9a-f]{64}$ ]] || echo "build-in-docker: NOTE: the SDK image is not pinned by digest (${IMAGE}); the build is not reproducible across machines" >&2
command -v docker > /dev/null 2>&1 || die "docker is required"
EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "${REPO}" log -1 --format=%ct HEAD)}"
COMMIT="$(git -C "${REPO}" rev-parse HEAD)"
DIRTY=false; [ -n "$(git -C "${REPO}" status --porcelain)" ] && DIRTY=true   # a package built from uncommitted changes says so in its manifest
mkdir -p -- "${OUT}"

# Git Bash on Windows rewrites /paths in arguments; docker wants the native form of the host paths.
export MSYS_NO_PATHCONV=1
native() { if command -v cygpath > /dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi; }

docker run --rm \
  -e SOURCE_DATE_EPOCH="${EPOCH}" -e AWID_PACKAGE_GIT_COMMIT="${COMMIT}" -e AWID_PACKAGE_GIT_DIRTY="${DIRTY}" -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
  -v "$(native "${REPO}"):/src:ro" -v "$(native "$(cd "${OUT}" && pwd)"):/out" -v awid-nuget-cache:/root/.nuget/packages \
  "${IMAGE}" bash -c '
    set -euo pipefail
    mkdir /work
    tar -C /src --exclude=bin --exclude=obj --exclude=artifacts --exclude=.git --exclude=node_modules --exclude=publish -cf - . | tar -C /work -xf -
    cd /work
    bash deploy-vm/package/build-package.sh --version "$0" --out /out --source-date-epoch "${SOURCE_DATE_EPOCH}"
  ' "${VERSION}"
