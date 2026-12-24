import { useEffect, useRef, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { api, type BillingView, type Plan } from "../api";
import { PlanConfirmDialog } from "../components/PlanConfirmDialog";
import { Card, Empty, ErrorBanner, Loading, PageHeader, SuccessBanner, useAsync, WarningBanner } from "../components/ui";
import { priceText } from "../deploy";
import { formatDate } from "../format";
import { policyVersion } from "../site/legal";
import { bundledPlans, PricingTable } from "../site/Pricing";
import "../styles/pricing.css";

const statusWords: Record<string, string> = {
  active: "Active", past_due: "Payment overdue: being retried. Deploy is paused until it succeeds", pending: "Waiting for payment", cancelled: "Cancelled", expired: "Expired",
};

/** What the page waits for after a payment: the server's confirmation (from the provider's verified webhook), never the browser's redirect. */
type Waiting = { kind: "checkout" } | { kind: "upgrade"; plan: string };

/** How long the page keeps checking for the confirmation, and how often. */
export const confirmationTimeoutMs = 120_000;
export const confirmationIntervalMs = 3_000;

function confirmed(waiting: Waiting, billing: BillingView): boolean {
  const paid = billing.subscription?.source === "payment" && (billing.subscription.status === "active" || billing.subscription.status === "past_due");
  return waiting.kind === "checkout" ? paid && !billing.pendingCheckout : billing.plan === waiting.plan;
}

/**
 * The account's plan, its subscription and invoices, and plan changes. Payment details are never collected here: a first paid plan is paid on the provider's checkout, and a plan is
 * active only once the server has the provider's VERIFIED confirmation, which this page waits for after a checkout or an upgrade (a redirect proves nothing).
 */
export function BillingPage() {
  const { data, error, loading, reload } = useAsync(() => api.billing(), []);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const [params, setParams] = useSearchParams();
  const [waiting, setWaiting] = useState<Waiting | null>(() => (params.get("checkout") === "complete" ? { kind: "checkout" } : null));
  // A purchase waits for the confirmation dialog, where the customer reviews it and ticks the REQUIRED acceptance (never pre-ticked, never remembered).
  const [confirming, setConfirming] = useState<Plan | null>(null);
  const [confirmError, setConfirmError] = useState<string | null>(null);
  // One plan change at a time: a second click (or a double click) while one is being sent sends nothing.
  const sending = useRef(false);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (params.get("checkout")) setParams({}, { replace: true });   // a reload must not wait again
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    if (!waiting) return;
    const until = Date.now() + confirmationTimeoutMs;
    let stopped = false;
    let timer = 0;
    const check = async () => {
      if (stopped) return;
      try {
        const billing = await api.billing();
        if (stopped) return;
        if (confirmed(waiting, billing)) {
          setWaiting(null);
          const name = bundledPlans.find((p) => p.id === (waiting.kind === "upgrade" ? waiting.plan : billing.subscription?.plan))?.name ?? "paid";
          setMessage({ ok: true, text: waiting.kind === "checkout" ? `Payment confirmed: your ${name} plan is active.` : `Your upgrade is confirmed: the ${name} plan is active.` });
          await reload();
          return;
        }
      } catch { /* checked again below */ }
      if (Date.now() >= until) {
        setWaiting(null);
        setMessage({ ok: false, text: "The payment provider has not confirmed the payment yet. Your plan changes automatically as soon as it does: do not pay again. If nothing changes within an hour, contact support." });
        await reload();
        return;
      }
      timer = window.setTimeout(() => void check(), confirmationIntervalMs);
    };
    timer = window.setTimeout(() => void check(), confirmationIntervalMs / 2);
    return () => { stopped = true; window.clearTimeout(timer); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [waiting]);

  /** Whether choosing `plan` is a purchase that charges money now (a first paid plan, or a higher paid plan): the server then requires the acceptance. Cancelling or moving down charges nothing. */
  function isPurchase(plan: Plan): boolean {
    if (!plan.paid || !data?.catalog.paymentsAvailable) return false;
    const rank = (id: string | null | undefined) => bundledPlans.findIndex((p) => p.id === id);
    return rank(plan.id) > rank(data.plan ?? "free");
  }

  /** A purchase opens the confirmation dialog; a change that charges nothing (moving down, back to Free) is sent at once, as before. */
  function choose(plan: Plan, purchase = isPurchase(plan)) {
    if (sending.current) return;
    setMessage(null);
    if (purchase) {
      setConfirmError(null);
      setConfirming(plan);
      return;
    }
    void send(plan, false);
  }

  /** Sends the plan change once. A purchase is sent only from the dialog, after the acceptance was ticked there, and carries the version accepted. */
  async function send(plan: Plan, purchase: boolean) {
    if (sending.current) return;
    sending.current = true;
    setBusy(true);
    let leaving = false;
    try {
      const result = await api.changePlan(plan.id, purchase ? policyVersion : undefined);
      if (result.kind === "checkout" && result.redirectUrl) {
        leaving = true;   // the dialog stays busy while the browser leaves: nothing can be sent twice
        window.location.assign(result.redirectUrl);   // a full page load: the checkout page's own policy allows the provider's checkout
        return;
      }
      setConfirming(null);
      if (result.kind === "processing") setWaiting({ kind: "upgrade", plan: plan.id });
      setMessage({ ok: result.kind === "processing" || result.kind === "scheduled" || result.kind === "unchanged", text: result.message });   // "declined": nothing changed
      await reload();
    } catch (e) {
      const text = e instanceof Error ? e.message : "The plan could not be changed.";
      if (purchase) setConfirmError(text);   // shown in the dialog, which stays open
      else setMessage({ ok: false, text });
    } finally {
      if (!leaving) {
        sending.current = false;
        setBusy(false);
      }
    }
  }

  const pendingPlan = data?.pendingCheckout ? bundledPlans.find((p) => p.id === data.pendingCheckout?.plan) : undefined;

  // The billing plan: the one Deploy uses, or the subscription's (a failed renewal is still that plan until it ends), otherwise Free.
  const billedPlan = data?.plan ?? data?.subscription?.plan ?? (data ? "free" : null);
  const planName = data?.catalog.plans.find((p) => p.id === billedPlan)?.name ?? bundledPlans.find((p) => p.id === billedPlan)?.name ?? null;

  return (
    <>
      <PageHeader title="Plans and billing" description="Your AWID Deploy plan, what it includes, and how to change it. Plans are charged in US dollars; dirham amounts are approximate." />
      <p className="small muted">
        Before you pay, read the <Link to="/terms">Terms and Conditions</Link> and the <Link to="/refund-policy">Refund and cancellation policy</Link>
        {data?.catalog.paymentsAvailable ? ": you accept them when you confirm a purchase." : "."}
      </p>
      {confirming && (
        <PlanConfirmDialog
          plan={confirming}
          upgradeFrom={data?.subscription?.source === "payment" ? bundledPlans.find((p) => p.id === data.plan && p.paid) ?? null : null}
          busy={busy}
          error={confirmError}
          onConfirm={() => void send(confirming, true)}
          onCancel={() => { if (!sending.current) setConfirming(null); }}
        />
      )}
      {waiting && (
        <div className="banner banner-info" role="status" aria-live="polite">
          <span className="banner-body">
            <span>{waiting.kind === "checkout" ? "Payment received by the payment provider. Waiting for its confirmation before activating your plan…" : "Waiting for the payment provider to confirm the upgrade…"}</span>
          </span>
        </div>
      )}
      {message && (message.ok ? <SuccessBanner>{message.text}</SuccessBanner> : <WarningBanner>{message.text}</WarningBanner>)}
      {!waiting && pendingPlan && data?.pendingCheckout && (
        <WarningBanner>
          A payment for the {pendingPlan.name} plan was started {formatDate(data.pendingCheckout.createdAt)} and is not complete; it grants nothing until it is paid.{" "}
          <button type="button" className="button button-small" onClick={() => choose(pendingPlan, true)}>Continue to payment</button>
        </WarningBanner>
      )}
      {error && !data ? <Card><ErrorBanner message={error} onRetry={reload} /></Card> : !data && loading ? <Card><Loading lines={3} /></Card> : data && (
        <>
          <Card title="Current plan">
            <dl className="details">
              <dt>Plan</dt>
              <dd><strong>{planName ?? "No plan"}</strong>{data.access === "suspended" && <span className="small"> — the account is suspended</span>}</dd>
              {data.limits && (<><dt>Includes</dt><dd>{data.limits.maxActiveDeployments} running and {data.limits.maxSavedProjects} kept (running or stopped), each up to {data.limits.maxMemoryMb} MB memory, {data.limits.maxCpuCores} CPU and {data.limits.maxDiskMb} MB disk</dd></>)}
              {data.subscription && (
                <>
                  <dt>Status</dt><dd>{statusWords[data.subscription.status] ?? data.subscription.status}{data.subscription.source === "admin" && " (set by the AWID team)"}</dd>
                  <dt>Period</dt><dd>{formatDate(data.subscription.startsAt)} – {new Date(data.subscription.endsAt).getFullYear() > 2100 ? "no end date" : formatDate(data.subscription.endsAt)}</dd>
                  {data.subscription.scheduledPlan && (<><dt>Scheduled change</dt><dd>to {data.subscription.scheduledPlan} at the end of the period</dd></>)}
                </>
              )}
            </dl>
            {!data.catalog.paymentsAvailable && (
              <p className="small muted">Online payment is coming soon. During the launch, paid plans are activated by the AWID team; nothing is charged through this page.</p>
            )}
          </Card>

          <Card title="Plans">
            <PricingTable variant="dashboard" currentPlan={billedPlan} onChoose={(plan) => choose(plan)} />
          </Card>

          <Card title="Invoices">
            {data.invoices.length === 0 ? <Empty title="No invoices">Invoices appear here once online payment is available and you subscribe to a paid plan.</Empty> : (
              <div className="table-wrap">
                <table className="table-stack">
                  <thead><tr><th scope="col">Number</th><th scope="col">Plan</th><th scope="col">Amount</th><th scope="col">Status</th><th scope="col">Period</th></tr></thead>
                  <tbody>
                    {data.invoices.map((i) => (
                      <tr key={i.number}>
                        <td className="cell-primary">{i.number}</td>
                        <td data-label="Plan">{i.plan}</td>
                        <td data-label="Amount">{priceText(i.amountMinor, i.currency)}</td>
                        <td data-label="Status">{i.status}</td>
                        <td data-label="Period">{formatDate(i.periodStart)} – {formatDate(i.periodEnd)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </Card>
        </>
      )}
    </>
  );
}
