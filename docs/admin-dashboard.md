# Administration dashboard

A separate, protected area of the dashboard at **`/admin`** for the people who run AWID: users, deployments, logs and platform switches. It is a different experience
from the user dashboard (its own navigation, its own lazily-loaded code) and it is **authorized on the server**: hiding the link is not the protection.

## Who is an administrator

Administrators are listed by **user id** in the Gateway's configuration:

```
# deploy/.env
ADMIN_USER_IDS=3f0c1c2e-....,9b1d....        # comma-separated user ids; empty (the default): nobody
```

Compose passes it as `Gateway__Admin__UserIds`; apply with `$C up -d gateway`. A user id is shown in the dashboard's Account page (and in `awid whoami`).

* Being listed is the **only** way to become an administrator. No endpoint grants or removes the role, so it cannot be escalated from inside the application, and a stolen
  account that is not listed gets nothing.
* With no administrator configured, **every** `/api/admin/*` endpoint answers **404**, as if it did not exist.

## How every request is authorized

`Awid.Gateway/Admin/AdminAccess.cs` runs before every `/api/admin` endpoint. A request passes only when **all** hold:

1. administrators are configured;
2. it carries the dashboard's **session cookie** and **no `Authorization` header**: a CLI access token can never administer, even next to a valid cookie;
3. the signed-in user is listed (otherwise **404**: a non-administrator cannot even tell the endpoints exist; the attempt is logged);
4. the administrator's email address is verified (a disabled account has no valid session at all);
5. a state-changing request carries the CSRF header (`X-Awid-Csrf`) and stays within the sensitive rate limit (`GatewayApplication.SensitivePolicy`).

Every change (also lifting a suspension, a ban or a deactivation) **requires a reason** and is written to the **append-only admin audit trail** (`admin_audit_events`) in the same database transaction as the change itself:
administrator id and email, action, target type and id, what changed ("before -> after"), the reason, the outcome (`succeeded`, `failed`, `pending`), IP address and time.
A database trigger refuses every `UPDATE` and `DELETE` on that table, so nothing in the application can rewrite or erase it. Account changes are also recorded in the user's own
audit events (what the user sees in their dashboard), without naming the administrator.

The Gateway reaches deployments through the Deploy API's **administrator routes** (`/api/operator/admin/*`). They are not under `/api/deploy`, so the user proxy can never
forward to them; they require the service token **and** the marker header `X-Awid-Operator: admin` that only the Gateway's admin endpoints set.

**Never shown to administrators:** environment-variable values (only their count), decrypted credentials, stored configuration blobs, password hashes, token secrets.

## What administrators can do

| Area | Capability | API |
|---|---|---|
| Overview | users (total, active in 30 days, new, unverified, suspended, banned), deployments by state, resources allocated, runtime capacity and firewall verdict, Deploy API reachability, registry state, failed sign-ins (24 h), recent deployment failures and admin actions | `GET /api/admin/overview` |
| Users | search by email, name or id; filter by status (active, unverified, suspended, deactivated, banned) and plan; deployments and allocated resources per user | `GET /api/admin/users` |
| User | details, registration, plan and entitlement, subscriptions, sessions, tokens, 30-day usage, deployments, account activity, admin actions on the account | `GET /api/admin/users/{id}` |
| | **deactivate / reactivate**: deactivated accounts are signed out everywhere and cannot sign in; their deployments keep running | `POST .../deactivate`, `.../reactivate` |
| | **suspend / unsuspend**: the account can still sign in and see its data, but cannot create, update, restart or start deployments (Deploy access "suspended", with the reason shown to the user); optionally stops its deployments | `POST .../suspend`, `.../unsuspend` |
| | **ban / unban**: deactivated for abuse, signed out; by default its deployments are stopped (never deleted) | `POST .../ban`, `.../unban` |
| | **set plan**: replaces any administrator-granted plan (a paid subscription is never touched) with `free`, `starter`, `pro`, `business` for 1-36 months or without end, or `none` | `POST .../plan` |
| Deployments | all deployments across users; filter by owner (email or id), state, owner's plan, name; resource-heavy and failing ones are marked | `GET /api/admin/deployments` |
| Deployment | details, live runtime status, activity history, admin actions; **stop / start / restart** (stop is non-destructive; the owner cannot start what an administrator stopped); **permanent delete** only with the deployment's name typed exactly | `GET /api/admin/deployments/{id}`, `POST .../stop|start|restart`, `POST .../delete` |
| Logs | searchable: sign-ins and account events; deployment activity incl. runtime failures; administrative actions | `GET /api/admin/logs?source=account|deployment|admin` |
| Billing (in Logs) | every payment provider event (Paddle webhooks and reconciliation findings): what it did, its ids and amount; the problems that need an administrator (a refused payment, a duplicate subscription to refund, a failed cancellation) until marked resolved, with a reason (audited) | `GET /api/admin/logs?source=billing[&attention=true]`, `POST /api/admin/billing/events/{id}/resolve` |
| Settings | the platform switches below | `GET /api/admin/settings`, `PUT /api/admin/settings/{key}` |

Administrators cannot deactivate, suspend or ban their own account. Unbanning does not start the deployments the ban stopped: an administrator starts them (the owner cannot
start what an administrator stopped). Reads (opening a user or a deployment) are not written to the audit trail; changes are.

## Platform switches

Stored in `platform_settings`; a key nobody has set has its default. Only these keys exist; none of them can turn on something the deployment's configuration keeps off
(registry issuance, external registries and payments are not switches).

| Key | Default | Effect |
|---|---|---|
| `registrations.open` | `true` | Off: nobody can create a new account (503); existing accounts are not affected. |
| `deploy.creation.open` | `true` | Off: no new deployment can be created (503 from the Gateway); existing ones keep running and can be updated, stopped and started. |
| `deploy.free_plan.open` | `false` | On: every verified account without another plan gets the Free plan. Either this or `DEPLOY_FREE_PREVIEW_ENABLED` opens it. Subject to the same capacity check as the Free plan. |
| `plans.<id>.available` | `true` for Free, `false` for paid plans | Off: the plan is shown as "coming soon" on the pricing page and cannot be chosen; users who have it keep it. **On only when the Runtime's configured capacity holds one account at the plan's limits** (otherwise 409, audited as failed; see `docs/pricing-and-billing.md`, "Capacity"). |
| `announcement` | empty | A short message shown at the top of every user's dashboard. |

## First administrator, step by step

1. Sign in to the dashboard with the account that will administer; copy its user id from the Account page.
2. Put it in `ADMIN_USER_IDS` in `deploy/.env` on the Gateway host and run `$C up -d gateway`.
3. Sign out and in again; the sidebar shows **Administration**. Open `/admin`.

To remove an administrator, take the id out of `ADMIN_USER_IDS` and restart the Gateway: the next request is refused.
