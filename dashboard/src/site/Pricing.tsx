import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { api, type Plan } from "../api";
import { cpuCoresText, priceText } from "../deploy";
import bundled from "../plans.json";

/** The plans as the platform enforces them. The bundled copy is kept identical to the server's catalog by a test; the server adds whether each plan is offered right now. */
export const bundledPlans: Plan[] = bundled.plans as Plan[];

/** Until the server says otherwise, a paid plan is not offered: it is turned on only once the platform has the capacity for it (the server's default too). */
const offline: Plan[] = bundledPlans.map((p) => ({ ...p, available: !p.paid }));

function useCatalog(): { plans: Plan[]; paymentsAvailable: boolean } {
  const [catalog, setCatalog] = useState<{ plans: Plan[]; paymentsAvailable: boolean }>({ plans: offline, paymentsAvailable: false });
  useEffect(() => {
    let alive = true;
    api.plans()
      .then((live) => {
        if (!alive) return;
        // The words and numbers come from the bundled copy (identical); availability comes from the server.
        const available = new Map(live.plans.map((p) => [p.id, p.available !== false]));
        setCatalog({ plans: bundledPlans.map((p) => ({ ...p, available: available.get(p.id) ?? !p.paid })), paymentsAvailable: live.paymentsAvailable });
      })
      .catch(() => { /* the bundled catalog is shown as it is */ });
    return () => { alive = false; };
  }, []);
  return catalog;
}

function memoryText(mb: number): string {
  return mb >= 1024 ? `${mb / 1024} GB` : `${mb} MB`;
}

/**
 * The AWID Deploy pricing: four plans in Moroccan dirhams, each with the limits the platform ENFORCES and the policies it does not meter. Used on the public landing page (dark art
 * direction, "nx" classes) and in the dashboard's billing page.
 */
export function PricingTable({ variant = "site", currentPlan, onChoose, signedIn }: {
  variant?: "site" | "dashboard";
  currentPlan?: string | null;
  /** The dashboard's choice handler; on the site, the buttons lead to registration instead. */
  onChoose?: (plan: Plan) => void;
  signedIn?: boolean;
}) {
  const { plans, paymentsAvailable } = useCatalog();
  const site = variant === "site";

  return (
    <div className={site ? "pricing pricing-site" : "pricing pricing-dashboard"}>
      <div className="pricing-grid" role="list">
        {plans.map((plan) => {
          const price = plan.prices.MAD ?? 0;
          const current = currentPlan === plan.id;
          const featured = plan.id === "pro";
          return (
            <article key={plan.id} role="listitem" className={`pricing-card${featured ? " pricing-featured" : ""}${current ? " pricing-current" : ""}`} aria-labelledby={`plan-${plan.id}`}>
              {featured && <span className="pricing-tag">Most popular</span>}
              <h3 id={`plan-${plan.id}`}>{plan.name}</h3>
              <p className="pricing-audience">{plan.audience}</p>
              <p className="pricing-price"><span className="pricing-amount">{priceText(price)}</span>{plan.paid && <span className="pricing-period"> / month</span>}</p>
              <ul className="pricing-features">
                <li><strong>{plan.limits.maxDeployments}</strong> {plan.limits.maxDeployments === 1 ? "deployment" : "deployments"}</li>
                <li>Up to <strong>{memoryText(plan.limits.maxMemoryMb)}</strong> memory and <strong>{cpuCoresText(plan.limits.maxCpuCores)}</strong> per deployment</li>
                <li>Up to <strong>{memoryText(plan.limits.maxDiskMb)}</strong> disk per deployment</li>
                <li>HTTPS address on awid.tech, stop and start any time</li>
                <li>{plan.support}</li>
              </ul>
              <div className="pricing-action">
                {current ? (
                  <span className="pricing-badge">Your plan</span>
                ) : plan.available === false ? (
                  <span className="pricing-badge">{plan.paid ? "Coming soon" : "Not available right now"}</span>
                ) : site ? (
                  <Link to={signedIn ? "/dashboard/billing" : `/register?plan=${plan.id}`} className={`nx-button ${featured ? "nx-button-primary" : "nx-button-ghost"}`}>
                    {plan.paid ? `Choose ${plan.name}` : "Start for free"}
                  </Link>
                ) : (
                  <button type="button" className={featured ? "button button-primary" : "button"} onClick={() => onChoose?.(plan)}>
                    {plan.paid ? (paymentsAvailable ? `Upgrade to ${plan.name}` : `${plan.name}: coming soon`) : `Switch to ${plan.name}`}
                  </button>
                )}
              </div>
            </article>
          );
        })}
      </div>

      <div className="pricing-notes">
        <h3>Included in every plan, and what is not metered</h3>
        <dl>
          <dt>Logs</dt><dd>{bundledPlans[0].logs}</dd>
          <dt>Traffic</dt><dd>{bundledPlans[1].traffic} The Free plan is fair use too; abusive traffic is suspended.</dd>
          <dt>Builds</dt><dd>{bundledPlans[0].builds}</dd>
          <dt>Custom domains</dt><dd>{bundledPlans[0].customDomains}</dd>
          <dt>At a limit</dt>
          <dd>
            A new deployment is refused, with the reason, once your plan's deployments are all in use (a stopped deployment keeps its slot until you delete it). Memory, CPU and disk
            above your plan are lowered to its limits. Nothing that already runs is stopped, and moving to a smaller plan never deletes anything.</dd>
          <dt>Capacity</dt>
          <dd>
            Every deployment's memory, CPU and disk are reserved for it, never oversubscribed. Plans open as platform capacity is added; while the platform is full, a new deployment
            or a start is refused with a clear message instead of slowing everyone down.
          </dd>
          <dt>Payment</dt>
          <dd>
            {paymentsAvailable
              ? "Paid plans are billed monthly in Moroccan dirhams. You can cancel at any time; a downgrade takes effect at the end of the period you paid for."
              : "Online payment is coming soon. Until then, paid plans are activated by the AWID team on request; no payment details are collected here."}
          </dd>
        </dl>
      </div>
    </div>
  );
}
