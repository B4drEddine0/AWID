import { useEffect, useRef, useState } from "react";
import { api, ApiError, type BuildVariables, type BuildVariablesInfo, type ImageBuild } from "../api";
import { describeDeployError, describeLoadError } from "../deploy";
import { isPublicBuildName } from "../envNames";
import { buildChange, describeStaged, MAX_VARIABLES, stageRemoval, unstage, variableCountAfter, type StagedChange } from "../environment";
import { formatDate, formatRelative } from "../format";
import { Card, CommandBlock, ConfirmButton, ErrorBanner, Loading, useAsync, usePolling, WarningBanner } from "./ui";
import { VariableEditor, VariableTable } from "./Variables";

/** null: this platform version keeps no build variables. */
async function load(id: string): Promise<{ info: BuildVariablesInfo | null }> {
  try {
    return { info: await api.buildVariables(id) };
  } catch (e) {
    if (e instanceof ApiError && e.status === 404) return { info: null };
    throw new Error(describeLoadError(e, "Could not load the build variables."));
  }
}

const buildLabels: Record<ImageBuild["status"], { label: string; tone: string }> = {
  queued: { label: "Waiting to build", tone: "warning" },
  building: { label: "Building the image", tone: "warning" },
  deploying: { label: "Deploying the new image", tone: "warning" },
  succeeded: { label: "Built and deployed", tone: "online" },
  failed: { label: "Failed", tone: "danger" },
  canceled: { label: "Cancelled", tone: "neutral" },
};
const isActive = (b: ImageBuild | undefined) => b !== undefined && (b.status === "queued" || b.status === "building" || b.status === "deploying");

/**
 * The build variables of a deployment: used while its IMAGE is built, never given to the running app. Saving a change is never a restart: it builds a new image from the source saved with
 * the last push and deploys it, or, without a saved source, keeps the variables for the owner's next push.
 */
export function BuildVariablesSection({ deploymentId, reported, emailVerified, blockedReason, onDeployed }: {
  deploymentId: string;
  /** The names the CLI reported with the push that built the image. */
  reported: BuildVariables | null | undefined;
  emailVerified: boolean; blockedReason: string | null;
  /** A build ended: the deployment may run another image now. */
  onDeployed: () => void;
}) {
  const loaded = useAsync(() => load(deploymentId), [deploymentId]);
  const [staged, setStaged] = useState<StagedChange[]>([]);
  const [failure, setFailure] = useState<{ message: string; problems: string[] } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [request, setRequest] = useState<{ name: string; n: number } | null>(null);
  const info = loaded.data?.info ?? null;
  const latest = info?.builds[0];
  const active = isActive(latest);
  usePolling(() => { if (loaded.data?.info !== null) void loaded.reload(); }, active ? 4000 : 30_000);

  // When a build that was running has ended, the page reads the deployment again: its image, status and history changed.
  const running = useRef<string | null>(null);
  useEffect(() => {
    if (active) running.current = latest!.id;
    else if (running.current) { running.current = null; setNotice(null); onDeployed(); }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [loaded.data]);

  const title = "Build variables";
  if (loaded.error && !loaded.data) return <Card title={title}><ErrorBanner message={loaded.error} onRetry={loaded.reload} /></Card>;
  if (!loaded.data) return <Card title={title}><Loading lines={3} label="Loading the build variables…" /></Card>;
  if (!info) {
    return (
      <Card title={title}>
        <p className="section-note">This platform version cannot manage build variables from the dashboard yet. Put them in <code>awid.toml</code> under <code>[build.args]</code> and push:</p>
        <CommandBlock command="awid deploy push" />
      </Card>
    );
  }

  const max = info.max || MAX_VARIABLES;
  const ready = info.automatic.state === "ready";
  const cannot = !emailVerified ? "Verify your email address to change build variables." : null;

  async function run(action: () => Promise<string | null>) {
    setFailure(null);
    setNotice(null);
    try {
      setNotice(await action());
      await loaded.reload();
    } catch (e) {
      const said = describeDeployError(e, "update");
      setFailure(said.ambiguous
        ? { message: "The platform did not confirm it. What is shown below is what it has now; check it before you try again.", problems: [] }
        : { message: said.message, problems: said.problems });
      await loaded.reload();
    }
  }
  const save = () => run(async () => {
    const result = await api.changeBuildVariables(deploymentId, buildChange(staged));
    setStaged([]);
    return result.message;
  });

  return (
    <Card title={title}>
      <div className="stack">
        <p className="section-note">
          <strong>Build variables:</strong> Used when your application is built. Changes require a new image build and deployment.
          Your running app does not see them: add what it reads while it runs to <strong>Runtime variables</strong>.
        </p>

        {failure && (
          <div className="stack">
            <ErrorBanner message={failure.message} />
            {failure.problems.length > 0 && <ul className="section-note">{failure.problems.map((p) => <li key={p}>{p}</li>)}</ul>}
          </div>
        )}
        {notice && <p role="status">{notice}</p>}
        {latest && <LatestBuild deploymentId={deploymentId} build={latest} onCancel={() => run(async () => { await api.cancelBuild(deploymentId, latest.id); return null; })} />}
        {info.pending && !active && (
          <WarningBanner>
            <strong>The running image does not have your latest build variables yet.</strong> {info.automatic.message ?? "Build the image to apply them."}
          </WarningBanner>
        )}

        <VariableTable variables={info.variables} staged={staged} disabled={Boolean(cannot)} empty="No build variables"
          note={(v) => noteOf(info, v.name)}
          onChange={(name) => { setFailure(null); setRequest({ name, n: Date.now() }); }} onRemove={(name) => { setFailure(null); setStaged((s) => stageRemoval(s, name)); }} onUndo={(name) => setStaged((s) => unstage(s, name))} />
        <VariableEditor kind="build" placeholder="VITE_API_URL" variables={info.variables} disabled={Boolean(cannot)} staged={staged} setStaged={setStaged} max={max} request={request} />

        {staged.length > 0 && (
          <div className="stack" role="region" aria-label="Build changes to save">
            <p><strong>{staged.length} change{staged.length === 1 ? "" : "s"} lined up</strong></p>
            <ul className="section-note">{staged.map((c) => <li key={c.name}>{describeStaged(c)}</li>)}</ul>
            <p className="section-note">
              {ready
                ? "Saving builds a new image from the source of your last push and deploys it. Your app keeps serving the current version until the new one is ready; if the build fails, nothing changes."
                : `Saving keeps the variables but builds nothing. ${info.automatic.message ?? ""}`}
            </p>
            <div className="row">
              {cannot
                ? <span className="small muted">{cannot}</span>
                : ready
                  ? <ConfirmButton danger={false} small={false} label="Save, build and deploy" confirmLabel="Save, build and deploy" message="A new image is built and deployed now." onConfirm={save} />
                  : <button type="button" className="button button-primary" onClick={() => void save()}>Save</button>}
              <button type="button" className="button" onClick={() => { setStaged([]); setFailure(null); }}>Discard changes</button>
              <span className="small muted">{variableCountAfter(info.variables, staged)} of {max} variables after saving</span>
            </div>
          </div>
        )}

        {staged.length === 0 && !active && (ready
          ? (
            <div className="row">
              {cannot || blockedReason
                ? <span className="small muted">{cannot ?? blockedReason}</span>
                : <ConfirmButton danger={false} label="Build and deploy now" confirmLabel="Build and deploy" message="The image is built again from the source of your last push, and deployed." onConfirm={() => run(async () => { await api.startBuild(deploymentId); return "The build was started."; })} />}
            </div>
          )
          : !info.pending && info.automatic.message && <p className="small muted">{info.automatic.message}</p>)}
        {!ready && (info.automatic.state === "no_source" || info.automatic.state === "stale_source") && <CommandBlock command="awid deploy push --save-source" label="Copy the push command" />}

        <details>
          <summary>How build variables reach your build</summary>
          <div className="stack">
            <ul className="section-note">
              <li><strong>Plain</strong> variables are Docker build arguments. Your Dockerfile must declare them (<code>ARG NAME</code>, in the stage that uses it). They are recorded in the image, so they are not for passwords.</li>
              <li><strong>Secret</strong> variables are Docker build secrets: a step reads them with <code>{"RUN --mount=type=secret,id=NAME"}</code>, as the file <code>/run/secrets/NAME</code>. They are not stored in the image or its history, and AWID hides their values in the build log.</li>
              <li><code>NEXT_PUBLIC_*</code>, <code>VITE_*</code> and similar names are compiled into the code your visitors download, so they are always public and cannot be secret.</li>
              <li>When a name is set in several places, the first of these wins: <code>--build-arg</code> on the command line, the variables here, <code>[build.args]</code> in <code>awid.toml</code>, the default in the Dockerfile. A push says when one replaces another. <code>.env</code> is never read by a build.</li>
            </ul>
            <Reported reported={reported} />
            {info.source && (
              <div className="row">
                <span className="small muted">Your source was saved {formatRelative(info.source.savedAt)} ({(info.source.sizeBytes / 1024 / 1024).toFixed(1)} MB, encrypted) so that a change here can build the image.</span>
                <ConfirmButton label="Delete the saved source" confirmLabel="Delete the saved source" message="Changes here then build nothing until you push with --save-source again. Your app keeps running." onConfirm={() => run(async () => { await api.removeSource(deploymentId); return "The saved source was deleted."; })} />
              </div>
            )}
          </div>
        </details>
      </div>
    </Card>
  );
}

function noteOf(info: BuildVariablesInfo, name: string): string | null {
  const v = info.variables.find((x) => x.name === name)!;
  const notes = [
    isPublicBuildName(name) ? "Public: compiled into the code your visitors download." : null,
    v.used === false ? (v.secret ? `Not used by your Dockerfile: no step mounts the secret ${name}.` : `Not used by your Dockerfile: it has no ARG ${name}.`) : null,
    v.overridesPush ? "Replaces the value from awid.toml or --build-arg of your last push." : null,
  ].filter(Boolean);
  return notes.length > 0 ? notes.join(" ") : null;
}

function Reported({ reported }: { reported: BuildVariables | null | undefined }) {
  const args = reported?.args ?? [];
  const secrets = reported?.secrets ?? [];
  if (args.length === 0 && secrets.length === 0) return null;
  return (
    <div className="small muted">
      Your last push was built with {args.length > 0 && <>the build arguments <code>{args.join(", ")}</code></>}{args.length > 0 && secrets.length > 0 && " and "}{secrets.length > 0 && <>the build secrets <code>{secrets.join(", ")}</code></>}.
    </div>
  );
}

function LatestBuild({ deploymentId, build, onCancel }: { deploymentId: string; build: ImageBuild; onCancel: () => Promise<void> }) {
  const [open, setOpen] = useState(false);
  const [log, setLog] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const { label, tone } = buildLabels[build.status] ?? { label: build.status, tone: "neutral" };

  // `build` is a new object each time the list is read, so an open log follows the build.
  useEffect(() => {
    if (!open) return;
    let current = true;
    api.imageBuild(deploymentId, build.id).then(
      (b) => { if (current) { setLog(b.log ?? ""); setError(null); } },
      (e: unknown) => { if (current) setError(describeLoadError(e, "Could not load the build log.")); });
    return () => { current = false; };
  }, [open, deploymentId, build]);

  return (
    <section className="stack" aria-label="Latest build">
      <div className="row">
        <span className={`badge badge-${tone}`} role="status"><span className="badge-dot" aria-hidden="true" /> {label}</span>
        <span className="small muted">{build.finishedAt ? formatDate(build.finishedAt) : `started ${formatRelative(build.startedAt ?? build.createdAt)}`}</span>
        <button type="button" className="button button-small" aria-expanded={open} onClick={() => setOpen((o) => !o)}>{open ? "Hide build log" : "Show build log"}</button>
        {(build.status === "queued" || build.status === "building") && <ConfirmButton label="Cancel build" confirmLabel="Cancel build" message="The running version is not affected." onConfirm={onCancel} />}
      </div>
      {build.error && <p className="section-note">{build.error}{build.status === "failed" && " The version that was running before still runs."}</p>}
      {open && error && <ErrorBanner message={error} />}
      {open && !error && (log === null ? <Loading lines={2} label="Loading the build log…" /> : <pre className="log-output" role="log" aria-label="Build log" tabIndex={0}>{log || "No output yet."}</pre>)}
    </section>
  );
}
