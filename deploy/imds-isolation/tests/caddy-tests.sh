#!/usr/bin/env bash
# Does the production Caddy keep working when NET_RAW is dropped?   Runs INSIDE the disposable VM (see lib.sh guard).
#
# Uses the REAL image (deploy/caddy.Dockerfile: Caddy 2.11.7 + caddy-dns/cloudflare v0.2.4), the REAL preflight entrypoint
# (deploy/caddy-preflight.sh) and the REAL deploy/Caddyfile.staging for syntax, started with the staging override's
# entrypoint/command and "cap_drop: [NET_RAW]". Certificates come from Pebble (the Let's Encrypt test CA) with
# pebble-challtestsrv answering DNS, so HTTP-01 and TLS-ALPN-01 issuance, HTTP/1.1, HTTP/2 and HTTP/3 are exercised for real.
#
# WHAT THIS CANNOT COVER: the DNS-01 challenge through Cloudflare (needs a real Cloudflare zone and token). The strace check
# below shows Caddy never asks for a raw/packet socket in any path that ran; the DNS-01 code (libdns + the Go resolver) uses
# ordinary UDP/TCP sockets, but that part is argued, not demonstrated. The token used here is a made-up string of the right
# shape; it is never sent anywhere because the test Caddyfile has no Cloudflare directive.
set -u
# shellcheck source=lib.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
guard
CADDY_IMG=awid-caddy-test:2.11.7
NET=acmenet
CIP=172.31.77.20; DNSIP=172.31.77.10; PIP=172.31.77.11
cleanup() { docker rm -f caddy-nr caddy-cmp caddy-h3c pebble challtest > /dev/null 2>&1; docker network rm "$NET" > /dev/null 2>&1; }
trap cleanup EXIT
systemctl is-active docker > /dev/null || refuse "docker is not running"
W=/tmp/caddytest; mkdir -p "$W"

say "== 0. images"
if ! docker image inspect "$CADDY_IMG" > /dev/null 2>&1; then
  docker build -q -t "$CADDY_IMG" -f "${REPO}/deploy/caddy.Dockerfile" "${REPO}/deploy" > /dev/null 2> "$W/build.err" && pass "built the pinned production image from deploy/caddy.Dockerfile" || { fail "image build failed: $(tail -3 "$W/build.err")"; summary; exit 1; }
else pass "production image already built"; fi
pull() { docker image inspect "$1" > /dev/null 2>&1 || docker pull -q "$1" > /dev/null 2>&1; }
PEBBLE=ghcr.io/letsencrypt/pebble:latest; CHALL=ghcr.io/letsencrypt/pebble-challtestsrv:latest
pull "$PEBBLE" && pull "$CHALL" || { PEBBLE=letsencrypt/pebble:latest; CHALL=letsencrypt/pebble-challtestsrv:latest; pull "$PEBBLE"; pull "$CHALL"; }
docker image inspect "$PEBBLE" > /dev/null 2>&1 && docker image inspect "$CHALL" > /dev/null 2>&1 || { fail "cannot get the Pebble images"; summary; exit 1; }
pull curlimages/curl:latest
# No curl image here speaks HTTP/3, so the pinned Caddy image is also the HTTP/3 CLIENT: a second Caddy whose reverse_proxy transport
# is "versions h3" (QUIC over UDP) forwards one request to the Caddy under test.
h3_get() { # $1 server ip, $2 server name  -> prints the response headers (the client adds "Via: 3.0 Caddy" when the upstream hop used HTTP/3)
  cat > "$W/h3client.Caddyfile" << CF
{
	auto_https off
	admin off
}
:8081 {
	reverse_proxy https://$1 {
		transport http {
			versions 3
			tls_server_name $2
			tls_insecure_skip_verify
		}
	}
}
CF
  docker rm -f caddy-h3c > /dev/null 2>&1
  docker run -d --name caddy-h3c --network "$NET" -v "$W/h3client.Caddyfile:/etc/caddy/Caddyfile:ro" "$CADDY_IMG" > /dev/null
  sleep 2
  docker run --rm --network "$NET" curlimages/curl:latest -si -m 8 http://caddy-h3c:8081/ 2> /dev/null | tr -d ""
  docker rm -f caddy-h3c > /dev/null 2>&1
}

say "== 1. module present, preflight, and the REAL Caddyfile.staging adapts and validates under cap_drop NET_RAW"
docker run --rm --entrypoint caddy "$CADDY_IMG" list-modules 2> /dev/null | grep -q '^dns.providers.cloudflare' && pass "cloudflare DNS module is in the image" || fail "cloudflare module missing"
python3 -c "import random,string;print('cfut_'+''.join(random.choice(string.ascii_letters+string.digits+'_') for _ in range(40)))" > "$W/token"
chmod 644 "$W/token"
STAGING_ENV=(-e PUBLIC_DOMAIN=awid.test -e ACME_EMAIL=test@awid.test -e SSLIP_ACME_CA=https://pebble:14000/dir -e AWID_ACME_CA=https://pebble:14000/dir -e SSLIP_DOMAIN=203-0-113-10.sslip.test -e RELEASES_ORIGIN=releases.invalid -e CLOUDFLARE_API_TOKEN=unused)
MOUNTS=(-v "${REPO}/deploy/Caddyfile.staging:/etc/caddy/Caddyfile:ro" -v "${REPO}/deploy/caddy-preflight.sh:/etc/caddy/preflight.sh:ro" -v "$W/token:/run/secrets/cloudflare_api_token:ro")
if docker run --rm --cap-drop NET_RAW "${STAGING_ENV[@]}" "${MOUNTS[@]}" --entrypoint /bin/sh "$CADDY_IMG" /etc/caddy/preflight.sh caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile > "$W/validate.log" 2>&1; then pass "preflight + 'caddy validate' of the real Caddyfile.staging succeed with NET_RAW dropped"; else fail "validate failed: $(tail -3 "$W/validate.log")"; fi
echo 'not-a-token' > "$W/badtoken"
docker run --rm --cap-drop NET_RAW "${STAGING_ENV[@]}" -v "${REPO}/deploy/caddy-preflight.sh:/etc/caddy/preflight.sh:ro" -v "$W/badtoken:/run/secrets/cloudflare_api_token:ro" --entrypoint /bin/sh "$CADDY_IMG" /etc/caddy/preflight.sh true > "$W/bad.log" 2>&1; rc=$?
{ [ "$rc" = 64 ] && ! grep -q 'not-a-token' "$W/bad.log"; } && pass "a malformed token is still refused with exit 64 and is not echoed (preflight unchanged)" || fail "preflight with a bad token: exit ${rc}"

say "== 2. Pebble ACME test CA + challenge DNS on a private network"
docker network create --subnet 172.31.77.0/24 "$NET" > /dev/null
docker run -d --name challtest --network "$NET" --ip "$DNSIP" "$CHALL" -defaultIPv4 "$CIP" -defaultIPv6 "" -http01 "" -https01 "" -tlsalpn01 "" -doh "" > /dev/null
cat > "$W/pebble.json" << 'JSON'
{"pebble":{"listenAddress":"0.0.0.0:14000","managementListenAddress":"0.0.0.0:15000","certificate":"test/certs/localhost/cert.pem","privateKey":"test/certs/localhost/key.pem","httpPort":80,"tlsPort":443,"ocspResponderURL":"","externalAccountBindingRequired":false}}
JSON
docker create --name pebble --network "$NET" --ip "$PIP" -e PEBBLE_VA_NOSLEEP=1 "$PEBBLE" -config /pebble.json -dnsserver "${DNSIP}:8053" > /dev/null
docker cp "$W/pebble.json" pebble:/pebble.json; docker start pebble > /dev/null
sleep 3; docker cp pebble:/test/certs/pebble.minica.pem "$W/pebble.minica.pem" 2> /dev/null && pass "Pebble is up and its CA root was exported" || { fail "no Pebble root: $(docker logs pebble 2>&1 | tail -3)"; summary; exit 1; }

say "== 3. production Caddy image, staging entrypoint, cap_drop NET_RAW: ACME (HTTP-01 / TLS-ALPN-01), h1/h2/h3"
cat > "$W/Caddyfile" << 'CF'
{
	email test@awid.test
	acme_ca https://pebble:14000/dir
	acme_ca_root /pebble.minica.pem
	servers {
		protocols h1 h2 h3
	}
}
a.awid.test, b.awid.test {
	respond "caddy-ok"
}
CF
docker run -d --name caddy-nr --network "$NET" --ip "$CIP" --cap-drop NET_RAW "${STAGING_ENV[@]}" \
  -v "$W/Caddyfile:/etc/caddy/Caddyfile:ro" -v "${REPO}/deploy/caddy-preflight.sh:/etc/caddy/preflight.sh:ro" -v "$W/token:/run/secrets/cloudflare_api_token:ro" -v "$W/pebble.minica.pem:/pebble.minica.pem:ro" \
  --entrypoint /bin/sh "$CADDY_IMG" /etc/caddy/preflight.sh caddy run --config /etc/caddy/Caddyfile --adapter caddyfile > /dev/null
PID=$(docker inspect caddy-nr -f '{{.State.Pid}}')
CAPEFF=$(awk '$1=="CapEff:"{print $2}' "/proc/${PID}/status"); n=$((16#$CAPEFF))
say "   Caddy (pid ${PID}) CapEff=${CAPEFF}"
[ $(( (n >> 13) & 1 )) = 0 ] && pass "effective capabilities have NO NET_RAW" || fail "NET_RAW still effective"
[ $(( (n >> 10) & 1 )) = 1 ] && pass "NET_BIND_SERVICE kept (Caddy binds 80/443)" || fail "NET_BIND_SERVICE lost"
if wait_for "docker logs caddy-nr 2>&1 | grep -c 'certificate obtained successfully' | grep -qx 2" 90; then pass "both certificates obtained from Pebble (ACME HTTP-01/TLS-ALPN-01) with NET_RAW dropped"; else fail "ACME issuance did not complete: $(docker logs caddy-nr 2>&1 | grep -iE 'error|fail' | tail -3 | cut -c1-200)"; fi
docker logs caddy-nr 2>&1 | grep -qiE 'operation not permitted|permission denied' && fail "Caddy logged a permission error: $(docker logs caddy-nr 2>&1 | grep -iE 'operation not permitted|permission denied' | head -2 | cut -c1-200)" || pass "no 'operation not permitted' / 'permission denied' in Caddy's log"
r=$(docker run --rm --network "$NET" curlimages/curl:latest -sk --http1.1 --resolve "a.awid.test:443:${CIP}" https://a.awid.test/ 2> /dev/null); [ "$r" = caddy-ok ] && pass "HTTPS over HTTP/1.1 served" || fail "h1 reply: '${r}'"
r=$(docker run --rm --network "$NET" curlimages/curl:latest -sk --http2 -o /dev/null -w '%{http_version}' --resolve "b.awid.test:443:${CIP}" https://b.awid.test/ 2> /dev/null); [ "$r" = 2 ] && pass "HTTPS over HTTP/2 served" || fail "h2 version: '${r}'"
r=$(h3_get "$CIP" a.awid.test); { printf '%s
' "$r" | grep -q '^HTTP/1.1 200' && printf '%s
' "$r" | grep -q '^Via: 3.0 Caddy'; } && pass "HTTPS over HTTP/3 (QUIC, UDP 443) served with NET_RAW dropped (client: a second Caddy whose upstream transport is HTTP/3; its Via header says so)" || fail "h3 reply: '${r}'"
say "   DNS from the Caddy container (cap-dropped):"
docker exec caddy-nr nslookup pebble > /dev/null 2>&1 && pass "Docker embedded DNS resolves a service name" || fail "service-name lookup failed"
docker exec caddy-nr nslookup example.com > /dev/null 2>&1 && pass "upstream DNS (UDP/53 via the embedded resolver) works" || info "upstream DNS did not resolve example.com (no internet from the VM?)"
docker exec caddy-nr wget -q -O /dev/null -T 5 https://example.com 2> /dev/null && pass "outbound HTTPS to the internet works" || info "outbound HTTPS not reachable from the VM"

say "== 4. strace from the first instruction: does Caddy EVER ask for a raw or packet socket? (default capabilities, so nothing can hide behind an EPERM)"
STRACE_IMG=awid-caddy-strace:test
docker image inspect "$STRACE_IMG" > /dev/null 2>&1 || printf 'FROM %s
RUN apk add --no-cache strace
' "$CADDY_IMG" | docker build -q -t "$STRACE_IMG" - > /dev/null 2>&1
if docker image inspect "$STRACE_IMG" > /dev/null 2>&1; then
  CIP2=172.31.77.21
  # Pebble resolves names through challtestsrv: point two more names at this second Caddy.
  for h in c.awid.test d.awid.test; do docker run --rm --network "$NET" curlimages/curl:latest -s -X POST -d "{\"host\":\"${h}.\",\"addresses\":[\"${CIP2}\"]}" "http://${DNSIP}:8055/add-a" > /dev/null; done
  sed 's/a\.awid\.test, b\.awid\.test/c.awid.test, d.awid.test/' "$W/Caddyfile" > "$W/Caddyfile2"
  docker run -d --name caddy-cmp --network "$NET" --ip "$CIP2" --cap-add SYS_PTRACE "${STAGING_ENV[@]}"     -v "$W/Caddyfile2:/etc/caddy/Caddyfile:ro" -v "${REPO}/deploy/caddy-preflight.sh:/etc/caddy/preflight.sh:ro" -v "$W/token:/run/secrets/cloudflare_api_token:ro" -v "$W/pebble.minica.pem:/pebble.minica.pem:ro"     --entrypoint /bin/sh "$STRACE_IMG" -c 'sh /etc/caddy/preflight.sh strace -f -e trace=socket,socketpair -o /strace.log caddy run --config /etc/caddy/Caddyfile --adapter caddyfile' > /dev/null
  wait_for "docker logs caddy-cmp 2>&1 | grep -c 'certificate obtained successfully' | grep -qx 2" 90 && pass "(traced run) certificates obtained" || info "(traced run) issuance did not complete: $(docker logs caddy-cmp 2>&1 | grep -iE 'error' | tail -1 | cut -c1-160)"
  docker run --rm --network "$NET" curlimages/curl:latest -sk --resolve "c.awid.test:443:${CIP2}" https://c.awid.test/ > /dev/null 2>&1
  h3_get "$CIP2" c.awid.test > /dev/null
  docker exec caddy-cmp nslookup example.com > /dev/null 2>&1
  sleep 2; docker stop -t 3 caddy-cmp > /dev/null; docker cp caddy-cmp:/strace.log "$W/strace.log" > /dev/null 2>&1
  total=$(grep -c 'socket(' "$W/strace.log"); raw=$(grep -cE 'AF_PACKET|SOCK_RAW' "$W/strace.log")
  say "   traced ${total} socket() calls: startup, ACME (directory, order, HTTP-01/TLS-ALPN-01 validation), HTTP/1.1, HTTP/3 and DNS; raw/packet sockets requested: ${raw}"
  say "   kinds: $(grep -oE 'socket\(AF_[A-Z0-9]+, SOCK_[A-Z]+' "$W/strace.log" | sort | uniq -c | tr '
' ';')"
  [ "$total" -ge 10 ] && pass "the trace covers real activity (${total} socket calls)" || fail "trace too small to mean anything (${total})"
  grep -q 'SOCK_DGRAM' "$W/strace.log" && pass "the trace includes UDP sockets (QUIC / DNS paths ran)" || info "no UDP socket in the trace"
  [ "$raw" -eq 0 ] && pass "Caddy never requested AF_PACKET or SOCK_RAW" || fail "Caddy requested raw/packet sockets: $(grep -E 'AF_PACKET|SOCK_RAW' "$W/strace.log" | head -2)"
else
  info "could not build the strace image: raw-socket trace skipped"
fi
summary
