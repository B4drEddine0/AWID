import { useEffect, useState, type ReactNode } from "react";
import { Link, NavLink, Outlet, useLocation } from "react-router-dom";
import { useAuth } from "../auth";
import { Icon, type IconName } from "../components/Icon";
import { Card, Empty, ThemeToggle } from "../components/ui";
import { applyPageMeta } from "../seo";

const links: { to: string; label: string; icon: IconName; end?: boolean }[] = [
  { to: "/admin", label: "Overview", icon: "overview", end: true },
  { to: "/admin/users", label: "Users", icon: "account" },
  { to: "/admin/deployments", label: "Deployments", icon: "deploy" },
  { to: "/admin/domains", label: "Custom domains", icon: "globe" },
  { to: "/admin/logs", label: "Logs and audit", icon: "book" },
  { to: "/admin/settings", label: "Platform settings", icon: "shield" },
];

/**
 * The administration area: a separate experience from the user dashboard, with its own navigation. Showing it is NOT the protection: every /api/admin request is authorized on the
 * server (administrators listed in the Gateway's configuration only), so a non-administrator who opens these pages sees nothing but this notice and empty answers.
 */
export function AdminLayout() {
  const { user } = useAuth();
  const { pathname } = useLocation();
  const [menuOpen, setMenuOpen] = useState(false);

  useEffect(() => {
    applyPageMeta({ title: "Administration · AWID", index: false });
    setMenuOpen(false);
  }, [pathname]);

  if (!user?.isAdmin) {
    return (
      <main id="main" className="content centered">
        <Card><Empty title="Not available">This area is for AWID administrators. <Link to="/dashboard">Back to your dashboard</Link>.</Empty></Card>
      </main>
    );
  }

  return (
    <div className="shell admin-shell">
      <a className="skip-link" href="#main">Skip to content</a>
      <aside className={menuOpen ? "sidebar is-open" : "sidebar"}>
        <div className="sidebar-top">
          <Link to="/admin" className="brand">AWID</Link>
          <button type="button" className="menu-button" aria-expanded={menuOpen} aria-controls="admin-menu" onClick={() => setMenuOpen((o) => !o)}>
            <Icon name={menuOpen ? "close" : "menu"} />
            <span>{menuOpen ? "Close" : "Menu"}</span>
          </button>
        </div>
        <div id="admin-menu" className="sidebar-menu">
          <nav aria-label="Administration">
            <ul>
              {links.map((link) => (
                <li key={link.to}>
                  <NavLink to={link.to} end={link.end} className={({ isActive }) => (isActive ? "nav-link active" : "nav-link")}>
                    <Icon name={link.icon} />
                    {link.label}
                  </NavLink>
                </li>
              ))}
            </ul>
          </nav>
          <div className="sidebar-footer">
            <span className="sidebar-account">
              <span className="small">Administrator</span>
              <span className="sidebar-email" title={user.email}>{user.email}</span>
            </span>
            <div className="row">
              <Link className="button button-small" to="/dashboard"><Icon name="arrowRight" />Your dashboard</Link>
              <ThemeToggle />
            </div>
          </div>
        </div>
      </aside>
      <main id="main" className="content" tabIndex={-1}>
        <Outlet />
      </main>
    </div>
  );
}

/**
 * A sensitive administrative action, confirmed with a REASON (recorded in the audit trail) and, for a permanent delete, the target's name typed exactly. Nothing is sent before
 * the confirmation.
 */
export function ReasonAction({ label, danger = false, description, typeToConfirm, option, onConfirm }: {
  label: string;
  danger?: boolean;
  description: ReactNode;
  /** The exact text (e.g. the deployment's name) the administrator must type to confirm. */
  typeToConfirm?: string;
  /** An optional checkbox (e.g. "also stop the account's deployments"). */
  option?: { label: string; defaultValue: boolean };
  onConfirm: (reason: string, option: boolean, typed: string) => Promise<void>;
}) {
  const [open, setOpen] = useState(false);
  const [reason, setReason] = useState("");
  const [typed, setTyped] = useState("");
  const [checked, setChecked] = useState(option?.defaultValue ?? false);
  const [busy, setBusy] = useState(false);
  const ready = reason.trim().length > 0 && (!typeToConfirm || typed === typeToConfirm);

  if (!open) {
    return <button type="button" className={`button button-small${danger ? " button-danger" : ""}`} onClick={() => setOpen(true)}>{label}</button>;
  }
  return (
    <div className="admin-dialog" role="group" aria-label={label} onKeyDown={(e) => { if (e.key === "Escape") setOpen(false); }}>
      <div className="small">{description}</div>
      <label className="small">Reason (recorded in the audit trail)
        <textarea rows={2} maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} autoFocus />
      </label>
      {typeToConfirm && (
        <label className="small">Type <code>{typeToConfirm}</code> to confirm
          <input value={typed} onChange={(e) => setTyped(e.target.value)} autoComplete="off" spellCheck={false} />
        </label>
      )}
      {option && <label className="row small"><input type="checkbox" checked={checked} onChange={(e) => setChecked(e.target.checked)} />{option.label}</label>}
      <div className="row">
        <button
          type="button"
          className={`button button-small ${danger ? "button-danger-solid" : "button-primary"}`}
          disabled={!ready || busy}
          onClick={async () => {
            setBusy(true);
            try {
              await onConfirm(reason.trim(), checked, typed);
              setOpen(false);
              setReason("");
              setTyped("");
            } finally {
              setBusy(false);
            }
          }}
        >
          {busy ? "Working…" : label}
        </button>
        <button type="button" className="button button-small" disabled={busy} onClick={() => setOpen(false)}>Cancel</button>
      </div>
    </div>
  );
}
