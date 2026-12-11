# Custom domains

Every AWID Deploy deployment is served at its own `https://<name>.awid.tech` address. With a custom domain it is **also** served
at a host name you own (`app.example.com`, `www.example.com` or `example.com`). The AWID address never stops working and stays the
default; a custom domain is an extra name for the same deployment.

Custom domains are **off on a platform until an operator enables them** (see [Operations](#operations)). Until then the dashboard
and `awid deploy domains list` say "not available on this platform yet". On the hosted platform (`awid.dev`) they are on since 2026-12-11.

**Status (2026-12-11):** **switched on for the hosted platform** (Deploy API configuration only; see "Switched on" below). The public
guide is `/docs/custom-domains`; the Deploy demo on the landing page simulates them, labelled as such. Custom domains are part of AWID Deploy, so they need an
active Starter, Pro or Business plan (1, 3 or 10 domains). See [Production readiness](#production-readiness-2026-12-11) for what was
verified and what switching them on takes.

## Plans

| Plan | Custom domains |
|---|---:|
| Free | 0 |
| Starter | 1 |
| Pro | 3 |
| Business | 10 |

The number counts the domains you have added across **all** your deployments, pending or connected. A removed domain, or one that
belonged to a deleted deployment, frees its place at once. Prices and resource limits are not affected. See
[pricing-and-billing.md](pricing-and-billing.md) for how beta and grandfathered grants are treated.

## Adding a domain

In the dashboard: open the deployment, **Domains**, type the name, **Add domain**. From the CLI (in the folder with `awid.toml`, or
give the deployment id first):

```
awid deploy domains add app.example.com
awid deploy domains list
awid deploy domains verify app.example.com     # check now; the platform also checks every few minutes
awid deploy domains remove app.example.com     # asks first; --yes skips the question
```

Adding a domain gives you **two DNS records** to create at your DNS provider. Both are checked by the AWID platform itself; nothing
the browser or the CLI says is trusted.

### 1. Ownership: a TXT record

| Type | Name | Value |
|---|---|---|
| TXT | `_awid-challenge.app.example.com` | `awid-domain-verification=<token shown for this domain>` |

The token is random (32 bytes from a cryptographic generator) and belongs to **this claim only**. Adding the same domain again, or
another user adding it, gives a different token, so an old TXT record never proves a new claim. **Keep the record**: ownership is
checked again regularly while the domain is connected.

### 2. Routing: where the name points

**A subdomain** (`app.example.com`, `www.example.com`):

| Type | Name | Value |
|---|---|---|
| CNAME | `app.example.com` | `<name>.awid.tech` |

**An apex domain** (`example.com`) cannot have a CNAME record. Use the A record(s) shown in the dashboard (the Deploy VM's public
IPv4 address), and remove every other A record and **all AAAA records** for that name. A DNS provider's "CNAME flattening" or
"ALIAS/ANAME" record pointing to `<name>.awid.tech` works too, as long as the published A records end up being AWID's.

The routing check requires that **every** address the name resolves to (following CNAMEs) is AWID's:

* an A record to any other address is refused (visitors would sometimes reach another server);
* an AAAA (IPv6) record is refused: AWID Deploy is reachable over IPv4 only for now;
* a proxy in front (for example Cloudflare's orange cloud) shows the proxy's addresses and is refused: set the record to "DNS only";
* a CAA record on the name or a parent that does not allow `letsencrypt.org` is refused **before** any certificate is requested, with
  the record to add.

### What happens next

| Status | Meaning |
|---|---|
| Waiting for the TXT record (`pending_verification`) | The claim exists; nothing is routed. Checked every 10 minutes, or on **Check DNS now**. Expires after 7 days without the TXT record. |
| Ownership verified (`verified`) | The TXT record proved ownership; the name is now reserved for you. Waiting for the routing record. |
| Connected (`active`) | Both checks passed; the name is on the deployment's route and its certificate is being obtained. |
| Suspended (`suspended`) | Verified, but not served: beyond the plan's allowance, the plan lapsed, you suspended it, or its ownership record has been missing for a day. Everything about it is kept. |

**HTTPS** is shown separately and is **ready only when a browser-trusted certificate is actually served** for the name (the
platform makes a real TLS handshake and checks it against the public trust store) **and has not ended since**. Until then the
dashboard shows no link and the CLI says the certificate is being obtained; it usually takes under a minute. States: not yet,
being obtained, ready, expiring (renewal due: still valid, probed every few minutes), or failing with the reason. A certificate
whose end date has passed is never shown as ready, even before it is probed again.

## Removing, moving and losing a domain

* **Removing** a domain takes it off the deployment's route at once; you can then delete the DNS records. To move a domain to
  another of your deployments, remove it and add it there (the new claim has a new token).
* **Deleting** a deployment releases its domains.
* **Losing ownership:** the TXT record is checked every hour while the domain is connected, and every 10 minutes once it is found
  missing. From the first check that **conclusively** finds it missing (a resolver failure never counts, and never moves the clock):
  * the domain is still served for **24 hours** (a mistake can be fixed in time; the dashboard shows the deadlines);
  * after 24 hours it is **taken off the route** (suspended): the deployment no longer receives its traffic, even if the name still
    points to AWID. The claim stays reserved, so nobody else can take it yet, and restoring the record serves it again;
  * after **3 days** the claim is **released**: anyone who proves ownership with their own token can claim it.

  A new owner who cannot wait can ask support: an operator can release a claim at once (see [Operations](#operations)).
* **Losing routing:** if the name stops pointing only to AWID for more than 3 days, it is taken off the route (back to "ownership
  verified") until the record is fixed. A temporary DNS outage never changes anything: a lookup that fails is retried, never counted
  as a missing record.
* **Stopping** a deployment stops serving its domains with it; starting it serves them again at once.

## Plan changes

The plan decides how many custom domains are **served**; records are never deleted because of the plan.

* **Downgrade:** the domains within the new allowance stay served (connected ones first, then the oldest); the others are
  **suspended** (`plan_limit`) with all their settings. To choose which ones stay, suspend one (`awid deploy domains suspend`, or
  **Suspend** in the dashboard) and resume another (`resume`); a resume beyond the allowance is refused.
* **Lapse** (no Deploy plan, or a suspended account): every custom domain is suspended (`plan_lapsed`). The deployment and its
  `https://<name>.awid.tech` address are not affected. New domains cannot be added and none can be resumed.
* **Upgrade or renewal:** domains the plan had suspended are resumed (up to the allowance, oldest first) and served again once
  their DNS checks pass. A domain **you** suspended stays suspended until you resume it.
* While the plan cannot be read (the platform's account service is unreachable), nothing is suspended and nothing is newly
  connected; "Check DNS now" answers 503 until it can be read again.
* The plan is applied on every monitor pass (every 2 minutes) and before every manual check, under the same per-account lock as
  adding a domain, so concurrent changes cannot serve more domains than the plan allows. A suspended domain still counts as one of
  your added domains.

## Security model

* **One owner per name.** A name can be *verified* by only one claim at a time (a database unique index). Several users may have a
  pending claim; the first to prove ownership with **their own** token wins, the others are told the name is in use.
* **Unverified names are never routed.** A name reaches a deployment's route only after both checks pass on the server. Removal,
  expiry and deletion remove it from the route before the name is released, and the Runtime Manager refuses to put a name on one
  deployment's route while another deployment's route still carries it, so a released name can never deliver one tenant's traffic
  to another.
* **No on-demand TLS.** Caddy obtains a certificate only for names that are on a route, i.e. verified and pointing to AWID. A TLS
  connection for any other name fails at the handshake; nothing is served for it. This also keeps the ACME rate limits out of reach of
  anyone who merely points a name at AWID.
* **Input:** names are normalised (lower case, trailing dot removed, internationalised names converted to their `xn--` form) and
  must be a plain DNS host name: no scheme, path, port, user, wildcard or IP address, at least two labels, and not under a reserved
  suffix (`awid.tech`, `awid.dev`) or a special-use name (`localhost`, `.local`, `.test`, `.example`, `.invalid`, `.onion`,
  `.internal`, `.arpa`, `.lan`, `.home`, `.corp`, `.localdomain`).
* **No serving without ongoing checks:** the Runtime Manager holds each deployment's custom names on a **lease of 3 hours** that only
  the Deploy API renews (its monitor re-sends every list every 2 minutes). If the Deploy API stops confirming them (rolled back,
  broken, switched off without withdrawing), the names leave the route when the lease ends. After a Runtime Manager restart, names
  still on a route are kept for 15 minutes only, until the Deploy API confirms them; a name the Deploy API released meanwhile is
  never brought back.
* **One change at a time:** every change of a deployment's domains (checks, activation, removal, suspension, plan enforcement, an
  operator's release, the monitor) runs under that deployment's lock and sends the whole list computed inside it, so the Runtime
  Manager always ends with the database's current list.
* **Access logs:** requests for custom domains are logged exactly like `<name>.awid.tech` ones: method, host, status, size and
  timing only. The path and query string, request headers (cookies, authorization), the client's address, TLS details and response
  headers are never logged (`deploy-vm/Caddyfile`, one filter for every site, including the catch-all).
* **Access:** every endpoint is behind the Gateway's session and CSRF checks; another user's deployment or domain answers 404.
  Adding, removing and resuming need a verified email address. Claims, checks, removals, suspensions and resumptions share their own
  rate limit (10 a minute per user), whatever the letter case of the path.
* **Audit:** additions, verifications, connections, disconnections, suspensions, resumptions and removals (including those caused by
  deleting or taking down a deployment, and an operator's release) are recorded in the deployment's activity history with the name
  only; the verification token is never logged or shown to an operator.

## Troubleshooting

| Message | What to do |
|---|---|
| No TXT record `_awid-challenge.…` was found yet | Create it exactly as shown. Some DNS providers append the zone: enter only `_awid-challenge.app` in a zone `example.com`. Changes can take minutes to hours. |
| The TXT record holds a different verification value | It is from an earlier claim. Replace the value with the one shown now. |
| … does not resolve to an address yet | Create the CNAME (subdomain) or A record (apex). |
| … resolves to …, which is not AWID | Remove the other A records, or turn off the proxy ("DNS only"). |
| … has an IPv6 (AAAA) address | Remove the AAAA records for the name. |
| A CAA record … does not allow Let's Encrypt | Add `CAA 0 issue "letsencrypt.org"` on the name shown. |
| DNS could not be checked right now | Nothing changed; the platform retries. |
| Domain already in use | Another deployment (yours or someone else's) has proven ownership. Remove it there first, or contact support. |
| Connected, HTTPS failing | The platform shows why the certificate could not be obtained (usually the CAA record or a rate limit); it retries automatically. |
| The ownership TXT record … has been missing since … | Restore the record before the dates shown: it is taken off the route a day after it was first found missing and released after three. |
| Suspended: beyond your plan's allowance | Suspend another domain and resume this one, or move to a larger plan. |
| Suspended: your plan has lapsed | Renew the plan; the domains are served again automatically. |
| Domain already in use (and it is yours now) | The previous holder's claim is released three days after its TXT record disappeared; for a faster handover, contact support. |

## Limitations

* IPv4 only: AAAA records must not be present.
* No wildcard domains (`*.example.com`).
* A certificate is issued by Let's Encrypt per domain over HTTP-01/TLS-ALPN-01, so port 80 or 443 of the Deploy VM must be reachable
  from the internet and the name must point directly at it. Let's Encrypt's rate limits apply (for example 50 certificates per
  registered domain per week, 5 failed validations per name per hour); Caddy backs off and retries.
* Up to 25 names per deployment on the Runtime Manager, whatever the plan.

## API

All under the Gateway's `/api/deploy` (session cookie and `X-Awid-Csrf: 1` for changes):

| Method and path | Answer |
|---|---|
| `GET /deployments/{id}/domains` | `{ available, used, max, domains: [...] }` |
| `POST /deployments/{id}/domains` `{ "hostname": "app.example.com" }` | 201 with the domain and its `records`; 400 invalid name; 403 plan has none or email not verified; 409 limit reached, already added, or in use; 503 not enabled |
| `GET /deployments/{id}/domains/{domainId}` | the domain |
| `POST /deployments/{id}/domains/{domainId}/verify` | checks DNS now; the domain as it is after the check |
| `DELETE /deployments/{id}/domains/{domainId}` | 204; the name is off the route |
| `POST /deployments/{id}/domains/{domainId}/suspend` | the domain, suspended by its owner (not served; kept) |
| `POST /deployments/{id}/domains/{domainId}/resume` | the domain, checked again and served when its DNS is right; 409 when the plan has no room; 403 without a plan |

A domain: `id`, `hostname`, `status` (`pending_verification`, `verified`, `active`, `suspended`), `suspension` (`plan_limit`,
`plan_lapsed`, `owner`, `ownership_lost` or null) and `suspensionDetail`, `ownershipLostSince`, `apex`, `problem`, `records`
(`purpose`, `type`, `name`, `value`, `note`),
`certificateStatus` (`none`, `pending`, `issued`, `expiring`, `invalid`, `unreachable`), `certificateNotAfter`,
`certificateDetail`, `httpsReady` and `url` (only when HTTPS is ready), and timestamps.

## Operations

### How traffic flows

Custom names follow the same path as `*.awid.tech`: DNS → the Deploy VM's public IP → Caddy (ports 80/443, the Docker compose stack)
→ the deployment's route → its container. The Gateway (awid.dev) is not on this path; it only forwards the management API.

* The **Deploy API** stores claims (table `custom_domains`), runs the DNS checks over DNS-over-HTTPS
  (`https://cloudflare-dns.com/dns-query`, then `https://dns.google/resolve`), and sends each deployment's full list of connected
  names to the Runtime Manager (`PUT /deployments/{id}/hostnames` on its Unix socket). A background monitor (every 2 minutes) applies
  each account's current plan, rechecks pending claims every 10 minutes, connected and suspended ones every hour (every 10 minutes
  while an ownership record is missing), certificates every 5 minutes until issued and while they near their end, and re-sends every
  list (which renews the Runtime Manager's lease).
* The **Runtime Manager** keeps each deployment's names, on a 3-hour lease (`Runtime__CustomHostnameLease`), and writes them into the
  deployment's own Caddy route (one route, several host matchers), so they follow every update, restart and container replacement;
  a stop removes them with the route. An unchanged list only renews the lease (no Caddy reload). After a restart of the Runtime
  Manager it keeps the names it finds on Caddy's routes for 15 minutes (`Runtime__CustomHostnameAdoptionGrace`) until the Deploy
  API re-sends them; the reconciler (every 30 seconds) takes names whose lease ended off the route.
* **Caddy**'s automatic HTTPS obtains a certificate for each host on a route (HTTP-01 or TLS-ALPN-01, Let's Encrypt, the account
  email `ACME_EMAIL`) and renews it. The wildcard `*.awid.tech` certificate (DNS-01) is unchanged. There is no `on_demand` TLS.

### Prerequisites (all on the Deploy VM side; none are applied by this change)

1. **Inbound 80 and 443 from the internet** to the Deploy VM: Docker publishes them (`deploy-vm/docker-compose.yml`) and the
   `DOCKER-USER` rules allow them; **verify the Azure NSG** of the Deploy VM allows TCP 80 and 443 from `Internet` (today only 443
   may be needed by `*.awid.tech`; HTTP-01 needs 80, TLS-ALPN-01 needs 443 — allow both).
2. **A static public IPv4** for the Deploy VM (the apex A record points to it; if it changes, every apex customer breaks). Confirm the
   Azure public IP is *Static*.
3. **Outbound HTTPS** from the host to the DoH resolvers above (the Deploy API runs on the host; the host's outbound traffic is not
   filtered today) and to Let's Encrypt's ACME API from the Caddy container.
4. `ACME_EMAIL` set to a monitored address (already required by the Caddyfile).
5. The CAA records of `awid.tech`, if any, are not affected; customers' CAA records are checked by the platform.

### Configuration (`/etc/awid/deploy-api.env`)

```
Deploy__CustomDomains__Enabled=true
Deploy__CustomDomains__ExpectedIPv4__0=<deploy-vm-public-ipv4>
# Optional: Deploy__CustomDomains__ExpectedIPv6__0 (leave unset: IPv4 only), Deploy__CustomDomains__DnsOverHttpsEndpoints__0/1,
# Deploy__CustomDomains__ReservedSuffixes__0 (default awid.dev; the PublicDomain awid.tech is always reserved)
```

Without both settings the feature stays off: the endpoints answer 503 (the list answers `available: false`) and the monitor does
nothing. The plan allowance comes from the Gateway (`maxCustomDomains` in the entitlement answer); an older Gateway sends none, which
the Deploy API treats as 0.

### Releasing a claim (operator procedure)

Use this when the holder of a name no longer owns it and its new owner cannot wait for the automatic release (three days after the
ownership record disappeared), or to stop a domain being served at once.

1. Find the claim: in the dashboard, **Administration → Custom domains** (search by part of the name or by status; open a claim to see
   its owner, deployment, ownership record, routing and certificate state and the actions already taken on it). The same through the
   API (administrator session and CSRF header): `GET /api/admin/domains?hostname=app.example.com` (or `?q=&status=&offset=&limit=`)
   and `GET /api/admin/domains/{id}`. Neither ever shows the verification value; a non-administrator gets 404 for all of them.
2. Confirm the request: the person asking must show they control the name's DNS now (for example by adding a TXT record you choose).
3. Release it: **Release domain** on the claim's page (it states the consequences and needs a reason), or
   `POST /api/admin/domains/{id}/release` with `{"reason": "..."}` (required; recorded). The claim is removed, the name
   leaves the deployment's route, and the administrators' audit trail (`domain.release`), the owner's activity and the deployment's
   history record it. A 202 answer (`routeUpdated: false`) means the Runtime Manager did not confirm yet: the name is released, and the
   monitor sends the deployment's list again until it is confirmed; the Runtime Manager's lease removes it in any case.
4. The new owner adds the domain to their own deployment and proves it with their own TXT record.

### Production readiness (2026-12-11)

**Tests.** Unit and API tests cover ownership (TXT), routing (CNAME/A, AAAA, proxies, CAA), isolation between tenants, plan allowances,
downgrade/lapse/renewal, removal, release, deletion, takedown, concurrency, rate limits and the operator release. A real Caddy test (internal
CA) covers multi-host routes, refusal of a second deployment, no certificate for unrouted names, and the access-log filter. The isolated
**ACME** test (`Awid.Tests/Runtime/CaddyAcmeIntegrationTests.cs`, environment `.github/scripts/start-acme-test-env.sh`, run by the Docker smoke
workflow) runs Pebble, Let's Encrypt's test CA, against the repository's Caddyfile. It shows:

* a routed name gets an ACME certificate over a real challenge;
* a name that points at the server but is on no route never gets one;
* a failed challenge leaves no certificate and no fallback, and the name is issued on Caddy's own retry once DNS is fixed;
* a 150-second certificate is renewed before it ends, with every handshake in between served and trusted.

**Live facts** (read-only, recorded in the operator's deployment log):

* Deploy VM public IPv4 9.205.156.48 (static); `awid.tech` and `*.awid.tech` point to it.
* No AAAA record exists for `awid.tech`, and no CAA record.
* The NSG allows TCP 80 and 443 from the Internet, and ufw allows 80 and 443.
* Migration `20261201114235_AddCustomDomains` is applied.
* The running Gateway (`f5cde91`) and Deploy VM code (`928a2b3`) both contain the feature, and CLI 0.2.2 has `awid deploy domains`.

**Switched on, 2026-12-11 (owner-approved):**

* A `CanNotDelete` lock `no-delete-public-ip` on the Deploy VM's public IP resource (`awid-deploy-vm-ip`).
* `/etc/awid/deploy-api.env`: the two settings below appended (backup `deploy-api.env.bak-before-custom-domains-20261211T115747Z` beside
  it), then only `awid-deploy-api` restarted: health 200, no failure in its log, the Runtime Manager and every container unchanged.
* Verified on the hosted platform with the released CLI: a deployment on a paid plan reports its allowance; names under awid.tech and
  awid.dev, IP addresses and invalid names are refused; a name whose TXT record does not exist stays "waiting for the TXT record" and
  is served **no** certificate (the TLS handshake fails; port 80 only redirects); removal frees the allowance; `remove` without a terminal
  refuses to act without `--yes`. The existing deployment kept answering throughout.
* **Not yet verified on the hosted platform:** issuance of a Let's Encrypt certificate for a real domain, its renewal and ownership loss.
  These need a domain the owner controls that is not under awid.dev or awid.tech; the same paths are covered in CI against Pebble.

The steps that were taken:

1. Add `Deploy__CustomDomains__Enabled=true` and `Deploy__CustomDomains__ExpectedIPv4__0=9.205.156.48` to `/etc/awid/deploy-api.env`
   on the Deploy VM, then restart `awid-deploy-api`. No other service restarts.
2. Recommended first: a `CanNotDelete` lock on the Deploy VM's public IP resource. Apex customers point A records at that address; if it
   were deleted and reallocated to someone else, their names would serve that party. A lock costs nothing.
3. Test with a domain the owner controls on a paid test account (step 5 of the rollout below), then an apex domain.

**AWID's own DNS:** no change is needed. Customers create records in **their** zones only. **Azure:** no new resource and no size change.

**Cost:** none that recurs. Let's Encrypt certificates are free. The Deploy VM, its static IP and its bandwidth are already paid for. A
certificate adds a few kilobytes to Caddy's volume. Note that `caddy_data` is not part of the off-site backup; if it is lost, Caddy
obtains every certificate again, within Let's Encrypt's per-domain limits.

### Rollout (in order; each step is reversible)

1. **Runtime Manager** with the hostnames endpoint and multi-host routes. Without names it writes exactly the routes it wrote
   before (one host), so existing deployments and tunnels are unaffected.
2. **Deploy API** with migration `20261201114235_AddCustomDomains` (additive: one new table and its indexes). The feature flag stays
   off.
3. **Gateway** with the `maxCustomDomains` allowance and the domain rate limit, and the **dashboard**.
4. Check the prerequisites above, then set the configuration and restart the Deploy API.
5. Test with a domain you own on a test account: TXT, CNAME, connected, a trusted certificate, removal; then an apex domain.
6. Release the CLI with `awid deploy domains`.

### Rollback (always in this order)

1. **Turn it off first:** set `Deploy__CustomDomains__Enabled=false` and restart the Deploy API. The endpoints answer 503 (the list
   `available: false`), and within one monitor pass (2 minutes) every connected name is taken off its route: the log shows
   "custom host names of … were taken off its route" for each deployment. The claims are kept; turning the feature on again serves
   them again after their next check.
2. **Check** with the Caddy admin API that every managed route (`deploy-<id>`) has a single host.
3. **Then** roll back binaries, in reverse rollout order: dashboard and Gateway, the Deploy API, the Runtime Manager. A Deploy API
   rolled back without step 1 never confirms the names again, so the Runtime Manager drops them when their 3-hour lease ends; step 1
   makes that immediate. A previous Runtime Manager does not know custom names: install it only after step 2.
4. **Database (last, optional):** the migration's `Down` drops `custom_domains`; only after the feature is off and no route carries a
   custom name.
