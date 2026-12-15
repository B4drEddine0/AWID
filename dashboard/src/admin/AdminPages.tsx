import { Fragment, useState } from "react";
import { Link, useParams, useSearchParams } from "react-router-dom";
import { adminApi, api, type AdminAction, type AdminDeploymentRow, type AdminSetting, type AdminSubscriptionSummary, type AdminUserRow } from "../api";
import { Breakable, Card, DeploymentStatus, Empty, ErrorBanner, Loading, PageHeader, SuccessBanner, useAsync } from "../components/ui";
import { cpuCoresText, eventText } from "../deploy";
import { formatDate, formatRelative } from "../format";
import { ReasonAction } from "./AdminLayout";
import { ManagedBy, SubscriptionButtons, SubscriptionDialog, SubscriptionState, periodText, planName, type SubscriptionAction, type SubscriptionNotice } from "./Subscription";

const states = ["", "running", "starting", "stopped", "stopping", "failed", "crashlooping", "updating", "deleting", "deleted"];
const plans = ["", "free", "starter", "pro", "business", "beta", "none"];
const accountStatuses = ["", "active", "unverified", "suspended", "deactivated", "banned"];

function message(e: unknown, fallback: string): string {
  return e instanceof Error && e.message ? e.message : fallback;
}

function AccountStatus({ status }: { status: string }) {
  const tone = status === "active" ? "online" : status === "unverified" ? "neutral" : "danger";
  return <span className={`badge badge-${tone}`}><span className="badge-dot" aria-hidden="true" /> {status}</span>;
}

function AdminActions({ actions }: { actions: AdminAction[] }) {
  if (actions.length === 0) return <Empty title="No administrative actions">Actions taken by administrators appear here.</Empty>;
  return (
    <div className="table-wrap">
      <table className="table-stack log-table">
        <thead><tr><th scope="col">When</th><th scope="col">Administrator</th><th scope="col">Action</th><th scope="col">What changed</th><th scope="col">Reason</th><th scope="col">Outcome</th></tr></thead>
        <tbody>
          {actions.map((a) => (
            <tr key={a.id}>
              <td data-label="When"><time dateTime={a.createdAt} title={formatDate(a.createdAt)}>{formatRelative(a.createdAt)}</time></td>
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

// ---- Overview ------------------------------------------------------------------------------------------------------------------------------

export function AdminOverviewPage() {
  const { data, error, loading, reload } = useAsync(() => adminApi.overview(), []);
  const o = data as any;
  return (
    <>
      <PageHeader title="Platform overview" description="Users, deployments, capacity and service health, with the latest important events." actions={<button className="button button-small" disabled={loading} onClick={() => void reload()}>Refresh</button>} />
      {error && <ErrorBanner message={error} onRetry={reload} />}
      {!o && loading ? <Card><Loading lines={5} /></Card> : o && (
        <>
          <Card title="Users">
            <div className="admin-stats">
              <div className="admin-stat"><strong>{o.users.total}</strong>registered</div>
              <div className="admin-stat"><strong>{o.users.active30d}</strong>active in 30 days</div>
              <div className="admin-stat"><strong>{o.users.new7d}</strong>new in 7 days</div>
              <div className="admin-stat"><strong>{o.users.unverified}</strong>unverified</div>
              <div className="admin-stat"><strong>{o.users.suspended}</strong>suspended</div>
              <div className="admin-stat"><strong>{o.users.banned + o.users.deactivated}</strong>banned or deactivated</div>
            </div>
          </Card>
          <Card title="Deployments">
            {o.deployments ? (
              <>
                <div className="admin-stats">
                  <div className="admin-stat"><strong>{o.deployments.total}</strong>total (not deleted)</div>
                  {["running", "starting", "stopped", "failed", "crashlooping", "updating"].map((s) => (
                    <div key={s} className="admin-stat"><strong>{o.deployments.byState?.[s] ?? 0}</strong>{s}</div>
                  ))}
                </div>
                <p className="small">
                  Allocated to deployments that are meant to run: {o.deployments.allocated.memoryMb} MB memory, {cpuCoresText(o.deployments.allocated.cpuCores)}, {o.deployments.allocated.diskMb} MB disk.
                  {o.services.runtime?.diagnostics && <> Reserved on the runtime host: {o.services.runtime.diagnostics.reservedMemoryMb} MB, {o.services.runtime.diagnostics.reservedCpuCores} cores, {o.services.runtime.diagnostics.reservedDiskMb} MB disk ({o.services.runtime.diagnostics.capacityMode}).</>}
                </p>
              </>
            ) : <ErrorBanner message={o.deploymentsProblem ?? "The Deploy API could not be read."} />}
          </Card>
          <Card title="Service health">
            <dl className="details">
              <dt>Gateway and database</dt><dd><DeploymentStatus status="running" /></dd>
              <dt>Deploy API</dt><dd>{o.services.deployApi === "ok" ? <DeploymentStatus status="running" /> : <span className="badge badge-danger">{o.services.deployApi}</span>}</dd>
              <dt>Runtime Manager</dt>
              <dd>{!o.services.runtime ? "unknown" : !o.services.runtime.reachable ? <span className="badge badge-danger">unreachable</span>
                : <>{o.services.runtime.diagnostics?.firewallOk ? <span className="badge badge-online">firewall verified</span> : <span className="badge badge-danger">firewall: {o.services.runtime.diagnostics?.firewall ?? "unknown"}</span>} {o.services.runtime.diagnostics?.lastReconcile && <span className="small muted">last reconciliation: {o.services.runtime.diagnostics.lastReconcile}</span>}</>}
              </dd>
              <dt>Registry issuance</dt><dd>{o.services.registry.enabled ? (o.services.registry.issuancePaused ? "enabled, paused" : "enabled") : "disabled"}</dd>
              <dt>Former free preview (ignored: Deploy needs a paid plan)</dt><dd>{o.services.freePreviewConfigured ? "set, ignored" : "off"}</dd>
              <dt>Failed sign-ins (24 h)</dt><dd>{o.failedLogins24h}</dd>
            </dl>
          </Card>
          <Card title="Recent deployment failures">
            {Array.isArray(o.recentFailures) && o.recentFailures.length > 0 ? (
              <ul className="small">
                {o.recentFailures.map((e: any) => (
                  <li key={e.id}><Link to={`/admin/deployments/${e.deploymentId}`}>{e.deploymentName}</Link>: {eventText(e)}{e.message ? ` — ${e.message}` : ""} <span className="muted">({formatRelative(e.createdAt)})</span></li>
                ))}
              </ul>
            ) : <Empty title="No recent failures" />}
          </Card>
          <Card title="Recent administrative actions"><AdminActions actions={o.recentAdminActions} /></Card>
        </>
      )}
    </>
  );
}

// ---- Users ---------------------------------------------------------------------------------------------------------------------------------

export function AdminUsersPage() {
  const [params, setParams] = useSearchParams();
  const q = params.get("q") ?? "", status = params.get("status") ?? "", plan = params.get("plan") ?? "", offset = Number(params.get("offset") ?? 0);
  const [draft, setDraft] = useState(q);
  const { data, error, loading, reload } = useAsync(() => adminApi.users({ q, status, plan, offset, limit: 50 }), [q, status, plan, offset]);
  const [managing, setManaging] = useState<{ id: string; action: SubscriptionAction } | null>(null);
  const [notice, setNotice] = useState<SubscriptionNotice | null>(null);
  const set = (key: string, value: string) => { const next = new URLSearchParams(params); if (value) next.set(key, value); else next.delete(key); next.delete("offset"); setParams(next); };

  return (
    <>
      <PageHeader title="Users" description="Search accounts, see and manage their subscription, and open one for everything else." />
      {notice && (notice.ok ? <SuccessBanner>{notice.text}</SuccessBanner> : <ErrorBanner message={notice.text} />)}
      <Card>
        <form className="admin-filters" onSubmit={(e) => { e.preventDefault(); set("q", draft.trim()); }}>
          <label>Search (email, name or id)<input value={draft} onChange={(e) => setDraft(e.target.value)} /></label>
          <label>Status<select value={status} onChange={(e) => set("status", e.target.value)}>{accountStatuses.map((s) => <option key={s} value={s}>{s || "any"}</option>)}</select></label>
          <label>Plan<select value={plan} onChange={(e) => set("plan", e.target.value)}>{plans.map((p) => <option key={p} value={p}>{p || "any"}</option>)}</select></label>
          <button type="submit" className="button button-small">Search</button>
        </form>
        {error && <ErrorBanner message={error} onRetry={reload} />}
        {!data && loading ? <Loading lines={4} /> : data && (data.items.length === 0 ? <Empty title="No users match" /> : (
          <>
            <p className="small muted">{data.total} account(s)</p>
            <div className="table-wrap">
              <table className="table-stack">
                <thead><tr><th scope="col">Email</th><th scope="col">Status</th><th scope="col">Subscription</th><th scope="col">Deployments</th><th scope="col">Allocated</th><th scope="col">Registered</th><th scope="col">Manage</th></tr></thead>
                <tbody>
                  {data.items.map((u: AdminUserRow) => (
                    <Fragment key={u.id}>
                    <tr>
                      <td className="cell-primary"><Link to={`/admin/users/${u.id}`}>{u.email}</Link> {u.isAdmin && <span className="admin-badge">admin</span>}</td>
                      <td data-label="Status"><AccountStatus status={u.status} /></td>
                      <td data-label="Subscription">
                        {u.subscription.plan && <strong>{planName(u.subscription.plan)} </strong>}
                        <SubscriptionState state={u.subscription.state} /> {u.subscription.managedBy && <ManagedBy by={u.subscription.managedBy} />}
                      </td>
                      <td data-label="Deployments">{u.deployments ? `${u.deployments.deployments} (${u.deployments.running} running, ${u.deployments.failed} failing)` : "0"}</td>
                      <td data-label="Allocated">{u.deployments ? `${u.deployments.memoryMb} MB · ${u.deployments.cpuCores} CPU` : "—"}</td>
                      <td data-label="Registered">{formatDate(u.createdAt)}</td>
                      <td data-label="Manage">
                        <SubscriptionButtons subscription={u.subscription} email={u.email} open={managing?.id === u.id ? managing.action : null}
                          onPick={(action) => { setNotice(null); setManaging(managing?.id === u.id && managing.action === action ? null : { id: u.id, action }); }} />
                      </td>
                    </tr>
                    {managing?.id === u.id && (
                      <tr><td colSpan={7}>
                        <SubscriptionDialog key={managing.action} userId={u.id} email={u.email} accountStatus={u.status} subscription={u.subscription} action={managing.action}
                          onClose={() => setManaging(null)} onDone={async (n) => { setManaging(null); setNotice(n); await reload(); }} />
                      </td></tr>
                    )}
                    </Fragment>
                  ))}
                </tbody>
              </table>
            </div>
            <div className="row">
              {offset > 0 && <button className="button button-small" onClick={() => { const n = new URLSearchParams(params); n.set("offset", String(Math.max(0, offset - 50))); setParams(n); }}>Previous</button>}
              {offset + 50 < data.total && <button className="button button-small" onClick={() => { const n = new URLSearchParams(params); n.set("offset", String(offset + 50)); setParams(n); }}>Next</button>}
            </div>
          </>
        ))}
      </Card>
    </>
  );
}

export function AdminUserPage() {
  const { id = "" } = useParams();
  const { data, error, loading, reload } = useAsync(() => adminApi.user(id), [id]);
  const [notice, setNotice] = useState<{ ok: boolean; text: string } | null>(null);
  const [managing, setManaging] = useState<SubscriptionAction | null>(null);
  const d = data as any;

  async function act(action: "deactivate" | "reactivate" | "suspend" | "unsuspend" | "ban" | "unban", reason: string, stopDeployments?: boolean) {
    setNotice(null);
    try {
      const result = await adminApi.userAction(id, action, reason, stopDeployments);
      const failed = result.stoppedDeployments.filter((s) => !s.ok).length;
      setNotice({ ok: failed === 0, text: `Done: the account is now ${result.status}.${result.stoppedDeployments.length ? ` ${result.stoppedDeployments.length - failed} deployment(s) stopped${failed ? `, ${failed} could not be stopped` : ""}.` : ""}` });
    } catch (e) {
      setNotice({ ok: false, text: message(e, "The action failed.") });
    }
    await reload();
  }

  if (error && !d) return <><PageHeader title="User" /><Card><ErrorBanner message={error} onRetry={reload} /></Card></>;
  if (!d && loading) return <><PageHeader title="User" /><Card><Loading lines={5} /></Card></>;
  if (!d) return null;
  const u = d.user;
  const sub: AdminSubscriptionSummary = d.subscription;

  return (
    <>
      <p><Link to="/admin/users">← All users</Link></p>
      <PageHeader title={u.email} description={`Account ${u.id}`} />
      {notice && (notice.ok ? <SuccessBanner>{notice.text}</SuccessBanner> : <ErrorBanner message={notice.text} />)}
      <Card title="Account">
        <dl className="details">
          <dt>Status</dt><dd><AccountStatus status={u.status} /> {u.isAdmin && <span className="admin-badge">administrator</span>}</dd>
          <dt>Name</dt><dd>{u.displayName ?? "—"}</dd>
          <dt>Registered</dt><dd>{formatDate(u.createdAt)} ({formatRelative(u.createdAt)})</dd>
          <dt>Email verified</dt><dd>{u.emailVerifiedAt ? formatDate(u.emailVerifiedAt) : "no"}</dd>
          {u.suspendedAt && (<><dt>Suspended</dt><dd>{formatDate(u.suspendedAt)} — {u.suspensionReason}</dd></>)}
          {u.bannedAt && (<><dt>Banned</dt><dd>{formatDate(u.bannedAt)} — {u.banReason}</dd></>)}
          {u.disabledAt && !u.bannedAt && (<><dt>Deactivated</dt><dd>{formatDate(u.disabledAt)}</dd></>)}
          <dt>Sessions</dt><dd>{d.sessions.active} active{d.sessions.lastSeenAt && `, last seen ${formatRelative(d.sessions.lastSeenAt)}`}</dd>
          <dt>Access tokens</dt><dd>{d.tokens.active} active</dd>
          <dt>Usage (30 days)</dt><dd>{d.usage30d ? `${d.usage30d.computeMinutes} compute minutes, ${d.usage30d.requests} tunnel requests` : "none recorded"}</dd>
        </dl>
        <div className="row">
          {u.status !== "banned" && (u.disabledAt
            ? <ReasonAction label="Reactivate" description="The account can sign in again." onConfirm={(r) => act("reactivate", r)} />
            : <ReasonAction label="Deactivate" danger description="The account is signed out everywhere and cannot sign in until it is reactivated. Its deployments keep running." onConfirm={(r) => act("deactivate", r)} />)}
          {u.suspendedAt
            ? <ReasonAction label="Lift suspension" description="Deploy access returns to what the account's plan allows." onConfirm={(r) => act("unsuspend", r)} />
            : <ReasonAction label="Suspend" danger description="The account can still sign in, but it cannot create, update, restart or start deployments. The reason is shown to the user." option={{ label: "Also stop its running deployments (not deleted)", defaultValue: false }} onConfirm={(r, stop) => act("suspend", r, stop)} />}
          {u.bannedAt
            ? <ReasonAction label="Unban" description="The account can sign in again (and is no longer deactivated). Deployments stopped with the ban stay stopped until an administrator starts them." onConfirm={(r) => act("unban", r)} />
            : <ReasonAction label="Ban" danger description="For abuse: the account is deactivated and signed out, and cannot sign in until it is unbanned." option={{ label: "Also stop its deployments (not deleted)", defaultValue: true }} onConfirm={(r, stop) => act("ban", r, stop)} />}
        </div>
      </Card>

      <Card title="Subscription">
        <dl className="details">
          <dt>Status</dt><dd><SubscriptionState state={sub.state} /></dd>
          {sub.current && (<><dt>{sub.current.endedAt ? "Last plan" : "Plan"}</dt><dd><strong>{planName(sub.current.plan)}</strong>, {periodText(sub.current)}{sub.current.legacy && " (early plan with larger limits)"}</dd></>)}
          {sub.current && (<><dt>Managed by</dt><dd><ManagedBy by={sub.current.managedBy} /> {sub.current.managedBy === "manual" ? "Set by an administrator, no payment." : "Changed only through the payment provider."}</dd></>)}
          {sub.manual && sub.provider && (() => {
            const other = sub.current?.id === sub.manual.id ? sub.provider : sub.manual;
            return <><dt>Also holds</dt><dd><strong>{planName(other.plan)}</strong> <SubscriptionState state={other.state} /> <ManagedBy by={other.managedBy} /> {periodText(other)}</dd></>;
          })()}
          <dt>Deploy access</dt><dd>{d.entitlement.access}{d.entitlement.plan && ` (${d.entitlement.plan})`}</dd>
          {d.entitlement.limits && (<><dt>Limits</dt><dd>{d.entitlement.limits.maxActiveDeployments} running · {d.entitlement.limits.maxSavedProjects} kept · {d.entitlement.limits.maxMemoryMb} MB · {cpuCoresText(d.entitlement.limits.maxCpuCores)} · {d.entitlement.limits.maxDiskMb} MB disk</dd></>)}
        </dl>
        {d.subscriptions.length > 0 && (
          <div className="table-wrap">
            <table className="table-stack">
              <thead><tr><th scope="col">Plan</th><th scope="col">Status</th><th scope="col">Managed by</th><th scope="col">From</th><th scope="col">Until</th></tr></thead>
              <tbody>{d.subscriptions.map((s: any) => (
                <tr key={s.id}><td className="cell-primary">{planName(s.plan)}</td><td data-label="Status"><SubscriptionState state={s.state} /></td><td data-label="Managed by"><ManagedBy by={s.managedBy} /></td><td data-label="From">{formatDate(s.startsAt)}</td><td data-label="Until">{s.endedAt ? formatDate(s.endedAt) : s.noEnd ? "no end" : formatDate(s.endsAt)}</td></tr>
              ))}</tbody>
            </table>
          </div>
        )}
        {sub.provider && !sub.manual && <p className="small">This subscription is managed by Paddle. Cancel or refund it in the Paddle dashboard; to block the account right away, suspend it.</p>}
        {managing
          ? <SubscriptionDialog key={managing} userId={id} email={u.email} accountStatus={u.status} subscription={sub} action={managing} onClose={() => setManaging(null)}
              onDone={async (n) => { setManaging(null); setNotice(n); await reload(); }} />
          : <SubscriptionButtons subscription={sub} email={u.email} open={null} onPick={(action) => { setNotice(null); setManaging(action); }} />}
      </Card>

      <Card title="Deployments">
        {d.deploymentsProblem && <ErrorBanner message={d.deploymentsProblem} />}
        {d.deployments?.items?.length ? <DeploymentRows rows={d.deployments.items.map((x: any) => ({ deployment: x, ownerEmail: u.email, ownerStatus: u.status, ownerPlan: d.entitlement.plan }))} /> : <Empty title="No deployments" />}
      </Card>

      <Card title="Account activity">
        {d.activity.length === 0 ? <Empty title="No activity" /> : (
          <ul className="small">{d.activity.map((a: any, i: number) => <li key={i}><code>{a.type}</code> {a.detail ?? ""} <span className="muted">— {formatDate(a.createdAt)}{a.ipAddress ? `, ${a.ipAddress}` : ""}</span></li>)}</ul>
        )}
      </Card>
      <Card title="Administrative actions on this account"><AdminActions actions={d.adminActions} /></Card>
    </>
  );
}

// ---- Deployments ---------------------------------------------------------------------------------------------------------------------------

function DeploymentRows({ rows }: { rows: AdminDeploymentRow[] }) {
  return (
    <div className="table-wrap">
      <table className="table-stack">
        <thead><tr><th scope="col">Name</th><th scope="col">State</th><th scope="col">Owner</th><th scope="col">Resources</th><th scope="col">Health</th><th scope="col">Created</th><th scope="col">Updated</th></tr></thead>
        <tbody>
          {rows.map(({ deployment: d, ownerEmail, ownerPlan }) => {
            const heavy = d.memoryMb >= 512 || d.cpuCores >= 1;
            const unhealthy = ["failed", "crashlooping"].includes(d.state) || d.restartCount > 3;
            return (
              <tr key={d.deploymentId}>
                <td className="cell-primary"><Link to={`/admin/deployments/${d.deploymentId}`}>{d.name}</Link></td>
                <td data-label="State"><DeploymentStatus status={d.state} />{d.stoppedBy === "admin" && <span className="small muted"> by admin</span>}</td>
                <td data-label="Owner">{ownerEmail ? <Link to={`/admin/users/${d.userId}`}>{ownerEmail}</Link> : d.userId}{ownerPlan && <span className="small muted"> ({ownerPlan})</span>}</td>
                <td data-label="Resources">{d.memoryMb} MB · {d.cpuCores} CPU {heavy && <span className="admin-badge">heavy</span>}</td>
                <td data-label="Health">{unhealthy ? <span className="admin-badge">{d.lastError ? "failing" : `${d.restartCount} restarts`}</span> : <span className="muted">—</span>}</td>
                <td data-label="Created">{formatDate(d.createdAt)}</td>
                <td data-label="Updated">{d.updatedAt ? formatDate(d.updatedAt) : "never"}</td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

export function AdminDeploymentsPage() {
  const [params, setParams] = useSearchParams();
  const q = params.get("q") ?? "", state = params.get("state") ?? "", plan = params.get("plan") ?? "", userId = params.get("user") ?? "", offset = Number(params.get("offset") ?? 0);
  const [draft, setDraft] = useState(q);
  const [owner, setOwner] = useState(userId);
  const { data, error, loading, reload } = useAsync(() => adminApi.deployments({ q, state, plan, userId, offset, limit: 50, includeDeleted: state === "deleted" }), [q, state, plan, userId, offset]);
  const set = (entries: Record<string, string>) => { const next = new URLSearchParams(params); for (const [k, v] of Object.entries(entries)) { if (v) next.set(k, v); else next.delete(k); } next.delete("offset"); setParams(next); };

  return (
    <>
      <PageHeader title="Deployments" description="Every user's deployments. Find failing or resource-heavy ones and act on them." />
      <Card>
        <form className="admin-filters" onSubmit={(e) => { e.preventDefault(); set({ q: draft.trim(), user: owner.trim() }); }}>
          <label>Name or id<input value={draft} onChange={(e) => setDraft(e.target.value)} /></label>
          <label>Owner (email or id)<input value={owner} onChange={(e) => setOwner(e.target.value)} /></label>
          <label>State<select value={state} onChange={(e) => set({ state: e.target.value })}>{states.map((s) => <option key={s} value={s}>{s || "any (not deleted)"}</option>)}</select></label>
          <label>Owner's plan<select value={plan} onChange={(e) => set({ plan: e.target.value })}>{plans.map((p) => <option key={p} value={p}>{p || "any"}</option>)}</select></label>
          <button type="submit" className="button button-small">Search</button>
        </form>
        {error && <ErrorBanner message={error} onRetry={reload} />}
        {!data && loading ? <Loading lines={4} /> : data && (data.items.length === 0 ? <Empty title="No deployments match" /> : (
          <>
            <p className="small muted">{data.total} deployment(s)</p>
            <DeploymentRows rows={data.items} />
            <div className="row">
              {offset > 0 && <button className="button button-small" onClick={() => { const n = new URLSearchParams(params); n.set("offset", String(Math.max(0, offset - 50))); setParams(n); }}>Previous</button>}
              {offset + 50 < data.total && <button className="button button-small" onClick={() => { const n = new URLSearchParams(params); n.set("offset", String(offset + 50)); setParams(n); }}>Next</button>}
            </div>
          </>
        ))}
      </Card>
    </>
  );
}

export function AdminDeploymentPage() {
  const { id = "" } = useParams();
  const { data, error, loading, reload } = useAsync(() => adminApi.deployment(id), [id]);
  const [notice, setNotice] = useState<{ ok: boolean; text: string } | null>(null);

  async function act(action: "stop" | "start" | "restart", reason: string) {
    setNotice(null);
    try { await adminApi.deploymentAction(id, action, reason); setNotice({ ok: true, text: `The ${action} was carried out.` }); }
    catch (e) { setNotice({ ok: false, text: message(e, `The ${action} failed.`) }); }
    await reload();
  }

  if (error && !data) return <><PageHeader title="Deployment" /><Card><ErrorBanner message={error} onRetry={reload} /></Card></>;
  if (!data && loading) return <><PageHeader title="Deployment" /><Card><Loading lines={5} /></Card></>;
  if (!data) return null;
  const d = data.detail.deployment;
  const gone = d.state === "deleted" || d.state === "deleting";
  const stopped = Boolean(d.stoppedSince);

  return (
    <>
      <p><Link to="/admin/deployments">← All deployments</Link></p>
      <PageHeader title={d.name} description={`Deployment ${d.deploymentId}`} />
      {notice && (notice.ok ? <SuccessBanner>{notice.text}</SuccessBanner> : <ErrorBanner message={notice.text} />)}
      <Card title="Deployment">
        <dl className="details">
          <dt>State</dt><dd><DeploymentStatus status={d.state} />{d.stoppedBy && <span className="small muted"> stopped by {d.stoppedBy}</span>}</dd>
          <dt>Owner</dt><dd>{data.owner ? <Link to={`/admin/users/${data.owner.id}`}>{data.owner.email}</Link> : d.userId}</dd>
          <dt>Address</dt><dd><Breakable text={d.publicUrl} /></dd>
          <dt>Image</dt><dd><Breakable text={d.imageRef} /></dd>
          <dt>Resources</dt><dd>{d.memoryMb} MB memory · {cpuCoresText(d.cpuCores)} · {d.diskMb} MB disk · port {d.port} · health {d.healthCheckPath}</dd>
          <dt>Environment</dt><dd>{d.envVarCount === null ? "unreadable" : `${d.envVarCount} variable(s)`} <span className="small muted">(values are never shown to administrators)</span></dd>
          <dt>Created</dt><dd>{formatDate(d.createdAt)}</dd>
          <dt>Last updated</dt><dd>{d.updatedAt ? formatDate(d.updatedAt) : "never"}</dd>
          <dt>Runtime</dt><dd>{data.detail.runtime ? `${data.detail.runtime.status}${data.detail.runtime.restartCount ? `, ${data.detail.runtime.restartCount} restarts` : ""}${data.detail.runtime.lastError ? ` — ${data.detail.runtime.lastError}` : ""}` : "—"}</dd>
          {d.lastError && (<><dt>Last error</dt><dd>{d.lastError}</dd></>)}
        </dl>
        {!gone && (
          <div className="row">
            {stopped
              ? <ReasonAction label="Start" description="Starts the deployment from its saved configuration." onConfirm={(r) => act("start", r)} />
              : <ReasonAction label="Stop" danger description="Stops the deployment without deleting it. Its owner cannot start it again; an administrator can." onConfirm={(r) => act("stop", r)} />}
            {!stopped && <ReasonAction label="Restart" description="Replaces the container with a new one from the same configuration (health-checked; the previous one is restored if it fails)." onConfirm={(r) => act("restart", r)} />}
            <ReasonAction label="Delete permanently" danger typeToConfirm={d.name}
              description={<>The deployment, its configuration, environment variables and address are removed for good. <strong>This cannot be undone.</strong> Prefer Stop unless deletion is required.</>}
              onConfirm={async (r, _o, typed) => {
                setNotice(null);
                try { await adminApi.deleteDeployment(id, typed, r); setNotice({ ok: true, text: "The deployment is being deleted." }); }
                catch (e) { setNotice({ ok: false, text: message(e, "The delete failed.") }); }
                await reload();
              }} />
          </div>
        )}
      </Card>
      <Card title="Activity">
        {data.detail.events.length === 0 ? <Empty title="No activity recorded" /> : (
          <ol className="timeline">
            {data.detail.events.map((e) => (
              <li key={e.id} className={`timeline-item timeline-${e.severity}`}>
                <span className="timeline-dot" aria-hidden="true" />
                <div className="timeline-body"><span className="timeline-title">{eventText(e)}</span> <span className="small muted">{formatDate(e.createdAt)}</span>{e.message && <p className="small">{e.message}</p>}</div>
              </li>
            ))}
          </ol>
        )}
      </Card>
      <Card title="Administrative actions on this deployment"><AdminActions actions={data.adminActions} /></Card>
    </>
  );
}

// ---- Logs ------------------------------------------------------------------------------------------------------------------------------------

const sources = [
  { id: "account", label: "Accounts and sign-ins" },
  { id: "deployment", label: "Deployments and runtime" },
  { id: "admin", label: "Administrative actions" },
  { id: "billing", label: "Billing (payment provider)" },
] as const;

/** A billing event that needs an administrator: refused (it did not match what AWID asked for) or a problem (a duplicate to refund, a cancellation that failed). */
function needsAttention(r: { outcome?: string; resolvedAt?: string | null }): boolean {
  return (r.outcome === "rejected" || r.outcome === "problem") && !r.resolvedAt;
}

export function AdminLogsPage() {
  const [params, setParams] = useSearchParams();
  const source = (params.get("source") ?? "account") as "account" | "deployment" | "admin" | "billing";
  const attention = source === "billing" && params.get("attention") === "1";
  const [notice, setNotice] = useState<{ ok: boolean; text: string } | null>(null);
  const q = params.get("q") ?? "", type = params.get("type") ?? "", userId = params.get("user") ?? "";
  const [draft, setDraft] = useState({ q, type, userId });
  const [older, setOlder] = useState<Record<string, unknown>[]>([]);
  const { data, error, loading, reload } = useAsync(async () => { setOlder([]); return adminApi.logs({ source, q, type, userId, limit: 100, attention: attention || undefined }); }, [source, q, type, userId, attention]);
  const rows = [...(data ?? []), ...older] as any[];

  async function more() {
    const last = rows[rows.length - 1];
    if (!last) return;
    setOlder([...older, ...(await adminApi.logs({ source, q, type, userId, before: last.id, limit: 100, attention: attention || undefined }))]);
  }

  return (
    <>
      <PageHeader title="Logs and audit" description="Sign-ins and account events, deployment activity (including runtime failures) and every administrative action. Newest first." />
      <Card>
        <div className="row" role="tablist" aria-label="Log source">
          {sources.map((s) => (
            <button key={s.id} type="button" role="tab" aria-selected={source === s.id} className={source === s.id ? "button button-small button-primary" : "button button-small"}
              onClick={() => { const n = new URLSearchParams(params); n.set("source", s.id); setParams(n); }}>{s.label}</button>
          ))}
        </div>
        <form className="admin-filters" onSubmit={(e) => { e.preventDefault(); const n = new URLSearchParams(params); for (const [k, v] of Object.entries({ q: draft.q, type: draft.type, user: draft.userId })) { if (v.trim()) n.set(k, v.trim()); else n.delete(k); } setParams(n); }}>
          <label>Search<input value={draft.q} onChange={(e) => setDraft({ ...draft, q: e.target.value })} /></label>
          <label>Type {source === "deployment" ? "(e.g. failures, stopped)" : "(prefix, e.g. user., deploy.)"}<input value={draft.type} onChange={(e) => setDraft({ ...draft, type: e.target.value })} /></label>
          <label>User id<input value={draft.userId} onChange={(e) => setDraft({ ...draft, userId: e.target.value })} /></label>
          <button type="submit" className="button button-small">Filter</button>
        </form>
        {source === "billing" && (
          <label className="row small">
            <input type="checkbox" checked={attention} onChange={(e) => { const n = new URLSearchParams(params); if (e.target.checked) n.set("attention", "1"); else n.delete("attention"); setParams(n); }} />
            Only problems that need an administrator (not resolved yet)
          </label>
        )}
        {notice && (notice.ok ? <SuccessBanner>{notice.text}</SuccessBanner> : <ErrorBanner message={notice.text} />)}
        {error && <ErrorBanner message={error} onRetry={reload} />}
        {!data && loading ? <Loading lines={5} /> : rows.length === 0 ? <Empty title="Nothing found" /> : source === "billing" ? (
          <div className="table-wrap">
            <table className="table-stack log-table">
              <thead><tr><th scope="col">When</th><th scope="col">Who</th><th scope="col">Event</th><th scope="col">What happened</th></tr></thead>
              <tbody>
                {rows.map((r) => (
                  <tr key={r.id}>
                    <td data-label="When">{formatDate(r.receivedAt)}</td>
                    <td data-label="Who">{r.userId ? <Link to={`/admin/users/${r.userId}`}>user</Link> : "—"}</td>
                    <td data-label="Event"><code>{r.eventType}</code> <strong className={needsAttention(r) ? "text-danger" : undefined}>{r.outcome}</strong><br /><span className="small muted">{r.eventId}</span></td>
                    <td data-label="What happened">
                      {r.detail ?? ""}
                      {(r.providerSubscriptionRef || r.providerTransactionRef || r.amountMinor != null) && (
                        <span className="small muted"> {[r.providerSubscriptionRef, r.providerTransactionRef, r.amountMinor != null ? `${(r.amountMinor / 100).toFixed(2)} ${r.currency ?? ""}` : null].filter(Boolean).join(" · ")}</span>
                      )}
                      {r.resolvedAt && <span className="small muted"> Resolved {formatDate(r.resolvedAt)} by {r.resolvedBy}.</span>}
                      {needsAttention(r) && (
                        <ReasonAction label="Mark resolved" description={<>Record that <code>{r.eventId}</code> was handled (for example: the payment was refunded in Paddle&apos;s dashboard). It stays in the log.</>}
                          onConfirm={async (reason) => {
                            try { await adminApi.resolveBillingEvent(r.id, reason); setNotice({ ok: true, text: "Marked resolved." }); await reload(); }
                            catch (e) { setNotice({ ok: false, text: message(e, "It could not be marked resolved.") }); }
                          }} />
                      )}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : (
          <>
            <div className="table-wrap">
              <table className="table-stack log-table">
                <thead><tr><th scope="col">When</th><th scope="col">{source === "admin" ? "Administrator" : "Who"}</th><th scope="col">What</th><th scope="col">Details</th></tr></thead>
                <tbody>
                  {rows.map((r) => (
                    <tr key={r.id}>
                      <td data-label="When">{formatDate(r.createdAt)}</td>
                      <td data-label="Who">{source === "admin" ? r.adminEmail : source === "deployment" ? (r.actor === "owner" ? <Link to={`/admin/users/${r.userId}`}>owner</Link> : r.actor) : r.email ?? r.userId ?? "—"}</td>
                      <td data-label="What"><code>{source === "admin" ? r.action : r.type}</code>{source === "deployment" && <> <Link to={`/admin/deployments/${r.deploymentId}`}>{r.deploymentName}</Link></>}</td>
                      <td data-label="Details">{source === "admin" ? <>{r.targetType} {r.targetId}: {r.changes} {r.reason && <em>— {r.reason}</em>} ({r.outcome})</> : source === "deployment" ? r.message ?? "" : <>{r.detail ?? ""} {r.ipAddress && <span className="muted">{r.ipAddress}</span>}</>}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            {rows.length % 100 === 0 && <button type="button" className="button button-small" onClick={() => void more()}>Show older</button>}
          </>
        )}
      </Card>
    </>
  );
}

// ---- Settings --------------------------------------------------------------------------------------------------------------------------------

function SettingRow({ setting, onSaved }: { setting: AdminSetting; onSaved: (text: string, ok: boolean) => void }) {
  const [value, setValue] = useState(setting.value);
  const next = setting.kind === "bool" ? (setting.value === "true" ? "false" : "true") : value;
  return (
    <div className="admin-stat">
      <strong className="small">{setting.label}</strong>
      <p className="small muted">{setting.description}</p>
      <p className="small">Now: <code>{setting.value || "(empty)"}</code>{setting.value === setting.default && <span className="muted"> (default)</span>}</p>
      {setting.kind === "text" && <input value={value} maxLength={256} onChange={(e) => setValue(e.target.value)} aria-label={setting.label} />}
      <ReasonAction
        label={setting.kind === "bool" ? (setting.value === "true" ? "Turn off" : "Turn on") : "Save"}
        danger={setting.kind === "bool" && setting.value === "true" && setting.key !== "deploy.free_plan.open"}
        description={<>Change <code>{setting.key}</code> from <code>{setting.value || "(empty)"}</code> to <code>{next || "(empty)"}</code>. It applies at once, to everyone.</>}
        onConfirm={async (reason) => {
          try { await adminApi.changeSetting(setting.key, next, reason); onSaved(`${setting.label}: changed.`, true); }
          catch (e) { onSaved(message(e, "The setting could not be changed."), false); }
        }} />
    </div>
  );
}

export function AdminSettingsPage() {
  const { data, error, loading, reload } = useAsync(() => adminApi.settings(), []);
  const { data: catalog } = useAsync(() => api.plans(), []);   // the provider's real state, as the pricing page sees it
  const [notice, setNotice] = useState<{ ok: boolean; text: string } | null>(null);
  return (
    <>
      <PageHeader title="Platform settings" description="Switches that apply at once to everyone. Every change needs a reason and is recorded." />
      {notice && (notice.ok ? <SuccessBanner>{notice.text}</SuccessBanner> : <ErrorBanner message={notice.text} />)}
      {error && <ErrorBanner message={error} onRetry={reload} />}
      {!data && loading ? <Card><Loading lines={5} /></Card> : data && (
        <>
          <Card title="Switches">
            <div className="admin-stats">
              {data.settings.map((s) => <SettingRow key={`${s.key}:${s.value}`} setting={s} onSaved={(text, ok) => { setNotice({ ok, text }); void reload(); }} />)}
            </div>
          </Card>
          <Card title="Capacity check">
            <p className="small">
              Every deployment's limits are reserved on the Runtime host (nothing is oversubscribed). A plan can be offered only when ONE account using all of that plan's deployments at
              their maximum fits in the configured tenant capacity; how many such accounts the host serves is your decision.
              {data.capacity ? <> Configured: {data.capacity.maxTenants ?? "?"} deployments, {data.capacity.maxMemoryMb ?? "?"} MB, {data.capacity.maxCpuCores ?? "?"} vCPU, {data.capacity.maxDiskMb ?? "?"} MB disk ({data.capacity.mode}); reserved now: {data.capacity.deployments} deployments, {data.capacity.reservedMemoryMb} MB, {data.capacity.reservedCpuCores} vCPU.</>
                : <> The Runtime's capacity cannot be read right now, so no plan can be turned on.</>}
            </p>
            <div className="table-wrap">
              <table className="table-stack">
                <thead><tr><th scope="col">Plan</th><th scope="col">One account at its limits</th><th scope="col">Verdict</th></tr></thead>
                <tbody>
                  {data.planCapacity.map((p) => (
                    <tr key={p.plan}>
                      <td className="cell-primary">{p.plan}</td>
                      <td data-label="Needs">{p.deployments} deployments · {p.memoryMb} MB · {p.cpuCores} vCPU · {p.diskMb} MB disk</td>
                      <td data-label="Verdict">{p.fits ? <span className="badge badge-online">fits</span> : <span className="admin-badge">does not fit</span>} <span className="small">{p.verdict}</span></td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </Card>
          <Card title="Decided by the deployment's configuration (not changeable here)">
            <dl className="details">
              <dt>DEPLOY_FREE_PREVIEW_ENABLED (ignored: Deploy needs a paid plan)</dt><dd>{data.configuration.freePreviewEnabled ? "set, ignored" : "off"}</dd>
              <dt>Registry credential issuance (REGISTRY_ENABLED)</dt><dd>{data.configuration.registryEnabled ? "on" : "off"}</dd>
              <dt>Administrators (ADMIN_USER_IDS)</dt><dd>{data.configuration.administrators}</dd>
              <dt>Online payment (payment provider)</dt><dd>{catalog === null || catalog === undefined ? "–" : catalog.paymentsAvailable ? "available: paid plans that are offered can be bought online" : "not configured: paid plans show \"coming soon\""}</dd>
            </dl>
          </Card>
        </>
      )}
    </>
  );
}
