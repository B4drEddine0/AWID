#!/usr/bin/env bash
# Driver for the IMDS-isolation tests. Run it on a developer machine or CI runner with Docker (NOT on a real AWID VM).
#
#   deploy/imds-isolation/tests/run-tests.sh [flow] [boot] [ipam] [caddy] [ufw]      (default: all five)
#
# It builds a DISPOSABLE "VM": Ubuntu 24.04 + systemd + Docker CE $DOCKER_VERSION (default 29.10.1) + iptables 1.8.10 (nf_tables) + ufw - the versions of the
# live Tunnel VM - and runs it as a --privileged container with its own Docker daemon, its own netfilter rules and its own
# systemd. The tests then flush chains, create bridges, restart that Docker and "reboot" its network state; none of it can
# reach the host's Docker, because the inner dockerd has its own sockets, volumes and network namespace.
#   - needs a Linux kernel with nf_tables, overlayfs and cgroup v2 (Docker Desktop / WSL2 / a Linux CI runner);
#   - --privileged: do not run it on a machine where that is unacceptable;
#   - leaves the container "awid-imds-vm" and two volumes behind for reruns: "docker rm -f awid-imds-vm" and
#     "docker volume rm awid-imds-docker awid-imds-containerd" remove them.
# Exit: 0 all phases passed, 1 a check failed, 2 cannot run here.
set -u
export MSYS_NO_PATHCONV=1                       # Git Bash on Windows: do not rewrite /sys/... into C:\Program Files\Git\sys\...
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "${HERE}/../../.." && pwd)"
NAME=awid-imds-vm
DOCKER_VERSION="${DOCKER_VERSION:-29.10.1}"   # the live Tunnel VM's Docker (2026-12-10)
IMAGE="awid-imds-vm:docker-${DOCKER_VERSION}"
# Git Bash on Windows hands native docker.exe MSYS paths it cannot open: convert only the host paths this script passes (not /sys/...).
native() { if command -v cygpath > /dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi; }
PHASES=("$@"); [ "${#PHASES[@]}" -gt 0 ] || PHASES=(flow boot ipam caddy ufw)

case "$(hostname | cut -d. -f1)" in awid-deploy-vm | mytunnel-staging-vm | awid-tunnel*) echo "REFUSING: real AWID VM"; exit 2 ;; esac
command -v docker > /dev/null || { echo "docker not found"; exit 2; }

if ! docker image inspect "$IMAGE" > /dev/null 2>&1; then
  echo "== building ${IMAGE} (a few minutes the first time)"
  docker build -q --build-arg "DOCKER_VERSION=${DOCKER_VERSION}" -t "$IMAGE" -f "$(native "${HERE}/Dockerfile.vm")" "$(native "${HERE}")" > /dev/null || { echo "image build failed"; exit 2; }
fi
if ! docker ps --format '{{.Names}}' | grep -qx "$NAME"; then
  docker rm -f "$NAME" > /dev/null 2>&1
  docker volume create awid-imds-docker > /dev/null; docker volume create awid-imds-containerd > /dev/null
  docker run -d --name "$NAME" --privileged --cgroupns=host -v /sys/fs/cgroup:/sys/fs/cgroup:rw --tmpfs /run --tmpfs /run/lock \
    -v awid-imds-docker:/var/lib/docker -v awid-imds-containerd:/var/lib/containerd "$IMAGE" > /dev/null || exit 2
fi
for _ in $(seq 1 40); do docker exec "$NAME" systemctl is-active docker > /dev/null 2>&1 && break; sleep 1; done
docker exec "$NAME" systemctl is-active docker > /dev/null 2>&1 || { echo "inner Docker did not start"; exit 2; }

# Copy what the tests read: the proposed files, the real compose/Caddy files and the pinned Caddy build.
docker exec "$NAME" sh -c 'mkdir -p /repo/deploy; touch /etc/awid-imds-test-vm'
docker cp "$(native "${REPO}/deploy/imds-isolation")" "$NAME:/repo/deploy/"
for f in docker-compose.yml docker-compose.staging.yml Caddyfile Caddyfile.staging caddy.Dockerfile caddy-preflight.sh; do docker cp "$(native "${REPO}/deploy/${f}")" "$NAME:/repo/deploy/${f}"; done
# Windows checkouts may carry CRLF: everything copied in is read by Linux tools.
docker exec "$NAME" sh -c 'find /repo -type f -exec sed -i "s/\r$//" {} + ; chmod +x /repo/deploy/imds-isolation/*.sh /repo/deploy/imds-isolation/tests/*.sh'

rc=0
for p in "${PHASES[@]}"; do
  echo; echo "################ phase: ${p}"
  docker exec "$NAME" bash "/repo/deploy/imds-isolation/tests/${p}-tests.sh" || rc=1
done
echo; [ "$rc" -eq 0 ] && echo "ALL PHASES PASSED" || echo "AT LEAST ONE PHASE FAILED"
exit "$rc"
