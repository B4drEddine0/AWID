# Caddy with the Cloudflare DNS module (dns.providers.cloudflare) for DNS-01 wildcard certificates.
# All three versions are pinned so a rebuild never picks up a different Caddy or plugin. Update them together:
# the builder and runtime tags must name the same Caddy release, and xcaddy builds exactly that version.
FROM caddy:2.11.7-builder AS builder
RUN xcaddy build v2.11.7 --with github.com/caddy-dns/cloudflare@v0.2.4

FROM caddy:2.11.7
COPY --from=builder /usr/bin/caddy /usr/bin/caddy
