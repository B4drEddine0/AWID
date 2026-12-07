import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { api, type MadDisplay, type Plan } from "../api";
import { approximateMad, cpuCoresText, priceText } from "../deploy";
import { formatDate } from "../format";
import bundled from "../plans.json";
import { taxNotice } from "./legal";

/** The plans as the platform enforces them. The bundled copy is kept identical to the server's catalog by a test; the server adds whether each plan is offered right now. */
export const bundledPlans: Plan[] = bundled.plans as Plan[];

/** Until the server says otherwise, a paid plan is not offered: it is turned on only once the platform has the capacity for it (the server's default too). */
const offline: Plan[] = bundledPlans.map((p) => ({ ...p, available: !p.paid }));

interface Catalog { plans: Plan[]; paymentsAvailable: boolean; display: MadDisplay | null }

function useCatalog(): Catalog {
  const [catalog, setCatalog] = useState<Catalog>({ plans: offline, paymentsAvailable: false, display: null });
  useEffect(() => {
    let alive = true;
    api.plans()
      .then((live) => {
        if (!alive) return;
        // The words and numbers come from the bundled copy (identical); availability comes from the server.
        const available = new Map(live.plans.map((p) => [p.id, p.available !== false]));
        // The dirham conversion is the server's (it reads the rate); without it, only the charged dollar price is shown.
        const display = live.display && live.display.perUsd > 0 ? live.display : null;
        setCatalog({ plans: bundledPlans.map((p) => ({ ...p, available: available.get(p.id) ?? !p.paid })), paymentsAvailable: live.paymentsAvailable, display });
      })
      .catch(() => { /* the bundled catalog is shown as it is */ });
    return () => { alive = false; };
  }, []);
  return catalog;
}

/** The dirham symbol, isolated so that the right-to-left script does not reorder the text around it. */
function MadSymbol({ display }: { display: MadDisplay }) {
  return <bdi dir="rtl" lang="ar">{display.symbol}</bdi>;
}

/** Where the approximate dirham amounts come from: the published rate (with the credit its source asks for) or the configured fixed approximation. */
function MadNote({ display }: { display: MadDisplay }) {
  const rate = display.perUsd.toFixed(2);
  return (
    <>
      Amounts in Moroccan dirhams (MAD, <MadSymbol display={display} />) are approximate and for information only; you are never charged in dirhams.{" "}
      {display.live ? (
        <>
          They use 1 USD ≈ {rate} MAD, the rate published on {formatDate(display.asOf)} (
          {display.sourceUrl ? <a href={display.sourceUrl} target="_blank" rel="noopener noreferrer">Rates By Exchange Rate API</a> : display.source}), updated daily.
        </>
      ) : (
        <>They use a fixed approximate rate of 1 USD ≈ {rate} MAD, not a live exchange rate.</>
      )}{" "}
      Your bank's rate and fees may differ.
    </>
  );
}

function memoryText(mb: number): string {
  return mb >= 1024 ? `${mb / 1024} GB` : `${mb} MB`;
}

/**
 * The AWID Deploy pricing: four plans charged in US dollars, with an APPROXIMATE dirham amount for orientation (never charged), each with the limits the platform ENFORCES and the
 * policies it does not meter. Used on the public landing page (dark art direction, "nx" classes) and in the dashboard's billing page.
 */
export function PricingTable({ variant = "site", currentPlan, onChoose, signedIn }: {
  variant?: "site" | "dashboard";
  currentPlan?: string | null;
  /** The dashboard's choice handler; on the site, the buttons lead to registration instead. */
  onChoose?: (plan: Plan) => void;
  signedIn?: boolean;
}) {
  const { plans, paymentsAvailable, display } = useCatalog();
  const site = variant === "site";

  return (
    <div className={site ? "pricing pricing-site" : "pricing pricing-dashboard"}>
      <div className="pricing-grid" role="list">
        {plans.map((plan) => {
          const price = plan.prices.USD ?? 0;
          const current = currentPlan === plan.id;
          const featured = plan.id === "pro";
          return (
            <article key={plan.id} role="listitem" className={`pricing-card${featured ? " pricing-featured" : ""}${current ? " pricing-current" : ""}`} aria-labelledby={`plan-${plan.id}`}>
              {featured && <span className="pricing-tag">Most popular</span>}
              <h3 id={`plan-${plan.id}`}>{plan.name}</h3>
              <p className="pricing-audience">{plan.audience}</p>
              <p className="pricing-price"><span className="pricing-amount">{priceText(price)}</span>{plan.paid && <span className="pricing-period"> / month</span>}</p>
              {display && price > 0 && (
                <p className="pricing-approx">≈ {approximateMad(price, display.perUsd)} <MadSymbol display={display} /> (MAD) a month, approximate</p>
              )}
              {plan.paid ? (
                <ul className="pricing-features">
                  <li><strong>{plan.limits.maxActiveDeployments}</strong> running {plan.limits.maxActiveDeployments === 1 ? "deployment" : "deployments"}</li>
                  <li><strong>{plan.limits.maxSavedProjects}</strong> saved {plan.limits.maxSavedProjects === 1 ? "project" : "projects"} (running or stopped)</li>
                  <li>Up to <strong>{memoryText(plan.limits.maxMemoryMb)}</strong> memory and <strong>{cpuCoresText(plan.limits.maxCpuCores)}</strong> per deployment</li>
                  <li>Up to <strong>{memoryText(plan.limits.maxDiskMb)}</strong> disk per deployment</li>
                  <li>HTTPS address on awid.tech, stop and start any time</li>
                  <li><strong>{plan.limits.maxCustomDomains}</strong> custom {plan.limits.maxCustomDomains === 1 ? "domain" : "domains"}, once the platform switches custom domains on</li>
                  <li>Tunnels included</li>
                  <li>{plan.support}</li>
                </ul>
              ) : (
                <ul className="pricing-features">
                  <li>AWID Tunnel: temporary addresses, and reserved subdomains once signed in</li>
                  <li>The dashboard, access tokens for CI and usage</li>
                  <li><strong>No AWID Deploy</strong>: running apps on AWID needs Starter, Pro or Business</li>
                  <li>{plan.support}</li>
                </ul>
              )}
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
          <dt>AWID Deploy</dt><dd>Running apps on AWID needs an active Starter, Pro or Business plan. The Free plan is for tunnels and the dashboard.</dd>
          <dt>Logs</dt><dd>{bundledPlans[1].logs}</dd>
          <dt>Traffic</dt><dd>{bundledPlans[1].traffic} Tunnels on the Free plan are fair use too; abusive traffic is suspended.</dd>
          <dt>Builds</dt><dd>{bundledPlans[1].builds}</dd>
          <dt>Custom domains</dt><dd>Your own domain names, such as app.example.com or example.com, with automatic HTTPS, besides each deployment&apos;s awid.tech address: 1 on Starter, 3 on Pro, 10 on Business. They are built into AWID Deploy and are switched on for the platform separately; until then every deployment is served at its awid.tech address. <Link to="/docs/custom-domains">How they work</Link></dd>
          <dt>At a limit</dt>
          <dd>
            Two counts are enforced. Running deployments: a new deployment or a start is refused, with the reason, once that many run; stop one to make room. Saved projects:
            every deployment you keep, running or stopped, counts; a new deployment is refused once that many are kept, and a stopped one keeps its slot until you delete it.
            Memory, CPU and disk above your plan are lowered to its limits. Nothing that already runs is stopped, and moving to a smaller paid plan never stops or deletes anything:
            the new limits apply to new deployments and starts.</dd>
          <dt>Without a paid plan</dt>
          <dd>
            When a plan ends, is canceled, or its renewal payment fails, nothing can be created, started, updated or restarted. Running deployments keep running for 72 hours,
            then are stopped, never deleted: their settings, variables and address are kept, and you start them again once a paid plan is active.
          </dd>
          <dt>Capacity</dt>
          <dd>
            A plan's numbers are per-deployment ceilings, not reserved hardware. The platform admits a deployment only while every running deployment's memory and disk limits
            fit the servers (they are never oversubscribed) and their CPU ceilings stay within the share kept for customers. While the platform is full, a new deployment or a
            start is refused with a clear message instead of slowing everyone down; nothing that already runs is touched.
          </dd>
          <dt>Currency</dt>
          <dd>Plans are charged in US dollars (USD).{display && <> <MadNote display={display} /></>}</dd>
          <dt>Taxes</dt>
          <dd>{taxNotice}</dd>
          <dt>Payment</dt>
          <dd>
            {paymentsAvailable
              ? "Paid plans are billed monthly in US dollars. You can cancel at any time; a downgrade takes effect at the end of the period you paid for."
              : "Online payment is coming soon. Until then, paid plans are activated by the AWID team on request; no payment details are collected here."}
          </dd>
        </dl>
      </div>
    </div>
  );
}
