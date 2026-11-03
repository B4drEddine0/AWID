#!/bin/sh
# STAGING ONLY. Entrypoint of the Caddy container in deploy/docker-compose.staging.yml: checks the Cloudflare
# token file before Caddy (or any other command, such as "caddy validate") reads it, then runs that command.
#
# The Cloudflare DNS module prints a malformed token in full ("API token '...' appears invalid"). This check
# accepts only values the module also accepts, so the module never gets to print one. It never prints the token.
# Runs under the image's busybox sh and grep: the {32,255} bound stays within musl's limit of 255 repetitions.
set -eu

file=${PREFLIGHT_TOKEN_FILE:-/run/secrets/cloudflare_api_token}

fail() {
    echo "caddy-preflight: $1. The token is not shown; see \"Token\" in docs/staging.md." >&2
    exit 64
}

[ -f "$file" ] || fail "$file is missing"
[ -r "$file" ] || fail "$file is not readable in the container"
# Exactly one line; one trailing newline is allowed, as Caddy's {file.*} placeholder strips it.
[ "$(grep -c '' "$file" || true)" = 1 ] || fail "$file must contain the token on a single line and nothing else"
LC_ALL=C grep -qE '^(cf(ut|at)_[A-Za-z0-9_-]{32,255}[A-Za-z0-9_-]?|[A-Za-z0-9_-]{35,50})$' "$file" \
    || fail "$file does not hold a well-formed Cloudflare API token"

exec "$@"
