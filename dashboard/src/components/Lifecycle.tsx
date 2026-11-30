import { useState } from "react";
import { api, type Deployment } from "../api";
import { describeDeployError, isStopped } from "../deploy";
import { formatDate, formatRelative } from "../format";
import { Card, ConfirmButton, ErrorBanner, SuccessBanner } from "./ui";

/**
 * Stop and Start a deployment WITHOUT deleting it. Stop keeps the deployment, its configuration, environment variables, address and history; only its container goes (it uses no
 * resources while stopped). Start runs it again from the saved configuration. Delete stays separate and is the only way to remove a deployment.
 */
export function LifecycleCard({ deployment, emailVerified, blockedReason, onChanged }: {
  deployment: Deployment;
  emailVerified: boolean;
  /** Why neither action can be taken now (an update in progress, a deletion), or null. */
  blockedReason: string | null;
  onChanged: () => void;
}) {
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const stopped = isStopped(deployment);
  const status = deployment.status.toLowerCase();
  const byAdmin = deployment.stoppedBy === "admin";

  async function stop() {
    setError(null);
    setNotice(null);
    try {
      const result = await api.stopDeployment(deployment.deploymentId);
      setNotice(result.pending
        ? "The stop is recorded and is being completed. The deployment stays stopped; this page shows when it is done."
        : `"${deployment.name}" is stopped. Nothing was deleted: start it again whenever you want.`);
    } catch (e) {
      const info = describeDeployError(e, "stop");
      setError(info.message);
    } finally {
      onChanged();
    }
  }

  async function start() {
    setError(null);
    setNotice(null);
    try {
      await api.startDeployment(deployment.deploymentId);
      setNotice(`"${deployment.name}" is starting with its saved configuration and environment variables.`);
    } catch (e) {
      const info = describeDeployError(e, "start");
      setError(info.message);
    } finally {
      onChanged();
    }
  }

  const reason = !emailVerified ? "Verify your email address to stop or start deployments." : blockedReason;

  return (
    <Card title={stopped ? "Start this deployment" : "Stop this deployment"}>
      {notice && <SuccessBanner>{notice}</SuccessBanner>}
      {error && <ErrorBanner message={error} />}
      {stopped ? (
        <>
          <p className="section-note">
            Stopped {deployment.stoppedSince ? <>{formatDate(deployment.stoppedSince)} ({formatRelative(deployment.stoppedSince)})</> : null}
            {byAdmin ? " by an administrator." : "."} Its configuration, environment variables, address and history are kept, and it uses no resources while stopped.
          </p>
          {byAdmin ? (
            <p className="small muted">An administrator stopped this deployment, so it cannot be started from here. Contact support if you think this is a mistake.</p>
          ) : status === "stopping" ? (
            <p className="small muted">The stop is being completed. Start becomes available once it is done.</p>
          ) : (
            <div className="row">
              {reason
                ? <span className="small muted">{reason}</span>
                : <ConfirmButton danger={false} label="Start deployment" confirmLabel="Start deployment" message={`"${deployment.name}" is started from its saved configuration.`} onConfirm={() => start()} />}
            </div>
          )}
        </>
      ) : (
        <>
          <p className="section-note">
            Stops the app without deleting anything: {deployment.publicUrl} stops answering and the deployment uses no resources until you start it again. Its configuration, environment
            variables, address and history are kept. To remove the deployment for good, use Delete below.
          </p>
          <div className="row">
            {reason
              ? <span className="small muted">{reason}</span>
              : <ConfirmButton danger={false} label="Stop deployment" confirmLabel="Stop deployment" message={`"${deployment.name}" stops answering now. Nothing is deleted.`} onConfirm={() => stop()} />}
          </div>
        </>
      )}
    </Card>
  );
}
