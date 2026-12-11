import { Link } from "react-router-dom";
import { useAuth } from "../auth";
import { Icon } from "../components/Icon";
import { CopyButton } from "../components/ui";
import { dashboardPath, docsUrl, installCommand } from "../routes";
import { DeployDemo } from "./deploy/DeployDemo";
import { Experience } from "./experience/Experience";
import { Horizon } from "./Horizon";
import { legalDetails } from "./legal";
import { legalLinks } from "./LegalLinks";
import { PricingTable } from "./Pricing";
import { Steps } from "./Steps";
import "../styles/landing.css";
import "../styles/pricing.css";

// The landing page presents one platform with two capabilities: AWID Tunnel (the app on your machine,
// public) and AWID Deploy (the app running on AWID). Each has a live, simulated demo, and both share one
// CLI, one account and one dashboard. Its own art direction (landing.css), separate from the dashboard and
// docs. Every statement and command here describes current CLI, gateway and Deploy behaviour (a test checks
// the commands against the CLI's own usage text); update it together with the product, never ahead of it.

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
          <a href="#tunnel" className="nx-nav-product">Tunnel</a>
          <a href="#deploy" className="nx-nav-product">Deploy</a>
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
        <Experience
          kicker={<><a href="#tunnel">AWID Tunnel</a><a href="#deploy" className="xp-kicker-deploy">AWID Deploy</a></>}
          title={<><span>Share it from localhost.</span>{" "}<span className="xp-title-accent">Run it on AWID.</span></>}
          lede={<>One CLI, one account, one dashboard. <strong>Tunnel</strong> gives the app on your machine a public HTTPS address; <strong>Deploy</strong> runs it on AWID as a container with its own address. Try the tunnel right here: type on the laptop, then open the address from the visitor&apos;s phone.</>}
          actions={<>
            <a href="#steps" className="nx-button nx-button-primary">Install in one line<Icon name="arrowRight" /></a>
            <a href="#deploy" className="nx-button nx-button-ghost">See Deploy in action</a>
            <Link to={docsUrl} className="nx-button nx-button-ghost"><Icon name="book" />Docs</Link>
          </>}
        />

        <section className="pf" id="platform" aria-labelledby="platform-title">
          <div className="nx-wrap">
            <header className="pf-head">
              <p className="nx-kicker">One platform, two ways to ship</p>
              <h2 id="platform-title" className="pf-title">Expose it while you build. <span>Deploy it when it&apos;s ready.</span></h2>
              <p className="pf-lede">The same <code>awid</code> CLI, the same sign-in and the same dashboard cover both: start with a tunnel to the app on your laptop, then run it on AWID without changing tools.</p>
            </header>
            <div className="pf-grid">
              <article className="pf-card" id="tunnel" aria-labelledby="tunnel-title">
                <p className="pf-tag">AWID Tunnel</p>
                <h3 id="tunnel-title">Your local app, at a public HTTPS address</h3>
                <p>The CLI opens an outbound connection to the gateway, so nothing on your machine listens for incoming traffic and no ports are opened.</p>
                <ul className="pf-points">
                  <li>Without an account: a random address on awid.dev for up to 2 hours.</li>
                  <li>Signed in with <code>awid login</code>: no time limit, a subdomain you choose and reserve, usage in the dashboard.</li>
                  <li>In CI: an access token as <code>AWID_TOKEN</code>; revoke it and its tunnels disconnect.</li>
                  <li>See and stop your connected tunnels in the dashboard; <code>awid status</code> checks the gateway and your sign-in.</li>
                </ul>
                <div className="pf-cmds">
                  <Command command="awid http 3000" />
                  <Command command="awid http 3000 --subdomain my-app" />
                </div>
                <p className="pf-links"><a href="#main">Try the tunnel demo ↑</a><Link to="/docs/tunnels">Tunnel docs</Link></p>
              </article>
              <article className="pf-card pf-card-deploy" aria-labelledby="deploy-card-title">
                <p className="pf-tag">AWID Deploy</p>
                <h3 id="deploy-card-title">Your app running on AWID, even when your machine is off</h3>
                <p>A deployment is one container from an image you built, with its own address at <code>https://&lt;name&gt;.awid.tech</code>. AWID checks its health path and restarts it when it stops answering.</p>
                <ul className="pf-points">
                  <li><code>awid deploy init</code> recognises the project and writes <code>awid.toml</code> and a Dockerfile.</li>
                  <li><code>awid deploy push</code> builds, pushes and deploys; later pushes update the same deployment, and a version that fails its health check is rolled back. The image goes to your own space in the platform registry with a short-lived credential: no registry account or <code>docker login</code> needed.</li>
                  <li>Logs, encrypted environment variables, restart, stop and start, from the CLI or the dashboard.</li>
                  <li>Your own domain, such as app.example.com, with automatic HTTPS: 1, 3 or 10 per plan. AWID checks your DNS records, then obtains the certificate.</li>
                </ul>
                <div className="pf-cmds">
                  <Command command="awid deploy init" />
                  <Command command="awid deploy push" />
                </div>
                <p className="pf-note">AWID Deploy is part of the Starter, Pro and Business plans, from $5 a month; the Free plan covers tunnels and the dashboard. Deploy is in early access: paid plans are activated by the AWID team on request, and online payment is coming soon.</p>
                <p className="pf-links"><a href="#deploy">Try the Deploy demo ↓</a><Link to="/docs/deploy">Deploy docs</Link></p>
              </article>
            </div>
            <ul className="pf-shared">
              <li><strong>One CLI</strong><code>awid http …</code> for tunnels, <code>awid deploy …</code> for deployments, installed once.</li>
              <li><strong>One account</strong><code>awid login</code> once; access tokens work for both in CI.</li>
              <li><strong>One dashboard</strong>Tunnels, reserved subdomains, deployments, usage, tokens and billing.</li>
            </ul>
          </div>
        </section>

        <section className="dps" id="deploy" aria-labelledby="deploy-title">
          <div className="nx-wrap">
            <header className="dps-head">
              <p className="nx-kicker">AWID Deploy · live demo</p>
              <h2 id="deploy-title" className="dps-title">From a project folder <span>to a running deployment.</span></h2>
              <p className="dps-lede">A terminal in a Node.js project, and the deployment&apos;s page in the dashboard, side by side. Run <code>awid deploy init</code> and <code>awid deploy push</code>, then check its status, read its logs, set a variable, connect a custom domain, or restart and stop it from either side.</p>
            </header>
            <DeployDemo />
            <p className="dps-foot"><span>The commands and messages are the CLI&apos;s own; the addresses, ids and registry are examples.</span><Link to="/docs/deploy">Read the Deploy guide</Link></p>
          </div>
        </section>

        <Steps />

        <section id="pricing" className="nx-pricing" aria-labelledby="pricing-title">
          <div className="nx-wrap">
            <div className="nx-pricing-head">
              <p className="nx-kicker">AWID Deploy pricing</p>
              <h2 id="pricing-title">Run your apps on AWID, from $5 a month</h2>
              <p>
                Simple monthly plans, charged in US dollars, with an approximate amount in dirhams. Every limit below is enforced by the platform, and every deployment's resources are reserved for it: no surprise bills, and nothing is ever
                stopped or deleted because you reached a limit. During early access, paid plans are activated by the AWID team on request; online payment is coming soon. Tunnels stay free.
              </p>
            </div>
            <PricingTable variant="site" signedIn={Boolean(user)} />
          </div>
        </section>

        <section className="nx-final" aria-labelledby="final-title">
          <Horizon />
          <div className="nx-wrap nx-final-inner">
            <p className="nx-kicker">Tunnels free during the public preview</p>
            <h2 id="final-title" className="nx-final-cmd">
              <span className="nx-final-line"><span className="nx-final-prompt" aria-hidden="true">&gt; </span>awid http 3000</span>
              <span className="nx-final-line"><span className="nx-final-prompt" aria-hidden="true">&gt; </span>awid deploy push</span>
            </h2>
            <p className="nx-final-note">AWID Tunnel is currently available at no charge, and AWID Deploy runs on the paid plans. Usage limits and availability may change as the service evolves.</p>
            <p className="nx-final-label">Tunnels work without an account. Deploy needs an account with a Starter, Pro or Business plan.</p>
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
            <Link to="/docs/tunnels">Tunnel docs</Link>
            <Link to="/docs/deploy">Deploy docs</Link>
            <Link to="/docs/limits">Limits</Link>
            <a href="#pricing">Pricing</a>
            <Link to="/docs/security">Security</Link>
            <a href={legalDetails.repositoryUrl} rel="noopener noreferrer">GitHub</a>
            <Link to={user ? dashboardPath : "/login"}>{user ? "Dashboard" : "Sign in"}</Link>
            {legalLinks.map((link) => <Link key={link.to} to={link.to}>{link.label}</Link>)}
          </nav>
          <p className="nx-footer-note">The demos on this page are simulations: they do not open a tunnel, build, push or deploy anything, or connect to your computer.</p>
        </div>
      </footer>
    </div>
  );
}
