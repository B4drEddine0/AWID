import type { ReactNode } from "react";
import { Link, NavLink } from "react-router-dom";
import { useAuth } from "../auth";
import { Icon } from "../components/Icon";
import { ThemeToggle } from "../components/ui";
import { dashboardPath, docsUrl } from "../routes";
import { legalDetails } from "./legal";
import { legalLinks } from "./LegalLinks";
import "../styles/site.css";

/** Header and footer for the public pages. Signed-in visitors get a link straight to their dashboard. */
export function PublicLayout({ children }: { children: ReactNode }) {
  const { user, loading } = useAuth();

  return (
    <div className="site">
      <a className="skip-link" href="#main">Skip to content</a>
      <header className="site-header">
        <div className="site-header-inner">
          <Link to="/" className="brand">AWID</Link>
          <nav aria-label="Site" className="site-nav">
            <NavLink to={docsUrl} className={({ isActive }) => (isActive ? "is-current" : undefined)}>Docs</NavLink>
            <Link to="/#pricing">Pricing</Link>
            {loading ? null : user ? (
              <Link to={dashboardPath} className="button button-small site-cta">Open dashboard<Icon name="arrowRight" /></Link>
            ) : (
              <>
                <Link to="/login">Sign in</Link>
                <Link to="/register" className="button button-small site-cta">Create account</Link>
              </>
            )}
          </nav>
        </div>
      </header>
      <main id="main">{children}</main>
      <footer className="site-footer">
        <div className="site-footer-inner">
          <span className="brand">AWID</span>
          <nav aria-label="Footer" className="site-footer-links">
            <Link to={docsUrl}>Documentation</Link>
            <a href={legalDetails.repositoryUrl} rel="noopener noreferrer">GitHub</a>
            <Link to={user ? dashboardPath : "/login"}>{user ? "Dashboard" : "Sign in"}</Link>
            {legalLinks.map((link) => <Link key={link.to} to={link.to}>{link.label}</Link>)}
          </nav>
          <ThemeToggle />
        </div>
      </footer>
    </div>
  );
}
