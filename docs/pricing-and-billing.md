# Pricing, plans and billing readiness

## Launch plans (Morocco, prices in MAD / DH)

| Plan | Price / month | For | Deployments | Per deployment | Support |
|---|---:|---|---:|---|---|
| Free | 0 DH | learning, experiments, small personal apps | 2 | 256 MB, 0.5 vCPU, 512 MB disk | documentation and community |
| Starter | 49 DH | personal projects and small applications | 3 | 512 MB, 0.5 vCPU, 1 GB disk | email, best effort |
| Pro | 149 DH | serious projects and small businesses | 6 | 512 MB, 1 vCPU, 2 GB disk | email, within 2 business days |
| Business | 399 DH | growing applications and professional workloads | 15 | 512 MB, 1 vCPU, 2 GB disk | priority email, within 1 business day |

The catalog lives in **one place in code**, `Awid.Gateway/ControlPlane/Plans.cs` (`PlanCatalog`), and is copied into `dashboard/src/plans.json` for the public pricing page;
the test `BillingTests.The_pricing_page_shows_exactly_the_plans_the_platform_enforces` fails if the two ever differ. Prices are a list per plan (`PlanPrice(currency, amountMinor)`),
so other currencies can be added without touching anything else. `GET /api/plans` (public) serves the catalog with each plan's availability.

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

## Payment readiness (no provider integrated)

No payment provider is integrated, no payment details are collected anywhere, and no paid plan can be activated without a **verified** payment. What exists:

* **Data model** (migration `AddAdministrationAndBilling`): `subscriptions` gains `status` (`pending`, `active`, `past_due`, `cancelled`, `expired`), `source` (`admin`,
  `payment`), `provider`, `provider_subscription_ref`, `amount_minor`, `currency`, `scheduled_plan`, `created_at`, `updated_at`; new tables `invoices` (number, status, plan, amount,
  period, provider reference) and `payments` (one verified provider event each; unique on provider + reference, so a webhook delivered twice changes nothing).
* **Entitlements** count only `active` and `past_due` subscriptions inside their period. A `pending` subscription (a checkout whose payment was not verified) grants nothing.
* **`IPaymentProvider`** (`Awid.Gateway/Billing/PaymentProvider.cs`): `CreateCheckoutAsync` (a hosted checkout: the provider collects payment details on its own pages),
  `VerifyWebhookAsync` (verify signature/timestamp or read back from the provider; return null for anything not verified), `CancelAtPeriodEndAsync`. The registered
  implementation is **`NoPaymentProvider`**: not available, creates nothing, accepts no webhook.
* **`BillingService`**: an upgrade without a provider answers **"coming soon"** and creates nothing. With a provider: a `pending` subscription and an `open` invoice, then the checkout.
  `ApplyAsync` (verified events only) activates a subscription only for a payment of **at least the asked price, in its currency**; a failed renewal makes it `past_due` (access
  continues until its end while the provider retries); cancel and refund end it. A downgrade of a paid plan is **scheduled** for the end of the paid period. An hourly pass marks
  ended paid subscriptions `expired`.
* **Endpoints**: `GET /api/billing`, `POST /api/billing/plan` (signed in), `POST /api/billing/webhooks/{provider}` (404 while no provider is integrated).
* **Dashboard**: `/dashboard/billing` shows the plan, subscription, invoices and the plans; paid plans say "coming soon". The landing page's pricing section leads visitors to
  registration (`/register?plan=...`) and signed-in users to the billing page.

### Adding a Moroccan provider later

1. Implement `IPaymentProvider` (hosted checkout only; verify every webhook; idempotent on the provider's payment id).
2. Register it in place of `NoPaymentProvider` (`services.AddSingleton<IPaymentProvider, YourProvider>()`), with its secrets as configuration, never in code.
3. Nothing else changes: entitlements read subscriptions, and only `BillingService.ApplyAsync` turns verified events into subscription changes.
4. Test against the provider's sandbox: a checkout, a webhook delivered twice, a short payment, a failed renewal, a refund.

Until then, administrators grant plans from the administration dashboard (`source = admin`, amount 0, recorded in the admin audit trail).
