# AWID Security Audit — Traceability Report

> **Dated report (2026-11-10).** A traceability report for one security assessment, kept as a record. It does not cover later features; the current security model is in [architecture.md](architecture.md).

**Audit source:** External security assessment (findings referenced in commit `c4d509b` and `1e1f338`)\
**Report date:** 2026-11-10  
**Compiler:** Derived from commit bodies, codebase inspection, and test evidence  
**Scope:** AWID gateway, control plane, CLI, and dashboard

---

## Summary

| Status | Count |
|--------|-------|
| VERIFIED | 8 |
| UNRESOLVED — ORIGINAL FINDING UNKNOWN | 4 |
| **Total findings** | **12** |
| Separate controls | 1 (Control A — Turnstile CAPTCHA) |

The original audit document is not present in the repository. Finding subjects for AWID-02, 03, 06, and 10 cannot be established from available evidence; these are recorded as unresolved until the source document is located.

---

## Findings

### AWID-01 — Host Validation / HTTP 421

| Field | Value |
|-------|-------|
| **Severity** | Medium |
| **Status** | VERIFIED |
| **Remediation commit** | `c4d509b` |

**Description:** The gateway accepted requests whose `Host` header did not match the configured public domain or any registered tunnel subdomain. A request with a foreign authority could reach internal API endpoints or receive application responses that implicitly confirm the host is valid.

**Implementation:** `HostValidationMiddleware` (`Awid.Gateway/HostValidationMiddleware.cs`) runs only when `Gateway:PublicScheme` is `https` (production/staging). It passes requests that match:
1. The exact `Gateway:PublicDomain` (apex)
2. A single-label subdomain of `Gateway:PublicDomain` (tunnel hosts and reserved-subdomain paths)
3. Any entry in `Gateway:AltDomains` (alternative apex domains, e.g. the staging sslip.io name)
4. An IP-address host (Docker health checks, direct-to-socket connections)

Any other authority receives `421 Misdirected Request` with a plain-text body. `AltDomains` subdomains are explicitly rejected (apex only).

**Automated tests:** `HostValidationTests` class in `Awid.Tests/Gateway/HostValidationTests.cs`:
- Exact public domain, valid tunnel subdomain, and IP-address hosts all pass through (200)
- Unrelated domains, suffix-confusion (`awid.dev.evil.example`), prefix-confusion (`evilawid.dev`), deep subdomains (`a.b.awid.dev`), and empty hosts all receive 421
- `AltDomains` apex passes; its subdomains receive 421
- Trailing-dot FQDN notation is normalised before comparison
- `Gateway_with_https_scheme_includes_new_security_headers` (integration) confirms the middleware activates under https scheme

**Limitations:** `HostValidationMiddleware` is inactive in `http` environments (development and tests). In production, Caddy provides a first layer of host filtering before traffic reaches the gateway; the middleware is defence-in-depth.

---

### AWID-02 — UNRESOLVED — ORIGINAL FINDING UNKNOWN

| Field | Value |
|-------|-------|
| **Status** | UNRESOLVED |

No reference to AWID-02 exists in any commit message, code comment, source file, or documentation in this repository. The subject, severity, and remediation of this finding cannot be established without the original audit document.

**Action required:** Locate the original audit report and add an entry for this finding.

---

### AWID-03 — UNRESOLVED — ORIGINAL FINDING UNKNOWN

| Field | Value |
|-------|-------|
| **Status** | UNRESOLVED |

No reference to AWID-03 exists in any commit message, code comment, source file, or documentation in this repository. The subject, severity, and remediation of this finding cannot be established without the original audit document.

**Action required:** Locate the original audit report and add an entry for this finding.

---

### AWID-04 — HSTS on Tunnel Error Responses

| Field | Value |
|-------|-------|
| **Severity** | Low |
| **Status** | VERIFIED |
| **Remediation commit** | `c4d509b` |

**Description:** When a browser visits a tunnel subdomain that has no registered tunnel (or is not yet connected), the gateway returns a 404 error response. If this response omits `Strict-Transport-Security`, the browser may subsequently allow HTTP fallback to the same origin, defeating HSTS enforcement for the tunnel visitor. Similarly, 421 responses from `HostValidationMiddleware` for foreign hosts must carry HSTS to prevent retry over HTTP.

**Implementation:** Two places now emit HSTS unconditionally when `Gateway:PublicScheme` is `https`:

1. **`HostValidationMiddleware`** (`Awid.Gateway/HostValidationMiddleware.cs`, line 67): adds `Strict-Transport-Security: max-age=31536000` on every 421 response. This path bypasses the security-header middleware (which only runs for gateway-host requests).

2. **`GatewayErrors.WriteAsync`** (tunnel routing path): adds `Strict-Transport-Security` on 404 responses for unknown or disconnected tunnels. This path also bypasses the main security-header middleware because tunnel responses are handled before that middleware runs.

The main security-header middleware (`GatewayApplication.cs` lines 154–173) adds HSTS on all gateway-host responses when `PublicScheme` is `https`.

**Automated tests:** `HostValidationIntegrationTests` in `Awid.Tests/Gateway/HostValidationTests.cs`:
- `Tunnel_404_includes_hsts_when_public_scheme_is_https` — sends `GET /` to a subdomain with no tunnel; asserts `Strict-Transport-Security` is present on the 404 response
- `Tunnel_404_does_not_include_hsts_when_public_scheme_is_http` — confirms HSTS is absent in HTTP environments (development)
- `Adds_hsts_to_421_response` (`HostValidationTests`) — asserts HSTS is present on 421 responses from the middleware

---

### AWID-05 — Reserved Subdomains

| Field | Value |
|-------|-------|
| **Severity** | Medium |
| **Status** | VERIFIED |
| **Remediation commit** | `c4d509b` |

**Description:** Without a blocklist of reserved subdomain names, users could register tunnels (or control-plane subdomain reservations) under names like `api`, `admin`, `auth`, or `mail`, impersonating gateway infrastructure or receiving traffic intended for first-party services.

**Implementation:** `GatewayOptions.ReservedSubdomains` (`Awid.Gateway/GatewayOptions.cs`, lines 65–85) is the authoritative list. It covers:
- Gateway infrastructure (`www`, `api`, `app`, `admin`, `dashboard`, `gateway`, `tunnel`, `status`, `docs`, `static`)
- Authentication and account management (`auth`, `login`, `logout`, `account`, `accounts`, `register`, `signup`, `verify`, `confirm`)
- Identity/SSO (`id`, `identity`, `sso`, `oauth`, `saml`)
- Security and abuse (`security`, `abuse`, `cert`, `pki`, `ssl`, `tls`)
- Email infrastructure (`mail`, `smtp`, `imap`, `pop`, `mx`, `email`, `webmail`, `noreply`, `mailer`, `bounce`)
- Support and documentation (`help`, `support`)
- Payments and billing (`pay`, `payment`, `billing`, `checkout`, `invoice`)
- Infrastructure and monitoring (`health`, `monitor`, `metrics`, `cdn`, `assets`, `media`, `files`)
- Operations (`ops`, `internal`)

`ControlPlaneOptions.ReservedSubdomains` is populated from the same list at startup via `PostConfigure`, ensuring the control-plane subdomain-reservation endpoint rejects the same names as the tunnel authenticator.

**Automated tests:** `ReservedSubdomainTests` class in `Awid.Tests/Gateway/ReservedSubdomainTests.cs`:
- `Reserved_names_are_in_the_default_list` — parameterised assertion that specific names (`api`, `www`, `auth`, `mail`, `admin`, `monitor`, etc.) appear in the default list
- `Default_reserved_list_has_no_duplicates` — the list contains no duplicate entries (case-insensitive)
- `Default_reserved_list_contains_only_valid_subdomain_labels` — all entries are lowercase valid subdomain labels
- Case-insensitive comparison tests (uppercase, mixed-case input still matched)
- `Invalid_or_reserved_subdomains_are_rejected` (`TunnelLifecycleTests`) — `api` and `www` produce `TunnelRejectedException` from the tunnel authenticator

---

### AWID-06 — UNRESOLVED — ORIGINAL FINDING UNKNOWN

| Field | Value |
|-------|-------|
| **Status** | UNRESOLVED |

No reference to AWID-06 exists in any commit message, code comment, source file, or documentation in this repository. The subject, severity, and remediation of this finding cannot be established without the original audit document.

**Action required:** Locate the original audit report and add an entry for this finding.

---

### AWID-07 — SPA Fallback Exclusions for Probe Paths

| Field | Value |
|-------|-------|
| **Severity** | Low |
| **Status** | VERIFIED |
| **Remediation commit** | `21b1870` |

**Description:** The `MapFallback` SPA handler served `index.html` for any unmatched path, including sub-paths of the health-check endpoints such as `/health/ready` and `/ready/unknown`. A monitoring probe or Caddy health check hitting `/health/ready` would receive HTTP 200 with `text/html` rather than 404, potentially causing false-positive health reports. The `/health` and `/ready` endpoints themselves were unaffected because `MapGet` matches them first; only sub-paths were broken.

**Root cause:** The `MapFallback` exclusion guard in `GatewayApplication.cs` checked for `/api/*`, distribution paths (`/install.ps1`, `/install.sh`, `/releases/*`), and `/.well-known/*`, but did not exclude `/health/*` or `/ready/*`.

**Implementation:** Two `StartsWithSegments` checks added to the `MapFallback` exclusion guard (`GatewayApplication.cs`):
```csharp
|| context.Request.Path.StartsWithSegments("/health")
|| context.Request.Path.StartsWithSegments("/ready")
```
Exact paths `/health` and `/ready` continue to match their `MapGet` handlers first and are unaffected by this change.

**Automated tests:** `HealthPathFallbackTests` class in `Awid.Tests/Gateway/DashboardHostingTests.cs`:
- `Health_returns_200_json` — `GET /health` returns 200 with `application/json` and `{"status":"Healthy"}`
- `Ready_returns_200_without_control_plane` — `GET /ready` returns 200 with `{"status":"Ready"}`
- `Health_subpath_returns_404_not_spa` — `GET /health/ready` returns 404; body does not contain `<title>SPA</title>`
- `Ready_subpath_returns_404_not_spa` — `GET /ready/unknown` returns 404; body does not contain `<title>SPA</title>`
- `Normal_frontend_route_still_returns_spa` — `GET /dashboard` returns 200 SPA (regression guard)

---

### AWID-08 — Security Headers (COOP, CORP, Permissions-Policy)

| Field | Value |
|-------|-------|
| **Severity** | Low |
| **Status** | VERIFIED |
| **Remediation commit** | `c4d509b` |

**Description:** Gateway responses lacked several defence-in-depth security headers beyond the basic CSP and `X-Content-Type-Options`. Missing headers included `Cross-Origin-Opener-Policy`, `Cross-Origin-Resource-Policy`, and `Permissions-Policy`.

**Implementation:** The security-header middleware (`GatewayApplication.cs`, lines 154–173) now sets the following on all gateway-host responses:

| Header | Value |
|--------|-------|
| `X-Content-Type-Options` | `nosniff` |
| `Referrer-Policy` | `same-origin` |
| `X-Frame-Options` | `DENY` |
| `Content-Security-Policy` | `default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self' [+Cloudflare when Turnstile configured]; connect-src 'self'; frame-src [Cloudflare when configured]; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'` |
| `Cross-Origin-Opener-Policy` | `same-origin` |
| `Cross-Origin-Resource-Policy` | `same-origin` |
| `Permissions-Policy` | `accelerometer=(), ambient-light-sensor=(), camera=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()` |
| `Strict-Transport-Security` | `max-age=31536000` (only when `PublicScheme` is `https`) |

These headers are set before the response body is written and are present on all gateway-host responses (dashboard, API, health endpoints). They are intentionally absent on tunnel-proxied responses (which belong to the developer's application).

**Automated tests:** `HostValidationIntegrationTests.Gateway_with_https_scheme_includes_new_security_headers` (`HostValidationTests.cs`):
- Asserts `Cross-Origin-Opener-Policy`, `Cross-Origin-Resource-Policy`, and `Permissions-Policy` are present on `GET /health`

`DashboardHostingTests.Gateway_serves_dashboard_with_security_headers_and_spa_fallback` (`DashboardHostingTests.cs`):
- Asserts `frame-ancestors 'none'` is in the CSP on `GET /`
- Asserts `X-Content-Type-Options: nosniff` is on `GET /`
- Asserts `Content-Security-Policy` is **absent** on tunnel-proxied responses (tunnel isolation)

`HostValidationIntegrationTests` CSP tests: verify the CSP is extended with Cloudflare sources only when both Turnstile keys are configured, and that the secret key is never leaked.

---

### AWID-09 — Sliding-Window Rate Limiting and IPv6 /64 Bucketing

| Field | Value |
|-------|-------|
| **Severity** | Medium |
| **Status** | VERIFIED |
| **Remediation commit** | `c4d509b` |

**Description:** Authentication endpoints lacked per-IP rate limiting, allowing unlimited brute-force or credential-stuffing attempts. A fixed-window limiter would also allow burst attacks at window boundaries.

**Implementation:** `GatewayApplication.cs` wires ASP.NET Core's `AddRateLimiter` with four named policies, all backed by the `PerIp` helper (lines 349–378):

```csharp
private static RateLimitPartition<string> PerIp(HttpContext context, int permitsPerMinute)
```

Key design decisions:
- **Sliding window, 6 segments** (`SegmentsPerWindow = 6`, i.e. 10-second buckets): eliminates the burst loophole at fixed-window boundaries.
- **IPv6 /64 bucketing**: for IPv6 addresses, the lower 8 bytes are zeroed before forming the rate-limit key (`key = $"v6:64/{new IPAddress(bytes)}"`). A single host usually controls a /64 block; without this, rotating through the /64 would trivially bypass a per-address limiter.
- **429 with `Retry-After`**: the `OnRejected` callback sets status 429 and writes a `Retry-After` header derived from `MetadataName.RetryAfter`.
- **Queue limit 0**: requests are rejected immediately when the limit is reached rather than queued.

Named policies and their limits:
| Policy | Endpoints | Default limit |
|--------|-----------|---------------|
| `auth` | Register, login, change password, password-reset, email-verify-request | 10 req/min/IP (`AuthRequestsPerMinutePerIp`) |
| `sensitive` | Operator tunnel-stop endpoint | 20 req/min/IP |
| `device-poll` | Device-code token exchange | 60 req/min/IP |
| `tunnel-connect` | Tunnel WebSocket upgrade | 30 req/min/IP (`TunnelConnectionsPerMinutePerIp`) |

**Automated tests:** Rate-limiting logic is exercised indirectly through the integration test suite (all auth tests use `AuthRequestsPerMinutePerIp = 1000` to avoid spurious 429s during test runs). Dedicated unit tests for the IPv6 bucketing and sliding-window policy are not present; the policy is validated by configuration and code inspection.

**Limitations:** No dedicated rate-limiter unit tests exist. The IPv6 /64 bucketing is verified by code inspection only; a determined attacker with a larger IPv6 allocation would not be fully mitigated by this policy alone.

---

### AWID-10 — UNRESOLVED — ORIGINAL FINDING UNKNOWN

| Field | Value |
|-------|-------|
| **Status** | UNRESOLVED |

No reference to AWID-10 exists in any commit message, code comment, source file, or documentation in this repository. The subject, severity, and remediation of this finding cannot be established without the original audit document.

**Action required:** Locate the original audit report and add an entry for this finding.

---

### AWID-11 — RFC 9116 security.txt

| Field | Value |
|-------|-------|
| **Severity** | Informational |
| **Status** | VERIFIED |
| **Remediation commit** | `c4d509b` |

**Description:** The gateway had no `/.well-known/security.txt` file, contrary to RFC 9116 which requires a security contact disclosure for responsible vulnerability reporting.

**Implementation:** `GatewayApplication.cs` registers a `MapGet("/.well-known/security.txt", ...)` handler (lines 231–247) that generates the file dynamically from `GatewayOptions`. The response:
- Sets `Contact:` to `{baseUrl}/security`
- Sets `Canonical:` to `{baseUrl}/.well-known/security.txt`
- Sets `Expires:` to one year from the current UTC time (RFC 9116 §2.5.5: SHOULD be less than a year ahead), using `TimeProvider.GetUtcNow()` so tests can inject a fake clock
- Sets `Preferred-Languages: en` and `Policy:` pointing to the security page

The endpoint is registered before `MapFallback`, so it always returns the real response and is never swallowed by the SPA fallback. The `/.well-known` prefix is also excluded from `MapFallback` to ensure unknown well-known paths return 404 rather than SPA HTML.

**Automated tests:** `HostValidationIntegrationTests` in `Awid.Tests/Gateway/HostValidationTests.cs`:
- `Security_txt_is_served_at_well_known_path` — `GET /.well-known/security.txt` returns 200; body contains `Contact:`, `Expires:`, and `Policy:` fields
- `Security_txt_expires_within_one_year` — parses the `Expires:` date and asserts it is in the future and no more than one year ahead (RFC 9116 §2.5.5)
- `Unknown_well_known_path_returns_404_not_spa` — `GET /.well-known/does-not-exist` returns 404; body does not contain `<title>SPA</title>`

---

### AWID-12 — Minimum Password Length of 12

| Field | Value |
|-------|-------|
| **Severity** | Low |
| **Status** | VERIFIED |
| **Remediation commit** | `c4d509b` |

**Description:** No minimum password length was enforced, allowing accounts to be registered with trivially short passwords that are easily brute-forced or guessed.

**Implementation:** `ControlPlaneOptions.MinPasswordLength` defaults to `12` (`Awid.ControlPlane/ControlPlaneOptions.cs`, line 30). `AccountService.ValidatePassword` (`Awid.ControlPlane/Services/AccountService.cs`, lines 62–68) rejects passwords shorter than `MinPasswordLength`:

```csharp
public string? ValidatePassword(string? password)
{
    var min = options.Value.MinPasswordLength;
    if (string.IsNullOrEmpty(password) || password.Length < min)
        return $"Password must be at least {min} characters.";
    // ... additional checks
}
```

The same `MinPasswordLength` threshold is enforced in `PasswordResetService.ConfirmAsync` (line 129), so the minimum applies at registration, change-password, and password-reset confirmation. `ValidatePassword` is also called explicitly in the registration endpoint (`ApiEndpoints.RegisterAsync`) before the service layer is invoked, so invalid passwords are rejected before any database work.

**Automated tests:**
- `ControlPlaneApiTests` — registration with password `"short"` returns 422 (validation error)
- `PasswordResetTests.Confirm_rejects_weak_password` — password-reset confirmation with `newPassword = "short"` returns 400
- All other integration tests use `"correct horse battery"` (20 characters), which passes the minimum

---

## Control A — Cloudflare Turnstile CAPTCHA

| Field | Value |
|-------|-------|
| **Type** | Defence-in-depth control (not a numbered finding) |
| **Status** | VERIFIED |
| **Implementation commit** | `1e1f338` |

Turnstile CAPTCHA protects the registration and login endpoints against automated credential-stuffing and account-creation abuse. Backend validation rejects requests with missing or invalid Turnstile tokens when `ControlPlane:TurnstileSecretKey` is configured. Paired key validation at startup (via `OptionsValidationException`) prevents misconfiguration where a site key from one Turnstile widget is used with the secret key from another.

The CSP is extended with `https://challenges.cloudflare.com` in both `script-src` and `frame-src` only when both keys are configured, keeping the policy tight when Turnstile is disabled.

**Automated tests:** `ControlPlaneOptionsValidationTests` and `HostValidationIntegrationTests` CSP tests in `Awid.Tests/Gateway/HostValidationTests.cs`. Frontend tests in `auth.test.tsx` confirm the widget is rendered on auth forms.

**Limitations:** Turnstile is bypassed on staging using Cloudflare's test key pair. Production uses live keys; end-to-end CAPTCHA enforcement is production-only.

---

## Limitations and Caveats

1. **Original audit document absent.** AWID-02, 03, 06, and 10 have no references anywhere in this repository. Their subjects, severities, and remediation steps are unknown. This report cannot verify them.

2. **HSTS is header-only in tests.** The automated test suite runs over HTTP on loopback. `Strict-Transport-Security` header presence is verified; the browser's HTTPS enforcement behaviour is not exercised in automated tests.

3. **No dedicated rate-limiter unit tests.** The IPv6 /64 bucketing and sliding-window policy for AWID-09 are validated by code inspection only. The integration test suite overrides `AuthRequestsPerMinutePerIp` to 1000 to avoid spurious 429s.

4. **No Docker gateway healthcheck.** Docker Compose does not define a `healthcheck` for the gateway service. The `/health` and `/ready` endpoints exist and are tested, but Docker does not poll them to gate service startup or restarts.

5. **Turnstile is optional on staging.** The Cloudflare test key pair is accepted on staging, so CAPTCHA enforcement is not exercised end-to-end outside production.

6. **Staging re-probe not performed.** This report is based on code inspection and automated test evidence. No independent re-probe of the staging environment was performed after each remediation commit.

---

## Conclusion

Of the 12 original AWID security findings, **8 are verified** as remediated based on code inspection and automated test evidence:

AWID-01, 04, 05, 07, 08, 09, 11, 12

**4 findings remain unresolved** because no information about their subjects exists in this repository:

AWID-02, 03, 06, 10

To close the 4 unresolved findings, the original audit document must be located and each finding matched to its remediation (or a remediation planned if none has been applied).
