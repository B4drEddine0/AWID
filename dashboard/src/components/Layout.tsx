import { NavLink, Outlet, useNavigate } from "react-router-dom";
import { useAuth } from "../auth";
import { Icon, type IconName } from "./Icon";
import { ThemeToggle } from "./ui";

const links: { to: string; label: string; icon: IconName; end?: boolean }[] = [
  { to: "/", label: "Overview", icon: "overview", end: true },
  { to: "/tunnels", label: "Tunnels", icon: "tunnel" },
  { to: "/projects", label: "Projects", icon: "project" },
  { to: "/tokens", label: "Access tokens", icon: "key" },
  { to: "/usage", label: "Usage", icon: "usage" },
  { to: "/account", label: "Account", icon: "account" },
];

export function Layout() {
  const { user, signOut } = useAuth();
  const navigate = useNavigate();

  return (
    <div className="shell">
      <a className="skip-link" href="#main">Skip to content</a>
      <aside className="sidebar">
        <span className="brand"><Icon name="mark" />AWID</span>
        <nav aria-label="Main">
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
          <span className="small" title={user?.email}>{user?.email}</span>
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
        </div>
      </aside>
      <main id="main" className="content">
        <Outlet />
      </main>
    </div>
  );
}
