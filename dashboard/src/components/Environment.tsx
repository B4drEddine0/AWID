import { useState } from "react";
import { api, ApiError, type EnvironmentVariable } from "../api";
import { describeDeployError, describeLoadError } from "../deploy";
import { buildChange, buildTimeNames, describeStaged, restartImpact, stageRemoval, unstage, variableCountAfter, MAX_VARIABLES, type StagedChange } from "../environment";
import { VariableEditor, VariableTable } from "./Variables";
import { Card, CommandBlock, ConfirmButton, ErrorBanner, Loading, useAsync, WarningBanner } from "./ui";

type Loaded = { kind: "ok"; variables: EnvironmentVariable[]; max: number } | { kind: "unsupported" };

async function loadEnvironment(id: string): Promise<Loaded> {
  try {
    const view = await api.deploymentEnvironment(id);
    return { kind: "ok", variables: view.variables, max: view.max || MAX_VARIABLES };
  } catch (e) {
    // The deployment itself loaded (this card is on its page), so a 404 here means the platform has no environment API yet.
    if (e instanceof ApiError && e.status === 404) return { kind: "unsupported" };
    throw new Error(describeLoadError(e, "Could not load the environment variables."));
  }
}

/**
 * The runtime environment variables of a deployment. Secret values are NEVER shown (the platform does not send them); plain values are. Changes are lined up and saved TOGETHER:
 * saving is one request, which the platform applies as one restart, health-checked and rolled back when the new version does not become healthy.
 */
export function EnvironmentSection({ deploymentId, deploymentName, port, emailVerified, blockedReason, onApplied, onUncertainOutcome }: {
  deploymentId: string;
  deploymentName: string;
  /** The port AWID sends traffic to. */
  port?: number;
  emailVerified: boolean;
  /** Why nothing can be saved right now (an update is running, the deployment is being deleted); null when it can. */
  blockedReason: string | null;
  /** The platform said the change was applied. */
  onApplied: (summary: string) => void;
  /** The request failed in a way that does not say whether it took effect: the page checks the deployment itself and reports. */
  onUncertainOutcome: () => void;
}) {
  const env = useAsync(() => loadEnvironment(deploymentId), [deploymentId]);
  const [staged, setStaged] = useState<StagedChange[]>([]);
  const [failure, setFailure] = useState<{ message: string; problems: string[] } | null>(null);
  // "Change" on a row asks the editor below to open on that variable.
  const [editRequest, setEditRequest] = useState<{ name: string; n: number } | null>(null);

  if (env.error && !env.data) return <Card title="Runtime variables"><ErrorBanner message={env.error} onRetry={env.reload} /></Card>;
  if (!env.data) return <Card title="Runtime variables"><Loading lines={3} label="Loading the environment variables…" /></Card>;

  if (env.data.kind === "unsupported") {
    return (
      <Card title="Runtime variables">
        <p className="section-note">This platform version cannot manage environment variables from the dashboard yet. Use the AWID CLI:</p>
        <CommandBlock command="awid deploy env list" />
      </Card>
    );
  }

  const { variables, max } = env.data;
  const cannot = !emailVerified ? "Verify your email address to change environment variables." : blockedReason;

  const portStaged = staged.find((c) => c.name === "PORT");
  const portChange = portStaged && "value" in portStaged && port !== undefined && portStaged.value !== String(port) ? portStaged.value || "nothing" : null;

  async function save() {
    setFailure(null);
    try {
      const result = await api.changeDeploymentEnvironment(deploymentId, buildChange(staged));
      setStaged([]);
      await env.reload();
      onApplied(result.changed
        ? `The environment of "${deploymentName}" was saved and the deployment was restarted once: the new version is starting.`
        : (result.message ?? "Nothing changed, so the deployment was not restarted."));
    } catch (e) {
      const info = describeDeployError(e, "update");
      if (info.ambiguous) {
        setStaged([]);
        onUncertainOutcome();
        return;
      }
      // The environment may have changed under us (another save, the CLI): show what is there now, keep what was lined up.
      if (e instanceof ApiError && e.status === 409) await env.reload();
      setFailure({ message: info.message, problems: info.problems });
    }
  }

  return (
    <Card title="Runtime variables">
      <div className="stack">
        <p className="section-note">
          <strong>Runtime variables:</strong> Used when your application starts. Changes restart the running container and do not require rebuilding the image.
          Every process of the app sees them, whatever it is written in. <strong>Secret values are never shown</strong>, here or anywhere else: once saved they can only be replaced or removed.
          Changes are lined up below and saved together; saving restarts the deployment <strong>once</strong>.
        </p>

        {failure && (
          <div className="stack">
            <ErrorBanner message={failure.message} />
            {failure.problems.length > 0 && <ul className="section-note">{failure.problems.map((p) => <li key={p}>{p}</li>)}</ul>}
          </div>
        )}

        <VariableTable variables={variables} empty="No runtime variables" staged={staged} disabled={Boolean(cannot)}
          onChange={(name) => { setFailure(null); setEditRequest({ name, n: Date.now() }); }} onRemove={(name) => { setFailure(null); setStaged((s) => stageRemoval(s, name)); }} onUndo={(name) => setStaged((s) => unstage(s, name))} />

        <VariableEditor kind="runtime" placeholder="DATABASE_URL" variables={variables} disabled={Boolean(cannot)} staged={staged} setStaged={setStaged} max={max} request={editRequest} />

        {staged.length > 0 && (
          <div className="stack" role="region" aria-label="Changes to save">
            <p><strong>{staged.length} change{staged.length === 1 ? "" : "s"} lined up</strong></p>
            <ul className="section-note">{staged.map((c) => <li key={c.name}>{describeStaged(c)}</li>)}</ul>
            {buildTimeNames(staged).length > 0 && (
              <WarningBanner>
                <strong>{buildTimeNames(staged).join(", ")}</strong> {buildTimeNames(staged).length === 1 ? "is" : "are"} compiled into your browser code when the image is BUILT, so changing {buildTimeNames(staged).length === 1 ? "it" : "them"} here does not change
                what visitors receive. Add {buildTimeNames(staged).length === 1 ? "it" : "them"} to <strong>Build variables</strong> below. (Server code still reads them here at run time.)
              </WarningBanner>
            )}
            {portChange !== null && (
              <WarningBanner>
                You set <code>PORT</code> to {portChange}, but AWID sends traffic to port {port}. If your app listens on <code>PORT</code>, use {port}, or change the deployment's port too.
              </WarningBanner>
            )}
            <p className="section-note">{restartImpact(deploymentName, staged.length)}</p>
            <div className="row">
              {cannot
                ? <span className="small muted">{cannot}</span>
                : <ConfirmButton danger={false} small={false} label="Save and restart" confirmLabel="Save and restart" message={`"${deploymentName}" restarts once now and is briefly unavailable.`} onConfirm={save} />}
              <button type="button" className="button" onClick={() => { setStaged([]); setFailure(null); }}>Discard changes</button>
              <span className="small muted">{variableCountAfter(variables, staged)} of {max} variables after saving</span>
            </div>
          </div>
        )}

        <p className="small muted">
          A <code>.env</code> file on your machine is never sent or read by itself: import it above, or run <code>awid deploy env set --from-file .env</code>.
        </p>
      </div>
    </Card>
  );
}
