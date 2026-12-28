import { useEffect } from "react";
import { Link, useLocation } from "react-router-dom";
import { useAuth } from "../auth";
import { Icon } from "../components/Icon";
import { CopyButton } from "../components/ui";
import { dashboardPath, docsUrl, installCommand } from "../routes";
import { HeroVideo } from "./HeroVideo";
import { Horizon } from "./Horizon";
import { legalDetails } from "./legal";
import { legalLinks } from "./LegalLinks";
import { PricingTable } from "./Pricing";
import { ProductDemos } from "./ProductDemos";
import { Steps } from "./Steps";
import { usePageMeta } from "../seo";
import "../styles/landing.css";
import "../styles/pricing.css";

// The landing page presents one platform with two capabilities: AWID Tunnel (the app on your machine, public) and AWID Deploy
// (the app running on AWID). The hero says it and shows it in a three-minute film (HeroVideo); the next section lets visitors try both, as
// live simulated demos behind two tabs; then the five commands, the plans, and the public-preview terms. Everything else is in the footer and the docs. Its own art direction (landing.css), separate
// from the dashboard and docs. Every statement and command here describes current CLI, gateway and Deploy behaviour (a test
// checks the commands against the CLI's own usage text); update it together with the product, never ahead of it.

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
              <a href="#get-started" className="nx-button nx-button-small nx-button-primary">Get started</a>
            </>
          )}
        </nav>
      </div>
    </header>
  );
}

interface FooterLink { label: string; to?: string; href?: string }

function Footer() {
  const { user } = useAuth();
  const groups: { title: string; links: FooterLink[] }[] = [
    { title: "Product", links: [
      { label: "AWID Tunnel", href: "#tunnel" },
      { label: "AWID Deploy", href: "#deploy" },
      { label: "Pricing", href: "#pricing" },
      { label: "Dashboard", to: user ? dashboardPath : "/login" },
    ] },
    { title: "Resources", links: [
      { label: "Documentation", to: docsUrl },
      { label: "Installation", to: "/docs/installation" },
      { label: "Tunnel docs", to: "/docs/tunnels" },
      { label: "Deploy docs", to: "/docs/deploy" },
      { label: "Custom domains", to: "/docs/custom-domains" },
      { label: "Limits", to: "/docs/limits" },
      { label: "Troubleshooting", to: "/docs/troubleshooting" },
    ] },
    { title: "Account", links: user
      ? [{ label: "Account settings", to: `${dashboardPath}/account` }, { label: "Plans and billing", to: "/docs/deploy-plans" }]
      : [{ label: "Sign in", to: "/login" }, { label: "Create an account", to: "/register" }, { label: "Plans and billing", to: "/docs/deploy-plans" }] },
    { title: "Project", links: [
      { label: "GitHub", href: legalDetails.repositoryUrl },
      { label: "Report an issue", href: legalDetails.issuesUrl },
      { label: "Contributing", href: `${legalDetails.repositoryUrl}/blob/main/CONTRIBUTING.md` },
      { label: "Security", to: "/docs/security" },
    ] },
    { title: "Legal", links: legalLinks.map((l) => ({ label: l.label, to: l.to })) },
  ];
  return (
    <footer className="nx-footer">
      <div className="nx-wrap">
        <div className="nx-footer-top">
          <div className="nx-footer-id">
            <Link to="/" className="nx-brand">AWID</Link>
            <p>Public HTTPS addresses for the apps on your machine, and a place to run them. One CLI, one account, one dashboard.</p>
          </div>
          <nav aria-label="Footer" className="nx-footer-nav">
            {groups.map((g) => (
              <div key={g.title} className="nx-footer-group">
                <h2>{g.title}</h2>
                <ul>
                  {g.links.map((l) => (
                    <li key={l.label}>
                      {l.to ? <Link to={l.to}>{l.label}</Link>
                        : l.href?.startsWith("#") ? <a href={l.href}>{l.label}</a>
                          : <a href={l.href} rel="noopener noreferrer">{l.label}<Icon name="external" className="nx-ext" /></a>}
                    </li>
                  ))}
                </ul>
              </div>
            ))}
          </nav>
        </div>
        <div className="nx-footer-base">
          <p>© 2026 {legalDetails.ownerDisplayName}. The code is open source under the {legalDetails.codeLicence}.</p>
          <p>The demos on this page are simulations: they do not open a tunnel, build, push or deploy anything, or connect to your computer.</p>
        </div>
      </div>
    </footer>
  );
}

/**
 * Arriving with a section in the address (/#pricing from the docs or legal pages, a shared link, a reload) scrolls to it once the page is
 * rendered: the browser's own jump happens before this single-page app has drawn the section. Same-page links (#pricing in the header)
 * are ordinary anchors and need nothing; the sticky header's height is kept clear by scroll-padding-top (landing.css).
 */
function useScrollToHash() {
  const { hash } = useLocation();
  useEffect(() => {
    const id = decodeURIComponent(hash.slice(1));
    if (!id) return;
    const frame = requestAnimationFrame(() => document.getElementById(id)?.scrollIntoView?.({ block: "start" }));
    return () => cancelAnimationFrame(frame);
  }, [hash]);
}

export function LandingPage() {
  const { user } = useAuth();
  usePageMeta({ title: "AWID · Share localhost on HTTPS, or run your app on AWID", path: "/" });
  useScrollToHash();

  return (
    <div className="nx">
      <a className="skip-link" href="#main">Skip to content</a>
      <Header />
      <main id="main">
        <section className="hero" aria-labelledby="hero-title">
          <div className="nx-wrap hero-grid">
            <div className="hero-copy">
              <h1 id="hero-title" className="hero-title"><span>Share it from localhost.</span>{" "}<span className="hero-title-accent">Run it on AWID.</span></h1>
              <p className="hero-lede">One CLI for both. <strong>Tunnel</strong> gives the app on your machine a public HTTPS address in one command. <strong>Deploy</strong> runs it on AWID as a container with its own address, even when your machine is off.</p>
              <div className="hero-actions">
                <a href="#get-started" className="nx-button nx-button-primary nx-button-large">Get started<Icon name="arrowRight" /></a>
                <a href="#demo" className="nx-button nx-button-ghost nx-button-large">Explore the demos</a>
                <Link to={docsUrl} className="hero-docs"><Icon name="book" />Documentation</Link>
              </div>
              <p className="hero-note">Tunnels are free during the public preview. The CLI runs on Windows, macOS and Linux.</p>
            </div>
            <HeroVideo />
          </div>
        </section>

        <section id="demo" className="demo" aria-label="Try AWID in your browser">
          <div className="nx-wrap demo-stage">
            <ProductDemos />
          </div>
        </section>

        <Steps />

        <section id="pricing" className="nx-pricing" aria-labelledby="pricing-title">
          <div className="nx-wrap">
            <div className="nx-pricing-head">
              <h2 id="pricing-title">Run your apps on AWID, from $5 a month</h2>
              <p>
                Simple monthly plans, charged in US dollars, with an approximate amount in dirhams. Every limit below is enforced by the platform, and every deployment's resources are reserved for it: no surprise bills, and nothing is ever
                stopped or deleted because you reached a limit. Paid plans renew monthly and can be cancelled at any time; payments are processed by Paddle. Tunnels stay free.
              </p>
            </div>
            <PricingTable variant="site" signedIn={Boolean(user)} />
          </div>
        </section>

        <section className="nx-final" aria-labelledby="final-title">
          <Horizon />
          <div className="nx-wrap nx-final-inner">
            <h2 id="final-title" className="nx-final-title">Tunnels free during the public preview</h2>
            <p className="nx-final-cmd" aria-hidden="true">
              <span className="nx-final-line"><span className="nx-final-prompt">&gt; </span>awid http 3000</span>
              <span className="nx-final-line"><span className="nx-final-prompt">&gt; </span>awid deploy push</span>
            </p>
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
      <Footer />
    </div>
  );
}
