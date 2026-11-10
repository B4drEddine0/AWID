import { useState, type FormEvent } from "react";
import { Link } from "react-router-dom";
import { api, ApiError } from "../api";
import { useAuth } from "../auth";
import { Card, Empty, ErrorBanner, Field, Loading, PageHeader, SuccessBanner, useAsync } from "../components/ui";
import { auditLabel, formatDate, formatRelative } from "../format";

function AccountVerifyResend() {
  const [status, setStatus] = useState<"idle" | "sending" | "sent" | "error">("idle");

  async function resend() {
    setStatus("sending");
    try {
      await api.requestEmailVerification();
      setStatus("sent");
    } catch (e) {
      setStatus("error");
    }
  }

  if (status === "sent") {
    return (
      <span className="row">
        <span className="badge badge-warning"><span className="badge-dot" aria-hidden="true" />Unverified</span>
        <span className="muted small">Verification email sent — check your inbox.</span>
      </span>
    );
  }

  return (
    <span className="row">
      <span className="badge badge-warning"><span className="badge-dot" aria-hidden="true" />Unverified</span>
      <button className="link-button small" onClick={resend} disabled={status === "sending"}>
        {status === "sending" ? "Sending…" : status === "error" ? "Failed — try again" : "Send verification email"}
      </button>
    </span>
  );
}

export function AccountPage() {
  const { user } = useAuth();
  const audit = useAsync(api.audit);
  const [current, setCurrent] = useState("");
  const [next, setNext] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);
  const [busy, setBusy] = useState(false);

  async function changePassword(event: FormEvent) {
    event.preventDefault();
    setSaved(false);
    if (next.length < 10) {
      setError("The new password must be at least 10 characters.");
      return;
    }
    setBusy(true);
    try {
      await api.changePassword(current, next);
      setCurrent("");
      setNext("");
      setError(null);
      setSaved(true);
      await audit.reload();
    } catch (e) {
      setError(e instanceof ApiError ? e.message : "Could not change the password.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <PageHeader title="Account" description="Your profile, password and recent security events." />
      <Card title="Profile">
        <dl className="details">
          <dt>Email</dt><dd>{user?.email}</dd>
          <dt>Name</dt><dd>{user?.displayName ?? <span className="muted">Not set</span>}</dd>
          <dt>Member since</dt><dd>{formatDate(user?.createdAt ?? null)}</dd>
          <dt>Email verification</dt>
          <dd>
            {user?.emailVerifiedAt
              ? (
                <span className="row">
                  <span className="badge badge-online"><span className="badge-dot" aria-hidden="true" />Verified</span>
                  <span className="muted small">{formatDate(user.emailVerifiedAt)}</span>
                </span>
              )
              : <AccountVerifyResend />
            }
          </dd>
        </dl>
      </Card>
      <Card title="Change password">
        <form onSubmit={changePassword} className="stack narrow">
          {saved && (
            <SuccessBanner>
              Password changed. Your other browser sessions were signed out. Access tokens keep working; revoke them under <Link to="/dashboard/tokens">Access tokens</Link> if you need to.
            </SuccessBanner>
          )}
          {error && <ErrorBanner message={error} />}
          <Field label="Current password">
            <input type="password" autoComplete="current-password" required value={current} onChange={(e) => setCurrent(e.target.value)} />
          </Field>
          <Field label="New password" hint="At least 10 characters. A passphrase works well.">
            <input type="password" autoComplete="new-password" required minLength={10} maxLength={256} value={next} onChange={(e) => setNext(e.target.value)} />
          </Field>
          <div><button className="button button-primary" disabled={busy}>{busy ? "Changing…" : "Change password"}</button></div>
        </form>
      </Card>
      <Card title="Security activity">
        <p className="section-note">Sign-ins, password changes, CLI logins and token changes on your account. If you see something you did not do, change your password and revoke your access tokens.</p>
        {audit.error ? <ErrorBanner message={audit.error} onRetry={audit.reload} /> : !audit.data && audit.loading ? <Loading lines={4} /> : audit.data!.length === 0 ? (
          <Empty title="No activity yet" />
        ) : (
          <div className="table-wrap">
            <table className="table-stack">
              <thead>
                <tr><th scope="col">Event</th><th scope="col">When</th><th scope="col">Detail</th><th scope="col">IP address</th></tr>
              </thead>
              <tbody>
                {audit.data!.map((e, i) => (
                  <tr key={i}>
                    <td className="cell-primary">{auditLabel(e.type)}</td>
                    <td data-label="When"><time dateTime={e.createdAt} title={formatDate(e.createdAt)}>{formatRelative(e.createdAt)}</time></td>
                    <td data-label="Detail">{e.detail ?? <span className="muted">—</span>}</td>
                    <td data-label="IP address">{e.ipAddress ? <code>{e.ipAddress}</code> : <span className="muted">—</span>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </Card>
    </>
  );
}
