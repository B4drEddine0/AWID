import { useCallback, useEffect, useRef, useState } from "react";
import { Link, useLocation, useNavigate, useParams } from "react-router-dom";
import { api, ApiError, type Deployment } from "../api";
import { useAuth } from "../auth";
import { AddressSection } from "../components/Address";
import { BuildVariablesSection } from "../components/BuildVariables";
import { EnvironmentSection } from "../components/Environment";
import { DomainsSection } from "../components/Domains";
import { LifecycleCard } from "../components/Lifecycle";
import { Timeline } from "../components/Timeline";
import { UpdateSection } from "../components/UpdateDeployment";
import { Breakable, Card, ConfirmButton, DeploymentAddress, DeploymentStatus, Empty, ErrorBanner, Loading, PageHeader, RefreshWarning, SuccessBanner, useAsync, usePolling, WarningBanner } from "../components/ui";
import { describeDeployError, describeLoadError, displayStatus, failureHelp, isStopped, pollInterval, resolveUnconfirmedUpdate, resourcesText, shortImageRef, statusInfo } from "../deploy";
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

/** An update whose answer was lost: what the record looked like when it was sent, and when. The page then reads the record until it can say what became of it. */
interface UnconfirmedUpdate { before: Deployment; sentAt: number; gaveUp: boolean; kind: "update" | "restart" }

export function DeploymentPage() {
  const { id = "" } = useParams();
  const navigate = useNavigate();
  const location = useLocation();
  const { user } = useAuth();
  const { data, error, loading, reload } = useAsync(() => loadDeployment(id), [id]);
  const [actionError, setActionError] = useState<string | null>(null);
  const [unconfirmed, setUnconfirmed] = useState<UnconfirmedUpdate | null>(null);
  // What became of an update, once known (applied, did not take effect): shown until the next one.
  const [updateResult, setUpdateResult] = useState<{ ok: boolean; text: string } | null>(null);
  const notUpdatingSince = useRef<number | null>(null);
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
  // While the outcome of an update is not known the record is read as often as for a deployment that is changing.
  usePolling(reload, pollInterval(unconfirmed ? "updating" : deployment?.status));

  // Each time the record is read: decide what became of an update whose answer was lost. Its updatedAt moves only when an update succeeds (see resolveUnconfirmedUpdate).
  useEffect(() => {
    if (!deployment || !unconfirmed) {
      notUpdatingSince.current = null;
      return;
    }
    const now = Date.now();
    if (deployment.status.toLowerCase() === "updating") notUpdatingSince.current = null;
    else notUpdatingSince.current ??= now;
    const resolution = resolveUnconfirmedUpdate(deployment, unconfirmed.before, {
      notUpdatingForMs: notUpdatingSince.current === null ? 0 : now - notUpdatingSince.current,
      elapsedMs: now - unconfirmed.sentAt,
    });
    if (resolution === "applied") {
      setUnconfirmed(null);
      setUpdateResult({ ok: true, text: unconfirmed.kind === "restart" ? "The restart was carried out: the new container is starting." : "The update was applied: the new version is starting." });
    } else if (resolution === "not-applied") {
      setUnconfirmed(null);
      setUpdateResult({ ok: false, text: unconfirmed.kind === "restart"
        ? `The restart did not take effect: the previous container is still the one running.${deployment.lastError ? ` ${deployment.lastError}` : ""} You can restart again.`
        : `The update did not take effect: the previous version is still the one deployed.${deployment.lastError ? ` ${deployment.lastError}` : ""} You can update again.` });
    } else if (resolution === "unconfirmed" && !unconfirmed.gaveUp) {
      setUnconfirmed({ ...unconfirmed, gaveUp: true });
    }
    // Only a fresh reading of the deployment decides.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [data]);

  // A restart is an update that changes nothing: the same answers, the same unknown outcome, and the same way of finding out what became of it (updatedAt moves when it succeeds).
  async function restart() {
    if (!deployment) return;
    setActionError(null);
    setUpdateResult(null);
    try {
      const restarted = await api.restartDeployment(id);
      setUnconfirmed(null);
      setUpdateResult({ ok: true, text: `"${restarted.name}" was restarted: the new container is starting.` });
      await reload();
    } catch (e) {
      const info = describeDeployError(e, "restart");
      if (info.ambiguous) {
        setUnconfirmed({ before: deployment, sentAt: Date.now(), gaveUp: false, kind: "restart" });
        await reload();
        return;
      }
      setActionError([info.message, ...info.problems].join(" "));
    }
  }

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

  const shownStatus = displayStatus(deployment);
  const info = statusInfo(shownStatus);
  const stopped = isStopped(deployment);
  const help = failureHelp(deployment);
  // The platform confirmed the teardown of a deletion requested from this page: its record then reads "stopped".
  const deleted = deleteRequested && deployment.status === "stopped";
  // Pending: the record says "deleting", or the delete was answered 202 (which holds even when the record keeps another status, such as "failed").
  const deleting = (deployment.status === "deleting" || deletePending) && !deleted;
  const updating = deployment.status.toLowerCase() === "updating";
  // Why a new update cannot be started now: another is running (here or from the CLI), the last one's outcome is not known yet, or the deployment is going away.
  const updateBlocked = deleting || deleted ? "This deployment is being deleted."
    : unconfirmed ? `The previous ${unconfirmed.kind} has not been confirmed yet.`
    : updating ? "Another update is in progress."
    : stopped ? "This deployment is stopped. Start it first to change it."
    : null;
  // Stop and Start are refused while another change runs or the deployment is going away (a stopped deployment can always be started).
  const lifecycleBlocked = deleting || deleted ? "Stop and start are not available while the deployment is deleted."
    : unconfirmed ? `Stop and start are available again once the ${unconfirmed.kind} is confirmed.`
    : updating ? "Stop and start are available again once the update has finished."
    : null;
  const restartBlocked = !user?.emailVerifiedAt ? "Verify your email address to restart deployments." : updateBlocked;
  const resources = resourcesText(deployment);
  const envNames = deployment.envVarNames ?? [];

  return (
    <>
      {back}
      <PageHeader title={deployment.name} description={`Deployment ${deployment.deploymentId}`} />
      {refreshWarning}
      {notice && <SuccessBanner>{notice}</SuccessBanner>}
      {actionError && <ErrorBanner message={actionError} />}
      {updateResult && (updateResult.ok ? <SuccessBanner>{updateResult.text}</SuccessBanner> : <ErrorBanner message={updateResult.text} />)}
      {unconfirmed && !unconfirmed.gaveUp && (
        <WarningBanner>
          <strong>The {unconfirmed.kind} was sent, but the platform did not confirm it.</strong> It may still be running, or it may already have finished. This page is checking the deployment
          and will say what happened. <strong>Do not send the {unconfirmed.kind} again</strong> until it does.
        </WarningBanner>
      )}
      {unconfirmed?.gaveUp && (
        <WarningBanner>
          <strong>The outcome of the {unconfirmed.kind} is still not confirmed.</strong> The deployment has not finished updating, or could not be read. The {unconfirmed.kind} was not repeated and may still be running or may
          have finished; this page keeps checking. Do not send it again until the status is no longer Updating.
        </WarningBanner>
      )}
      {updating && !unconfirmed && (
        <WarningBanner>
          <strong>An update is in progress.</strong> The new version is being applied; if it cannot start or does not become healthy, the previous version is restored automatically. This page keeps checking.
        </WarningBanner>
      )}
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
          <dd><DeploymentStatus status={shownStatus} />{info.description && <span className="small muted"> {info.description}</span>}</dd>
          <dt>Address</dt>
          <dd>
            <DeploymentAddress url={deployment.publicUrl} />
          </dd>
          <dt>Created</dt>
          <dd>{formatDate(deployment.createdAt)} ({formatRelative(deployment.createdAt)})</dd>
          {deployment.updatedAt && (<><dt>Last updated</dt><dd>{formatDate(deployment.updatedAt)} ({formatRelative(deployment.updatedAt)})</dd></>)}
          {typeof deployment.restartCount === "number" && (<><dt>Restarts</dt><dd>{deployment.restartCount}</dd></>)}
          {deployment.lastError && (<><dt>Last error</dt><dd>{deployment.lastError}</dd></>)}
        </dl>
        {help.length > 0 && (
          <div className="guidance" role="note" aria-label="What to do">
            <strong>What to do</strong>
            <ul>{help.map((h) => <li key={h}>{h}</li>)}</ul>
          </div>
        )}
      </Card>

      {(deployment.imageRef || resources) && (
        <Card title={updating ? "Configuration being applied" : "Configuration"}>
          <dl className="details">
            {deployment.imageRef && (<><dt>Image</dt><dd><Breakable text={shortImageRef(deployment.imageRef, user?.id ?? "")} /></dd></>)}
            {resources && (<><dt>Resources</dt><dd>{resources}</dd></>)}
            {typeof deployment.port === "number" && (<><dt>Port</dt><dd>{deployment.port}</dd></>)}
            {deployment.healthCheckPath && (<><dt>Health check</dt><dd><code>{deployment.healthCheckPath}</code></dd></>)}
            {deployment.envVarNames && (
              <>
                <dt>Runtime variables</dt>
                <dd>
                  {envNames.length === 0
                    ? "None."
                    : <>{envNames.map((n, i) => <span key={n}>{i > 0 && ", "}<code>{n}</code></span>)} <span className="small muted">(values are never shown)</span></>}
                </dd>
              </>
            )}
          </dl>
        </Card>
      )}

      {!deleted && (
        <AddressSection
          deploymentId={deployment.deploymentId}
          emailVerified={Boolean(user?.emailVerifiedAt)}
          blockedReason={deleting ? "This deployment is being deleted." : unconfirmed || updating ? "The subdomain can be changed once the update has finished." : null}
          onChanged={(text) => { setUpdateResult({ ok: true, text }); void reload(); }}
        />
      )}

      {!deleted && !stopped && <Logs id={deployment.deploymentId} />}

      {!deleted && <Timeline deploymentId={deployment.deploymentId} refreshKey={data} />}

      {!deleted && (
        <LifecycleCard
          deployment={deployment}
          emailVerified={Boolean(user?.emailVerifiedAt)}
          blockedReason={lifecycleBlocked}
          onChanged={() => void reload()}
        />
      )}

      {!deleted && (
        <EnvironmentSection
          deploymentId={deployment.deploymentId}
          deploymentName={deployment.name}
          port={deployment.port ?? undefined}
          emailVerified={Boolean(user?.emailVerifiedAt)}
          blockedReason={updateBlocked}
          onApplied={(text) => {
            setUnconfirmed(null);
            setUpdateResult({ ok: true, text });
            void reload();
          }}
          onUncertainOutcome={() => {
            setUpdateResult(null);
            setUnconfirmed({ before: deployment, sentAt: Date.now(), gaveUp: false, kind: "update" });
            void reload();
          }}
        />
      )}

      {!deleted && deployment.imageRef && (
        <BuildVariablesSection
          deploymentId={deployment.deploymentId}
          reported={deployment.buildVariables}
          emailVerified={Boolean(user?.emailVerifiedAt)}
          blockedReason={updateBlocked}
          onDeployed={() => void reload()}
        />
      )}

      {!deleted && (
        <UpdateSection
          deployment={deployment}
          userId={user?.id ?? ""}
          emailVerified={Boolean(user?.emailVerifiedAt)}
          blockedReason={updateBlocked}
          onApplied={(updated) => {
            setUnconfirmed(null);
            setUpdateResult({ ok: true, text: `The update was applied: "${updated.name}" is starting the new version.` });
            void reload();
          }}
          onUncertainOutcome={() => {
            setUpdateResult(null);
            setUnconfirmed({ before: deployment, sentAt: Date.now(), gaveUp: false, kind: "update" });
            void reload();
          }}
        />
      )}

      {!deleted && <DomainsSection deploymentId={deployment.deploymentId} publicUrl={deployment.publicUrl} emailVerified={Boolean(user?.emailVerifiedAt)} />}

      {!deleted && !stopped && (
        <Card title="Restart this deployment">
          <p className="section-note">
            Replaces the running container with a new one from the same image and settings; your environment variables are kept and the address stays the same. The app is briefly unavailable,
            and if the new container cannot start, the previous one is restored. Use it too when the app has stopped or keeps crashing; if the platform no longer holds the deployment at all, it says so and nothing is changed.
          </p>
          <div className="row">
            {restartBlocked
              ? <span className="small muted">{restartBlocked}</span>
              : <ConfirmButton danger={false} label="Restart deployment" confirmLabel="Restart deployment" message={`"${deployment.name}" is restarted now and is briefly unavailable.`} onConfirm={() => restart()} />}
          </div>
        </Card>
      )}

      {!deleted && (
        <Card title="Delete this deployment">
          <p className="section-note">
            The deployment is removed for good: its container, configuration, environment variables and address. This cannot be undone (to pause it instead, use Stop). Your image stays
            in the registry, so you can deploy it again.
          </p>
          <div className="row">
            {deleting
              ? <button type="button" className="button button-small" onClick={() => void remove(deployment.name)}>Retry deletion</button>
              : <ConfirmButton label="Delete deployment" confirmLabel="Delete deployment" message={updating ? `"${deployment.name}" is stopped and removed now. The update in progress is cancelled.` : `"${deployment.name}" is stopped and removed now.`} onConfirm={() => remove(deployment.name)} />}
          </div>
        </Card>
      )}
    </>
  );
}
