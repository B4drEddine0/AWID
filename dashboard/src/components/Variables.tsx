import { useEffect, useRef, useState, type ClipboardEvent, type FormEvent } from "react";
import type { EnvironmentVariable } from "../api";
import { classifyName } from "../envNames";
import { referencesIn, stageEdit, stagePaste, validateVariableName, type StagedChange } from "../environment";
import { Empty, Field } from "./ui";

/** The variables as they are, with what is lined up for each. Secret values are NEVER shown, whatever the server sent. */
export function VariableTable({ variables, staged, disabled, empty, note, onChange, onRemove, onUndo }: {
  variables: EnvironmentVariable[]; staged: StagedChange[]; disabled: boolean; empty: string;
  /** Something to say under a variable's name. */
  note?: (v: EnvironmentVariable) => string | null;
  onChange: (name: string) => void; onRemove: (name: string) => void; onUndo: (name: string) => void;
}) {
  const pending = (name: string) => staged.find((c) => c.name === name);
  const added = staged.filter((c) => c.action === "add");
  if (variables.length === 0 && added.length === 0) return <Empty title={empty}>Add one below. Nothing is sent until you save.</Empty>;

  return (
    <div className="table-wrap">
      <table className="table-stack">
        <thead><tr><th>Name</th><th>Kind</th><th>Value</th><th><span className="visually-hidden">Actions</span></th></tr></thead>
        <tbody>
          {variables.map((v) => {
            const change = pending(v.name);
            const said = note?.(v);
            return (
              <tr key={v.name}>
                <td data-label="Name">
                  <code>{v.name}</code>{change && <span className="badge badge-warning"> {change.action === "remove" ? "will be removed" : "will change"}</span>}
                  {said && <div className="small muted">{said}</div>}
                </td>
                <td data-label="Kind">{v.secret ? "Secret" : "Plain"}</td>
                <td data-label="Value">{v.secret ? <span className="muted" aria-label="hidden">•••••••• (hidden)</span> : v.value ? <code>{v.value}</code> : <span className="muted">(empty)</span>}</td>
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
              <td data-label="Value"><span className="muted">{c.action === "add" && c.value === "" ? "(empty), not saved yet" : "not saved yet"}</span></td>
              <td data-label=""><button type="button" className="button button-small" onClick={() => onUndo(c.name)}>Undo</button></td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

const MAX_FILE = 1024 * 1024;

/** Adds a variable, or changes one (type its name, or press Change on a row); or takes several from a .env file. Lines the changes up; sends nothing. */
export function VariableEditor({ variables, disabled, staged, setStaged, max, request, placeholder, kind }: {
  variables: EnvironmentVariable[]; disabled: boolean; staged: StagedChange[]; setStaged: (next: StagedChange[]) => void; max: number; request: { name: string; n: number } | null; placeholder: string;
  /** "runtime" or "build": the two editors are on one page. */
  kind: string;
}) {
  const [name, setName] = useState("");
  const [value, setValue] = useState("");
  // A value with line breaks (a key, a certificate) needs a box that keeps them: a single-line input silently drops them.
  const [multiline, setMultiline] = useState(false);
  const [makeEmpty, setMakeEmpty] = useState(false);
  // The Secret box follows the name rule until the user touches it, and an existing variable keeps its own flag.
  const [secretChoice, setSecretChoice] = useState<boolean | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [pasteOpen, setPasteOpen] = useState(false);
  const [paste, setPaste] = useState("");
  const [pasteProblems, setPasteProblems] = useState<string[]>([]);
  const valueInput = useRef<HTMLInputElement & HTMLTextAreaElement>(null);

  function reset(nextName = "") {
    setName(nextName); setValue(""); setMultiline(false); setMakeEmpty(false); setSecretChoice(null); setError(null);
  }

  // Press "Change" on a row: the editor takes that name, empty value, and the cursor goes to the value.
  useEffect(() => {
    if (!request) return;
    reset(request.name);
    requestAnimationFrame(() => valueInput.current?.focus());
  }, [request]);

  const current = variables.find((v) => v.name === name.trim());
  const rule = name.trim() && !validateVariableName(name.trim()) ? classifyName(name.trim()) : null;
  const secret = secretChoice ?? (current ? current.secret : rule?.secret ?? true);
  const reason = secretChoice !== null ? "your choice" : current ? "this variable's current setting" : rule?.reason ?? "secret unless the name says otherwise";
  const quotes = /^(["'`])[\s\S]*\1$/.test(value) && value.length > 1;

  function submit(event: FormEvent) {
    event.preventDefault();
    if (disabled) return;
    const result = stageEdit(staged, variables, { name: name.trim(), value, secret, stated: makeEmpty });
    if (result.error) { setError(result.error); return; }
    setStaged(result.staged);
    reset();
  }

  function pasteName(e: ClipboardEvent<HTMLInputElement>) {
    // Lines of a .env file pasted into the name: open the box that reads them.
    const text = e.clipboardData.getData("text");
    if (!text.includes("=")) return;
    e.preventDefault();
    setPaste(text); setPasteProblems([]); setPasteOpen(true);
  }

  function pasteValue(e: ClipboardEvent<HTMLInputElement>) {
    const text = e.clipboardData.getData("text").replace(/\r\n?/g, "\n").replace(/\n+$/, "");
    if (!text.includes("\n")) return;
    e.preventDefault();
    setMultiline(true); setValue(text); setMakeEmpty(false); setError(null);
  }

  function submitPaste() {
    if (disabled) return;
    const result = stagePaste(staged, variables, paste);
    setPasteProblems(result.problems);
    if (result.problems.length === 0) { setStaged(result.staged); setPaste(""); setPasteOpen(false); }
    else if (result.staged.length !== staged.length) { setStaged(result.staged); }
  }

  async function readFile(file: File | undefined) {
    if (!file) return;
    if (file.size > MAX_FILE) { setPasteProblems(["The file is larger than 1 MB."]); return; }
    setPaste(await file.text());
    setPasteProblems([]);
  }

  const valueProps = {
    ref: valueInput, value, autoComplete: "new-password", spellCheck: false, disabled: disabled || makeEmpty,
    onChange: (e: { target: { value: string } }) => { setValue(e.target.value); setError(null); },
  };
  const references = referencesIn(paste);

  return (
    <div className="stack">
      <form onSubmit={submit} noValidate className="stack" aria-label={`Add or change a ${kind} variable`}>
        <div className="row">
          <Field label="Name" error={error && !value ? error : undefined}>
            <input value={name} onChange={(e) => { setName(e.target.value); setError(null); }} onPaste={pasteName} autoComplete="off" spellCheck={false} placeholder={placeholder} disabled={disabled} />
          </Field>
          <Field label={current && current.secret ? "New value (leave empty to keep it)" : "Value"} error={error && value ? error : undefined}>
            {multiline
              ? <textarea {...valueProps} rows={5} className={secret ? "secret-text" : undefined} />
              : <input {...valueProps} type={secret ? "password" : "text"} onPaste={pasteValue} />}
          </Field>
        </div>
        {quotes && (
          <p className="small muted" role="status">
            The quotes are part of this value: your app receives them too. <button type="button" className="button button-ghost button-small" onClick={() => setValue(value.slice(1, -1))}>Remove the quotes</button>
          </p>
        )}
        <label className="row small">
          <input type="checkbox" checked={secret} onChange={(e) => setSecretChoice(e.target.checked)} disabled={disabled} />
          <span>Secret: hidden after saving <span className="muted">({reason})</span></span>
        </label>
        {name.trim() !== "" && (value === "" || makeEmpty) && (
          <label className="row small">
            <input type="checkbox" checked={makeEmpty} onChange={(e) => { setMakeEmpty(e.target.checked); setError(null); }} disabled={disabled} />
            <span>Set it to an empty value <span className="muted">(the variable exists and has no text)</span></span>
          </label>
        )}
        {error && !name.trim() && <span className="field-error" role="alert">{error}</span>}
        <div className="row">
          <button className="button button-small" disabled={disabled || !name.trim()}>{current ? "Line up this change" : "Line up this variable"}</button>
          <button type="button" className="button button-small" onClick={() => setPasteOpen((o) => !o)} aria-expanded={pasteOpen} disabled={disabled}>Import from .env…</button>
          <span className="small muted">{variables.length} of {max} variables</span>
        </div>
      </form>

      {pasteOpen && (
        <div className="stack">
          <Field label="Paste KEY=VALUE lines" hint="Read as a .env file: quotes, export, comments (#), empty values and quoted values over several lines work as they do on your machine. Each variable is secret unless its name says otherwise.">
            <textarea value={paste} onChange={(e) => { setPaste(e.target.value); setPasteProblems([]); }} rows={6} spellCheck={false} autoComplete="off" disabled={disabled} />
          </Field>
          <Field label="Or choose a file" hint="It is read in your browser. Nothing is sent until you save.">
            <input type="file" disabled={disabled} onChange={(e) => { void readFile(e.target.files?.[0]); e.target.value = ""; }} />
          </Field>
          {references.length > 0 && (
            <p className="small" role="status">
              <code>{references.join(", ")}</code> {references.length === 1 ? "refers" : "refer"} to another variable (<code>{"${NAME}"}</code>). Your app receives the text as it is written: put the full value here unless your app expands it itself.
            </p>
          )}
          {pasteProblems.length > 0 && <ul className="section-note" role="alert">{pasteProblems.map((p) => <li key={p}>{p}</li>)}</ul>}
          <div className="row"><button type="button" className="button button-small" onClick={submitPaste} disabled={disabled || !paste.trim()}>Line these up</button></div>
        </div>
      )}
    </div>
  );
}
