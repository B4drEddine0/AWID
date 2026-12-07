#!/usr/bin/env bash
# Checks a running AWID from the outside, read-only: DNS, TLS (verification always ON) and the health endpoints. No Azure access needed.
#
#   verify.sh --tunnel-domain <tunnel.example.com> [--deploy-domain <apps.example.com>] [--expect-ip <a.b.c.d>] [--deploy-expect-ip <a.b.c.d>]
#
# Tunnel host (docs/deployment.md section 7): the apex and a random subdomain resolve; /health answers 200; /ready answers 200 "Ready"
# (it checks the database); an unknown subdomain answers 404 with X-Awid-Error: tunnel_not_found (the wildcard certificate and routing work).
# Deploy host (docs/deploy-vm-setup.md sections 8 and 10): the apex and a random subdomain resolve and present a certificate that verifies.
# Exit 0 = every check passed, 1 = a check failed. Nothing is changed and no secret is involved.

set -o nounset -o pipefail

TUNNEL="" DEPLOY="" EXPECT_IP="" DEPLOY_EXPECT_IP=""
while (( $# > 0 )); do
  case "$1" in
    --tunnel-domain) TUNNEL="${2:-}"; shift 2 ;;
    --deploy-domain) DEPLOY="${2:-}"; shift 2 ;;
    --expect-ip) EXPECT_IP="${2:-}"; shift 2 ;;
    --deploy-expect-ip) DEPLOY_EXPECT_IP="${2:-}"; shift 2 ;;
    -h|--help) sed -n '2,10p' "$0"; exit 0 ;;
    *) printf 'ERROR: unknown argument: %s\n' "$1" >&2; exit 2 ;;
  esac
done
[[ -n "$TUNNEL$DEPLOY" ]] || { printf 'ERROR: give --tunnel-domain and/or --deploy-domain\n' >&2; exit 2; }
for d in "$TUNNEL" "$DEPLOY"; do [[ -z "$d" || "$d" =~ ^[a-z0-9.-]+\.[a-z]{2,}$ ]] || { printf 'ERROR: not a domain: %s\n' "$d" >&2; exit 2; }; done
command -v curl > /dev/null 2>&1 || { printf 'ERROR: curl is required\n' >&2; exit 2; }

FAILS=0
pass() { printf 'PASS  %s\n' "$*"; }
fail() { printf 'FAIL  %s\n' "$*"; FAILS=$((FAILS + 1)); }

resolve() { # prints the IPv4 addresses of a name, one per line
  if command -v dig > /dev/null 2>&1; then dig +short A "$1" | grep -E '^[0-9.]+$'
  elif command -v getent > /dev/null 2>&1; then getent ahostsv4 "$1" | awk '{print $1}' | sort -u
  else nslookup "$1" 2> /dev/null | awk '/^Address/ && $2 !~ /#/ {print $2}' | grep -E '^[0-9.]+$'; fi
}
probe_name() { printf 'awid-verify-%s' "$(od -An -N4 -tx1 /dev/urandom | tr -d ' \n')"; }

check_dns() { # domain, expected ip (optional)
  local domain="$1" expected="$2" sub apex wild
  sub="$(probe_name).$domain"
  apex=$(resolve "$domain" | sort -u | tr '\n' ' '); wild=$(resolve "$sub" | sort -u | tr '\n' ' ')
  if [[ -z "${apex// /}" ]]; then fail "DNS: $domain does not resolve (create the A record)"; else pass "DNS: $domain -> $apex"; fi
  if [[ -z "${wild// /}" ]]; then fail "DNS: *.$domain does not resolve (create the wildcard A record)"
  elif [[ "$wild" != "$apex" ]]; then fail "DNS: *.$domain -> $wild differs from the apex ($apex)"
  else pass "DNS: *.$domain -> $wild"; fi
  if [[ -n "$expected" && " $apex " != *" $expected "* ]]; then fail "DNS: $domain does not point to the expected $expected (a proxy in front? the record must be DNS-only)"; fi
  if command -v dig > /dev/null 2>&1 && [[ -n "$(dig +short AAAA "$domain")" ]]; then printf 'NOTE  %s has an AAAA record: keep it only if IPv6 is provisioned and firewalled (docs/deploy-vm-setup.md section 10)\n' "$domain"; fi
}

http() { # url -> "<code> <curl exit>" ; certificate verification stays on
  local out code rc
  out=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 20 "$1" 2> /dev/null); rc=$?
  code="${out:-000}"; printf '%s %s' "$code" "$rc"
}

if [[ -n "$TUNNEL" ]]; then
  printf '== Tunnel host %s\n' "$TUNNEL"
  check_dns "$TUNNEL" "$EXPECT_IP"
  read -r code rc <<< "$(http "https://$TUNNEL/health")"
  if [[ "$rc" == "60" || "$rc" == "35" ]]; then fail "TLS: the certificate for $TUNNEL does not verify (curl exit $rc): check the Cloudflare token and Caddy's log"
  elif [[ "$code" == "200" ]]; then pass "https://$TUNNEL/health -> 200"
  else fail "https://$TUNNEL/health -> $code (curl exit $rc)"; fi
  body=$(curl -sS --max-time 20 "https://$TUNNEL/ready" 2> /dev/null || true)
  if [[ "$body" == *'"Ready"'* ]]; then pass "https://$TUNNEL/ready -> Ready (the database answers)"; else fail "https://$TUNNEL/ready is not Ready: check PostgreSQL ($(printf '%s' "$body" | head -c 120))"; fi
  probe="$(probe_name).$TUNNEL"
  headers=$(curl -sS -o /dev/null -D - --max-time 20 "https://$probe/" 2> /dev/null || true)
  if [[ "$headers" == *" 404"* && "${headers,,}" == *"x-awid-error: tunnel_not_found"* ]]; then pass "an unknown subdomain answers 404 tunnel_not_found (wildcard certificate and routing work)"
  else fail "https://$probe/ did not answer 404 tunnel_not_found (wildcard certificate or routing)"; fi
fi

if [[ -n "$DEPLOY" ]]; then
  printf '== Deploy host %s\n' "$DEPLOY"
  check_dns "$DEPLOY" "$DEPLOY_EXPECT_IP"
  for name in "$DEPLOY" "$(probe_name).$DEPLOY"; do
    read -r code rc <<< "$(http "https://$name/")"
    if [[ "$rc" == "60" || "$rc" == "35" ]]; then fail "TLS: the certificate for $name does not verify (curl exit $rc)"
    elif [[ "$code" == "000" ]]; then fail "https://$name/ is unreachable (curl exit $rc): NSG 443, the VM, or Caddy"
    else pass "https://$name/ presents a valid certificate (HTTP $code)"; fi
  done
fi

printf '\n%d check(s) failed.\n' "$FAILS"
(( FAILS == 0 ))
