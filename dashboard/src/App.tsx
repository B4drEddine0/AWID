import { lazy, Suspense, type ReactNode } from "react";
import { Navigate, Route, Routes, useLocation } from "react-router-dom";
import { useAuth } from "./auth";
import { Layout } from "./components/Layout";
import { Loading } from "./components/ui";
import { LoginPage, RegisterPage } from "./pages/AuthPages";
import { ForgotPasswordPage, ResetPasswordPage, VerifyEmailPage } from "./pages/PasswordResetPages";
import { dashboardPath, legacyDashboardPaths } from "./routes";

// The landing page and the dashboard are separate chunks: visitors to one do not download the other.
const DocsPage = lazy(() => import("./docs/DocsPage").then((m) => ({ default: m.DocsPage })));
const LandingPage = lazy(() => import("./site/LandingPage").then((m) => ({ default: m.LandingPage })));
const OverviewPage = lazy(() => import("./pages/OverviewPage").then((m) => ({ default: m.OverviewPage })));
const TunnelsPage = lazy(() => import("./pages/TunnelsPage").then((m) => ({ default: m.TunnelsPage })));
const ProjectsPage = lazy(() => import("./pages/ProjectsPage").then((m) => ({ default: m.ProjectsPage })));
const DeployPage = lazy(() => import("./pages/DeployPage").then((m) => ({ default: m.DeployPage })));
const DeploymentPage = lazy(() => import("./pages/DeploymentPage").then((m) => ({ default: m.DeploymentPage })));
const TokensPage = lazy(() => import("./pages/TokensPage").then((m) => ({ default: m.TokensPage })));
const UsagePage = lazy(() => import("./pages/UsagePage").then((m) => ({ default: m.UsagePage })));
const AccountPage = lazy(() => import("./pages/AccountPage").then((m) => ({ default: m.AccountPage })));
const ActivatePage = lazy(() => import("./pages/ActivatePage").then((m) => ({ default: m.ActivatePage })));

const pageFallback = <div className="centered"><Loading /></div>;

function RequireAuth({ children }: { children: ReactNode }) {
  const { user, loading } = useAuth();
  const location = useLocation();
  if (loading) return pageFallback;
  if (!user) return <Navigate to={`/login?next=${encodeURIComponent(location.pathname + location.search)}`} replace />;
  return <>{children}</>;
}

/** Sends a pre-/dashboard bookmark (for example /tokens) to its new address, keeping query and hash. */
function LegacyRedirect({ to }: { to: string }) {
  const { search, hash } = useLocation();
  return <Navigate to={`${to}${search}${hash}`} replace />;
}

export function App() {
  return (
    <Suspense fallback={pageFallback}>
      <Routes>
        <Route index element={<LandingPage />} />
        <Route path="/docs/*" element={<DocsPage />} />
        <Route path="/login" element={<LoginPage />} />
        <Route path="/register" element={<RegisterPage />} />
        <Route path="/forgot-password" element={<ForgotPasswordPage />} />
        <Route path="/reset-password" element={<ResetPasswordPage />} />
        <Route path="/verify-email" element={<VerifyEmailPage />} />
        <Route element={<RequireAuth><Layout /></RequireAuth>}>
          <Route path={dashboardPath}>
            <Route index element={<OverviewPage />} />
            <Route path="tunnels" element={<TunnelsPage />} />
            <Route path="projects" element={<ProjectsPage />} />
            <Route path="deploy" element={<DeployPage />} />
            <Route path="deploy/:id" element={<DeploymentPage />} />
            <Route path="tokens" element={<TokensPage />} />
            <Route path="usage" element={<UsagePage />} />
            <Route path="account" element={<AccountPage />} />
          </Route>
          {/* The gateway builds this URL for 'awid login' (verificationUriComplete); it must not move. */}
          <Route path="/activate" element={<ActivatePage />} />
        </Route>
        {legacyDashboardPaths.map((path) => (
          <Route key={path} path={`/${path}`} element={<LegacyRedirect to={`${dashboardPath}/${path}`} />} />
        ))}
        <Route path="*" element={<Navigate to="/" replace />} />
      </Routes>
    </Suspense>
  );
}
