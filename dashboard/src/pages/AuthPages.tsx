import { useState, type FormEvent } from "react";
import { Link, Navigate, useNavigate, useSearchParams } from "react-router-dom";
import { api, ApiError } from "../api";
import { useAuth } from "../auth";
import { ErrorBanner, Field, useAsync } from "../components/ui";
import { TurnstileWidget } from "../components/Turnstile";
import { dashboardPath } from "../routes";
import { LegalLinks } from "../site/LegalLinks";
import { usePageMeta } from "../seo";

/** Only same-site relative paths are allowed as a post-login destination (no open redirect). */
export function safeNext(next: string | null): string {
  return next && next.startsWith("/") && !next.startsWith("//") && !next.startsWith("/\\") ? next : dashboardPath;
}

function AuthFrame({ title, children }: { title: string; children: React.ReactNode }) {
  usePageMeta({ title: `${title} · AWID`, index: false });   // sign-in pages are not search results
  return (
    <div className="auth-page">
      <header className="auth-bar">
        <Link to="/" className="brand">AWID</Link>
      </header>
      <main className="auth-main">
        <div className="auth-card card">
          <h1>{title}</h1>
          {children}
        </div>
      </main>
      <footer className="auth-legal">
        <LegalLinks />
      </footer>
    </div>
  );
}

function CheckEmailScreen({ email, onContinue }: { email: string; onContinue: () => void }) {
  const [resendState, setResendState] = useState<"idle" | "sending" | "sent" | "error">("idle");

  async function resend() {
    setResendState("sending");
    try {
      await api.requestEmailVerification();
      setResendState("sent");
    } catch {
      setResendState("error");
    }
  }

  return (
    <AuthFrame title="Check your email">
      <div className="stack">
        <p>We've sent a verification link to <strong>{email}</strong>.</p>
        <p className="muted">Click the link to verify your address. Some AWID features — like creating tokens and reserving subdomains — require a verified email.</p>
        <div className="forgot">
          {resendState === "sent" ? (
            <span className="muted small">Email sent — check your inbox.</span>
          ) : (
            <button className="link-button" onClick={resend} disabled={resendState === "sending"}>
              {resendState === "sending" ? "Sending…" : resendState === "error" ? "Failed — try again" : "Resend verification email"}
            </button>
          )}
        </div>
        <button className="button" onClick={onContinue}>Continue to dashboard</button>
      </div>
    </AuthFrame>
  );
}

export function LoginPage() {
  const { user, setUser } = useAuth();
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [turnstileToken, setTurnstileToken] = useState<string | null>(null);
  const [widgetKey, setWidgetKey] = useState(0);
  const next = safeNext(params.get("next"));

  const { data: config } = useAsync(() => api.publicConfig(), []);
  const turnstileEnabled = config?.turnstileEnabled ?? false;
  const turnstileSiteKey = config?.turnstileSiteKey ?? "";

  if (user) return <Navigate to={next} replace />;

  const canSubmit = !busy && (!turnstileEnabled || turnstileToken !== null);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      setUser(await api.login(email, password, turnstileToken ?? undefined));
      navigate(next, { replace: true });
    } catch (e) {
      // Reset the widget after any failure so the user gets a fresh token.
      setTurnstileToken(null);
      setWidgetKey((k) => k + 1);
      setError(e instanceof ApiError ? e.message : "Could not reach the server.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <AuthFrame title="Sign in">
      <form onSubmit={submit} className="stack">
        {error && <ErrorBanner message={error} />}
        <Field label="Email">
          <input type="email" autoComplete="email" required value={email} onChange={(e) => setEmail(e.target.value)} />
        </Field>
        <Field label="Password">
          <input type="password" autoComplete="current-password" required value={password} onChange={(e) => setPassword(e.target.value)} />
        </Field>
        {turnstileEnabled && turnstileSiteKey && (
          <TurnstileWidget
            key={widgetKey}
            siteKey={turnstileSiteKey}
            onToken={setTurnstileToken}
            onExpire={() => setTurnstileToken(null)}
          />
        )}
        <div className="forgot">
          <Link to="/forgot-password" className="link-button">Forgot password?</Link>
        </div>
        <button className="button button-primary" disabled={!canSubmit}>
          {busy ? "Signing in…" : turnstileEnabled && turnstileToken === null ? "Complete the security check above" : "Sign in"}
        </button>
      </form>
      <p className="muted">No account? <Link to={`/register?next=${encodeURIComponent(next)}`}>Create one</Link></p>
    </AuthFrame>
  );
}

export function RegisterPage() {
  const { user, setUser } = useAuth();
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const [email, setEmail] = useState("");
  const [displayName, setDisplayName] = useState("");
  const [password, setPassword] = useState("");
  const [errors, setErrors] = useState<Record<string, string[]>>({});
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [turnstileToken, setTurnstileToken] = useState<string | null>(null);
  const [widgetKey, setWidgetKey] = useState(0);
  const [registered, setRegistered] = useState<string | null>(null); // email after successful registration
  const next = safeNext(params.get("next"));

  const { data: config } = useAsync(() => api.publicConfig(), []);
  const turnstileEnabled = config?.turnstileEnabled ?? false;
  const turnstileSiteKey = config?.turnstileSiteKey ?? "";

  // Show "Check your email" screen immediately after registration.
  if (registered !== null) {
    return <CheckEmailScreen email={registered} onContinue={() => navigate(next, { replace: true })} />;
  }

  if (user) return <Navigate to={next} replace />;

  const canSubmit = !busy && (!turnstileEnabled || turnstileToken !== null);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (password.length < 10) {
      setErrors({ password: ["Password must be at least 10 characters."] });
      return;
    }
    setBusy(true);
    setErrors({});
    setError(null);
    try {
      const newUser = await api.register(email, password, displayName || undefined, turnstileToken ?? undefined);
      setUser(newUser); // Sets session in auth context (cookie already set by server)
      setRegistered(email);
    } catch (e) {
      setTurnstileToken(null);
      setWidgetKey((k) => k + 1);
      if (e instanceof ApiError && Object.keys(e.fieldErrors).length > 0) setErrors(e.fieldErrors);
      else setError(e instanceof Error ? e.message : "Registration failed.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <AuthFrame title="Create your account">
      <form onSubmit={submit} className="stack">
        {error && <ErrorBanner message={error} />}
        <Field label="Email" error={errors.email?.[0]}>
          <input type="email" autoComplete="email" required maxLength={254} value={email} onChange={(e) => setEmail(e.target.value)} />
        </Field>
        <Field label="Name (optional)">
          <input autoComplete="name" maxLength={100} value={displayName} onChange={(e) => setDisplayName(e.target.value)} />
        </Field>
        <Field label="Password" error={errors.password?.[0]} hint="At least 10 characters. A passphrase works well.">
          <input type="password" autoComplete="new-password" required minLength={10} maxLength={256} value={password} onChange={(e) => setPassword(e.target.value)} />
        </Field>
        {turnstileEnabled && turnstileSiteKey && (
          <TurnstileWidget
            key={widgetKey}
            siteKey={turnstileSiteKey}
            onToken={setTurnstileToken}
            onExpire={() => setTurnstileToken(null)}
          />
        )}
        <button className="button button-primary" disabled={!canSubmit}>
          {busy ? "Creating…" : turnstileEnabled && turnstileToken === null ? "Complete the security check above" : "Create account"}
        </button>
      </form>
      <p className="muted">Already registered? <Link to={`/login?next=${encodeURIComponent(next)}`}>Sign in</Link></p>
    </AuthFrame>
  );
}
