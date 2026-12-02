import { useState } from "react";
import { Link, useParams, useSearchParams } from "react-router-dom";
import { adminApi, ApiError, type AdminAction, type AdminDomain, type AdminDomainRow } from "../api";
import { Card, DeploymentStatus, Empty, ErrorBanner, Loading, PageHeader, SuccessBanner, useAsync, WarningBanner } from "../components/ui";
import { formatDate, formatRelative } from "../format";
import { ReasonAction } from "./AdminLayout";

const PAGE = 50;
const statuses = ["", "pending_verification", "verified", "active", "suspended"] as const;

const statusText: Record<AdminDomain["status"], string> = {
  pending_verification: "waiting for the TXT record",
  verified: "verified, not routed",
  active: "connected",
  suspended: "suspended",
};

const suspensionText: Record<NonNullable<AdminDomain["suspension"]>, string> = {
  plan_limit: "beyond the plan's allowance",
  plan_lapsed: "the plan lapsed",
  owner: "suspended by its owner",
  ownership_lost: "ownership record missing",
};

/**
 * What a failed administration request means, for every answer the server gives. 404 is also what a NON-administrator gets for every /api/admin path (the server hides
 * them), so it is never shown as "done". A request that got no answer is never reported as having changed anything.
 */
export function adminDomainError(e: unknown, fallback: string, notFound = "Not found."): string {
  if (e instanceof ApiError) {
    if (e.status === 401) return "Your session has ended. Sign in again.";
    if (e.status === 403) return "Only AWID administrators can do this.";
    if (e.status === 404) return notFound;
    if (e.status === 400) return e.message || "The request was not valid.";
    if (e.status === 429) return "Too many administrative actions. Wait a minute and try again.";
    if (e.status === 502 || e.status === 503) return "The Deploy service is unavailable right now, so nothing was changed. Try again shortly.";
    if (e.status === 504) return "The Deploy service did not answer in time: the outcome is unknown. Refresh to see the current state before trying again.";
    return e.detail ?? e.message ?? fallback;
  }
  return "The server could not be reached. Nothing is known to have changed: check your connection, then refresh to see the current state.";
}

function DomainStatus({ d }: { d: AdminDomain }) {
  if (d.removedAt) return <span className="badge badge-neutral"><span className="badge-dot" aria-hidden="true" /> released</span>;
  const tone = d.status === "active" ? "online" : d.status === "suspended" ? "danger" : "neutral";
  return (
    <>
      <span className={`badge badge-${tone}`}><span className="badge-dot" aria-hidden="true" /> {statusText[d.status]}</span>
      {d.suspension && <span className="admin-badge">{suspensionText[d.suspension]}</span>}
    </>
  );
}

function Owner({ userId, email }: { userId: string; email: string | null }) {
  return <Link to={`/admin/users/${userId}`}>{email ?? userId}</Link>;
}

function DeploymentLink({ d }: { d: AdminDomain }) {
  return (
    <>
      <Link to={`/admin/deployments/${d.deploymentId}`}>{d.deploymentName ?? d.deploymentId}</Link>
      {d.deploymentState && <> <DeploymentStatus status={d.deploymentState} /></>}
    </>
  );
}

function httpsText(d: AdminDomain): string {
  if (d.removedAt) return "Not served (released).";
  if (d.httpsReady) return `Ready${d.certificateNotAfter ? `, certificate valid until ${formatDate(d.certificateNotAfter)}` : ""}.`;
  if (d.status !== "active") return "Not served.";
  return d.certificateDetail ?? `Certificate ${d.certificateStatus}.`;
}

// ---- List --------------------------------------------------------------------------------------------------------------------------------------

/** Every open custom domain claim: search by part of the name and by status, and open one to see its DNS, ownership and certificate state or release it. */
export function AdminDomainsPage() {
  const [params, setParams] = useSearchParams();
  const q = params.get("q") ?? "", status = params.get("status") ?? "", offset = Math.max(0, Number(params.get("offset") ?? 0) || 0);
  const [draft, setDraft] = useState(q);
  const { data, error, loading, reload } = useAsync(async () => {
    try { return await adminApi.domains({ q, status, offset, limit: PAGE }); }
    catch (e) { throw new Error(adminDomainError(e, "The custom domains could not be loaded.", "This area is for AWID administrators.")); }
  }, [q, status, offset]);
  const set = (entries: Record<string, string>) => {
    const next = new URLSearchParams(params);
    for (const [k, v] of Object.entries(entries)) { if (v) next.set(k, v); else next.delete(k); }
    next.delete("offset");
    setParams(next);
  };
  const page = (to: number) => { const n = new URLSearchParams(params); if (to > 0) n.set("offset", String(to)); else n.delete("offset"); setParams(n); };
  const filtered = q !== "" || status !== "";

  return (
    <>
      <PageHeader title="Custom domains" description="Every custom domain users have added, with its owner, deployment and state. Open one to see its DNS and certificate, or to release it."
        actions={<button className="button button-small" disabled={loading} onClick={() => void reload()}>Refresh</button>} />
      <Card>
        <form className="admin-filters" role="search" onSubmit={(e) => { e.preventDefault(); set({ q: draft.trim().toLowerCase() }); }}>
          <label>Domain (or part of it)<input value={draft} onChange={(e) => setDraft(e.target.value)} placeholder="example.com" autoComplete="off" spellCheck={false} /></label>
          <label>Status<select value={status} onChange={(e) => set({ status: e.target.value })}>{statuses.map((s) => <option key={s} value={s}>{s ? statusText[s] : "any"}</option>)}</select></label>
          <button type="submit" className="button button-small">Search</button>
        </form>
        {error && <ErrorBanner message={error} onRetry={reload} />}
        {!data && loading ? <Loading lines={4} label="Loading the custom domains…" /> : data && (data.items.length === 0
          ? <Empty title={filtered ? "No custom domains match" : "No custom domains yet"}>{filtered ? "Try another name or status." : "Domains users add to their deployments appear here."}</Empty>
          : (
            <>
              <p className="small muted">{data.total} domain{data.total === 1 ? "" : "s"}{data.total > data.items.length && `, ${offset + 1}–${offset + data.items.length} shown`}</p>
              <div className="table-wrap">
                <table className="table-stack">
                  <thead><tr><th scope="col">Domain</th><th scope="col">Owner</th><th scope="col">Deployment</th><th scope="col">Status</th><th scope="col">HTTPS</th><th scope="col">Added</th><th scope="col">Last checked</th></tr></thead>
                  <tbody>
                    {data.items.map(({ domain: d, ownerEmail }: AdminDomainRow) => (
                      <tr key={d.id}>
                        <td className="cell-primary"><Link to={`/admin/domains/${d.id}`}>{d.hostname}</Link></td>
                        <td data-label="Owner"><Owner userId={d.userId} email={ownerEmail} /></td>
                        <td data-label="Deployment"><DeploymentLink d={d} /></td>
                        <td data-label="Status"><DomainStatus d={d} /></td>
                        <td data-label="HTTPS">{d.httpsReady ? "ready" : d.status === "active" ? d.certificateStatus : "—"}</td>
                        <td data-label="Added"><time dateTime={d.createdAt} title={formatDate(d.createdAt)}>{formatRelative(d.createdAt)}</time></td>
                        <td data-label="Last checked">{d.lastCheckedAt ? formatRelative(d.lastCheckedAt) : "never"}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
              <div className="row">
                {offset > 0 && <button className="button button-small" onClick={() => page(Math.max(0, offset - PAGE))}>Previous</button>}
                {offset + PAGE < data.total && <button className="button button-small" onClick={() => page(offset + PAGE)}>Next</button>}
              </div>
            </>
          ))}
      </Card>
    </>
  );
}

// ---- Detail ------------------------------------------------------------------------------------------------------------------------------------

function Actions({ actions }: { actions: AdminAction[] }) {
  if (actions.length === 0) return <Empty title="No administrative actions">Actions taken by administrators on this domain appear here.</Empty>;
  return (
    <div className="table-wrap">
      <table className="table-stack log-table">
        <thead><tr><th scope="col">When</th><th scope="col">Administrator</th><th scope="col">Action</th><th scope="col">What changed</th><th scope="col">Reason</th><th scope="col">Outcome</th></tr></thead>
        <tbody>
          {actions.map((a) => (
            <tr key={a.id}>
              <td data-label="When">{formatDate(a.createdAt)}</td>
              <td data-label="Administrator">{a.adminEmail}</td>
              <td data-label="Action"><code>{a.action}</code></td>
              <td data-label="What changed">{a.changes ?? ""}</td>
              <td data-label="Reason">{a.reason ?? ""}</td>
              <td data-label="Outcome">{a.outcome}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

const when = (at: string | null, none = "never") => (at ? <><time dateTime={at}>{formatDate(at)}</time> <span className="small muted">({formatRelative(at)})</span></> : none);

/** One custom domain claim: who holds it, its DNS, ownership, serving and certificate state, the actions taken on it, and the release. */
export function AdminDomainPage() {
  const { id = "" } = useParams();
  const { data, error, loading, reload } = useAsync(async () => {
    try { return await adminApi.domain(id); }
    catch (e) { throw new Error(adminDomainError(e, "The domain could not be loaded.", "No custom domain claim has this id.")); }
  }, [id]);
  const [notice, setNotice] = useState<{ ok: boolean; text: string } | null>(null);

  async function release(reason: string) {
    setNotice(null);
    try {
      const result = await adminApi.releaseDomain(id, reason);
      // Only what the server confirmed: the claim it removed, and whether the Runtime Manager already confirmed the route change.
      setNotice({
        ok: true,
        text: `${result.released.hostname} was released${result.released.removedAt ? ` at ${formatDate(result.released.removedAt)}` : ""}. `
          + (result.routeUpdated
            ? "Its deployment no longer serves it."
            : "The platform has not confirmed the route change yet; it keeps retrying, and the name stops being served when it does (within 3 hours at the latest)."),
      });
    } catch (e) {
      setNotice({ ok: false, text: adminDomainError(e, "The domain could not be released.", "This claim is no longer open: it was already released or removed, perhaps by someone else. Its current state is shown below.") });
    }
    await reload();
  }

  if (error && !data) return <><p><Link to="/admin/domains">← All custom domains</Link></p><PageHeader title="Custom domain" /><Card><ErrorBanner message={error} onRetry={reload} /></Card></>;
  if (!data && loading) return <><PageHeader title="Custom domain" /><Card><Loading lines={5} label="Loading the domain…" /></Card></>;
  if (!data) return null;
  const d = data.domain;

  return (
    <>
      <p><Link to="/admin/domains">← All custom domains</Link></p>
      <PageHeader title={d.hostname} description={`Custom domain claim ${d.id}`} actions={<button className="button button-small" disabled={loading} onClick={() => void reload()}>Refresh</button>} />
      {notice && (notice.ok ? <SuccessBanner>{notice.text}</SuccessBanner> : <ErrorBanner message={notice.text} />)}
      {error && data && <ErrorBanner message={error} onRetry={reload} />}
      {d.removedAt && <WarningBanner>Released or removed {formatDate(d.removedAt)}{d.removedReason ? `: ${d.removedReason}` : ""}. The name is free to be claimed again.</WarningBanner>}

      <Card title="Claim">
        <dl className="details">
          <dt>Status</dt><dd><DomainStatus d={d} /></dd>
          <dt>Owner</dt><dd><Owner userId={d.userId} email={data.owner?.email ?? null} /></dd>
          <dt>Deployment</dt><dd><DeploymentLink d={d} /></dd>
          <dt>Added</dt><dd>{when(d.createdAt)}</dd>
          {d.suspendedAt && (<><dt>Suspended</dt><dd>{when(d.suspendedAt)}</dd></>)}
        </dl>
      </Card>

      <Card title="Ownership (TXT record)">
        <dl className="details">
          <dt>Verified</dt><dd>{when(d.verifiedAt, "not yet")}</dd>
          <dt>Last seen in DNS</dt><dd>{when(d.ownershipConfirmedAt)}</dd>
          <dt>Missing since</dt><dd>{d.ownershipLostSince ? when(d.ownershipLostSince) : "—"}</dd>
        </dl>
        {d.ownershipLostSince && !d.removedAt && (
          <WarningBanner>
            The ownership record has been missing since {formatDate(d.ownershipLostSince)}. The platform takes the name off the route a day after it was first found missing and
            releases the claim three days after (the defaults), unless the record comes back.
          </WarningBanner>
        )}
        <p className="small muted">The verification value is never shown to administrators.</p>
      </Card>

      <Card title="Routing (DNS)">
        <dl className="details">
          <dt>Connected</dt><dd>{when(d.activatedAt, "not connected")}</dd>
          <dt>Points to AWID (last seen)</dt><dd>{when(d.routingConfirmedAt)}</dd>
          <dt>Last checked</dt><dd>{when(d.lastCheckedAt)}</dd>
          <dt>Current problem</dt><dd>{d.problem ?? "none"}</dd>
        </dl>
      </Card>

      <Card title="HTTPS">
        <dl className="details">
          <dt>Ready</dt><dd>{d.httpsReady ? <span className="badge badge-online">yes</span> : "no"} <span className="small">{httpsText(d)}</span></dd>
          <dt>Certificate</dt><dd>{d.certificateStatus}{d.certificateNotAfter && `, valid until ${formatDate(d.certificateNotAfter)}`}</dd>
          <dt>Last probed</dt><dd>{when(d.certificateCheckedAt)}</dd>
        </dl>
      </Card>

      {!d.removedAt && (
        <Card title="Release">
          <p className="small">Use this when the name has changed hands and its new owner cannot claim it, or to stop the domain being served at once.</p>
          <ReasonAction label="Release domain" danger
            description={<>
              <strong>{d.hostname}</strong> is released from its current owner{data.owner ? <> ({data.owner.email})</> : null} and <strong>stops being served</strong> by
              {" "}{d.deploymentName ?? "its deployment"}. The claim is removed (the owner keeps the deployment and its AWID address) and the name <strong>becomes claimable
              by another user</strong>, who must prove ownership with their own TXT record. The owner and the deployment&apos;s history are told; this cannot be undone
              (the owner can add the domain again and prove ownership again).
            </>}
            onConfirm={(reason) => release(reason)} />
        </Card>
      )}

      <Card title="Administrative actions on this domain"><Actions actions={data.adminActions} /></Card>
    </>
  );
}
