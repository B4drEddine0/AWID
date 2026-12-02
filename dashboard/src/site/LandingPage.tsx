import { Link } from "react-router-dom";
import { useAuth } from "../auth";
import { Icon } from "../components/Icon";
import { CopyButton } from "../components/ui";
import { dashboardPath, docsUrl, installCommand } from "../routes";
import { Experience } from "./experience/Experience";
import { Horizon } from "./Horizon";
import { PricingTable } from "./Pricing";
import { Steps } from "./Steps";
import "../styles/landing.css";
import "../styles/pricing.css";

// The landing page is a presentation, not a brochure: one live demo, then one way to start.
// Its own art direction (landing.css), separate from the dashboard and docs. Every statement here
// describes current CLI and gateway behaviour; update it together with the product, never ahead of it.

function Command({ command, label = "Copy command" }: { command: string; label?: string }) {
  return (
    <div className="nx-command">
      <pre><code><span className="nx-command-prompt" aria-hidden="true">&gt; </span>{command}</code></pre>
      <CopyButton value={command} label={label} className="nx-copy" iconOnly />
    </div>
  );
}

function Header() {
  const { user, loading } = useAuth();
  return (
    <header className="nx-header">
      <div className="nx-wrap nx-header-inner">
        <Link to="/" className="nx-brand">AWID</Link>
        <nav aria-label="Site" className="nx-nav">
          <Link to={docsUrl}>Docs</Link>
          <a href="#pricing">Pricing</a>
          {loading ? null : user ? (
            <Link to={dashboardPath} className="nx-button nx-button-small nx-button-primary">Open dashboard<Icon name="arrowRight" /></Link>
          ) : (
            <>
              <Link to="/login">Sign in</Link>
              <Link to="/register" className="nx-button nx-button-small nx-button-primary">Create account</Link>
            </>
          )}
        </nav>
      </div>
    </header>
  );
}

export function LandingPage() {
  const { user } = useAuth();

  return (
    <div className="nx">
      <a className="skip-link" href="#main">Skip to content</a>
      <Header />
      <main id="main">
        <Experience actions={<>
          <a href="#steps" className="nx-button nx-button-primary">Install in one line<Icon name="arrowRight" /></a>
          <Link to={docsUrl} className="nx-button nx-button-ghost"><Icon name="book" />Read the docs</Link>
        </>} />
        <Steps />

        <section id="pricing" className="nx-pricing" aria-labelledby="pricing-title">
          <div className="nx-wrap">
            <div className="nx-pricing-head">
              <p className="nx-kicker">AWID Deploy pricing</p>
              <h2 id="pricing-title">Run your apps on AWID, from $5 a month</h2>
              <p>
                Simple monthly plans, charged in US dollars, with an approximate amount in dirhams. Every limit below is enforced by the platform, and every deployment's resources are reserved for it: no surprise bills, and nothing is ever
                stopped or deleted because you reached a limit. Paid plans open as capacity is added. Tunnels stay free.
              </p>
            </div>
            <PricingTable variant="site" signedIn={Boolean(user)} />
          </div>
        </section>

        <section className="nx-final" aria-labelledby="final-title">
          <Horizon />
          <div className="nx-wrap nx-final-inner">
            <p className="nx-kicker">Free during the public preview</p>
            <h2 id="final-title" className="nx-final-cmd"><span aria-hidden="true">&gt; </span>awid http 3000</h2>
            <p className="nx-final-note">AWID is currently available at no charge. Usage limits and availability may change as the service evolves.</p>
            <div className="nx-final-install">
              <p className="nx-final-label">Install on Windows (PowerShell). macOS and Linux: <Link to="/docs/installation#macos-linux">see the installation docs</Link>.</p>
              <Command command={installCommand} label="Copy install command" />
            </div>
            <div className="nx-actions">
              {user
                ? <Link to={dashboardPath} className="nx-button nx-button-primary nx-button-large">Open your dashboard<Icon name="arrowRight" /></Link>
                : <Link to="/register" className="nx-button nx-button-primary nx-button-large">Create a free account<Icon name="arrowRight" /></Link>}
              <Link to={docsUrl} className="nx-button nx-button-ghost nx-button-large"><Icon name="book" />Read the docs</Link>
            </div>
          </div>
        </section>
      </main>

      <footer className="nx-footer">
        <div className="nx-wrap nx-footer-inner">
          <span className="nx-brand">AWID</span>
          <nav aria-label="Footer" className="nx-footer-links">
            <Link to={docsUrl}>Documentation</Link>
            <Link to="/docs/limits">Limits</Link>
            <a href="#pricing">Pricing</a>
            <Link to="/docs/security">Security</Link>
            <Link to={user ? dashboardPath : "/login"}>{user ? "Dashboard" : "Sign in"}</Link>
          </nav>
          <p className="nx-footer-note">The demo on this page is a simulation; it does not open a tunnel or connect to your computer.</p>
        </div>
      </footer>
    </div>
  );
}
