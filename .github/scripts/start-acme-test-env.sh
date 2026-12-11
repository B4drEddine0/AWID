#!/usr/bin/env bash
# An isolated ACME test environment for the custom-domain certificate tests (Awid.Tests/Runtime/CaddyAcmeIntegrationTests.cs):
#   * Pebble, Let's Encrypt's ACME test server, issuing short-lived certificates (150 s) so a renewal happens within the test;
#   * pebble-challtestsrv, the DNS server Pebble resolves the test names with (every name points at the Caddy below unless a test says otherwise);
#   * a real Caddy (the pinned image) with the repository's deploy-vm/Caddyfile, changed only where it must be: the admin API on TCP, internal TLS for
#     *.awid.tech instead of the Cloudflare DNS challenge, and Pebble as the ACME CA instead of Let's Encrypt.
# Nothing here talks to a public CA or a public DNS name. Everything runs on one Docker network on this machine; "stop" removes it.
# Writes the AWID_TEST_ACME_* variables to $GITHUB_ENV when that is set, otherwise prints them.
set -euo pipefail

NET=awid-acme
SUBNET=10.30.50.0/24
PEBBLE_IP=10.30.50.2
DNS_IP=10.30.50.3
CADDY_IP=10.30.50.4
PEBBLE_IMAGE=ghcr.io/letsencrypt/pebble:2.10.3
DNS_IMAGE=ghcr.io/letsencrypt/pebble-challtestsrv:2.10.3
CADDY_IMAGE=caddy:2.11.7
WORK="${RUNNER_TEMP:-${TMPDIR:-/tmp}}/awid-acme"

if [ "${1:-start}" = stop ]; then
  docker rm -f awid-acme-caddy awid-acme-pebble awid-acme-dns >/dev/null 2>&1 || true
  docker network rm "$NET" >/dev/null 2>&1 || true
  exit 0
fi

repo="$(cd "$(dirname "$0")/../.." && pwd)"
mkdir -p "$WORK"

cat > "$WORK/pebble-config.json" <<JSON
{
  "pebble": {
    "listenAddress": "0.0.0.0:14000",
    "managementListenAddress": "0.0.0.0:15000",
    "certificate": "test/certs/localhost/cert.pem",
    "privateKey": "test/certs/localhost/key.pem",
    "httpPort": 80,
    "tlsPort": 443,
    "ocspResponderURL": "",
    "externalAccountBindingRequired": false,
    "retryAfter": { "authz": 1, "order": 1 },
    "keyAlgorithm": "ecdsa",
    "profiles": { "default": { "description": "short-lived, so the test sees a renewal", "validityPeriod": 150 } }
  }
}
JSON

python3 - "$repo/deploy-vm/Caddyfile" "$WORK/Caddyfile" <<'PY'
import sys
src, out = sys.argv[1:3]
text = open(src, encoding="utf-8").read()
substitutions = [
    ("\tadmin unix//run/caddy/admin.sock|0660\n", "\tadmin 0.0.0.0:2019 {\n\t\torigins localhost\n\t}\n"),
    ("\ttls {\n\t\tdns cloudflare {$CLOUDFLARE_API_TOKEN}\n\t}\n", "\ttls internal\n"),
    ("{\n\temail {$ACME_EMAIL}\n",
     "{\n\temail {$ACME_EMAIL}\n\tacme_ca https://pebble:14000/dir\n\tacme_ca_root /etc/caddy/pebble-minica.pem\n\trenew_interval 10s\n\tocsp_stapling off\n"),
]
for old, new in substitutions:
    found = text.count(old)
    if found != 1:
        sys.exit(f"expected exactly one occurrence of {old!r} in {src}, found {found}")
    text = text.replace(old, new)
open(out, "w", encoding="utf-8").write(text)
PY

docker network create --subnet "$SUBNET" "$NET" >/dev/null
docker run -d --name awid-acme-dns --network "$NET" --ip "$DNS_IP" -p 127.0.0.1:8055:8055 \
  "$DNS_IMAGE" -defaultIPv6 "" -defaultIPv4 "$CADDY_IP" >/dev/null
docker run -d --name awid-acme-pebble --network "$NET" --ip "$PEBBLE_IP" --network-alias pebble -p 127.0.0.1:15000:15000 \
  -e PEBBLE_VA_NOSLEEP=1 -e PEBBLE_WFE_NONCEREJECT=0 -v "$WORK/pebble-config.json:/config.json:ro" \
  "$PEBBLE_IMAGE" -config /config.json -dnsserver "$DNS_IP:8053" >/dev/null
docker cp awid-acme-pebble:/test/certs/pebble.minica.pem "$WORK/pebble-minica.pem"
docker run -d --name awid-acme-caddy --network "$NET" --ip "$CADDY_IP" -p 127.0.0.1:2029:2019 -p 127.0.0.1:9443:443 \
  -e DEPLOY_DOMAIN=awid.tech -e ACME_EMAIL=acme-test@example.com \
  -v "$WORK/Caddyfile:/etc/caddy/Caddyfile:ro" -v "$WORK/pebble-minica.pem:/etc/caddy/pebble-minica.pem:ro" \
  "$CADDY_IMAGE" caddy run --config /etc/caddy/Caddyfile >/dev/null

ready=0
for _ in $(seq 1 30); do
  if curl -fsS -H 'Host: localhost' http://127.0.0.1:2029/config/ >/dev/null 2>&1 \
     && curl -fsSk https://127.0.0.1:15000/roots/0 -o "$WORK/acme-root.pem" 2>/dev/null; then ready=1; break; fi
  sleep 1
done
if [ "$ready" != 1 ]; then
  for c in awid-acme-caddy awid-acme-pebble awid-acme-dns; do echo "--- $c"; docker logs "$c" 2>&1 | tail -20; done
  echo "the ACME test environment did not come up" >&2
  exit 1
fi
grep -q "BEGIN CERTIFICATE" "$WORK/acme-root.pem"

vars="AWID_TEST_ACME_CADDY_ADMIN=127.0.0.1:2029
AWID_TEST_ACME_CADDY_HTTPS=127.0.0.1:9443
AWID_TEST_ACME_ROOT_PEM=$WORK/acme-root.pem
AWID_TEST_ACME_DNS=http://127.0.0.1:8055
AWID_TEST_ACME_CADDY_CONTAINER=awid-acme-caddy"
if [ -n "${GITHUB_ENV:-}" ]; then echo "$vars" >> "$GITHUB_ENV"; else echo "$vars"; fi
