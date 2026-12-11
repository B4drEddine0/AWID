import { useEffect, useState, type FormEvent } from "react";
import { Link, useNavigate, useSearchParams } from "react-router-dom";
import { api, ApiError } from "../api";
import { ErrorBanner, Field } from "../components/ui";
import { useAuth } from "../auth";
import { usePageMeta } from "../seo";

function AuthFrame({ title, children }: { title: string; children: React.ReactNode }) {
  usePageMeta({ title: `${title} · AWID`, index: false });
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
    </div>
  );
}

// ---- Forgot Password Page -------------------------------------------------------

export function ForgotPasswordPage() {
  const [email, setEmail] = useState("");
  const [busy, setBusy] = useState(false);
  const [submitted, setSubmitted] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    try {
      await api.requestPasswordReset(email);
      setSubmitted(true);
    } finally {
      setBusy(false);
    }
  }

  if (submitted) {
    return (
      <AuthFrame title="Check your email">
        <p>
          If <strong>{email}</strong> is registered, we've sent a password reset link.
          It expires in 1 hour.
        </p>
        <p>
          Didn't receive it? Check your spam folder, or{" "}
          <button className="link-button" onClick={() => setSubmitted(false)}>
            try again
          </button>
          .
        </p>
        <p className="muted">
          <Link to="/login">Back to sign in</Link>
        </p>
      </AuthFrame>
    );
  }

  return (
    <AuthFrame title="Reset your password">
      <form onSubmit={submit} className="stack">
        <p className="muted">
          Enter your email address and we'll send you a reset link.
        </p>
        <Field label="Email">
          <input
            type="email"
            autoComplete="email"
            required
            maxLength={254}
            value={email}
            onChange={(e) => setEmail(e.target.value)}
          />
        </Field>
        <button className="button button-primary" disabled={busy}>
          {busy ? "Sending…" : "Send reset link"}
        </button>
      </form>
      <p className="muted">
        Remembered it? <Link to="/login">Sign in</Link>
      </p>
    </AuthFrame>
  );
}

// ---- Reset Password Page --------------------------------------------------------

export function ResetPasswordPage() {
  const [params] = useSearchParams();
  const token = params.get("token") ?? "";
  const [password, setPassword] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [fieldErrors, setFieldErrors] = useState<Record<string, string[]>>({});
  const [done, setDone] = useState(false);

  if (!token) {
    return (
      <AuthFrame title="Invalid link">
        <p>This password reset link is missing a token. Please request a new one.</p>
        <p className="muted">
          <Link to="/forgot-password">Request a new link</Link>
        </p>
      </AuthFrame>
    );
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    setFieldErrors({});
    try {
      await api.confirmPasswordReset(token, password);
      setDone(true);
    } catch (e) {
      if (e instanceof ApiError && Object.keys(e.fieldErrors).length > 0) {
        setFieldErrors(e.fieldErrors);
      } else {
        setError(e instanceof ApiError ? e.message : "Could not reset password.");
      }
    } finally {
      setBusy(false);
    }
  }

  if (done) {
    return (
      <AuthFrame title="Password updated">
        <p>Your password has been changed. All existing sessions have been signed out.</p>
        <p className="muted">
          <Link to="/login">Sign in with your new password</Link>
        </p>
      </AuthFrame>
    );
  }

  return (
    <AuthFrame title="Set a new password">
      <form onSubmit={submit} className="stack">
        {error && <ErrorBanner message={error} />}
        <Field label="New password" error={fieldErrors.newPassword?.[0]} hint="At least 12 characters.">
          <input
            type="password"
            autoComplete="new-password"
            required
            minLength={12}
            maxLength={256}
            value={password}
            onChange={(e) => setPassword(e.target.value)}
          />
        </Field>
        <button className="button button-primary" disabled={busy}>
          {busy ? "Saving…" : "Set password"}
        </button>
      </form>
    </AuthFrame>
  );
}

// ---- Verify Email Page ----------------------------------------------------------

export function VerifyEmailPage() {
  const [params] = useSearchParams();
  const { setUser } = useAuth();
  const navigate = useNavigate();
  const token = params.get("token") ?? "";
  const [status, setStatus] = useState<"pending" | "success" | "error">("pending");

  useEffect(() => {
    if (!token) {
      setStatus("error");
      return;
    }
    api.confirmEmailVerification(token)
      .then(() => api.me().then(setUser).catch(() => {}))
      .then(() => setStatus("success"))
      .catch(() => setStatus("error"));
  }, [token]); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    if (status !== "success") return;
    const t = setTimeout(() => navigate("/dashboard", { replace: true }), 2500);
    return () => clearTimeout(t);
  }, [status, navigate]);

  if (status === "pending") {
    return (
      <AuthFrame title="Verifying your email…">
        <p>Please wait…</p>
      </AuthFrame>
    );
  }

  if (status === "success") {
    return (
      <AuthFrame title="Email verified">
        <p>Your email address is verified.</p>
        <p className="muted">
          Redirecting you to the dashboard…{" "}
          <Link to="/dashboard">continue now</Link>
        </p>
      </AuthFrame>
    );
  }

  return (
    <AuthFrame title="Link expired or already used">
      <p>This verification link is invalid, expired, or has already been used.</p>
      <p className="muted">
        Sign in to request a new verification email from your account settings.
      </p>
      <p className="muted">
        <Link to="/login">Sign in</Link>
      </p>
    </AuthFrame>
  );
}
