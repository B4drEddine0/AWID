# Networking, DNS and TLS

Runbooks: `docs/deployment.md` sections 1-3 and 10, `docs/staging.md` (DNS and certificates, Azure checklist), `docs/deploy-vm-setup.md`
sections 4, 7 and 10, `docs/deploy-operations.md` section 7, `docs/custom-domains.md` (Operations).

## Azure network (created by `provision.sh`)

| Resource | Setting | Why |
|---|---|---|
| Public IP `<vm>-ip` | **Standard SKU, Static** | DNS points at it; a dynamic address changes on deallocation and breaks every record and certificate. Billed while it exists, even with the VM stopped. |
| NSG `<vm>-nsg` | 22/tcp from `ADMIN_SOURCE_CIDR` only; 80/tcp and 443/tcp from the internet | 80 is needed for HTTP→HTTPS redirects and HTTP-01 (custom domains); 443 for everything else. Nothing else is published. |
| VNet `<vm>-vnet` | `VNET_ADDRESS_PREFIX` (default `10.20.0.0/16`), subnet `default` | Must not overlap Docker's `172.17.0.0/16` (default bridge), `172.30.0.0/24` (the Tunnel host's `edge` network) or `172.31.0.0/16` (Deploy tenant bridges). `lib.sh` refuses an overlap. |

`plan.sh` reports an existing rule with a different port or source as `drift`; it never edits or removes a rule the user made. If the
admin's address changes, update the rule (an approval) rather than opening 22 to the internet: the scripts refuse `0.0.0.0/0` and ranges
wider than /16 for SSH.

## Host firewall

* Tunnel host: UFW default deny incoming, allow 22, 80, 443 (`docs/deployment.md` section 1). IPv4 only; no AAAA records.
* Deploy host: UFW (`docs/deploy-vm-setup.md` section 4) **plus** the `DOCKER-USER` rules that isolate tenants from each other, the host,
  IMDS and the private network (section 7, `deploy-vm/iptables-setup.sh`), and the host-input rules and verifier when installed
  (sections 13-14). The Runtime Manager refuses to start tenants while the firewall verifier reports a failure.

## DNS

The Caddy images build in the Cloudflare DNS plugin, so the zone must be on **Cloudflare**. Records (`docs/deployment.md` section 2,
`docs/deploy-vm-setup.md` section 10):

| Name | Type | Value | Proxy |
|---|---|---|---|
| `<tunnel domain>` | A | Tunnel VM's static IP | **DNS only** (grey cloud) |
| `*.<tunnel domain>` | A | Tunnel VM's static IP | **DNS only** |
| `<deploy domain>` | A | Deploy VM's static IP | **DNS only** |
| `*.<deploy domain>` | A | Deploy VM's static IP | **DNS only** |

No AAAA records (the VMs have no public IPv6). Cloudflare's proxy must stay off: it would terminate TLS itself and break tunnels'
WebSockets, long requests and the wildcard routing. Changing DNS is a production change: approval first, and lower the TTL a day before a
planned cut-over. Check with `scripts/verify.sh --expect-ip <ip>` (it fails when the answer is a proxy address).

## TLS

* Caddy obtains the **apex and wildcard** certificates by ACME DNS-01 through the Cloudflare token (scoped Zone → DNS → Edit and Zone → Zone → Read on the one zone).
* Certificates and the ACME account live in the `caddy_data` volume. Never delete it to "fix" a certificate: re-issuing hits Let's Encrypt
  rate limits. Rehearse with the staging ACME CA (`docs/staging.md`).
* Recreating the Caddy container (`up -d` of the whole stack) is safe for the volume, but upgrades recreate only the Gateway (`docs/deployment.md` section 6).
* `verify.sh` connects with verification **on** and fails on an untrusted, expired or wrong-name certificate.

## Custom domains (Deploy)

Implemented, **not enabled** by default (`docs/custom-domains.md`): users prove ownership with a TXT record, point a CNAME (or A to the
Deploy IP), and Caddy obtains a per-domain certificate on demand (HTTP-01/TLS-ALPN-01, guarded by the Deploy API's `ask` endpoint).
Enabling it follows that document's Prerequisites and Rollout sections, in order; each step is a separate approval.
