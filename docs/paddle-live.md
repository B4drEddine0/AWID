# Paddle live: going from the sandbox to real payments

AWID's Paddle integration was built and tested in Paddle's **sandbox** ([paddle-sandbox.md](paddle-sandbox.md)). This page is the runbook for the separate **live** Paddle environment. The code supports live, but **nothing is live until you set the variables below on the production host**: with none of them set there is no payment provider, paid plans stay "coming soon" and no payment of any kind can be taken. The sandbox keeps working exactly as before, independently.

> **Status of this document.** The live catalog, client-side token and notification destination are prepared in Paddle (see the private migration report kept outside Git, which holds the identifiers). Nothing has been deployed, no live credential is in this repository and no real payment has been taken. Domain approval, account verification, the live API key and the production rollout are manual steps, listed in order in [the checklist](#the-checklist-in-order).

## Status (read-only audit, 2026-12-11)

| Item | State |
|---|---|
| Account verification (`onboarding`) | **pending** since 2026-11-29. Paddle's automated review waits until at least one domain is approved, so this cannot progress before step 3 below |
| Checkout domains (live) | **none** added. `awid.dev` is approved in the sandbox only |
| Payouts | not set up (comes after verification) |
| Live catalog | one product (tax category `saas`) and three monthly USD prices, 500, 1500 and 2900 cents, tagged `awid_plan` starter, pro and business: matches [pricing-and-billing.md](pricing-and-billing.md). Identifiers are in the private migration report |
| Live client-side token | one, active |
| Live API key for the Gateway | none yet (step 4) |
| Live notification destination | active, `https://awid.dev/api/billing/webhooks/paddle`, subscribed to exactly the 12 events listed below. **Rotate its secret before step 5**, and never copy it anywhere but the host's `deploy/.env` |
| Default payment link | not set (step 6) |
| Tax mode | `location` (Paddle calculates tax from the buyer's location; prices are shown tax-exclusive in USD, as `taxNotice` says) |
| Live subscriptions and transactions | none |
| Production Gateway | Paddle off: no `PADDLE_*` settings, `/api/billing/webhooks/paddle` answers 404 and paid plans are activated on request only |
| Sandbox | catalog matches; the sandbox notification destination still points at an old development tunnel and lacks `subscription.canceled`, `subscription.past_due` and `subscription.trialing`: point it at the tunnel you test with and subscribe the 12 events before a sandbox run |

**Who may complete verification.** Paddle asks the account administrator for their own personal details (date of birth, home address) and the business's legal name and address, and verifies the business and its stakeholders. Only the real seller can submit them. The legal name on the Terms, the Paddle account and the payouts must be the same party. Nothing in this repository can or should fill that in.

## How the two environments are kept apart

| Rule | Enforced by |
|---|---|
| Live is off unless explicitly configured. Empty values count as not set. | `PaddleCatalogOptions` (blank = absent); the compose file passes every variable through with an empty default |
| `PADDLE_ENVIRONMENT=production` is accepted **only** when the Gateway runs as Production. A developer's machine, the tests and any other hosting environment refuse live credentials at startup. | `PaddleCatalogOptions.Problem`, checked at startup |
| `sandbox` is refused in Production (a sandbox provider there would let anyone "pay" with a test card). | the same |
| Live needs **`PADDLE_LIVE_DOMAIN`** equal to `PUBLIC_DOMAIN`. The compose stacks set no ASP.NET environment, so **staging runs as Production too**; this second opt-in names the one domain where real payments may run, so a copied configuration does nothing anywhere else. | the same |
| Credentials must belong to the environment named: `pdl_live_…` API key and `live_…` client token for live, `pdl_sdbx_…` and `test_…` for the sandbox. A mismatch, or a live section missing any of the three credentials, stops the Gateway instead of silently running without payments. | the same; messages never repeat a value |
| The API host follows the environment: `api.paddle.com` for live, `sandbox-api.paddle.com` otherwise. It is not a separate setting. | `PaddleApi` |
| The browser opens the live checkout without `Paddle.Environment.set("sandbox")`, and refuses a live checkout with a token that is not a `live_` one. | `CheckoutPage.tsx` |
| The checkout page's Content-Security-Policy allows the live Paddle hosts (`cdn`, `api`, `buy.paddle.com`) when live, and the sandbox hosts when sandbox, never both. | `GatewayApplication` |
| Live credentials are never in Git, images or logs. Identifiers of the live catalog are not committed either (a test keeps the committed configuration free of any Paddle catalog). | `No_committed_configuration_holds_a_paddle_secret`, `The_development_configuration_holds_…` |

`Awid.Tests/Gateway/PaddleLiveModeTests.cs` covers the whole matrix with fake credentials and a fake Paddle API; nothing in the test suite can charge anyone.

## Configuration

Set in `deploy/.env` on the production host (mode `0600`, never committed). Compose maps each to the setting shown.

| Variable | Setting | Secret | Value |
|---|---|---|---|
| `PADDLE_ENVIRONMENT` | `Billing:Paddle:Environment` | no | `production` for live. Empty: Paddle is off |
| `PADDLE_LIVE_DOMAIN` | `Billing:Paddle:LiveDomain` | no | exactly the value of `PUBLIC_DOMAIN` |
| `PADDLE_PRODUCT_ID` | `Billing:Paddle:ProductId` | no | the **live** product id (`pro_…`) |
| `PADDLE_PRICE_STARTER`, `PADDLE_PRICE_PRO`, `PADDLE_PRICE_BUSINESS` | `Billing:Paddle:Prices:<plan>` | no | the **live** monthly USD price ids (`pri_…`), one per paid plan |
| `PADDLE_API_KEY` | `Billing:Paddle:ApiKey` | **yes** | the live API key (starts `pdl_live_`) |
| `PADDLE_WEBHOOK_SECRET` | `Billing:Paddle:WebhookSecret` | **yes** | the live notification destination's secret (starts `pdl_ntfset_`) |
| `PADDLE_CLIENT_TOKEN` | `Billing:Paddle:ClientToken` | no (public by design) | the live client-side token (starts `live_`) |

Not set by default and rarely needed: `Billing:Paddle:WebhookToleranceSeconds` (default 300) and `Billing:Paddle:ReconcileMinutes` (default 15; live requires at least 1).

The live identifiers are in the private migration report, not in this repository. The plans and prices must match what AWID charges: Starter 5, Pro 15 and Business 29 US dollars a month ([pricing-and-billing.md](pricing-and-billing.md)). The Gateway checks that a payment's price is one of these and that it bills the amount AWID asked for; anything else is recorded and never activates a plan.

### The API key's permissions

Create it in the Paddle dashboard (Developer tools, Authentication), name it for AWID, set an expiry you will track, and grant only what the Gateway calls: `customer.write`, `transaction.write` and `subscription.write` (each includes its `.read`). It does not need product, price, discount, notification or checkout-settings permissions, and it must not have any "admin" scope. The Gateway uses it for: finding or creating the customer, creating and cancelling the checkout transaction, changing or cancelling a subscription, and the reconciliation reads.

### Never put the key in chat, in Git or in an image

Paste it only into `deploy/.env` on the host (or your secret store), then restrict the file (`chmod 600 deploy/.env`). Compose passes it to the container's environment, which is visible to root and to anyone in the Docker group on that host, exactly like the other service secrets in this stack; treat that host accordingly. Rotate the key immediately if it is ever exposed.

## Webhooks (notification destination)

* **URL:** `https://<PUBLIC_DOMAIN>/api/billing/webhooks/paddle`
* **Events the Gateway uses** (subscribe to exactly these): `transaction.completed`, `transaction.payment_failed`, `subscription.created`, `subscription.activated`, `subscription.updated`, `subscription.past_due`, `subscription.canceled`, `subscription.paused`, `subscription.resumed`, `subscription.trialing`, `adjustment.created`, `adjustment.updated`. Any other event type that arrives is acknowledged with a note and changes nothing.
* **Signature:** every delivery carries `Paddle-Signature: ts=…;h1=…`. The Gateway verifies an HMAC-SHA256 of `{ts}:{raw body}` with the destination's secret in constant time, accepts several `h1` values (a secret rotation), ignores unknown signature schemes, and rejects a timestamp more than 300 seconds from now. A request that fails answers 400 and changes nothing. Verification cannot be switched off.
* **Replays and duplicates:** each event id is recorded; a delivery that arrives again answers 200 and changes nothing. A missed webhook is repaired by the periodic reconciliation, which reads the subscription and its transactions back from Paddle.
* **The signing secret:** shown in the Paddle dashboard, on the notification destination (Developer tools, Notifications). It is not in this repository and not in the private migration report. Copy it from the dashboard into `PADDLE_WEBHOOK_SECRET`.

### Paddle's IP addresses (an additional layer, never the only one)

Paddle publishes the addresses its webhooks come from: `GET https://api.paddle.com/ips` (read `data.ipv4_cidrs`; no credentials needed). Fetch the list when you configure a rule and again when you review it; do not copy it into code or documentation as a permanent list, because Paddle can change it.

* **Signature verification remains mandatory** and is the control that matters; an allowlist only reduces noise.
* **Where a rule would go.** Since the move to the current hosting (2026-12-10), `awid.dev` is DNS-only at Cloudflare: Paddle connects to the origin directly, so a rule belongs in the Tunnel VM's Caddy (a matcher on the path `/api/billing/webhooks/paddle` with `remote_ip` Paddle's ranges). If the record is ever proxied through Cloudflare again, the rule must move to a Cloudflare WAF custom rule, because the origin would then see Cloudflare's addresses. Review it whenever Paddle changes the list.
* Nothing in the repository, on Azure or on the production host was changed for this: the rule is yours to add if you want it.

## Domain approval and the default payment link

Paddle approves every domain that opens a checkout (Paddle dashboard, Website approval). For AWID that is the production gateway domain (`PUBLIC_DOMAIN`), where the checkout is the page `/dashboard/checkout`. Once it is approved, set the **default payment link** to `https://<PUBLIC_DOMAIN>/dashboard/checkout` (Paddle dashboard, Checkout, Checkout settings). Never point it at a development tunnel, localhost or an unapproved domain. Until the domain is approved, leave it unset. Paddle's review expects a live site with a product description, pricing, the terms, privacy policy and refund policy reachable from the site, and a contact address; see [the checklist](#the-checklist-in-order).

## Paddle Retain

AWID does **not** use Paddle Retain, so the integration does not pass `pwCustomer` and nothing needs configuring. If Retain is enabled later, it must be given the Paddle customer id (`ctm_…`) stored for the signed-in user, never AWID's own user id or an email address.

## The checklist, in order

1. **Paddle account verification** (domain review, business verification, identity verification, then payout details): see [Paddle's verification guidance](https://www.paddle.com/help/start/account-verification/what-is-account-verification). Submitted by you only.
2. **Make the public site ready for Paddle's review:** `awid.dev` must be reachable over HTTPS. The pages exist (Terms and Conditions at `/terms`, Privacy Policy at `/privacy`, Refund and cancellation policy at `/refund-policy`, Contact at `/contact`, all linked from every footer, and a tax disclosure beside the prices), but they are **not final until you supply the business details and legal text** only you can state: run `npm run check:legal` in `dashboard/` to list exactly what is missing, and see [legal-pages.md](legal-pages.md). Until then each page shows a visible "not final" notice. Do not submit the site for approval before `check:legal` passes. Paddle's seller handbook also asks for: the company name (legal name preferred for sole proprietors) in the Terms; the terms, refund policy and **buyer support details (email and phone number)** clearly on the website; the buyer accepting the terms and refund policy before purchase (built: see [legal-pages.md](legal-pages.md), "Acceptance before paying"); Paddle's Merchant of Record statement in the Terms (built, word for word); and telling Paddle about later changes to the refund policy, terms or contact details. The handbook recommends, but does not require, a 30-day money-back guarantee.
3. **Submit the domain(s)** for website approval.
4. **Create the live API key** with the permissions above and store it as `PADDLE_API_KEY` on the host.
5. **Copy the live webhook secret** from the notification destination into `PADDLE_WEBHOOK_SECRET`, and the live client-side token into `PADDLE_CLIENT_TOKEN`.
6. **Set the default payment link** once the domain is approved.
7. **Set the remaining variables** (`PADDLE_ENVIRONMENT=production`, `PADDLE_LIVE_DOMAIN`, the product and price ids) and **restart the Gateway**. The startup log says `Paddle LIVE payments are enabled` and `GET /api/billing/checkout-config` answers `"environment":"production"` with a `live_` token. Any mistake stops the Gateway at startup with a message that names the setting.
8. **Only then offer the paid plans** to customers from the administration dashboard (`plans.<id>.available`), starting with one plan, and watch Administration, Logs, Billing for events that need attention. The first live purchase should be your own small one, refunded afterwards, to see the webhook and plan activation work in production.

## Rolling back

To stop **new** purchases, switch the plans off in the administration dashboard (`plans.<id>.available`): customers keep what they have. Do not remove the Paddle variables while live subscriptions exist: with no provider the Gateway can no longer change or cancel those subscriptions at Paddle. To go back to no payments before the first customer, clear the `PADDLE_*` variables and restart; to return to the sandbox, do it on a development machine, never on the production host.
