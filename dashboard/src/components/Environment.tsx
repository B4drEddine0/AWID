import { useEffect, useRef, useState, type FormEvent } from "react";
import { api, ApiError, type EnvironmentVariable } from "../api";
import { describeDeployError, describeLoadError } from "../deploy";
import { classifyName } from "../envNames";
import { buildChange, buildTimeNames, describeStaged, restartImpact, stageEdit, stagePaste, stageRemoval, unstage, validateVariableName, variableCountAfter, MAX_VARIABLES, type StagedChange } from "../environment";
import { Card, CommandBlock, ConfirmButton, Empty, ErrorBanner, Field, Loading, useAsync, WarningBanner } from "./ui";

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
export function EnvironmentSection({ deploymentId, deploymentName, emailVerified, blockedReason, onApplied, onUncertainOutcome }: {
  deploymentId: string;
  deploymentName: string;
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

  if (env.error && !env.data) return <Card title="Environment variables"><ErrorBanner message={env.error} onRetry={env.reload} /></Card>;
  if (!env.data) return <Card title="Environment variables"><Loading lines={3} label="Loading the environment variables…" /></Card>;

  if (env.data.kind === "unsupported") {
    return (
      <Card title="Environment variables">
        <p className="section-note">This platform version cannot manage environment variables from the dashboard yet. Use the AWID CLI:</p>
        <CommandBlock command="awid deploy env list" />
      </Card>
    );
  }

  const { variables, max } = env.data;
  const cannot = !emailVerified ? "Verify your email address to change environment variables." : blockedReason;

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
    <Card title="Environment variables">
      <div className="stack">
        <p className="section-note">
          Your app reads these when it starts. <strong>Secret values are never shown</strong>, here or anywhere else: once saved they can only be replaced or removed. Changes are lined up below and saved together;
          saving restarts the deployment <strong>once</strong>.
        </p>

        {failure && (
          <div className="stack">
            <ErrorBanner message={failure.message} />
            {failure.problems.length > 0 && <ul className="section-note">{failure.problems.map((p) => <li key={p}>{p}</li>)}</ul>}
          </div>
        )}

        <VariableTable variables={variables} staged={staged} disabled={Boolean(cannot)}
          onChange={(name) => { setFailure(null); setEditRequest({ name, n: Date.now() }); }} onRemove={(name) => { setFailure(null); setStaged((s) => stageRemoval(s, name)); }} onUndo={(name) => setStaged((s) => unstage(s, name))} />

        <Editor variables={variables} disabled={Boolean(cannot)} staged={staged} setStaged={setStaged} max={max} request={editRequest} />

        {staged.length > 0 && (
          <div className="stack" role="region" aria-label="Changes to save">
            <p><strong>{staged.length} change{staged.length === 1 ? "" : "s"} lined up</strong></p>
            <ul className="section-note">{staged.map((c) => <li key={c.name}>{describeStaged(c)}</li>)}</ul>
            {buildTimeNames(staged).length > 0 && (
              <WarningBanner>
                <strong>{buildTimeNames(staged).join(", ")}</strong> {buildTimeNames(staged).length === 1 ? "is" : "are"} compiled into your browser code when the app is BUILT, so changing {buildTimeNames(staged).length === 1 ? "it" : "them"} here does not change
                what visitors receive. Put such values under <code>[build.args]</code> in <code>awid.toml</code> and run <code>awid deploy push</code>. (Server code still reads them here at run time.)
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
          Values compiled into the app at build time (<code>NEXT_PUBLIC_*</code>, <code>VITE_*</code>) are not runtime variables: set them in <code>awid.toml</code> under <code>[build.args]</code> and run <code>awid deploy push</code>.
          Multi-line values (keys, certificates): <code>awid deploy env set NAME --stdin</code>.
        </p>
      </div>
    </Card>
  );
}

function VariableTable({ variables, staged, disabled, onChange, onRemove, onUndo }: {
  variables: EnvironmentVariable[]; staged: StagedChange[]; disabled: boolean; onChange: (name: string) => void; onRemove: (name: string) => void; onUndo: (name: string) => void;
}) {
  const pending = (name: string) => staged.find((c) => c.name === name);
  const added = staged.filter((c) => c.action === "add");
  if (variables.length === 0 && added.length === 0) return <Empty title="No environment variables">Add one below. Nothing is sent until you save.</Empty>;

  return (
    <div className="table-wrap">
      <table className="table-stack">
        <thead><tr><th>Name</th><th>Kind</th><th>Value</th><th><span className="visually-hidden">Actions</span></th></tr></thead>
        <tbody>
          {variables.map((v) => {
            const change = pending(v.name);
            const removing = change?.action === "remove";
            return (
              <tr key={v.name}>
                <td data-label="Name"><code>{v.name}</code>{change && <span className="badge badge-warning"> {removing ? "will be removed" : "will change"}</span>}</td>
                <td data-label="Kind">{v.secret ? "Secret" : "Plain"}</td>
                <td data-label="Value">{v.secret ? <span className="muted" aria-label="hidden">•••••••• (hidden)</span> : <code>{v.value ?? ""}</code>}</td>
                <td data-label="">
                  <span className="row">
                    {change
                      ? <button type="button" className="button button-small" onClick={() => onUndo(v.name)}>Undo</button>
                      : (
                        <>
                          <button type="button" className="button button-small" disabled={disabled} onClick={() => onChange(v.name)} aria-label={`Change ${v.name}`}>Change</button>
                          <button type="button" className="button button-small button-danger" disabled={disabled} onClick={() => onRemove(v.name)} aria-label={`Remove ${v.name}`}>Remove</button>
                        </>
                      )}
                  </span>
                </td>
              </tr>
            );
          })}
          {added.map((c) => (
            <tr key={`new-${c.name}`}>
              <td data-label="Name"><code>{c.name}</code><span className="badge badge-warning"> will be added</span></td>
              <td data-label="Kind">{c.action === "add" && c.secret ? "Secret" : "Plain"}</td>
              <td data-label="Value"><span className="muted">not saved yet</span></td>
              <td data-label=""><button type="button" className="button button-small" onClick={() => onUndo(c.name)}>Undo</button></td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/** Adds a variable, or changes one (type its name, or press Change on a row); or pastes several. Lines the changes up; sends nothing. */
function Editor({ variables, disabled, staged, setStaged, max, request }: { variables: EnvironmentVariable[]; disabled: boolean; staged: StagedChange[]; setStaged: (next: StagedChange[]) => void; max: number; request: { name: string; n: number } | null }) {
  const [name, setName] = useState("");
  const [value, setValue] = useState("");
  // The Secret box follows the name rule until the user touches it, and an existing variable keeps its own flag.
  const [secretChoice, setSecretChoice] = useState<boolean | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [pasteOpen, setPasteOpen] = useState(false);
  const [paste, setPaste] = useState("");
  const [pasteProblems, setPasteProblems] = useState<string[]>([]);
  const valueInput = useRef<HTMLInputElement>(null);

  // Press "Change" on a row: the editor takes that name, empty value, and the cursor goes to the value.
  useEffect(() => {
    if (!request) return;
    setName(request.name); setValue(""); setSecretChoice(null); setError(null);
    requestAnimationFrame(() => valueInput.current?.focus());
  }, [request]);

  const current = variables.find((v) => v.name === name.trim());
  const rule = name.trim() && !validateVariableName(name.trim()) ? classifyName(name.trim()) : null;
  const secret = secretChoice ?? (current ? current.secret : rule?.secret ?? true);
  const reason = secretChoice !== null ? "your choice" : current ? "this variable's current setting" : rule?.reason ?? "secret unless the name says otherwise";

  function submit(event: FormEvent) {
    event.preventDefault();
    if (disabled) return;
    const result = stageEdit(staged, variables, { name: name.trim(), value, secret });
    if (result.error) { setError(result.error); return; }
    setStaged(result.staged);
    setName(""); setValue(""); setSecretChoice(null); setError(null);
  }

  function submitPaste() {
    if (disabled) return;
    const result = stagePaste(staged, variables, paste);
    setPasteProblems(result.problems);
    if (result.problems.length === 0) { setStaged(result.staged); setPaste(""); setPasteOpen(false); }
    else if (result.staged.length !== staged.length) { setStaged(result.staged); }
  }

  return (
    <div className="stack">
      <form onSubmit={submit} noValidate className="stack" aria-label="Add or change a variable">
        <div className="row">
          <Field label="Name" error={error && !value ? error : undefined}>
            <input value={name} onChange={(e) => { setName(e.target.value); setError(null); }} autoComplete="off" spellCheck={false} placeholder="DATABASE_URL" disabled={disabled} />
          </Field>
          <Field label={current && current.secret ? "New value (leave empty to keep it)" : "Value"} error={error && value ? error : undefined}>
            <input ref={valueInput} value={value} onChange={(e) => { setValue(e.target.value); setError(null); }} type={secret ? "password" : "text"} autoComplete="new-password" spellCheck={false} disabled={disabled} />
          </Field>
        </div>
        <label className="row small">
          <input type="checkbox" checked={secret} onChange={(e) => setSecretChoice(e.target.checked)} disabled={disabled} />
          <span>Secret: hidden after saving <span className="muted">({reason})</span></span>
        </label>
        {error && !name.trim() && <span className="field-error" role="alert">{error}</span>}
        <div className="row">
          <button className="button button-small" disabled={disabled || !name.trim()}>{current ? "Line up this change" : "Line up this variable"}</button>
          <button type="button" className="button button-small" onClick={() => setPasteOpen((o) => !o)} aria-expanded={pasteOpen} disabled={disabled}>Paste several…</button>
          <span className="small muted">{variables.length} of {max} variables</span>
        </div>
      </form>

      {pasteOpen && (
        <div className="stack">
          <Field label="Paste KEY=VALUE lines" hint="Each variable is secret unless its name says otherwise, as in the CLI. Comments (#) and blank lines are skipped.">
            <textarea value={paste} onChange={(e) => { setPaste(e.target.value); setPasteProblems([]); }} rows={6} spellCheck={false} autoComplete="off" disabled={disabled} />
          </Field>
          {pasteProblems.length > 0 && <ul className="section-note" role="alert">{pasteProblems.map((p) => <li key={p}>{p}</li>)}</ul>}
          <div className="row"><button type="button" className="button button-small" onClick={submitPaste} disabled={disabled || !paste.trim()}>Line these up</button></div>
        </div>
      )}
    </div>
  );
}
