# Pricing, plans and billing readiness

## Plans (charged in US dollars)

| Plan | Price / month | For | Deployments | Per deployment | Support |
|---|---:|---|---:|---|---|
| Free | $0 | learning, experiments, small personal apps | 2 | 256 MB, 0.5 vCPU, 512 MB disk | documentation and community |
| Starter | $5 | personal projects and small applications | 3 | 512 MB, 0.5 vCPU, 1 GB disk | email, best effort |
| Pro | $15 | serious projects and small businesses | 6 | 512 MB, 1 vCPU, 2 GB disk | email, within 2 business days |
| Business | $29 | growing applications and professional workloads | 15 | 512 MB, 1 vCPU, 2 GB disk | priority email, within 1 business day |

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

* **Sandbox only** (`PaddleCatalogOptions`): the Gateway refuses to start when `Billing:Paddle:Environment` is anything but `sandbox`, when the section is incomplete, when an
  API key is not a sandbox key (`pdl_sdbx_apikey_…`; a `pdl_live_apikey_…` key is refused), when a client token is not a sandbox token (`test_…`; a `live_…` token is refused), and
  when **any** `Billing:Paddle` setting is present in the Production environment (a sandbox provider in production would let anyone "pay" with a test card). The API host is fixed
  to `https://sandbox-api.paddle.com`; it is not a setting. Validation messages never repeat a configured value. The production configuration has no `Billing:Paddle` section.
* **No secrets in files:** Paddle API keys, webhook secrets and client-side tokens are never committed; a test scans the configuration files and the dashboard sources for them.
* **Credentials** (user secrets or environment variables on a development or staging Gateway, never in a file): `Billing:Paddle:ApiKey`, `Billing:Paddle:WebhookSecret` and
  `Billing:Paddle:ClientToken`, all three or none. Exact setup: [paddle-sandbox.md](paddle-sandbox.md).

### What is enforced, and what is not promised

* **Enforced** (by the Deploy API and the Runtime Manager): the number of deployments; memory, CPU and disk per deployment (requests above the plan are lowered to it);
  128 processes per container; non-root, no VOLUME, all capabilities dropped.
* **The same for every plan, stated as a policy, not metered:** logs are the live output of the running version (up to the last 5,000 lines; older output is not kept);
  traffic is fair use (not metered or billed; abusive traffic is suspended); builds run on the user's machine with the CLI (5 creations and 5 updates, restarts or starts per
  minute per user); **custom domains are not available yet**.
* Per-deployment ceilings never exceed the Runtime Manager's own (512 MB, 1 vCPU, 2 GB disk by default): larger plans buy more deployments and better support, not a bigger
  container than the platform runs.

### Capacity: no plan is offered that the host cannot hold

The Runtime Manager **reserves** every deployment's full memory, CPU and disk limits (nothing is oversubscribed) and refuses a deployment or a start (503, "the platform has no
room") once the configured totals (`Runtime:Capacity:*`) are reached. One account using all of its plan's deployments at their maximum needs:

| Plan | Deployments | Memory | vCPU | Container disk |
|---|---:|---:|---:|---:|
| Free | 2 | 512 MB | 1 | 1 GB |
| Starter | 3 | 1.5 GB | 1.5 | 3 GB |
| Pro | 6 | 3 GB | 6 | 12 GB |
| Business | 15 | 7.5 GB | 15 | 30 GB |

The Deploy VM today is **2 vCPU, 7.7 GB RAM** (measured), and the documented capacity proposal reserves **1 vCPU, 4 GB, 4 deployments** for tenants (the rest is for
PostgreSQL, Caddy, the Runtime Manager, the Deploy API and the OS; `docs/deploy-operations.md`). With that, **only Free fits one account at its limits**; Starter needs 1.5 vCPU,
Pro 6 and Business 15. Selling Pro or Business needs a **larger Runtime host** (the Runtime is one host: vertical scaling only) or a deliberate change of the plans' CPU, which is a
pricing decision.

This is enforced, not just documented:

* **Paid plans are not offered by default** (`plans.starter|pro|business.available` default `false`): the pricing page shows them as "Coming soon" and a plan change to them is refused.
* An administrator can turn a plan on (or open the Free plan to everyone) **only when the Runtime's configured capacity holds one account at that plan's limits** (`CapacityGuard`):
  the Gateway reads the configured totals from the Runtime's diagnostics; when they cannot be read, or the Runtime is in its testing mode, nothing is turned on (fail closed). The
  refusal names the shortfall and is recorded in the admin audit trail.
* An administrator's **plan grant** is a deliberate choice and is not blocked, but its answer carries a capacity warning when the host cannot hold that account at the plan's limits.
* The guard bounds ONE account. How many accounts the host serves (several customers rarely use all of their plan at once) is the administrators' decision, shown in the
  administration dashboard's **Capacity check** (configured totals, what is reserved now, and each plan's need).

### At a limit

A new deployment is refused, with the reason and the plan's numbers, once the plan's deployments are all in use. A **stopped** deployment keeps its slot (its name, address and
configuration are kept) until it is deleted. Memory, CPU and disk above the plan are lowered to its limits on create, update and start. **Nothing that already runs is stopped or
deleted because of a plan:** a downgrade only affects what is created or changed next.

### Compatibility with existing users

* Beta users keep exactly their limits (2 deployments, 256 MB, 0.5 vCPU, 512 MB disk).
* The Free plan has exactly the old free-preview limits.
* Existing `starter` and `pro` subscriptions only gain (Starter 2 -> 3 deployments and 256 -> 512 MB; Pro 5 -> 6 deployments). The migration marks every existing subscription
  `active` / source `admin`, so each keeps granting what it did.
* The Free plan stays **off by default** (`DEPLOY_FREE_PREVIEW_ENABLED` and the administrators' switch are both off).
* Paid plans are **not offered** by default (see Capacity). Administrators can still grant any plan to a person (with a capacity warning when it does not fit).

## Payments (Paddle, sandbox only)

Paid plans are charged through **Paddle Billing, sandbox only** (`PaddlePaymentProvider`), used when its three credentials are configured outside Production; otherwise there is
no provider and paid plans are "coming soon". Setup, credentials, webhook events and the local end-to-end test: **[paddle-sandbox.md](paddle-sandbox.md)**. Payment details are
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
* **Entitlements** count only `active` and `past_due` subscriptions inside their period. A `pending` subscription (a checkout whose payment was not verified) grants nothing.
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
  * **Failed renewal:** `past_due`, access continues until the end of the paid period while the provider retries; only Free can be chosen until the payment method works.
  * **Cancellation** (`subscription_cancelled`): no renewal; access continues until the end of what was paid for, or ends now when the provider says it is effective now.
    **Full refund**: access ends now.
  * **Several subscriptions at once** (an administrator's grant and a paid plan): the **highest plan** wins, for the entitlement and for the billing page. (Before, the one ending
    last won, so a 100-year grant hid a paid plan.)
  * **Plan availability** (the administrators' capacity switch) limits only moving UP to a plan: moving down, or stopping the renewal (Free), is always possible.
  * An hourly pass marks ended paid subscriptions `expired`.
* **Endpoints**: `GET /api/billing` (with an unpaid `pendingCheckout`), `POST /api/billing/plan`, `GET /api/billing/checkout-config` (signed in: the public values the checkout
  page needs), `POST /api/billing/webhooks/paddle` (verified on its raw body; 404 without a provider), `GET /api/admin/logs?source=billing[&attention=true]` and
  `POST /api/admin/billing/events/{id}/resolve` (administrators).
* **Dashboard**: `/dashboard/billing` shows the plan, subscription, invoices and the plans; paid plans say "coming soon". The landing page's pricing section leads visitors to
  registration (`/register?plan=...`) and signed-in users to the billing page.

### The provider contract

`IPaymentProvider` keeps the billing rules independent of Paddle: hosted checkout only; every webhook verified before it is reported (`VerifiedWebhook`); events idempotent on the
provider's reference and reporting the plan, customer, user and time they concern; plan changes on the existing subscription; immediate cancellation; and a read-back for the
reconciliation. Only `BillingService` turns verified events into subscription changes. Without a provider, administrators grant plans from the administration dashboard
(`source = admin`, amount 0, recorded in the admin audit trail).
