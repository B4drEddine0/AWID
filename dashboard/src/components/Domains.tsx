import { useState, type FormEvent } from "react";
import { api, ApiError, type CustomDomain } from "../api";
import { describeLoadError } from "../deploy";
import { formatRelative } from "../format";
import { Card, ConfirmButton, Empty, ErrorBanner, Loading, useAsync, WarningBanner } from "./ui";

type Loaded = { kind: "ok"; available: boolean; used: number; max: number | null; domains: CustomDomain[] } | { kind: "unsupported" };

async function loadDomains(id: string): Promise<Loaded> {
  try {
    const list = await api.deploymentDomains(id);
    return { kind: "ok", ...list };
  } catch (e) {
    // The deployment itself loaded (this card is on its page), so a 404 here means the platform has no custom domains yet.
    if (e instanceof ApiError && e.status === 404) return { kind: "unsupported" };
    throw new Error(describeLoadError(e, "Could not load the custom domains."));
  }
}

const statusText: Record<CustomDomain["status"], string> = {
  pending_verification: "Waiting for the TXT record",
  verified: "Ownership verified; waiting for the routing record",
  active: "Connected",
  suspended: "Suspended (not served)",
};

const suspensionTitle: Record<string, string> = {
  plan_limit: "Beyond your plan's allowance",
  plan_lapsed: "Your plan has lapsed",
  owner: "Suspended by you",
  ownership_lost: "Ownership record missing",
};

/** One line about HTTPS. Never says "ready" unless the platform saw a trusted certificate. */
export function httpsText(d: CustomDomain): string {
  if (d.status === "suspended") return "Not served while the domain is suspended.";
  if (d.status !== "active") return "Not yet: the certificate is obtained once the domain is connected.";
  switch (d.certificateStatus) {
    case "issued": return `Ready${d.certificateNotAfter ? ` (the certificate is renewed automatically; current one valid until ${new Date(d.certificateNotAfter).toLocaleDateString()})` : ""}.`;
    case "expiring": return "Ready, but the certificate ends soon and has not been renewed yet.";
    case "invalid": return d.certificateDetail ?? "A browser would reject the certificate.";
    case "none": return d.certificateDetail ?? "The deployment is not running; the certificate is obtained once it runs.";
    default: return d.certificateDetail ?? "The certificate is being obtained; this usually takes under a minute.";
  }
}

function errorText(e: unknown, fallback: string): string {
  if (e instanceof ApiError) {
    if (e.status === 429) return "Too many domain changes or checks. Try again in a minute.";
    return e.detail ?? e.message ?? fallback;
  }
  return describeLoadError(e, fallback);
}

/**
 * The custom domains of a deployment: the deployment keeps its own https://<name>.awid.tech address; each custom domain is added, proven with a TXT record, pointed to
 * AWID with a CNAME (or A records for an apex domain), and then served with its own HTTPS certificate. Every check happens on the platform; the page only shows it.
 */
export function DomainsSection({ deploymentId, deploymentName, emailVerified }: { deploymentId: string; deploymentName: string; emailVerified: boolean }) {
  const list = useAsync(() => loadDomains(deploymentId), [deploymentId]);
  const [hostname, setHostname] = useState("");
  const [busy, setBusy] = useState<string | null>(null);
  const [failure, setFailure] = useState<string | null>(null);
  const title = "Custom domains";

  if (list.error && !list.data) return <Card title={title}><ErrorBanner message={list.error} onRetry={list.reload} /></Card>;
  if (!list.data) return <Card title={title}><Loading lines={2} label="Loading the custom domains…" /></Card>;
  if (list.data.kind === "unsupported" || !list.data.available) {
    return (
      <Card title={title}>
        <p className="section-note">Custom domains are not available on this platform yet. Your deployment is served at https://{deploymentName}.awid.tech.</p>
      </Card>
    );
  }

  const { used, max, domains } = list.data;
  const atLimit = max !== null && used >= max;
  const cannot = !emailVerified ? "Verify your email address to add a domain." : max === 0 ? "Your plan does not include custom domains." : atLimit ? `Your plan includes up to ${max} custom domain${max === 1 ? "" : "s"}, all in use.` : null;

  async function add(e: FormEvent) {
    e.preventDefault();
    setFailure(null);
    setBusy("add");
    try {
      await api.addDomain(deploymentId, hostname);
      setHostname("");
      list.reload();
    } catch (err) {
      setFailure(errorText(err, "The domain could not be added."));
    } finally {
      setBusy(null);
    }
  }

  async function verify(d: CustomDomain) {
    setFailure(null);
    setBusy(d.id);
    try { await api.verifyDomain(deploymentId, d.id); list.reload(); }
    catch (err) { setFailure(errorText(err, "The DNS could not be checked.")); }
    finally { setBusy(null); }
  }

  async function suspend(d: CustomDomain) {
    setFailure(null);
    setBusy(d.id);
    try { await api.suspendDomain(deploymentId, d.id); list.reload(); }
    catch (err) { setFailure(errorText(err, "The domain could not be suspended.")); }
    finally { setBusy(null); }
  }

  async function resume(d: CustomDomain) {
    setFailure(null);
    setBusy(d.id);
    try { await api.resumeDomain(deploymentId, d.id); list.reload(); }
    catch (err) { setFailure(errorText(err, "The domain could not be resumed.")); }
    finally { setBusy(null); }
  }

  async function remove(d: CustomDomain) {
    setFailure(null);
    try { await api.removeDomain(deploymentId, d.id); list.reload(); }
    catch (err) { setFailure(errorText(err, "The domain could not be removed.")); }
  }

  return (
    <Card title={title}>
      <p className="section-note">
        Serve this deployment at your own domain as well as at https://{deploymentName}.awid.tech. AWID checks your DNS before connecting a domain and obtains its HTTPS certificate
        automatically. {max !== null && <>Your plan: {used} of {max} custom domain{max === 1 ? "" : "s"} in use.</>}
      </p>
      {failure && <ErrorBanner message={failure} />}

      {domains.length === 0
        ? <Empty title="No custom domain yet">Add one below, then create the DNS records it shows.</Empty>
        : domains.map((d) => (
          <section key={d.id} className="domain" aria-label={d.hostname}>
            <h3 className="domain-name">{d.url ? <a href={d.url} target="_blank" rel="noreferrer">{d.hostname}</a> : d.hostname}</h3>
            <dl className="details">
              <dt>Status</dt><dd>{statusText[d.status]}{d.lastCheckedAt && <span className="small muted"> · checked {formatRelative(d.lastCheckedAt)}</span>}</dd>
              <dt>HTTPS</dt><dd>{httpsText(d)}</dd>
            </dl>
            {d.suspension && (
              <WarningBanner><strong>{suspensionTitle[d.suspension] ?? "Suspended"}:</strong> {d.suspensionDetail ?? "This domain is not served for now."}</WarningBanner>
            )}
            {d.problem && <WarningBanner><strong>What to fix:</strong> {d.problem}</WarningBanner>}
            {d.status !== "active" && d.status !== "suspended" && (
              <>
                <p className="small">Create these records at your DNS provider{d.apex ? " (this is an apex domain, so it uses A records, not a CNAME)" : ""}:</p>
                <table className="dns-records">
                  <thead><tr><th>Type</th><th>Name</th><th>Value</th></tr></thead>
                  <tbody>
                    {d.records.map((r) => (
                      <tr key={`${r.type}-${r.name}-${r.value}`}>
                        <td>{r.type}</td><td><code>{r.name}</code></td><td><code>{r.value}</code>{r.note && <div className="small muted">{r.note}</div>}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </>
            )}
            <div className="row">
              <button type="button" className="button button-small" disabled={busy !== null} onClick={() => void verify(d)}>
                {busy === d.id ? "Checking…" : d.status === "active" ? "Check again" : "Check DNS now"}
              </button>
              {d.suspension === "owner" || d.suspension === "plan_limit" || d.suspension === "plan_lapsed"
                ? <button type="button" className="button button-small" disabled={busy !== null} onClick={() => void resume(d)}>{busy === d.id ? "Resuming…" : "Resume"}</button>
                : d.verifiedAt && !d.suspension && (
                  <ConfirmButton label="Suspend" confirmLabel="Suspend domain" message={`${d.hostname} stops being served until you resume it. Everything about it is kept.`} onConfirm={() => suspend(d)} />
                )}
              <ConfirmButton label="Remove" confirmLabel="Remove domain" message={`${d.hostname} stops being served by this deployment now.`} onConfirm={() => remove(d)} />
            </div>
          </section>
        ))}

      <form className="row" onSubmit={(e) => void add(e)}>
        <label className="field">
          <span>Domain</span>
          <input value={hostname} onChange={(e) => setHostname(e.target.value)} placeholder="app.example.com" autoComplete="off" spellCheck={false} disabled={cannot !== null} />
        </label>
        <button className="button button-primary" disabled={cannot !== null || busy !== null || hostname.trim() === ""}>{busy === "add" ? "Adding…" : "Add domain"}</button>
        {cannot && <span className="small muted">{cannot}</span>}
      </form>
    </Card>
  );
}
