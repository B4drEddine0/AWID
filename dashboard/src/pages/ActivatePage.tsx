import { useEffect, useRef, useState, type FormEvent } from "react";
import { useSearchParams } from "react-router-dom";
import { api, ApiError, type DeviceRequest } from "../api";
import { useAuth } from "../auth";
import { Card, ErrorBanner, Field, PageHeader, SuccessBanner } from "../components/ui";
import { Icon } from "../components/Icon";
import { formatDate } from "../format";

function lookupError(e: unknown): string {
  if (e instanceof ApiError && e.status === 404) return "That code is unknown, expired or already used. Run 'awid login' again for a new one.";
  if (e instanceof ApiError && e.status === 429) return e.message;
  return "Could not look up the code. Check your connection and try again.";
}

/**
 * Approves an `awid login` request after the user compares the code shown in their terminal.
 * A code in the link (verificationUriComplete) is looked up straight away; approving always takes a click.
 */
export function ActivatePage() {
  const { user } = useAuth();
  const [params] = useSearchParams();
  const linkCode = params.get("code") ?? "";
  const [code, setCode] = useState(linkCode);
  const [request, setRequest] = useState<DeviceRequest | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [done, setDone] = useState<"approved" | "denied" | null>(null);
  const result = useRef<HTMLDivElement>(null);

  async function lookup(value: string) {
    setError(null);
    setBusy(true);
    try {
      setRequest(await api.device(value.trim()));
    } catch (e) {
      setRequest(null);
      setError(lookupError(e));
    } finally {
      setBusy(false);
    }
  }

  useEffect(() => {
    if (linkCode) void lookup(linkCode);
    // Only the code from the link is looked up automatically, once.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    if (done) result.current?.focus();
  }, [done]);

  async function decide(approve: boolean) {
    if (!request) return;
    setBusy(true);
    setError(null);
    try {
      await (approve ? api.approveDevice(request.userCode) : api.denyDevice(request.userCode));
      setDone(approve ? "approved" : "denied");
    } catch (e) {
      setError(e instanceof ApiError && e.status === 429 ? e.message : "This request expired or was already answered. Run 'awid login' again.");
      setRequest(null);
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <PageHeader title="Authorize the CLI" description="Connect a terminal to your account so it can open tunnels for you." />
      <Card>
        {done ? (
          <div ref={result} tabIndex={-1} className="activate-result">
            {done === "approved" ? (
              <SuccessBanner>Approved. Return to your terminal: the CLI is now signed in as {user?.email}.</SuccessBanner>
            ) : (
              <SuccessBanner>Denied. The CLI was not given access. You can close this page.</SuccessBanner>
            )}
          </div>
        ) : (
          <div className="stack activate">
            {error && <ErrorBanner message={error} />}
            {!request ? (
              <form onSubmit={(e: FormEvent) => { e.preventDefault(); void lookup(code); }} className="stack narrow">
                <p className="muted">Run <code>awid login</code> in your terminal. It shows a code and opens this page; enter the code here if it did not fill in.</p>
                <Field label="Code shown in your terminal">
                  <input value={code} autoComplete="off" autoCapitalize="characters" spellCheck={false} placeholder="ABCD-EFGH" maxLength={16} className="code-input" onChange={(e) => setCode(e.target.value.toUpperCase())} />
                </Field>
                <div><button className="button button-primary" disabled={busy || !code.trim()}>{busy ? "Looking up…" : "Continue"}</button></div>
              </form>
            ) : (
              <>
                <div className="activate-code">
                  <span className="small muted">Check that your terminal shows this code</span>
                  <p className="user-code">{request.userCode}</p>
                </div>
                <dl className="details">
                  <dt>Device</dt><dd>{request.clientName ?? "unknown"}</dd>
                  <dt>Requested</dt><dd>{formatDate(request.createdAt)}</dd>
                  <dt>Expires</dt><dd>{formatDate(request.expiresAt)}</dd>
                  <dt>Account</dt><dd>{user?.email}</dd>
                </dl>
                <p className="banner banner-warning">
                  <span className="banner-body"><Icon name="shield" /><span>Approve only if you just ran <code>awid login</code> yourself. The CLI gets an access token that can open tunnels for this account.</span></span>
                </p>
                <div className="row">
                  <button type="button" className="button button-primary" disabled={busy} onClick={() => decide(true)}>Approve</button>
                  <button type="button" className="button" disabled={busy} onClick={() => decide(false)}>Deny</button>
                </div>
              </>
            )}
          </div>
        )}
      </Card>
    </>
  );
}
