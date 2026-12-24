import { useEffect, useId, useRef, useState, type KeyboardEvent } from "react";
import { createPortal } from "react-dom";
import { Link } from "react-router-dom";
import type { Plan } from "../api";
import { cpuCoresText, priceText } from "../deploy";
import { policyVersion, taxNotice } from "../site/legal";

function memoryText(mb: number): string {
  return mb >= 1024 ? `${mb / 1024} GB` : `${mb} MB`;
}

const focusable = 'a[href], button:not([disabled]), input:not([disabled]), [tabindex]:not([tabindex="-1"])';

/**
 * The confirmation before a purchase (a first paid plan, or a move to a higher paid plan): what is bought, what it costs and how it is billed, and the REQUIRED acceptance of the
 * Terms and Conditions and the Refund and cancellation policy. The box is never pre-ticked and nothing is sent until it is ticked; the server requires and records the same
 * acceptance (BillingService). Confirming continues to the existing payment flow (Paddle's checkout, or the provider's charge for an upgrade); this dialog takes no payment details.
 */
export function PlanConfirmDialog({ plan, upgradeFrom, busy, error, onConfirm, onCancel }: {
  plan: Plan;
  /** The paid plan the account has now, for an upgrade (charged the prorated difference now); null for a first paid plan (paid in the checkout). */
  upgradeFrom: Plan | null;
  busy: boolean;
  /** The server's refusal, shown in the dialog. */
  error: string | null;
  onConfirm: () => void;
  onCancel: () => void;
}) {
  const [accepted, setAccepted] = useState(false);   // never pre-ticked, never remembered: each purchase starts unticked
  const [missing, setMissing] = useState(false);
  const dialog = useRef<HTMLDivElement>(null);
  const checkbox = useRef<HTMLInputElement>(null);
  const id = useId();
  const price = plan.prices.USD ?? 0;

  // Opening: focus moves into the dialog and the page behind stops scrolling; closing gives focus back to what opened it.
  useEffect(() => {
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    dialog.current?.focus();
    const overflow = document.body.style.overflow;
    document.body.style.overflow = "hidden";
    return () => {
      document.body.style.overflow = overflow;
      opener?.focus?.();
    };
  }, []);

  function confirm() {
    if (busy) return;
    if (!accepted) {   // nothing is sent: the server would refuse it anyway
      setMissing(true);
      checkbox.current?.focus();
      return;
    }
    onConfirm();
  }

  function onKeyDown(e: KeyboardEvent<HTMLDivElement>) {
    if (e.key === "Escape") {
      e.stopPropagation();
      if (!busy) onCancel();
      return;
    }
    if (e.key !== "Tab" || !dialog.current) return;
    // Focus stays inside the dialog while it is open.
    const items = Array.from(dialog.current.querySelectorAll<HTMLElement>(focusable));
    if (items.length === 0) return;
    const first = items[0], last = items[items.length - 1];
    if (e.shiftKey && (document.activeElement === first || document.activeElement === dialog.current)) { e.preventDefault(); last.focus(); }
    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
  }

  return createPortal(
    <div className="modal-backdrop" onMouseDown={(e) => { if (e.target === e.currentTarget && !busy) onCancel(); }}>
      <div
        ref={dialog} className="modal plan-confirm" role="dialog" aria-modal="true" aria-labelledby={`${id}-title`} aria-describedby={`${id}-summary`}
        tabIndex={-1} onKeyDown={onKeyDown}
      >
        <h2 id={`${id}-title`} className="modal-title">{upgradeFrom ? `Upgrade to ${plan.name}` : `Subscribe to ${plan.name}`}</h2>

        <div id={`${id}-summary`} className="plan-confirm-summary">
          <p className="plan-confirm-price"><span className="plan-confirm-amount">{priceText(price)}</span> / month</p>
          <dl className="plan-confirm-terms">
            <dt>Plan</dt><dd>{plan.name}{upgradeFrom ? ` (now ${upgradeFrom.name})` : ""}</dd>
            <dt>Billing</dt>
            <dd>
              Monthly, in US dollars, renewed automatically each month until you cancel. Cancelling takes effect at the end of the period you have paid for.
            </dd>
            <dt>Today</dt>
            <dd>
              {upgradeFrom
                ? `The difference for the rest of the current period is charged now to the payment method of your subscription; then ${priceText(price)} a month.`
                : "You continue to the payment provider's secure checkout (Paddle). Nothing is charged until you complete the payment there."}
            </dd>
          </dl>
          <p className="plan-confirm-heading">Included</p>
          <ul className="plan-confirm-features">
            <li>{plan.limits.maxActiveDeployments} running {plan.limits.maxActiveDeployments === 1 ? "deployment" : "deployments"}, {plan.limits.maxSavedProjects} kept (running or stopped)</li>
            <li>Up to {memoryText(plan.limits.maxMemoryMb)} memory, {cpuCoresText(plan.limits.maxCpuCores)} and {memoryText(plan.limits.maxDiskMb)} disk per deployment</li>
            {plan.limits.maxCustomDomains !== undefined && <li>{plan.limits.maxCustomDomains} custom {plan.limits.maxCustomDomains === 1 ? "domain" : "domains"}, with automatic HTTPS</li>}
            <li>Tunnels included</li>
            <li>{plan.support}</li>
          </ul>
          <p className="small muted">{taxNotice}</p>
        </div>

        <div className="plan-confirm-accept">
          <label className="row">
            <input
              ref={checkbox} id={`${id}-accept`} type="checkbox" checked={accepted} disabled={busy}
              aria-invalid={missing || undefined} aria-describedby={missing ? `${id}-accept-error` : undefined}
              onChange={(e) => { setAccepted(e.target.checked); if (e.target.checked) setMissing(false); }}
            />
            <span>
              I have read and accept the <Link to="/terms" target="_blank" rel="noopener noreferrer">Terms and Conditions</Link> and the{" "}
              <Link to="/refund-policy" target="_blank" rel="noopener noreferrer">Refund and cancellation policy</Link> (version {policyVersion}).
            </span>
          </label>
          {missing && <p id={`${id}-accept-error`} className="field-error" role="alert">Tick the box to accept the Terms and Conditions and the Refund and cancellation policy. It is required to continue.</p>}
          {error && <p className="field-error" role="alert">{error}</p>}
        </div>

        <div className="modal-actions">
          <button type="button" className="button" onClick={onCancel} disabled={busy}>Cancel</button>
          <button type="button" className="button button-primary" onClick={confirm} disabled={busy} aria-busy={busy || undefined}>
            {busy ? "Continuing…" : "Confirm and Continue"}
          </button>
        </div>
      </div>
    </div>,
    document.body,
  );
}
