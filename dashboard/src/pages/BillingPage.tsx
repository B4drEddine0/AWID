import { useState } from "react";
import { api, type Plan } from "../api";
import { Card, Empty, ErrorBanner, Loading, PageHeader, SuccessBanner, useAsync, WarningBanner } from "../components/ui";
import { priceText } from "../deploy";
import { formatDate } from "../format";
import { PricingTable } from "../site/Pricing";
import "../styles/pricing.css";

const statusWords: Record<string, string> = {
  active: "Active", past_due: "Payment overdue (access continues while it is retried)", pending: "Waiting for payment", cancelled: "Cancelled", expired: "Expired",
};

/**
 * The account's plan, its subscription and invoices, and plan changes. Without a payment provider an upgrade says "coming soon" and changes nothing: no payment details are ever
 * collected here, and a paid plan is never activated without a verified payment.
 */
export function BillingPage() {
  const { data, error, loading, reload } = useAsync(() => api.billing(), []);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);

  async function choose(plan: Plan) {
    setMessage(null);
    try {
      const result = await api.changePlan(plan.id);
      if (result.kind === "checkout" && result.redirectUrl) {
        window.location.assign(result.redirectUrl);   // the provider's own page: AWID never sees payment details
        return;
      }
      setMessage({ ok: result.kind === "scheduled" || result.kind === "unchanged", text: result.message });
      await reload();
    } catch (e) {
      setMessage({ ok: false, text: e instanceof Error ? e.message : "The plan could not be changed." });
    }
  }

  const planName = data?.plan === "beta" ? "Beta" : data?.catalog.plans.find((p) => p.id === data?.plan)?.name ?? (data?.access === "preview" ? "Free" : null);

  return (
    <>
      <PageHeader title="Plans and billing" description="Your AWID Deploy plan, what it includes, and how to change it. Prices are in Moroccan dirhams (DH)." />
      {message && (message.ok ? <SuccessBanner>{message.text}</SuccessBanner> : <WarningBanner>{message.text}</WarningBanner>)}
      {error && !data ? <Card><ErrorBanner message={error} onRetry={reload} /></Card> : !data && loading ? <Card><Loading lines={3} /></Card> : data && (
        <>
          <Card title="Current plan">
            <dl className="details">
              <dt>Plan</dt>
              <dd><strong>{planName ?? "No plan"}</strong>{data.access === "suspended" && <span className="small"> — the account is suspended</span>}</dd>
              {data.limits && (<><dt>Includes</dt><dd>{data.limits.maxDeployments} deployments, each up to {data.limits.maxMemoryMb} MB memory, {data.limits.maxCpuCores} CPU and {data.limits.maxDiskMb} MB disk</dd></>)}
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
            <PricingTable variant="dashboard" currentPlan={data.plan ?? (data.access === "preview" ? "free" : null)} onChoose={(plan) => void choose(plan)} />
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
