// The logic of the Environment card, apart from the components so it can be tested directly. The Deploy API is always the authority: these checks only catch mistakes before a request
// is sent, and they mirror its rules (Awid.Deploy.EnvironmentApi) as they are today.

import type { EnvironmentChange, EnvironmentVariable } from "./api";
import { classifyName, isPublicBuildName } from "./envNames";
import { parseEnv } from "./deploy";
import { parseDotEnv } from "./dotenv";

export const MAX_VARIABLES = 128;
export const MAX_VALUE_LENGTH = 16 * 1024;
export const MAX_TOTAL_BYTES = 256 * 1024;

const namePattern = /^[A-Za-z_][A-Za-z0-9_]{0,254}$/;

/** One change the user has lined up and not saved yet. Nothing is sent until they save them all together. */
export type StagedChange =
  | { action: "add"; name: string; value: string; secret: boolean }
  /** The value (and maybe the flag) of an existing variable changes. `flagChanged` tells whether `secret` is a new decision or the flag it already had. */
  | { action: "update"; name: string; value: string; secret: boolean; flagChanged: boolean }
  /** A plain variable becomes secret; its value stays and is not needed. (The other direction needs the value again: see `update`.) */
  | { action: "make-secret"; name: string }
  | { action: "remove"; name: string };

export function validateVariableName(name: string): string | null {
  if (!name) return "Enter a name.";
  if (!namePattern.test(name)) return "Use letters, digits and '_' only, not starting with a digit (at most 255 characters).";
  return null;
}

export function validateValue(value: string): string | null {
  if (value.length > MAX_VALUE_LENGTH) return `A value can be at most ${MAX_VALUE_LENGTH} characters.`;
  if (value.includes("\u0000")) return "A value cannot contain a NUL character.";
  return null;
}

export interface EditInput {
  name: string; value: string; secret: boolean;
  /** The value is meant as it is, even when it is empty (a .env line `NAME=`, or "set it to an empty value"). */
  stated?: boolean;
}

/**
 * Lines up an addition or a change of one variable. For an existing variable, an EMPTY value means "leave the value as it is": only the flag may change, and only plain -> secret
 * (a secret becomes visible only by entering its value again; nobody learns it by flipping a switch). A new variable needs a value. Returns the new list, or the problem.
 */
export function stageEdit(staged: readonly StagedChange[], existing: readonly EnvironmentVariable[], input: EditInput): { staged: StagedChange[]; error?: string } {
  const nameProblem = validateVariableName(input.name);
  if (nameProblem) return { staged: [...staged], error: nameProblem };
  const valueProblem = validateValue(input.value);
  if (valueProblem) return { staged: [...staged], error: valueProblem };

  const current = existing.find((v) => v.name === input.name);
  let change: StagedChange;
  if (!current) {
    if (input.value === "" && !input.stated) return { staged: [...staged], error: "Enter a value, or choose to set it to an empty value." };
    change = { action: "add", name: input.name, value: input.value, secret: input.secret };
  } else if (input.value === "" && !input.stated) {
    if (current.secret === input.secret) return { staged: [...staged], error: "Nothing to change: enter a new value, or change the Secret setting." };
    if (!input.secret) return { staged: [...staged], error: `'${input.name}' is secret. To make it plain, enter its value again: the stored value is never shown.` };
    change = { action: "make-secret", name: input.name };
  } else {
    change = { action: "update", name: input.name, value: input.value, secret: input.secret, flagChanged: current.secret !== input.secret };
  }

  const next = [...staged.filter((c) => c.name !== input.name), change];
  const afterCount = existing.filter((v) => !next.some((c) => c.name === v.name && c.action === "remove")).length + next.filter((c) => c.action === "add").length;
  if (afterCount > MAX_VARIABLES) return { staged: [...staged], error: `At most ${MAX_VARIABLES} variables are allowed.` };
  return { staged: next };
}

export function stageRemoval(staged: readonly StagedChange[], name: string): StagedChange[] {
  return [...staged.filter((c) => c.name !== name), { action: "remove", name }];
}

export function unstage(staged: readonly StagedChange[], name: string): StagedChange[] {
  return staged.filter((c) => c.name !== name);
}

/**
 * Lines up every variable of pasted `KEY=VALUE` text. Each is secret unless the name rule says plain, exactly as `awid deploy env set` does. Problems name lines, never repeat them
 * (a line holds a secret).
 */
export function stagePaste(staged: readonly StagedChange[], existing: readonly EnvironmentVariable[], text: string): { staged: StagedChange[]; problems: string[] } {
  const parsed = parseEnv(text);
  const problems = [...parsed.problems];
  let next = [...staged];
  for (const [name, value] of Object.entries(parsed.vars)) {
    const valueProblem = validateValue(value);
    if (valueProblem) { problems.push(`${name}: ${valueProblem}`); continue; }
    const current = existing.find((v) => v.name === name);
    const secret = current ? current.secret : classifyName(name).secret;
    const result = stageEdit(next, existing, { name, value, secret, stated: true });
    if (result.error) problems.push(`${name}: ${result.error}`); else next = result.staged;
  }
  if (Object.keys(parsed.vars).length === 0 && problems.length === 0) problems.push("Nothing to add: paste KEY=VALUE lines.");
  return { staged: problems.length > 0 && Object.keys(parsed.vars).length === 0 ? [...staged] : next, problems };
}

/** Names in pasted .env text whose value refers to another variable, which nothing here expands. */
export function referencesIn(text: string): string[] {
  return parseDotEnv(text).references;
}

/** The request for everything lined up: ONE request, which the platform applies as ONE restart however many variables it carries. */
export function buildChange(staged: readonly StagedChange[]): EnvironmentChange {
  const set: NonNullable<EnvironmentChange["set"]> = [];
  const remove: string[] = [];
  for (const c of staged) {
    if (c.action === "add") set.push({ name: c.name, value: c.value, secret: c.secret });
    else if (c.action === "update") set.push(c.flagChanged ? { name: c.name, value: c.value, secret: c.secret } : { name: c.name, value: c.value });
    else if (c.action === "make-secret") set.push({ name: c.name, secret: true });
    else remove.push(c.name);
  }
  return { ...(set.length > 0 ? { set } : {}), ...(remove.length > 0 ? { remove } : {}) };
}

/** What the review shows for each lined-up change. Never contains a value. */
export function describeStaged(c: StagedChange): string {
  switch (c.action) {
    case "add": return `Add ${c.name} (${c.secret ? "secret" : "plain"}${c.value === "" ? ", empty" : ""})`;
    case "update": return `Change ${c.name}${c.value === "" ? " to an empty value" : ""}${c.flagChanged ? ` and make it ${c.secret ? "secret" : "plain"}` : ""}`;
    case "make-secret": return `Make ${c.name} secret (its value is kept)`;
    case "remove": return `Remove ${c.name}`;
  }
}

/** Names the user lined up that a framework compiles into browser code at BUILD time: setting them here will not change what the browser receives. */
export function buildTimeNames(staged: readonly StagedChange[]): string[] {
  return staged.filter((c) => c.action !== "remove" && isPublicBuildName(c.name)).map((c) => c.name);
}

/** What saving does to the deployment, in words (the CLI says the same before it asks). */
export function restartImpact(name: string, changes: number): string {
  return `Saving applies ${changes === 1 ? "this change" : `these ${changes} changes`} now and restarts "${name}" ONCE, however many variables change. The app is briefly unavailable while the new container starts. `
    + "The new version has 45 seconds to pass its health check; if it does not, the previous version and its previous variables are restored automatically.";
}

/** The total size of an environment, as the platform counts it, after the lined-up changes (plain values are known; secret ones are not, so this is a lower bound). */
export function variableCountAfter(existing: readonly EnvironmentVariable[], staged: readonly StagedChange[]): number {
  const removed = new Set(staged.filter((c) => c.action === "remove").map((c) => c.name));
  return existing.filter((v) => !removed.has(v.name)).length + staged.filter((c) => c.action === "add").length;
}
