import { useCallback, useEffect, useRef, useState } from "react";
import { Link, useLocation, useNavigate, useParams } from "react-router-dom";
import { api, ApiError, type Deployment } from "../api";
import { Card, ConfirmButton, DeploymentAddress, DeploymentStatus, Empty, ErrorBanner, Loading, PageHeader, RefreshWarning, SuccessBanner, useAsync, usePolling, WarningBanner } from "../components/ui";
import { describeDeployError, describeLoadError, pollInterval, statusInfo } from "../deploy";
import { formatDate, formatRelative } from "../format";

const tailChoices = [100, 500, 1000, 5000];

/** The deployment, or null when the platform has no such deployment (never created, not yours, or fully removed). */
async function loadDeployment(id: string): Promise<{ deployment: Deployment | null }> {
  try {
    return { deployment: await api.deployment(id) };
  } catch (e) {
    if (e instanceof ApiError && e.status === 404) return { deployment: null };
    throw new Error(describeLoadError(e, "Could not load the deployment."));
  }
}

function logsError(e: unknown): string {
  if (e instanceof ApiError && e.status === 404) return "Logs are not available for this deployment. It may not be running, or it has been removed.";
  return describeLoadError(e, "Could not load the logs.");
}

/** Recent log output of a deployment: a snapshot, refreshed on request. */
function Logs({ id }: { id: string }) {
  const [tail, setTail] = useState(100);
  const [text, setText] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [updatedAt, setUpdatedAt] = useState<Date | null>(null);
  const output = useRef<HTMLPreElement>(null);

  const load = useCallback(async () => {
    setLoading(true);
    try {
      setText(await api.deploymentLogs(id, tail));
      setError(null);
      setUpdatedAt(new Date());
    } catch (e) {
      setError(logsError(e));
    } finally {
      setLoading(false);
    }
  }, [id, tail]);

  useEffect(() => {
    void load();
  }, [load]);

  // New output is at the end: keep the view there.
  useEffect(() => {
    if (output.current) output.current.scrollTop = output.current.scrollHeight;
  }, [text]);

  return (
    <Card
      title="Logs"
      actions={(
        <div className="row">
          <label className="row small">
            <span>Lines</span>
            <select aria-label="Lines" value={tail} onChange={(e) => setTail(Number(e.target.value))}>
              {tailChoices.map((n) => <option key={n} value={n}>{n}</option>)}
            </select>
          </label>
          <button type="button" className="button button-small" disabled={loading} onClick={() => void load()}>{loading ? "Refreshing…" : "Refresh logs"}</button>
        </div>
      )}
    >
      {error && <ErrorBanner message={error} onRetry={() => void load()} />}
      {text === null && loading && !error ? <Loading label="Loading logs…" lines={4} /> : text !== null && (
        text.trim() === ""
          ? <Empty title="No log output yet">Output appears here once your app writes to its standard output or error.</Empty>
          : <pre ref={output} className="log-output" role="log" aria-label="Deployment logs" tabIndex={0}>{text}</pre>
      )}
      {updatedAt && <p className="small muted">Showing the last {tail} lines as of {updatedAt.toLocaleTimeString()}.</p>}
    </Card>
  );
}

export function DeploymentPage() {
  const { id = "" } = useParams();
  const navigate = useNavigate();
  const location = useLocation();
  const { data, error, loading, reload } = useAsync(() => loadDeployment(id), [id]);
  const [actionError, setActionError] = useState<string | null>(null);
  // A delete was asked for from this page (answered 202 or 404): "deleted" may be said once the platform's record agrees.
  const [deleteRequested, setDeleteRequested] = useState(false);
  // The delete was answered 202: recorded, NOT confirmed. Pending whatever status the record shows (a deployment whose start failed keeps "failed").
  const [deletePending, setDeletePending] = useState(false);

  const [notice] = useState(() => (location.state as { notice?: string } | null)?.notice ?? null);
  useEffect(() => {
    if (notice) navigate(location.pathname, { replace: true, state: null });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const deployment = data?.deployment ?? null;
  usePolling(reload, pollInterval(deployment?.status));

  async function remove(name: string) {
    setActionError(null);
    try {
      const outcome = await api.deleteDeployment(id);
      if (outcome === "deleted") {
        navigate("/dashboard/deploy", { state: { notice: `Deployment "${name}" was deleted.` } });
        return;
      }
      // HTTP 202: recorded, not confirmed. It is NOT deleted yet; the page keeps checking.
      setDeleteRequested(true);
      setDeletePending(true);
      await reload();
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) {
        setDeleteRequested(true);
        await reload();
        return;
      }
      const info = describeDeployError(e, "delete");
      // The outcome is unknown: look at the deployment again BEFORE telling the user what to do next, so the status shown is the current one.
      if (info.ambiguous) await reload();
      setActionError(info.message);
    }
  }

  const back = <p><Link to="/dashboard/deploy">← All deployments</Link></p>;

  // Only a page that has nothing to show is replaced by the error. Once it has loaded, a failed refresh is a warning on top of what is already there:
  // the logs and the status stay, and so does everything else the user is looking at.
  if (error && !data) {
    return <>{back}<PageHeader title="Deployment" /><Card><ErrorBanner message={error} onRetry={reload} /></Card></>;
  }
  if (!data && loading) {
    return <>{back}<PageHeader title="Deployment" /><Card><Loading lines={4} /></Card></>;
  }
  const refreshWarning = error ? <RefreshWarning message={error} onRetry={reload} /> : null;

  // Gone: a deployment we asked to delete that the platform no longer has, or one that never existed.
  if (!deployment) {
    return (
      <>
        {back}
        <PageHeader title="Deployment" />
        {refreshWarning}
        {deleteRequested
          ? <SuccessBanner>The deployment was deleted.</SuccessBanner>
          : <Card><Empty title="Deployment not found">It does not exist, or it belongs to another account.</Empty></Card>}
      </>
    );
  }

  const info = statusInfo(deployment.status);
  // The platform confirmed the teardown of a deletion requested from this page: its record then reads "stopped".
  const deleted = deleteRequested && deployment.status === "stopped";
  // Pending: the record says "deleting", or the delete was answered 202 (which holds even when the record keeps another status, such as "failed").
  const deleting = (deployment.status === "deleting" || deletePending) && !deleted;

  return (
    <>
      {back}
      <PageHeader title={deployment.name} description={`Deployment ${deployment.deploymentId}`} />
      {refreshWarning}
      {notice && <SuccessBanner>{notice}</SuccessBanner>}
      {actionError && <ErrorBanner message={actionError} />}
      {deleted && <SuccessBanner>The deployment was deleted. The platform has confirmed that it is gone.</SuccessBanner>}
      {deleting && (
        <WarningBanner>
          <strong>Deletion is pending.</strong> The platform has recorded your request but has not confirmed that the deployment is gone, so it is <strong>not deleted yet</strong>.
          It completes automatically, and this page keeps checking.
        </WarningBanner>
      )}

      <Card
        title="Status"
        actions={<button type="button" className="button button-small" disabled={loading} onClick={() => void reload()}>{loading ? "Checking…" : "Check again"}</button>}
      >
        <dl className="details">
          <dt>Status</dt>
          <dd><DeploymentStatus status={deployment.status} />{info.description && <span className="small muted"> {info.description}</span>}</dd>
          <dt>Address</dt>
          <dd>
            <DeploymentAddress url={deployment.publicUrl} />
          </dd>
          <dt>Created</dt>
          <dd>{formatDate(deployment.createdAt)} ({formatRelative(deployment.createdAt)})</dd>
          {typeof deployment.restartCount === "number" && (<><dt>Restarts</dt><dd>{deployment.restartCount}</dd></>)}
          {deployment.lastError && (<><dt>Last error</dt><dd>{deployment.lastError}</dd></>)}
        </dl>
      </Card>

      {!deleted && <Logs id={deployment.deploymentId} />}

      {!deleted && (
        <Card title="Delete this deployment">
          <p className="section-note">
            The container is stopped and removed, and {deployment.publicUrl} stops answering. This cannot be undone. Your image stays in the registry, so you can deploy it again.
          </p>
          <div className="row">
            {deleting
              ? <button type="button" className="button button-small" onClick={() => void remove(deployment.name)}>Retry deletion</button>
              : <ConfirmButton label="Delete deployment" confirmLabel="Delete deployment" message={`"${deployment.name}" is stopped and removed now.`} onConfirm={() => remove(deployment.name)} />}
          </div>
        </Card>
      )}
    </>
  );
}
