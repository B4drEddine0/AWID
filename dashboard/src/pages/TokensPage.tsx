import { useEffect, useRef, useState, type FormEvent } from "react";
import { api, ApiError, type CreatedToken, type Token } from "../api";
import { Card, ConfirmButton, CopyButton, Empty, ErrorBanner, Field, Loading, PageHeader, TokenStatus, useAsync } from "../components/ui";
import { Icon } from "../components/Icon";
import { formatDate, formatRelative } from "../format";

/** The one-time view of a new token's secret. Focus moves here so it is announced and copyable at once. */
function NewSecret({ created, onDone }: { created: CreatedToken; onDone: () => void }) {
  const panel = useRef<HTMLDivElement>(null);
  useEffect(() => panel.current?.focus(), []);

  return (
    <div ref={panel} className="banner banner-warning secret-banner" role="region" aria-labelledby="new-token-title" tabIndex={-1}>
      <div className="secret-body">
        <p id="new-token-title" className="banner-body"><Icon name="key" /><strong>Copy the token "{created.token.name}" now. It will not be shown again.</strong></p>
        <div className="command secret-value">
          <pre><code>{created.secret}</code></pre>
          <CopyButton value={created.secret} label="Copy token" className="button button-ghost command-copy" iconOnly />
        </div>
        <p className="small">
          Store it in your terminal with <code>awid login --paste</code>, or give it to a script or CI job as the <code>AWID_TOKEN</code> environment variable.
          Treat it like a password.
        </p>
      </div>
      <div className="panel-actions">
        <button type="button" className="button button-small" onClick={onDone}>I have stored it</button>
      </div>
    </div>
  );
}

export function TokensPage() {
  const { data, error, loading, reload } = useAsync(api.tokens);
  const [name, setName] = useState("");
  const [expiry, setExpiry] = useState("90");
  const [formError, setFormError] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [created, setCreated] = useState<CreatedToken | null>(null);
  const [busy, setBusy] = useState(false);
  const nameInput = useRef<HTMLInputElement>(null);

  async function create(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setFormError(null);
    try {
      setCreated(await api.createToken(name.trim(), expiry === "never" ? null : Number(expiry)));
      setName("");
      await reload();
    } catch (e) {
      setFormError(e instanceof ApiError ? e.message : "Could not create the token.");
    } finally {
      setBusy(false);
    }
  }

  async function revoke(token: Token) {
    setActionError(null);
    try {
      await api.revokeToken(token.id);
      await reload();
    } catch (e) {
      setActionError(e instanceof Error ? e.message : "Could not revoke the token.");
    }
  }

  const tokens = data ?? [];
  const active = tokens.filter((t) => t.active);
  const inactive = tokens.filter((t) => !t.active);

  return (
    <>
      <PageHeader title="Access tokens" description="Tokens let the CLI, scripts and CI open tunnels for your account. 'awid login' creates one for each device it signs in." />

      {created && <NewSecret created={created} onDone={() => { setCreated(null); nameInput.current?.focus(); }} />}

      <Card title="Create a token">
        <form onSubmit={create} className="inline-form">
          <Field label="Name" error={formError ?? undefined} hint="Say where it is used, so you know what to revoke later.">
            <input ref={nameInput} required maxLength={100} placeholder="e.g. laptop, ci-runner" value={name} aria-invalid={formError ? true : undefined} onChange={(e) => setName(e.target.value)} />
          </Field>
          <Field label="Expires">
            <select value={expiry} onChange={(e) => setExpiry(e.target.value)}>
              <option value="30">in 30 days</option>
              <option value="90">in 90 days</option>
              <option value="366">in 1 year</option>
              <option value="never">never</option>
            </select>
          </Field>
          <button className="button button-primary" disabled={busy || !name.trim()}>{busy ? "Creating…" : "Create token"}</button>
        </form>
      </Card>

      {actionError && <ErrorBanner message={actionError} />}

      <Card title={`Active tokens${data ? ` (${active.length})` : ""}`}>
        {error ? <ErrorBanner message={error} onRetry={reload} /> : !data && loading ? <Loading lines={4} /> : active.length === 0 ? (
          <Empty title="No active tokens">Create one above, or run <code>awid login</code> in a terminal.</Empty>
        ) : (
          <TokenTable tokens={active} onRevoke={revoke} />
        )}
      </Card>

      {inactive.length > 0 && (
        <Card title={`Revoked and expired (${inactive.length})`}>
          <p className="section-note">These tokens no longer work. They are kept here as a record.</p>
          <TokenTable tokens={inactive} />
        </Card>
      )}
    </>
  );
}

function TokenTable({ tokens, onRevoke }: { tokens: Token[]; onRevoke?: (t: Token) => Promise<void> }) {
  return (
    <div className="table-wrap">
      <table className="table-stack">
        <thead>
          <tr>
            <th scope="col">Name</th>
            <th scope="col">Prefix</th>
            <th scope="col">Status</th>
            <th scope="col">Last used</th>
            <th scope="col">Created</th>
            <th scope="col">Expires</th>
            {onRevoke && <th scope="col"><span className="visually-hidden">Actions</span></th>}
          </tr>
        </thead>
        <tbody>
          {tokens.map((t) => (
            <tr key={t.id} className={t.active ? undefined : "inactive"}>
              <td className="cell-primary">{t.name}</td>
              <td data-label="Prefix"><code>{t.prefix}…</code></td>
              <td data-label="Status"><TokenStatus revoked={t.revokedAt !== null} active={t.active} /></td>
              <td data-label="Last used">{formatRelative(t.lastUsedAt)}</td>
              <td data-label="Created">{formatDate(t.createdAt)}</td>
              <td data-label="Expires">{t.revokedAt ? `revoked ${formatDate(t.revokedAt)}` : t.expiresAt ? formatDate(t.expiresAt) : "never"}</td>
              {onRevoke && (
                <td className="actions">
                  <ConfirmButton label="Revoke" confirmLabel="Revoke token" message="It stops working now, and tunnels using it disconnect." onConfirm={() => onRevoke(t)} />
                </td>
              )}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
