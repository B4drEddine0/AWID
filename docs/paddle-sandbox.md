# Paddle Sandbox: setup and local end-to-end test

AWID Deploy's paid plans are charged through **Paddle Billing**. This page covers the **sandbox** (development, tests and staging); the separate live environment is in [paddle-live.md](paddle-live.md) and is not enabled anywhere. It lists what to set up in the Paddle sandbox, which credentials the Gateway needs and
where they go, the webhook events it handles, and how to run a complete local test. No real money moves in the sandbox: only Paddle's test cards work.

**The sandbox is kept apart from live by construction:** with `Environment` `sandbox` the API host is `https://sandbox-api.paddle.com` (never a separate setting); a Live API key (`pdl_live_apikey_…`) or a Live client token
(`live_…`) stops the Gateway at startup; and a sandbox section in the Production environment stops it too (a sandbox provider there would let anyone "pay" with a
test card). Never use `vendors.paddle.com` (Live) for this.

## What is already set up

The sandbox catalog exists (product "AWID", tax category SaaS, monthly USD prices, quantity 1, no trial). Its identifiers are in `Awid.Gateway/appsettings.Development.json`
(`Billing:Paddle`); they are not secrets.

| Plan | Paddle sandbox price | Price |
|---|---|---:|
| Starter | `pri_01m8p67dnn8yjjjf7v28m4k6zt` | $5.00 / month |
| Pro | `pri_01m8p67dtn6f2sk99zg6q352sr` | $15.00 / month |
| Business | `pri_01m8p67dz82bam60wqbjzar6g0` | $29.00 / month |

Free has no Paddle price. Product: `pro_01m8p67dhw3e5wff8x5cw2ags0`.

## 1. In the Paddle sandbox dashboard (sandbox-vendors.paddle.com)

Check the address bar says `sandbox-vendors.paddle.com` (never `vendors.paddle.com`, which is Live). The tunnel host is needed below, so start the tunnel first (section 4,
steps 1 to 3). Menu labels may differ slightly from these.

1. **API key** (Developer tools, Authentication, **API keys**, New API key): a name (for example `AWID local e2e`), an expiry of a few days, and the permissions below. Copy it
   (`pdl_sdbx_apikey_…`): it is shown once.

   | Permission | Why AWID needs it |
   |---|---|
   | Customers: read, write | find the user's Paddle customer by email, or create it |
   | Transactions: read, write | create the checkout, read it, cancel a replaced checkout, reconciliation |
   | Subscriptions: read, write | upgrade, downgrade, withdraw a scheduled change, cancel at the period end or immediately |
   | Prices: read (recommended) | the reconciliation and the plan changes read the price embedded in subscriptions and transactions; it is not confirmed that Paddle returns it without this permission |

   Not needed: products, adjustments (refunds and chargebacks arrive by webhook), notifications, discounts, reports. These are exactly the calls `PaddlePaymentProvider` makes:
   `GET`/`POST /customers`, `POST /transactions`, `GET`/`PATCH /transactions/{id}`, `GET /transactions?subscription_id=…`, `GET`/`PATCH /subscriptions/{id}`,
   `POST /subscriptions/{id}/cancel`.
2. **Client-side token** (Developer tools, Authentication, **Client-side tokens**, New client-side token). Copy it (`test_…`).
3. **Default payment link** (Checkout, **Checkout settings**, Default payment link): `https://<tunnel-host>/dashboard/checkout` (any domain is approved automatically in the
   sandbox). AWID also passes this page with every transaction it creates.
4. **Notification destination** (Developer tools, **Notifications**, New destination): type webhook (URL), URL `https://<tunnel-host>/api/billing/webhooks/paddle`, API
   version 1, and usage (traffic) type **platform and simulation** (otherwise runs of the simulator do not reach it). Events:
   * required: `transaction.completed`, `subscription.created`, `subscription.updated`, `subscription.past_due`, `subscription.canceled`, `adjustment.created`,
     `adjustment.updated`
   * also handled, select them too: `subscription.activated`, `subscription.paused`, `subscription.resumed`, `transaction.payment_failed` (recorded only)

   Save it and copy its **secret key** (`pdl_ntfset_…`): it is shown once.

A temporary (quick) cloudflared tunnel gets a **new host every time it starts**. After a restart, update the destination's URL, the default payment link and
`ControlPlane:DashboardUrl` (section 2), then restart the Gateway; a checkout created before keeps the old URL, so start a new one.

## 2. Credentials: environment variables or user secrets, never a file

| Setting | Value | Secret |
|---|---|---|
| `Billing:Paddle:ApiKey` | the sandbox API key | yes |
| `Billing:Paddle:WebhookSecret` | the notification destination's secret key | yes |
| `Billing:Paddle:ClientToken` | the client-side token (it is sent to the browser for Paddle.js, but kept out of source) | treat as one |

For a local Gateway (Development environment), use .NET user secrets (stored outside the repository). Placeholders only; the Paddle catalog ids already come from
`appsettings.Development.json`. Run these from the repository's root; they work unchanged in PowerShell and in Bash (every value is quoted, and `#` starts a comment in both):

```powershell
dotnet user-secrets --project Awid.Gateway set "ConnectionStrings:Awid" "Host=127.0.0.1;Port=5433;Database=awid;Username=postgres;Password=<LOCAL_DB_PASSWORD>"
dotnet user-secrets --project Awid.Gateway set "Billing:Paddle:ApiKey"        "<PDL_SDBX_APIKEY>"
dotnet user-secrets --project Awid.Gateway set "Billing:Paddle:WebhookSecret" "<PDL_NTFSET_SECRET>"
dotnet user-secrets --project Awid.Gateway set "Billing:Paddle:ClientToken"   "<TEST_CLIENT_TOKEN>"
dotnet user-secrets --project Awid.Gateway set "ControlPlane:DashboardUrl"    "https://<TUNNEL_HOST>"
dotnet user-secrets --project Awid.Gateway set "Gateway:DashboardPath"        "<ABSOLUTE_REPO_PATH>/dashboard/dist"
dotnet user-secrets --project Awid.Gateway set "Billing:Paddle:ReconcileMinutes" "1"      # optional: a faster reconciliation while testing
# After registering your test user (section 4, step 6), to see Administration, Logs, Billing; then restart the Gateway:
dotnet user-secrets --project Awid.Gateway set "Gateway:Admin:UserIds" "<YOUR_LOCAL_USER_ID>"
```

Values typed on a command line stay in the shell's history: clear it afterwards, or put them in a JSON file (for example
`{ "Billing:Paddle:ApiKey": "<PDL_SDBX_APIKEY>", … }`), pipe it into `dotnet user-secrets set` (it reads JSON from standard input) and delete the file:

```powershell
# PowerShell
Get-Content secrets.json | dotnet user-secrets set --project Awid.Gateway
Remove-Item secrets.json
```

```bash
# Bash
cat secrets.json | dotnet user-secrets set --project Awid.Gateway && rm secrets.json
```

Before starting, make sure the shell has no `ConnectionStrings__Awid` or `Billing__Paddle__*` environment variables: they would override the user secrets. These list the
NAMES of any such variables (never their values); no output means none:

```powershell
# PowerShell
(Get-ChildItem Env:).Name | Where-Object { $_ -match '^(ConnectionStrings__Awid|Billing__Paddle__)' }
```

```bash
# Bash
env | cut -d= -f1 | grep -E '^(ConnectionStrings__Awid|Billing__Paddle__)'
```

A Live API key or client token, or only one or two of the three credentials, stops the Gateway at startup.

Elsewhere (a staging Gateway): environment variables `Billing__Paddle__ApiKey`, `Billing__Paddle__WebhookSecret`, `Billing__Paddle__ClientToken`, plus the catalog
(`Billing__Paddle__Environment=sandbox`, `Billing__Paddle__ProductId`, `Billing__Paddle__Prices__starter|pro|business`), because `appsettings.Development.json` is only read in
Development. The three credentials are set together (all or none): with all three, the Paddle provider replaces "no provider"; with none, paid plans stay "coming soon".
A test fails if a key, secret or token is ever committed in a configuration file or in the dashboard.

Optional (not secrets): `Billing:Paddle:WebhookToleranceSeconds` (300: how old a webhook signature may be) and `Billing:Paddle:ReconcileMinutes` (15: how often missed webhooks
are reconciled; 0 turns it off).

## 3. What AWID does with Paddle

* **Checkout** (a first paid plan): the Gateway finds or creates the user's Paddle customer (by email) and creates a transaction for the plan's sandbox price, for that customer,
  with AWID's ids in `custom_data` (subscription, invoice, user). The browser only receives the transaction id; it opens Paddle's overlay on `/dashboard/checkout`, where the
  card is typed into Paddle's frame. One checkout at a time: a newer one cancels an unpaid older one at Paddle.
* **Plan changes** on the existing subscription (never a second one): an upgrade is `prorated_immediately` with `on_payment_failure: prevent_change` (applied only if the
  charge succeeds; a declined card changes nothing); a downgrade is `full_next_billing_period`; Free cancels at the period end. Each removes a scheduled cancellation first.
* **Webhooks** (`POST /api/billing/webhooks/paddle`): the `Paddle-Signature` header is verified on the raw body (HMAC-SHA256 of `ts:body` with the destination's secret, any
  `h1` during a secret rotation, the timestamp within 5 minutes). An unverified, tampered or malformed request is answered 400 and changes nothing. A verified event is recorded
  once in `payment_provider_events` (unique on its event id: a redelivery answers 200 and changes nothing), then applied, in one database transaction. Rate limit: 300 per minute
  per address.
* **What each event does:**

  | Paddle event | AWID |
  |---|---|
  | `transaction.completed`, origin `web`/`api` | the first payment: activates the plan, only for exactly the plan asked for, its ONE item at quantity 1, its catalog price less any discount at least the plan's price, in USD, for the subscription's user and customer |
  | `transaction.completed`, origin `subscription_recurring` | a renewal: extends the period (to Paddle's `billing_period.ends_at`), applies a scheduled downgrade, records a paid invoice |
  | `transaction.completed`, origin `subscription_update` | the prorated charge of an upgrade: recorded; the change itself comes with `subscription.updated` |
  | `subscription.*` with status `active`/`trialing` | the plan Paddle bills: an upgrade applies now; a downgrade from the next renewal; a scheduled cancellation keeps access until its date |
  | `subscription.past_due` | the renewal failed: past due, access continues to the end of the paid period while Paddle retries |
  | `subscription.canceled`, `subscription.paused` | access ends |
  | `adjustment.*`: an approved FULL refund, or a chargeback | access ends now, and the Paddle subscription is cancelled immediately so it never renews |
  | a partial refund, a credit, `transaction.payment_failed`, anything else | recorded, no change |

* **Refused, not applied** (recorded as `rejected` for administrators): MAD or any currency other than USD, a price that is not AWID's, another plan than the one asked for, too
  little, a discount, quantity other than 1, another customer's or another user's payment, a provider subscription that belongs to another AWID subscription.
* **Out of order:** each subscription keeps the time of the latest applied event; a state event that happened earlier is not applied (payments are idempotent by transaction id).
* **Late payment of a replaced checkout:** if a cancelled checkout was paid anyway while the user already pays for another subscription, it is NOT activated: AWID cancels it at
  Paddle immediately and records a `problem` ("DUPLICATE … refund this payment") for an administrator.
* **Reconciliation** (every 15 minutes): reads back from Paddle's API the checkouts of the last 7 days, the paid subscriptions, and those that ended in the last 3 days, and applies
  whatever a missed webhook would have (a payment, a renewal, a plan change, a failed renewal, a cancellation), through the same checks; it also cancels again at Paddle any
  subscription AWID ended (refund, chargeback, duplicate). The sandbox retries a failed webhook only 3 times within minutes, so this matters.
* **Administrators:** Administration, Logs, "Billing (payment provider)" lists every event, what it did and its ids and amounts; "Only problems that need an administrator" shows
  the refused ones and the problems; "Mark resolved" (with a reason, audited) once handled, for example after refunding the payment in Paddle's dashboard.
* **The browser never decides:** after a checkout the billing page waits for the server's confirmation (it polls for up to 2 minutes and says so); a redirect activates nothing.

The checkout page, and only it, has a Content-Security-Policy that allows Paddle's sandbox: `script-src` `https://cdn.paddle.com`; styles and images from
`https://sandbox-cdn.paddle.com` (plus inline styles, which Paddle.js injects); `connect-src` `https://sandbox-api.paddle.com`; frames from `https://sandbox-buy.paddle.com` and
`https://sandbox-cdn.paddle.com`. These are exactly the hosts paddle.js v2 uses in the sandbox. Every other page keeps the strict policy.

## 4. Local end-to-end test

You need PostgreSQL, the Gateway (Development), the dashboard, and an HTTPS tunnel so Paddle can reach your machine. Use a temporary local tunnel (cloudflared); never the
AWID Tunnel product or its VM. Follow this order: the tunnel's host is needed by the Paddle settings and by `ControlPlane:DashboardUrl`, so the tunnel starts first.

Every command below is a single line that works unchanged in PowerShell (Windows) and in Bash, run from the repository's root; values in `<…>` are placeholders to replace
(they are inside quotes, because an unquoted `<` is a redirection in both shells).

1. **Database (local only):** a PostgreSQL container on port 5433 (it avoids a PostgreSQL already on 5432), with an empty `awid` database. The Gateway creates the tables at
   startup (migrations run in Development).

   ```powershell
   docker run -d --name awid-paddle-e2e-pg -e "POSTGRES_PASSWORD=<LOCAL_DB_PASSWORD>" -e "POSTGRES_DB=awid" -p 127.0.0.1:5433:5432 postgres:18
   ```

2. **Build the dashboard**, which the Gateway serves so the checkout page gets its real security headers:

   ```powershell
   npm --prefix dashboard run build
   ```

3. **Start the tunnel** in its own terminal, and note its `https://….trycloudflare.com` host (it can start before the Gateway):

   ```powershell
   cloudflared tunnel --url http://localhost:5018
   ```

4. **Paddle and secrets:** create the API key, client token, default payment link and notification destination of section 1 with that host, then set the user secrets of
   section 2 (without `Gateway:Admin:UserIds` for now).
5. **Start the Gateway** in its own terminal (the Development environment, on `http://localhost:5018`):

   ```powershell
   dotnet run --project Awid.Gateway --launch-profile http
   ```

   Then open `https://<tunnel-host>/api/plans` in a browser: it must answer `"paymentsAvailable": true`. Keep the PC's clock synchronised (on Windows: Settings, Time and
   language, Date and time, Sync now): a webhook signed more than 5 minutes away from the Gateway's clock is refused.
6. **Register** a user at `https://<tunnel-host>/register` and sign in; `https://<tunnel-host>/api/me` shows its id. Email verification is not needed for billing, and in
   Development no email is sent (the Gateway's log shows only the recipient and the subject, never the link). To mark it verified anyway, in the LOCAL database only:

   ```powershell
   docker exec awid-paddle-e2e-pg psql -U postgres -d awid -c "UPDATE users SET email_verified_at = now() WHERE email = '<YOUR_TEST_EMAIL>';"
   ```

   To see Administration, Logs, Billing: set `Gateway:Admin:UserIds` to that id (section 2) and restart the Gateway.
7. **Offer the paid plans** (they are off by default and, locally, the capacity check cannot read a Runtime), in the LOCAL database only (it can be run again):

   ```powershell
   docker exec awid-paddle-e2e-pg psql -U postgres -d awid -c "INSERT INTO platform_settings (key, value, updated_at) VALUES ('plans.starter.available','true',now()),('plans.pro.available','true',now()),('plans.business.available','true',now()) ON CONFLICT (key) DO UPDATE SET value = 'true', updated_at = now();"
   ```

8. **Scenarios** (test cards: any future date, any CVC):
   * **Success:** choose Starter, pay with `4242 4242 4242 4242`. The billing page says it is waiting, then "Payment confirmed: your Starter plan is active". Administration, Logs,
     Billing shows `transaction.completed` applied.
   * **Declined:** choose a plan, pay with `4000 0000 0000 0002`: the checkout says the payment did not go through; nothing is activated.
   * **3-D Secure:** `4000 0038 0000 0446`.
   * **Upgrade:** from Starter choose Pro: "accepted", then confirmed when `subscription.updated` arrives. To see a declined upgrade, first change the subscription's payment
     method to a declining card through Paddle's customer portal.
   * **Downgrade:** from Pro choose Starter: scheduled; Pro is kept until the renewal.
   * **Cancel:** choose Free: Paddle schedules the cancellation; access continues to the period end.
   * **Refund:** in the sandbox dashboard, refund the transaction in full (sandbox refunds are approved automatically within minutes): access ends and the subscription is
     cancelled at Paddle.
   * **Failed renewal / renewal:** use Developer tools, Simulations: the `subscription_renewed` and `subscription_past_due` scenarios against your destination (for a renewal, the
     simulated payload must carry your subscription's ids).
   * **Redelivery:** in Notifications, replay an event: it answers 200 and changes nothing (recorded once).
   * **Tampering:** change the destination's secret in Paddle (or the user secret) and replay: the Gateway answers 400 and the log says why (never the body).
   * **Missed webhook:** stop the tunnel, pay, start it again after Paddle gave up (3 retries in the sandbox): within `ReconcileMinutes` the plan is activated by the
     reconciliation (`reconcile:txn_…` in the billing log).
   * **Late payment of a replaced checkout:** open a checkout for Starter, then (without paying) choose Business and pay it; the Starter checkout is cancelled at Paddle. If it
     was paid anyway, the billing log shows a DUPLICATE problem and the second subscription is cancelled at Paddle.
9. **What to expect along the way:**
   * Runs of the simulator carry Paddle's sample ids, which match no AWID subscription: the billing log records them as `rejected`. That is expected.
   * The checkout page's Content-Security-Policy has not been tried in a real browser before this test. If Paddle's overlay does not appear, the browser's console names the
     blocked host.
   * The local Gateway reads the dirham display rate from `open.er-api.com`; set `Billing:DisplayCurrency:Source` to `fixed` for no outbound call.
   * Every request through the tunnel reaches the Gateway from the same local address, so the per-address limits (for example 10 sign-in attempts a minute) are shared.
10. **Afterwards:** stop the Gateway and the tunnel (Ctrl+C in their terminals), remove the container and the three Paddle credentials from the user secrets, and delete (or let
    expire) the API key, the client token and the notification destination in the sandbox dashboard:

    ```powershell
    docker rm -f awid-paddle-e2e-pg
    dotnet user-secrets --project Awid.Gateway remove "Billing:Paddle:ApiKey"
    dotnet user-secrets --project Awid.Gateway remove "Billing:Paddle:WebhookSecret"
    dotnet user-secrets --project Awid.Gateway remove "Billing:Paddle:ClientToken"
    ```

**Where test traffic goes:** only to the local Gateway, through the temporary tunnel. The API host is fixed to the sandbox's; the production Gateway refuses a sandbox `Billing:Paddle`
section and has none; the only database is the local container named in `ConnectionStrings:Awid`; no Deploy API is configured locally, so nothing reaches the Deploy VM or Azure
and no deployment is created; emails are suppressed in Development; Paddle delivers webhooks only to the tunnel URL you register.

## 5. Automated tests

`Awid.Tests/Gateway/PaddleTests.cs` covers the signature (valid, tampered, wrong secret, malformed, replayed outside the tolerance, rotation), the event translation, and end to end
against a fake Paddle API and the real webhook endpoint: checkout creation, refusal of every invalid or MAD payment, redelivery, upgrades (accepted and declined), downgrades and
their renewal, out-of-order events, failed renewals, cancellation, refund, late payment of a replaced checkout, and the reconciliation. They need `AWID_TEST_POSTGRES`.
