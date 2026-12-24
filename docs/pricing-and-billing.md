# Pricing, plans and billing readiness

## Plans (charged in US dollars)

> **AWID Deploy is for paid plans only (2026-12-05).** Only an account with an ACTIVE subscription to Starter, Pro or Business (a verified payment, or an
> administrator's grant of such a plan, grandfathered grants included) may create, start, restart, update or reconfigure deployments, or get a push credential. The Free
> plan, the former beta allowlist, the former free preview, a pending checkout, a canceled or expired subscription and a **past-due** one (renewal payment failed) grant
> nothing. See "Who may use AWID Deploy" below.

| Plan | Price / month | For | Running deployments | Saved projects | Custom domains | Per deployment | Support |
|---|---:|---|---:|---:|---:|---|---|
| Free | $0 | tunnels, the dashboard and trying AWID | 0 (no AWID Deploy) | 0 | 0 | - | documentation and community |
| Starter | $5 | personal projects and small applications | 1 | 3 | 1 | 512 MB, 0.25 vCPU, 1 GB disk | email, best effort |
| Pro | $15 | serious projects and small businesses | 2 | 5 | 3 | 512 MB, 0.25 vCPU, 1 GB disk | email, within 2 business days |
| Business | $29 | growing applications and professional workloads | 3 | 10 | 10 | 512 MB, 0.5 vCPU, 2 GB disk | priority email, within 1 business day |

Revised on 2026-12-01 to keep AWID Deploy affordable for students and small budgets on a modest host: small CPU shares, and **two counts**
instead of one:

* **Running deployments** (`maxActiveDeployments`): deployments that run, start, update or are still being stopped. A **stopped** deployment does not count: its container is
  removed and it uses no CPU, memory or disk quota.
* **Saved projects** (`maxSavedProjects`): every deployment the user keeps, running or stopped (a deleted one does not count).
* **Custom domains** (`maxCustomDomains`, added 2026-12-01): host names of the user's own (`app.example.com`, `example.com`) claimed across all of the user's deployments,
  pending or connected; every deployment keeps its own `https://<name>.awid.tech` address whatever the count. Enforced by the Deploy API under a per-user lock, so
  concurrent claims cannot overshoot. The beta grant and an older Gateway that does not send the field mean 0; a grandfathered (legacy) grant gets the current plan's
  allowance; combining grants takes the larger. See [custom-domains.md](custom-domains.md).

Both are enforced independently by the Deploy API: a **creation** needs room in both (a new deployment is kept and runs), a **start** needs room in the running count. The two
counts are read under one per-user lock (the same PostgreSQL advisory lock for creations and starts), so concurrent requests cannot overshoot. The older single count
`maxDeployments` is still sent in every answer, equal to `maxSavedProjects`, so an older Deploy API keeps enforcing a correct (saved) limit; a newer Deploy API that talks to an
older Gateway falls back to the old rule (every kept deployment may run).

**Plans are charged in USD** (`PlanCatalog.ChargeCurrency`). The payment provider being prepared, Paddle, does not support the Moroccan dirham (MAD), so MAD is **never** a
transaction currency: a payment event in any other currency never activates a plan. The pricing page shows an **approximate** dirham amount next to each dollar price, for
orientation only (see "Approximate dirham amounts" below).

The catalog lives in **one place in code**, `Awid.Gateway/ControlPlane/Plans.cs` (`PlanCatalog`), and is copied into `dashboard/src/plans.json` for the public pricing page;
the test `BillingTests.The_pricing_page_shows_exactly_the_plans_the_platform_enforces` fails if the two ever differ. Prices are a list per plan (`PlanPrice(currency, amountMinor)`),
so other currencies can be added without touching anything else. `GET /api/plans` (public) serves the catalog with each plan's availability, the charged currency and the dirham
display rate.

### Approximate dirham amounts

* **Source:** ExchangeRate-API's open endpoint (`https://open.er-api.com/v6/latest/USD`, no key), which publishes the USD rates once a day. Its terms
  (exchangerate-api.com/terms and /docs/free, read 2026-11-30): commercial use is allowed, caching is allowed, **attribution is required** on the pages that show the rates (the
  pricing note's "Rates By Exchange Rate API" link), **redistribution is not** allowed, and the rates are "only suitable for informational or illustrative purposes", not for
  transactions. AWID complies: the rates are only displayed, `/api/plans` serves only the rounded display rate its own pricing page needs, and billing never reads them. Whether
  showing them through our own API counts as "end use" is not spelled out; ask support@exchangerate-api.com in writing before launch, or use `Source=fixed`.
* **Read on the server only** (`ExchangeRateService`): at most once every 12 hours (the source asks for at most hourly; a client that calls too often is blocked for 20 minutes),
  kept in memory; after a failed read the next attempt is 30 minutes later. Each read has 5 seconds and at most 256 KB. An answer without a plausible USD to MAD rate (outside 1 to
  100) is ignored, a publication date in the future is not believed, and an announced end of life of the endpoint is logged. The browser never calls the rate service.
* **Fallback and staleness:** freshness is judged by when the source **published** the rate. A rate published more than 72 hours ago is never shown (even if the source still
  answers with it); then, or with `Source=fixed`, the configured approximate rate is used (`FallbackMadPerUsd`, 10.0 by default), and the page says it is a fixed approximation,
  not a live rate.
* **Shown as approximate:** "≈ 50 د.م. (MAD) a month, approximate" under the dollar price, and a note that dirham amounts are for information only, never charged, with the rate,
  its date and source (or "fixed"). The bank's rate and fees may differ.
* **Settings** (`Billing:DisplayCurrency`): `Source` (`exchangerate-api` or `fixed`), `Url`, `RefreshHours` (12), `RetryMinutes` (30), `MaxAgeHours` (72),
  `FallbackMadPerUsd` (10.0). Invalid values stop the Gateway at startup. Tests always use `fixed`.

### Paddle sandbox catalog

The Paddle **sandbox** catalog matches these prices. Its identifiers are not secrets and are kept in the local development configuration
(`Awid.Gateway/appsettings.Development.json`, section `Billing:Paddle`). The provider charges with them once its credentials are configured (see [paddle-sandbox.md](paddle-sandbox.md)).

| Plan | Sandbox price id | Amount |
|---|---|---:|
| (product "AWID", tax category SaaS) | `pro_01m8p67dhw3e5wff8x5cw2ags0` | |
| Starter | `pri_01m8p67dnn8yjjjf7v28m4k6zt` | $5.00 / month |
| Pro | `pri_01m8p67dtn6f2sk99zg6q352sr` | $15.00 / month |
| Business | `pri_01m8p67dz82bam60wqbjzar6g0` | $29.00 / month |

Free has no Paddle price. Each price is monthly, without a trial, for a quantity of exactly 1, and carries its plan id in `custom_data.awid_plan`.

* **Two environments, never mixed** (`PaddleCatalogOptions`): `Billing:Paddle:Environment` is `sandbox` (development, tests, staging) or `production` (live). The Gateway refuses to start
  when the section is incomplete, when an API key or client token does not belong to the named environment (`pdl_sdbx_apikey_…`/`test_…` for the sandbox, `pdl_live_apikey_…`/`live_…`
  for live), when a sandbox section is present in the Production environment (a sandbox provider in production would let anyone "pay" with a test card), and when a live section is
  present anywhere but Production or without `LiveDomain` equal to the Gateway's public domain. The API host follows the environment (`sandbox-api.paddle.com` or `api.paddle.com`);
  it is not a setting. Validation messages never repeat a configured value. Only the sandbox catalog is in a committed file (the development settings); the live one is configured
  only on the production host ([paddle-live.md](paddle-live.md)).
* **No secrets in files:** Paddle API keys, webhook secrets and client-side tokens are never committed; a test scans the configuration files and the dashboard sources for them.
* **Credentials** (user secrets or environment variables on a development or staging Gateway, never in a file): `Billing:Paddle:ApiKey`, `Billing:Paddle:WebhookSecret` and
  `Billing:Paddle:ClientToken`, all three or none. Exact setup: [paddle-sandbox.md](paddle-sandbox.md).

### What is enforced, and what is not promised

* **Enforced** (by the Deploy API and the Runtime Manager): the number of running deployments and of saved projects; memory, CPU and disk per deployment (a creation or an update
  above the plan is refused with 422 `PLAN_LIMIT_EXCEEDED`, naming what was asked and the plan's maximum, and nothing is changed; the CLI checks the same rule first through
  `GET /api/deploy/limits`; the Runtime Manager applies the accepted values as Docker limits and reads them back);
  128 processes per container; non-root, no VOLUME, all capabilities dropped.
* **The same for every plan, stated as a policy, not metered:** logs are the live output of the running version (up to the last 5,000 lines; older output is not kept);
  traffic is fair use (not metered or billed; abusive traffic is suspended); builds run on the user's machine with the CLI (5 creations and 5 updates, restarts or starts per
  minute per user); custom domains per the table above, once the platform enables them ([custom-domains.md](custom-domains.md)).
* Per-deployment ceilings never exceed the Runtime Manager's own (512 MB, 1 vCPU, 2 GB disk by default; minimum 0.05 vCPU): larger plans buy more deployments and better
  support, not a bigger container than the platform runs.

### Capacity: no plan is offered that the host cannot hold

**Capacity is global and separate from the plans.** A plan's numbers are per-deployment CEILINGS and per-user counts, never reserved hardware. The Runtime Manager admits a
deployment (a creation or a start) only while the totals of every RUNNING deployment of every customer stay within the configured capacity (`Runtime:Capacity:*`): the number
of deployments and the SUM of their memory, CPU and disk limits. Memory and disk quotas are hard limits and are never overcommitted; CPU limits are ceilings and their sum is
kept below the host's CPUs so that the host services always keep a share. When the platform is full the deployment or start is refused (503, "the platform has no room") and
nothing that runs is touched: no running deployment is ever stopped or deleted to make room. Stopped deployments take no capacity (their containers are removed).

One account running all of its plan's deployments at their ceilings needs:

| Plan | Running | Memory | vCPU | Container disk |
|---|---:|---:|---:|---:|
| Free | 1 | 256 MB | 0.1 | 512 MB |
| Starter | 1 | 512 MB | 0.25 | 1 GB |
| Pro | 2 | 1 GB | 0.5 | 2 GB |
| Business | 3 | 1.5 GB | 1.5 | 6 GB |

The Deploy VM is a **Standard_B2s_v2 (2 vCPU, 8 GiB; 7.7 GB measured)**. The revised capacity proposal in `docs/deploy-operations.md` ("Proposed capacity") gives tenants
**12 running deployments, 4 GB of memory limits, 1.5 vCPU of CPU limits and 24 GB of disk quotas** (the rest is for PostgreSQL, Caddy, the Runtime Manager, the Deploy API and the
OS). With it **every plan fits one account at its limits**, and the whole VM runs, for example, 12 Free deployments, 6 Starter- or Pro-sized ones, or 3 Business-sized ones
(CPU is the binding limit for paid sizes). The proposal is not configured yet: until the operator sets it, admission stays closed. **The 1.5 vCPU ceiling needs operational
monitoring:** a B-series VM is burstable, its sustained CPU is below two full vCPUs, and once the CPU credits are spent the whole VM (tenants and host services) is
throttled to its baseline. See the monitoring rules in `docs/deploy-operations.md`.

This is enforced, not just documented:

* **Paid plans are not offered by default** (`plans.starter|pro|business.available` default `false`): the pricing page shows them as "Coming soon" and a plan change to them is refused.
* An administrator can turn a plan on (or open the Free plan to everyone) **only when the Runtime's configured capacity holds one account at that plan's limits** (`CapacityGuard`):
  the Gateway reads the configured totals from the Runtime's diagnostics; when they cannot be read, or the Runtime is in its testing mode, nothing is turned on (fail closed). The
  refusal names the shortfall and is recorded in the admin audit trail.
* An administrator's **plan grant** is a deliberate choice and is not blocked, but its answer carries a capacity warning when the host cannot hold that account at the plan's limits.
* The guard bounds ONE account. How many accounts the host serves (several customers rarely use all of their plan at once) is the administrators' decision, shown in the
  administration dashboard's **Capacity check** (configured totals, what is reserved now, and each plan's need).

### At a limit

* **Running limit reached:** a new deployment or a start is refused (409 "Running deployment limit reached") with the plan's number and what to do (stop one, or move to a
  larger plan). The deployment stays as it was.
* **Saved limit reached:** a new deployment is refused (409 "Deployment limit reached"), also when nothing runs: a **stopped** deployment keeps its saved slot (its name,
  address and configuration are kept) until the user deletes it. Nothing is ever deleted to make room.
* Memory, CPU and disk above the plan are refused on create and update (never silently lowered).
* **Start, restart and environment changes check the saved configuration against the CURRENT plan.** Each of them runs the deployment again with the resources it was
  saved with; when those exceed the owner's plan now (after a downgrade, or when a grant ended), the operation is refused with 422 `PLAN_LIMIT_EXCEEDED`
  (`configuration: "saved"`, the resources over the plan and the plan's maximum) before anything is recorded or the container is touched. The deployment, its
  configuration and its environment stay exactly as they were. The owner updates a running deployment with resources within the plan, or upgrades;
  a stopped deployment cannot be updated, so it starts again only once the plan allows it (or it is deleted and created again within the plan).
* An administrator's start or restart applies the **owner's** current plan the same way (and is refused when the owner has no Deploy plan). Grandfathered and
  administrator-granted plans are part of the owner's entitlement, so they count here like any plan. An administrator's start keeps its one privilege: it is not counted
  against the owner's running-deployments limit.
* **Nothing that already runs is stopped or deleted because of a plan.** A downgrade (or a subscription that ends) affects only what is created, started or restarted next:
  deployments over the new limits keep running with the resources they were started with, and stopped ones are kept. An upgrade opens the higher limits at once.

### Who may use AWID Deploy

`DeployEntitlementResolver` is the one decision, used by the dashboard (`GET /api/me/deploy`), the Deploy API (`GET /api/internal/users/{id}/entitlements`) and the push
credential issuer, so they cannot disagree. First match wins:

| Account | `access` | Deploy |
|---|---|---|
| Suspended by an administrator | `suspended` | nothing |
| An active Starter, Pro or Business subscription (paid, or an administrator's grant) inside its period | `subscription` | the plan's limits |
| A paid subscription whose renewal payment failed (`past_due`), and no active one | `payment_due` | nothing: treated as inactive |
| Anything else: Free, an administrator's grant of Free, a pending checkout, a canceled or expired subscription, the former beta allowlist | `none` | nothing |

Refusals say why: the Deploy API answers 403 "Paid plan required" (or "Payment required" for `payment_due`), the push credential endpoint `DEPLOY_ACCESS_REQUIRED`.

**Running deployments of an account without an active paid plan** are not left running for ever. The Deploy API's `EligibilityEnforcer` checks the accounts that have
running deployments every 10 minutes: on a clear "no paid plan" (`none` or `payment_due`) it writes an `access_lapsed` event on each running deployment's timeline with the
time it will be stopped, and once **72 hours** have passed since that event it stops the deployment as the platform (`stopped_by = billing`): never deleted, its
configuration, environment variables, address and history kept. A paid plan that is active again before the deadline closes the lapse (`access_restored`) and nothing is
stopped; after a stop the owner starts the deployment again once a paid plan is active (unlike an administrator's stop). A Core that cannot be asked, a suspension (the
administrators' own procedure) or an unknown answer stops nothing. The grace period is measured from the append-only timeline event, so restarting the Deploy API never
shortens it. Configuration (`/etc/awid/deploy-api.env`): `Deploy__Eligibility__Enabled` (default `true`), `Deploy__Eligibility__GracePeriod` (default `3.00:00:00`),
`Deploy__Eligibility__Interval` (default `00:10:00`). Custom domains of such an account are suspended (`plan_lapsed`) by the domain monitor, as before.

### Compatibility with existing users

* **Former beta users** no longer have Deploy access unless an administrator grants them a paid plan: the allowlist rows are kept but grant nothing. Their running
  deployments follow the rule above (stopped after 72 hours, never deleted).
* **Grandfathering (2026-12-01 revision), for legacy customers only.** A subscription that existed **before plans did** keeps what its plan granted before the revision
  (`PlanCatalog.LegacyLimits`: Starter 3, Pro 6, Business 15 deployments that may all run, at 0.5 / 1 / 1 vCPU and 1 / 2 / 2 GB) until it ends or is replaced.
  * **Identification is explicit**, never by date: the migration `MarkLegacyPlanGrants` sets `subscriptions.legacy_entitlement` ONCE, on the rows that
    `AddAdministrationAndBilling` converted into administrator's grants (source `admin`, no provider, no amount, `created_at = starts_at` as that migration set it, and not
    an `admin grant by ...` row of the administration API). In production both migrations run in the same upgrade, so every row present then predates the plans. No
    application code sets the flag, and the flag counts only on an administrator's grant (`PlanCatalog.LimitsFor`).
  * **Not grandfathered:** an ordinary administrator's grant, however early it was made; an operator's grant made since; every paid subscription (none existed before the
    revision: the payment provider was never live in production).
  * **Ends** when the grant expires (`ends_at`), is cancelled (`DELETE /api/operator/subscriptions/{id}`), or is replaced by an administrator (the administration API
    cancels it and writes an ordinary grant, which gets the revised limits).
  * **Combined with another subscription**, each limit is the larger of the two (`DeployEntitlementResolver.Combine`): buying a plan never takes away what a legacy grant
    gave. For the current plans, which grow in every limit, this is simply "the highest plan wins".
  * Before the upgrade, `SELECT id, user_id, plan, starts_at, ends_at, external_ref FROM subscriptions` lists the rows that will be marked; after it,
    `... WHERE legacy_entitlement` shows exactly those.
* **The Free plan has no AWID Deploy** (all its Deploy limits are 0). The former free preview is gone: `DEPLOY_FREE_PREVIEW_ENABLED` is still read so that an existing
  `deploy/.env` keeps working, but it grants nothing (the gateway logs a warning when it is set to true), and the administrators' switch `deploy.free_plan.open` no longer exists
  (a stored value is ignored).
* Paid plans are **not offered** by default (see Capacity). Administrators can still grant any plan to a person (with a capacity warning when it does not fit).

## Payments (Paddle)

> **Taxes:** prices are in US dollars and applicable taxes may be calculated at checkout, based on the customer's location (Paddle, as Merchant of Record, calculates them; the prices are created with tax mode `location`). That sentence (`taxNotice` in `dashboard/src/site/legal.ts`) is shown with the prices on the pricing section, on the billing page and on the payment page, and in the Terms and the Refund policy. The legal pages are described in [legal-pages.md](legal-pages.md).

Paid plans are charged through **Paddle Billing** (`PaddlePaymentProvider`), used only when its three credentials are configured and the section is valid; otherwise there is no
provider and paid plans are "coming soon". **Today only the sandbox is in use; live support is built and tested but not enabled.** Setup, credentials, webhook events and the local
end-to-end test in the sandbox: **[paddle-sandbox.md](paddle-sandbox.md)**; going live: **[paddle-live.md](paddle-live.md)**. Payment details are
only ever typed into Paddle's checkout, and no paid plan is activated without a **verified** event from Paddle. What exists:

* **Data model** (migration `AddAdministrationAndBilling`): `subscriptions` gains `status` (`pending`, `active`, `past_due`, `cancelled`, `expired`), `source` (`admin`,
  `payment`), `provider`, `provider_subscription_ref`, `amount_minor`, `currency`, `scheduled_plan`, `created_at`, `updated_at`; new tables `invoices` (number, status, plan, amount,
  period, provider reference) and `payments` (one verified provider event each; unique on provider + reference, so a webhook delivered twice changes nothing).
* **Currency column** (migration `ChargeInUsd`): the subscriptions' `currency` default is `USD`, and administrators' grants (amount 0, nothing was ever charged) are relabelled
  `USD`. No plan, status, period or amount changes, and no access changes. A row with a paid amount would keep the currency it was paid in (none exist: no provider has taken a
  payment). Down restores the `MAD` default only.
* **Provider events** (migration `AddPaymentProviderEvents`): `payment_provider_events` records every webhook (and reconciliation finding) once, unique on the provider's event
  id, with its outcome (`applied`, `ignored`, `rejected`, `problem`), ids and amounts (never a payment detail), and whether an administrator resolved it. `subscriptions` gains
  `provider_customer_ref` (the Paddle customer every event must be for), `provider_event_at` (the latest applied event, against out-of-order delivery) and `status_reason`
  (`refunded`, `chargeback`, `duplicate`: ended by AWID, so cancelled at the provider too).
* **Entitlements:** AWID Deploy counts only `active` subscriptions to a paid plan inside their period; `past_due` is reported as `payment_due` and grants nothing (see "Who
  may use AWID Deploy"). A `pending` subscription (a checkout whose payment was not verified) grants nothing. The billing view still shows a past-due subscription's plan.
* **`IPaymentProvider`** (`Awid.Gateway/Billing/PaymentProvider.cs`): `CreateCheckoutAsync` (a FIRST paid plan, hosted checkout: the provider collects payment details on its
  own pages), `CancelCheckoutAsync` (make an unpaid checkout unpayable), `ChangePlanAsync` (change the plan of the EXISTING provider subscription: `Immediately` for an upgrade,
  charged now and applied only if that charge succeeds; `NextPeriod` for a downgrade; it also removes a cancellation scheduled for the period end), `VerifyWebhookAsync` (verify
  signature/timestamp or read back from the provider; return null for anything not verified), `CancelAtPeriodEndAsync`. The registered implementation is **`NoPaymentProvider`**:
  not available, creates nothing, accepts no webhook.
* **`BillingService`** (subscription lifecycle):
  * **Without a provider** an upgrade answers **"coming soon"** and creates nothing.
  * **First paid plan:** a `pending` subscription and an `open` invoice, then the checkout. **One checkout at a time:** a newer checkout expires an unpaid older one, voids its invoice
    and makes it unpayable at the provider. A checkout unpaid for 24 hours expires on its own.
  * **Activation** only by a verified `payment_succeeded` of **at least the price of the plan paid for, in USD**; a payment in another currency (for example MAD) or for less
    activates nothing.
  * **A user who already pays never gets a second subscription.** An **upgrade** changes the same provider subscription (prorated charge now) and answers `processing`; the new plan
    applies when the provider reports a verified `plan_changed` (or `declined`: nothing changed). A **downgrade** is scheduled: the provider bills the new price from the next
    renewal, AWID keeps the paid plan until then, and the renewal payment at the new price applies it (with its own paid invoice). **Free** stops the renewal (access continues
    to the end of the paid period). Choosing the current plan again withdraws a scheduled change.
  * **Failed renewal:** `past_due` while the provider retries. AWID Deploy treats it as inactive at once (nothing can be created, started or changed; running deployments are
    stopped after 72 hours, never deleted); a successful retry makes it `active` again and Deploy access comes back by itself. Only Free can be chosen until the payment method works.
  * **Cancellation** (`subscription_cancelled`): no renewal; access continues until the end of what was paid for, or ends now when the provider says it is effective now.
    **Full refund**: access ends now.
  * **Several subscriptions at once** (an administrator's grant and a paid plan): the **highest plan** wins, for the entitlement and for the billing page. (Before, the one ending
    last won, so a 100-year grant hid a paid plan.)
  * **Plan availability** (the administrators' capacity switch) limits only moving UP to a plan: moving down, or stopping the renewal (Free), is always possible.
  * An hourly pass marks ended paid subscriptions `expired`.
* **Endpoints**: `GET /api/billing` (with an unpaid `pendingCheckout`), `POST /api/billing/plan` (body `{ plan, acceptedPolicyVersion }`; a purchase is refused with 400 unless `acceptedPolicyVersion` is exactly the current Terms and Refund policy version, and each accepted purchase is recorded in `policy_acceptances`: see [legal-pages.md](legal-pages.md)), `GET /api/billing/checkout-config` (signed in: the public values the checkout
  page needs), `POST /api/billing/webhooks/paddle` (verified on its raw body; 404 without a provider), `GET /api/admin/logs?source=billing[&attention=true]` and
  `POST /api/admin/billing/events/{id}/resolve` (administrators).
* **Dashboard**: `/dashboard/billing` shows the plan, subscription, invoices and the plans; paid plans say "coming soon". The landing page's pricing section leads visitors to
  registration (`/register?plan=...`) and signed-in users to the billing page.

### The provider contract

`IPaymentProvider` keeps the billing rules independent of Paddle: hosted checkout only; every webhook verified before it is reported (`VerifiedWebhook`); events idempotent on the
provider's reference and reporting the plan, customer, user and time they concern; plan changes on the existing subscription; immediate cancellation; and a read-back for the
reconciliation. Only `BillingService` turns verified events into subscription changes. Without a provider, administrators grant plans from the administration dashboard
(`source = admin`, amount 0, recorded in the admin audit trail).
