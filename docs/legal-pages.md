# Legal and contact pages

The public site has four pages that Paddle (and customers) expect before payments are taken, all reachable without signing in and linked from **every** footer (landing page, documentation and legal pages, sign-in and registration pages, the signed-in dashboard sidebar):

| Page | Address | Content |
|---|---|---|
| Terms and Conditions | `/terms` | who provides the service, what it is, accounts, plans and limits, prices/payment/taxes, plus the operator's liability and governing-law text |
| Privacy Policy | `/privacy` | what is stored, retention periods, other parties (Paddle, Cloudflare, Azure), cookies and browser storage, plus the operator's data-protection statement |
| Refund and cancellation policy | `/refund-policy` | how to cancel, how plan changes are charged, what a refund does to the plan, plus the operator's refund terms |
| Contact | `/contact` | support email, issue tracker, private security reporting, the project |

`/security` (the address `security.txt` advertises) redirects to the security section of the contact page. The pricing section, the billing page and the payment page carry the pricing and tax disclosure: *"Prices are in US dollars. Applicable taxes may be calculated at checkout, based on your location."*

## Acceptance before paying

Paddle's seller handbook requires sellers to "make sure the buyer accepts their terms & conditions and refund policy before they make a purchase". AWID does it on the server, not only in the page:

* The billing page shows an **unchecked** box ("I have read and accept the Terms and Conditions and the Refund and cancellation policy (version ...)") above the plans. It is never pre-checked and never remembered. Buying a first paid plan, a charged upgrade and "Continue to payment" all need it ticked; cancelling or moving to a cheaper plan charges nothing and does not.
* `POST /api/billing/plan` takes `{ "plan": "...", "acceptedPolicyVersion": "..." }`. For a purchase the server refuses (HTTP 400, error on `acceptedPolicyVersion`) unless the value is **exactly** the server's current `BillingPolicy.Version` (`Awid.Gateway/Billing/BillingPolicy.cs`). The check runs before anything is created, replaced or sent to Paddle, so a script that skips the page cannot get a checkout (or an immediate upgrade charge) without accepting. A boolean flag, an old version, a blank or a differently-cased value are all refused. An earlier unpaid checkout is left as it was.
* Every accepted purchase writes one row to the append-only table `policy_acceptances` (migration `AddPolicyAcceptances`): the account, the **policy version**, the documents (`terms,refund-policy`), the action (`checkout` or `upgrade`), the plan, the subscription, and **`accepted_at` from the server's clock** (a time sent by the browser is ignored). The row is written in the same save as the pending subscription. It holds no IP address and no payment detail, is not covered by the usage or audit retention, and no application code updates or deletes it. Query it with SQL, for example `select user_id, policy_version, action, plan, accepted_at from policy_acceptances order by accepted_at desc;`.
* `GET /api/billing` returns `policy.version`. The page sends the version it **displayed** (`policyVersion` in `dashboard/src/site/legal.ts`); a test keeps it identical to the server's. If the two ever differ (an old page after a policy change), the server refuses with "reload the page, read them and accept the current version".
* **Bump the version** (`BillingPolicy.Version` and `policyVersion`, and the date assertion in `BillingTests`) whenever the Terms or the Refund policy change in substance, including when you publish the operator details and legal text. Customers then accept again before their next purchase. Tell Paddle too: the handbook asks sellers to notify it of changes to the refund policy, terms or contact details.
* A declined upgrade still leaves its acceptance row (the customer did accept; the card was refused).

## Paddle's Merchant of Record statement

The Terms page contains, as a paragraph of its own and word for word, the statement Paddle's seller handbook tells sellers to add to their website terms:

> Our order process is conducted by our online reseller Paddle.com. Paddle.com is the Merchant of Record for all our orders. Paddle provides all customer service inquiries and handles returns.

Source: <https://www.paddle.com/seller-guides/seller-handbook>, section "Our policies" ("Add this text on their website T&Cs"); the handbook shows no date or version; read 2026-12-05. It is `merchantOfRecordStatement` in `legal.ts`, pinned by a test as a literal. Do not reword it: Paddle checks for it at website approval. Re-read the handbook before you submit the site, and if the wording changed, change the constant and bump the version.

## Nothing is invented

Everything lives in one file, `dashboard/src/site/legal.ts`:

* **Verified facts** (repository, project owner, issue and security-report links, licence): taken from `NOTICE`, `README.md` and `SECURITY.md`; `legal-sources.node.test.ts` checks them against those files.
* **Behaviour statements** (retention periods, cancellation and plan-change rules, no analytics, card details only in Paddle's checkout): each one mirrors the code, and a test compares the numbers with the C# defaults or the billing code.
* **Operator details** (legal name, address, support email, governing law, refund terms, liability wording, data-protection statement, effective date): only the operator can state these, so they are `null` in the repository. A page shows a section only when its text is supplied, never paraphrases it, and until then shows a visible **"This page is not final"** notice that lists exactly what is missing.

The project owner named in the repository (the copyright holder) is shown as such. It is deliberately **not** presented as the contracting party for paid plans: that is the "legal name of the party that provides the hosted service", which you must supply.

## Supplying the details

1. Edit the eight `null` fields in `legalDetails` in `dashboard/src/site/legal.ts` (plain text; separate paragraphs with a blank line; the legal wording is yours, have it reviewed by a lawyer).
2. `cd dashboard && npm run check:legal` lists what is still missing and exits non-zero until nothing is. Run it before the production rollout (and before submitting the site to Paddle).
3. `npm test` (the pages, the notice and the checks) and `npm run build`, then redeploy the dashboard with the gateway in the normal way. Nothing is deployed by these changes.

Which page needs which detail: Terms: legal name, address, governing law, liability wording, effective date. Privacy: legal name, address, support email, data-protection statement, effective date. Refunds: refund terms, support email, effective date. Contact: legal name, address, support email.

## Not covered

* Acceptance is required before a **purchase** only (below), not at sign-up: a Free account is not asked to accept anything on registration. Say so if you want that too.
* There is no self-service account deletion or data export (the privacy page says so and points to the contact page).
* Cookie consent is not needed for what exists (one strictly necessary session cookie, no analytics); revisit if that changes.
