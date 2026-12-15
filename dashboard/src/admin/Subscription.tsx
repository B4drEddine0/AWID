import { useState } from "react";
import { adminApi, type AdminSubscriptionSummary } from "../api";
import { formatDate } from "../format";
import { bundledPlans } from "../site/Pricing";

export type SubscriptionAction = "activate" | "deactivate";
export interface SubscriptionNotice { ok: boolean; text: string }

const paidPlans = bundledPlans.filter((p) => p.paid);
const rank = (id: string | null | undefined) => bundledPlans.findIndex((p) => p.id === id);
export const planName = (id: string | null | undefined) => bundledPlans.find((p) => p.id === id)?.name ?? id ?? "none";

const states: Record<string, { label: string; tone: string }> = {
  active: { label: "active", tone: "online" },
  past_due: { label: "past due", tone: "warning" },
  canceled: { label: "canceled", tone: "danger" },
  expired: { label: "expired", tone: "danger" },
  pending: { label: "payment pending", tone: "neutral" },
  scheduled: { label: "scheduled", tone: "neutral" },
  none: { label: "no subscription", tone: "neutral" },
};

export function SubscriptionState({ state }: { state: string }) {
  const s = states[state] ?? { label: state, tone: "neutral" };
  return <span className={`badge badge-${s.tone}`}><span className="badge-dot" aria-hidden="true" /> {s.label}</span>;
}

/** Who decides about a subscription: an administrator, or the payment provider (then nothing here can change it). */
export function ManagedBy({ by }: { by: string }) {
  return by === "manual"
    ? <span className="managed-by">Manual</span>
    : <span className="managed-by managed-by-provider">{by === "paddle" ? "Paddle" : by}</span>;
}

export function periodText(v: { state: string; endsAt: string | null; endedAt: string | null; scheduledPlan: string | null; managedBy: string }): string {
  if (v.endedAt) return `ended ${formatDate(v.endedAt)}`;
  if (!v.endsAt) return "no end date";
  if (v.state === "past_due") return `renewal payment failed, period ends ${formatDate(v.endsAt)}`;
  if (v.managedBy === "manual") return `until ${formatDate(v.endsAt)}`;
  if (v.scheduledPlan === "free") return `ends ${formatDate(v.endsAt)}, does not renew`;
  return `renews ${formatDate(v.endsAt)}${v.scheduledPlan ? ` on ${planName(v.scheduledPlan)}` : ""}`;
}

/** The plans an administrator can activate: all paid ones, except those a running Paddle subscription already gives (the server refuses them too). */
function activatable(sub: AdminSubscriptionSummary) {
  const paid = sub.provider?.state === "active" && !sub.provider.scheduledPlan ? rank(sub.provider.plan) : -1;
  return paidPlans.filter((p) => rank(p.id) > paid);
}

export function SubscriptionButtons({ subscription: sub, email, open, onPick }: {
  subscription: AdminSubscriptionSummary; email: string; open: SubscriptionAction | null; onPick: (action: SubscriptionAction) => void;
}) {
  return (
    <div className="row">
      {activatable(sub).length > 0 && (
        <button type="button" className="button button-small" aria-expanded={open === "activate"} aria-label={`${sub.manual ? "Change plan" : "Activate subscription"} for ${email}`} onClick={() => onPick("activate")}>
          {sub.manual ? "Change plan" : "Activate subscription"}
        </button>
      )}
      {sub.manual && (
        <button type="button" className="button button-small button-danger" aria-expanded={open === "deactivate"} aria-label={`Deactivate subscription for ${email}`} onClick={() => onPick("deactivate")}>
          Deactivate subscription
        </button>
      )}
    </div>
  );
}

/** The form behind either action. Nothing is sent before it is confirmed with a reason; the server checks everything again. */
export function SubscriptionDialog({ userId, email, accountStatus, subscription: sub, action, onClose, onDone }: {
  userId: string; email: string; accountStatus: string; subscription: AdminSubscriptionSummary; action: SubscriptionAction;
  onClose: () => void; onDone: (notice: SubscriptionNotice) => void | Promise<void>;
}) {
  const choices = activatable(sub);
  const [plan, setPlan] = useState(choices.some((p) => p.id === sub.manual?.plan) ? sub.manual!.plan : choices[0]?.id ?? "");
  const [months, setMonths] = useState(0);
  const [reason, setReason] = useState("");
  const [stop, setStop] = useState(false);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const limits = bundledPlans.find((p) => p.id === plan)?.limits;
  const activate = action === "activate";
  const title = activate ? (sub.manual ? "Change plan" : "Activate subscription") : "Deactivate subscription";
  const blocked = ["suspended", "banned", "deactivated"].includes(accountStatus);

  async function confirm() {
    setBusy(true);
    setProblem(null);
    try {
      if (activate) {
        const r = await adminApi.activateSubscription(userId, plan, months, reason.trim());
        await onDone(r.capacityWarning
          ? { ok: false, text: `${planName(plan)} is active for ${email}. Warning: ${r.capacityWarning}` }
          : { ok: true, text: `${planName(plan)} is active for ${email}.` });
      } else {
        const r = await adminApi.deactivateSubscription(userId, reason.trim(), stop);
        const failed = r.stoppedDeployments.filter((s) => !s.ok).length;
        const left = r.subscription.state === "active" ? ` The account keeps ${planName(r.subscription.plan)} through ${r.subscription.managedBy === "paddle" ? "Paddle" : r.subscription.managedBy}.` : "";
        await onDone({
          ok: failed === 0,
          text: `The manual subscription of ${email} is deactivated.${left}${r.stoppedDeployments.length ? ` ${r.stoppedDeployments.length - failed} deployment(s) stopped${failed ? `, ${failed} could not be stopped` : ""}.` : ""}`,
        });
      }
    } catch (e) {
      setProblem(e instanceof Error && e.message ? e.message : "The subscription could not be changed.");
      setBusy(false);
    }
  }

  return (
    <div className="admin-dialog" role="group" aria-label={`${title}: ${email}`} onKeyDown={(e) => { if (e.key === "Escape" && !busy) onClose(); }}>
      <strong>{title}: {email}</strong>
      {activate ? (
        <>
          <div className="admin-filters">
            <label>Plan<select value={plan} onChange={(e) => setPlan(e.target.value)} autoFocus>{choices.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}</select></label>
            <label>Duration<select value={months} onChange={(e) => setMonths(Number(e.target.value))}>
              <option value={0}>Until deactivated</option>{[1, 3, 6, 12].map((m) => <option key={m} value={m}>{m === 1 ? "1 month" : `${m} months`}</option>)}
            </select></label>
          </div>
          <p className="small">
            {limits && <>{planName(plan)} allows {limits.maxActiveDeployments} running and {limits.maxSavedProjects} kept deployments, and {limits.maxCustomDomains} custom domain(s). </>}
            It applies immediately and replaces any manual plan. No payment is taken.
            {sub.manual?.legacy && <> <strong>This account has an early plan with larger limits; replacing it cannot be undone.</strong></>}
          </p>
        </>
      ) : (
        <>
          <p className="small">
            The manual <strong>{planName(sub.manual?.plan)}</strong> plan ends immediately.{" "}
            {sub.provider?.state === "active"
              ? <>The account keeps the {planName(sub.provider.plan)} plan it pays for through Paddle.</>
              : <>The account can no longer create, start or update deployments. Running ones stop after the 72-hour grace period; nothing is deleted.</>}
          </p>
          {sub.provider?.state !== "active" && (
            <label className="row small"><input type="checkbox" checked={stop} onChange={(e) => setStop(e.target.checked)} />Stop running deployments now (only an administrator can start them again)</label>
          )}
        </>
      )}
      {sub.provider && <p className="small">The Paddle subscription ({planName(sub.provider.plan)}) is not changed, and any renewal continues.</p>}
      {activate && blocked && <p className="small"><strong>This account is {accountStatus}:</strong> the plan has no effect until that is lifted.</p>}
      <label className="small">Reason (recorded in the audit trail)
        <textarea rows={2} maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} autoFocus={!activate} />
      </label>
      {problem && <p className="field-error" role="alert">{problem}</p>}
      <div className="row">
        <button type="button" className={`button button-small ${activate ? "button-primary" : "button-danger-solid"}`} disabled={busy || !reason.trim() || (activate && !plan)} onClick={() => void confirm()}>
          {busy ? "Working…" : activate ? `Activate ${planName(plan)}` : `Deactivate ${planName(sub.manual?.plan)}`}
        </button>
        <button type="button" className="button button-small" disabled={busy} onClick={onClose}>Cancel</button>
      </div>
    </div>
  );
}
