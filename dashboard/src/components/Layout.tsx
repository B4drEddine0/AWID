import { useEffect, useRef, useState } from "react";
import { Link, NavLink, Outlet, useLocation, useNavigate } from "react-router-dom";
import { useAuth } from "../auth";
import { api } from "../api";
import { Icon, type IconName } from "./Icon";
import { LegalLinks } from "../site/LegalLinks";
import { Notifications } from "./Notifications";
import { ThemeToggle } from "./ui";
import { applyPageMeta } from "../seo";

const links: { to: string; label: string; icon: IconName; end?: boolean }[] = [
  { to: "/dashboard", label: "Overview", icon: "overview", end: true },
  { to: "/dashboard/tunnels", label: "Tunnels", icon: "tunnel" },
  { to: "/dashboard/projects", label: "Projects", icon: "project" },
  { to: "/dashboard/deploy", label: "Deploy", icon: "deploy" },
  { to: "/dashboard/tokens", label: "Access tokens", icon: "key" },
  { to: "/dashboard/usage", label: "Usage", icon: "usage" },
  { to: "/dashboard/billing", label: "Plans and billing", icon: "shield" },
  { to: "/dashboard/account", label: "Account", icon: "account" },
];

function VerificationBanner() {
  const [status, setStatus] = useState<"idle" | "sending" | "sent" | "error">("idle");

  async function resend() {
    setStatus("sending");
    try {
      await api.requestEmailVerification();
      setStatus("sent");
    } catch {
      setStatus("error");
    }
  }

  return (
    <div className="banner banner-warning" role="status" aria-label="Email verification required">
      <span className="banner-body">
        <Icon name="info" />
        <span>
          Verify your email to unlock all features (access tokens, subdomain reservations).{" "}
          {status === "sent" ? (
            <span>Verification email sent — check your inbox.</span>
          ) : (
            <button className="link-button" onClick={resend} disabled={status === "sending"}>
              {status === "sending" ? "Sending…" : status === "error" ? "Failed — try again" : "Resend verification email"}
            </button>
          )}
        </span>
      </span>
    </div>
  );
}

/** The browser tab title for a dashboard path. */
export function pageTitle(pathname: string): string {
  if (pathname === "/activate") return "Authorize the CLI · AWID";
  if (pathname.startsWith("/dashboard/deploy/")) return "Deployment · AWID";
  if (pathname === "/dashboard/billing") return "Plans and billing · AWID";
  const link = links.find((l) => l.to === pathname);
  return link ? `${link.label} · AWID` : "AWID";
}

export function Layout() {
  const { user, signOut } = useAuth();
  const navigate = useNavigate();
  const { pathname } = useLocation();
  const [menuOpen, setMenuOpen] = useState(false);
  const menuButton = useRef<HTMLButtonElement>(null);
  const main = useRef<HTMLElement>(null);
  const firstRender = useRef(true);

  // On every client-side navigation: set the tab title, close the phone menu, and move focus to the
  // new page's heading so keyboard and screen-reader users start at the content they asked for.
  useEffect(() => {
    applyPageMeta({ title: pageTitle(pathname), index: false });   // the dashboard is private
    setMenuOpen(false);
    if (firstRender.current) {
      firstRender.current = false;
      return;
    }
    const frame = requestAnimationFrame(() => {
      const heading = main.current?.querySelector<HTMLElement>("h1");
      if (heading) {
        heading.tabIndex = -1;
        heading.focus({ preventScroll: false });
      }
    });
    return () => cancelAnimationFrame(frame);
  }, [pathname]);

  useEffect(() => {
    if (!menuOpen) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        setMenuOpen(false);
        menuButton.current?.focus();
      }
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [menuOpen]);

  return (
    <div className="shell">
      <a className="skip-link" href="#main">Skip to content</a>
      <aside className={menuOpen ? "sidebar is-open" : "sidebar"}>
        <div className="sidebar-top">
          <Link to="/" className="brand">AWID</Link>
          <button
            ref={menuButton}
            type="button"
            className="menu-button"
            aria-expanded={menuOpen}
            aria-controls="dashboard-menu"
            onClick={() => setMenuOpen((open) => !open)}
          >
            <Icon name={menuOpen ? "close" : "menu"} />
            <span>{menuOpen ? "Close" : "Menu"}</span>
          </button>
        </div>
        <div id="dashboard-menu" className="sidebar-menu">
          <nav aria-label="Dashboard">
            <ul>
              {links.map((link) => (
                <li key={link.to}>
                  <NavLink to={link.to} end={link.end} className={({ isActive }) => (isActive ? "nav-link active" : "nav-link")}>
                    <Icon name={link.icon} />
                    {link.label}
                  </NavLink>
                </li>
              ))}
              {user?.isAdmin && (
                <li>
                  <NavLink to="/admin" className="nav-link">
                    <Icon name="shield" />
                    Administration
                  </NavLink>
                </li>
              )}
            </ul>
          </nav>
          <div className="sidebar-footer">
            <Notifications />
            <span className="sidebar-account">
              <span className="small">Signed in as</span>
              <span className="sidebar-email" title={user?.email}>{user?.email}</span>
            </span>
            <div className="row">
              <button
                type="button"
                className="button button-small"
                onClick={async () => {
                  await signOut();
                  navigate("/login");
                }}
              >
                <Icon name="signOut" />
                Sign out
              </button>
              <ThemeToggle />
            </div>
            <LegalLinks className="sidebar-legal" />
          </div>
        </div>
      </aside>
      <main id="main" ref={main} className="content" tabIndex={-1}>
        {user && !user.emailVerifiedAt && <VerificationBanner />}
        {user?.announcement && (
          <div className="banner banner-warning announcement" role="status" aria-label="Announcement">
            <span className="banner-body"><Icon name="info" /><span>{user.announcement}</span></span>
          </div>
        )}
        <Outlet />
      </main>
    </div>
  );
}
