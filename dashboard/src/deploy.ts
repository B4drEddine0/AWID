// Rules and wording for the Deploy pages, kept apart from the components so they can be tested directly.
// The server (the Deploy API and the Runtime Manager) is always the authority: these checks only catch mistakes before a request is sent,
// and they mirror the server's rules (Awid.Runtime.ImageReference, TenantNaming and RequestValidator) as they are today.

import { ApiError, type CreateDeployment, type Deployment, type DeploymentEvent } from "./api";

// ---- Status ------------------------------------------------------------------------------------------------------------------------

export type StatusTone = "online" | "warning" | "danger" | "neutral";

export interface StatusInfo {
  label: string;
  tone: StatusTone;
  /** The state is expected to change by itself, so the page keeps refreshing. */
  inProgress: boolean;
  description: string;
}

const statuses: Record<string, StatusInfo> = {
  updating: { label: "Updating", tone: "warning", inProgress: true, description: "A new version is being applied. If it cannot start or does not become healthy, the previous version is restored automatically. Wait for this to finish before changing anything else." },
  starting: { label: "Starting", tone: "warning", inProgress: true, description: "The container is starting. It becomes Running once its health check passes." },
  running: { label: "Running", tone: "online", inProgress: false, description: "The container is running and answering its health check." },
  stopping: { label: "Stopping", tone: "warning", inProgress: true, description: "The deployment is being stopped. Nothing is deleted: its configuration, environment and address are kept." },
  deleting: { label: "Deleting", tone: "warning", inProgress: true, description: "The deletion is recorded but the platform has not confirmed it yet. It is not deleted yet; it completes automatically." },
  crashlooping: { label: "Crash looping", tone: "danger", inProgress: false, description: "The container keeps crashing and the platform has stopped restarting it. Check the logs, fix the problem and deploy again." },
  failed: { label: "Failed", tone: "danger", inProgress: false, description: "The deployment could not be started or has failed. See the last error and the logs." },
  stopped: { label: "Stopped", tone: "neutral", inProgress: false, description: "The deployment is stopped: it does not run or answer, and it uses no resources. Its configuration, environment variables, address and history are kept; Start runs it again." },
  unknown: { label: "Unknown", tone: "neutral", inProgress: false, description: "The platform cannot report the state of this deployment right now." },
};

export function statusInfo(status: string): StatusInfo {
  const known = statuses[status.toLowerCase()];
  if (known) return known;
  const label = status ? status.charAt(0).toUpperCase() + status.slice(1) : "Unknown";
  return { label, tone: "neutral", inProgress: false, description: "" };
}

/** "1 CPU core", "0.5 CPU cores", "2 CPU cores": singular only for exactly one. */
export function cpuCoresText(cores: number): string {
  return `${cores} CPU ${cores === 1 ? "core" : "cores"}`;
}

/** What a deployment is configured to use, in one line ("256 MB memory · 0.25 CPU cores · 512 MB disk"); null when the server did not say. */
export function resourcesText(d: Pick<Deployment, "memoryMb" | "cpuCores" | "diskMb">): string | null {
  if (typeof d.memoryMb !== "number" || typeof d.cpuCores !== "number" || typeof d.diskMb !== "number") return null;
  return `${d.memoryMb} MB memory · ${cpuCoresText(d.cpuCores)} · ${d.diskMb} MB disk`;
}

/**
 * The status to SHOW for a deployment: a stopped deployment whose last start failed is reported "failed" by the platform; it is still stopped, which matters more for what the owner can
 * do (Start it again), so it is shown as "Start failed".
 */
export function displayStatus(d: Pick<Deployment, "status" | "stoppedSince">): string {
  return d.stoppedSince && d.status.toLowerCase() === "failed" ? "start-failed" : d.status;
}

statuses["start-failed"] = { label: "Start failed", tone: "danger", inProgress: false, description: "The deployment is stopped and its last start failed. See why below, fix it, then start it again." };

/** True while the deployment is stopped (or being stopped or started): it must be started before it can be updated, restarted or given a new environment. */
export function isStopped(d: Pick<Deployment, "stoppedSince">): boolean {
  return Boolean(d.stoppedSince);
}

/** How often to refresh a deployment: quickly while it is changing, slowly otherwise. */
export function pollInterval(status: string | undefined): number {
  return status && statusInfo(status).inProgress ? 3000 : 15000;
}

// ---- Image reference (mirrors Awid.Runtime.ImageReference.Parse) ----------------------------------------------------------------------

const MAX_IMAGE_REFERENCE = 512;
const MAX_REPOSITORY = 255;
const componentPattern = /^[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*$/;
const digestPattern = /^sha256:[0-9a-f]{64}$/;
// Case-insensitive: the server compares the reference's host with the registry's host ignoring case (it only requires the configured host itself to be lower-case).
const hostPattern = /^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)*(?::[0-9]{1,5})?$/i;
const ipv4Pattern = /^\d{1,3}(?:\.\d{1,3}){3}$/;

export const imageReferenceFormat = "<name>@sha256:<64 hex digits>";

/**
 * The image as a person writes and reads it: `<name>@sha256:…`. The platform's registry host and the user's namespace are internal details the dashboard never shows; they are
 * added by {@link expandImageRef} before a request is sent. A full reference (a CLI that printed one, an image outside the user's namespace) is left as it is.
 */
export function shortImageRef(imageRef: string, ownerId: string): string {
  const parts = imageRef.split("/");
  if (parts.length >= 3 && parts[0].includes(".") && ownerId && parts[1] === ownerId) return parts.slice(2).join("/");
  return imageRef;
}

/** `<name>@sha256:…` → `<registry>/<owner>/<name>@sha256:…`, the reference the server checks. Anything with a `/` already, or without a known registry, is returned unchanged. */
export function expandImageRef(input: string, registry: string | null | undefined, ownerId: string): string {
  const value = input.trim();
  const at = value.indexOf("@");
  const name = at < 0 ? value : value.slice(0, at);
  if (!value || name.includes("/") || !registry || !ownerId) return value;
  return `${registry}/${ownerId}/${value}`;
}

/** The registry host of a full image reference (the first component when it looks like a host), or null. Lets an update keep the host its deployment already uses. */
export function registryOf(imageRef: string | null | undefined): string | null {
  const first = imageRef?.split("/")[0];
  return first && first.includes(".") && imageRef!.includes("/") ? first : null;
}

/**
 * Everything wrong with an image reference under the platform's image policy; empty when it is acceptable. The policy:
 * the registry's host, an immutable sha256 digest (no tag), and a repository inside the owner's own namespace (`<user-id>/<name>`).
 * Which registry host is the platform's is the server's to say (it answers "Images may only come from the registry ..."); only its shape is checked here.
 */
export function imageRefProblems(imageRef: string, ownerId: string): string[] {
  if (!imageRef || imageRef.length > MAX_IMAGE_REFERENCE || /[\s\u0000-\u001f\u007f-\u009f]/.test(imageRef)) {
    return [`Image reference is required, at most ${MAX_IMAGE_REFERENCE} characters and must not contain whitespace.`];
  }

  const at = imageRef.indexOf("@");
  if (at < 0 || imageRef.indexOf("@", at + 1) >= 0) {
    return [`Image reference must be pinned by digest: ${imageReferenceFormat} (a tag or a name alone is not accepted).`];
  }

  const problems: string[] = [];
  const name = imageRef.slice(0, at);
  if (!digestPattern.test(imageRef.slice(at + 1))) problems.push("Image digest must be sha256: followed by 64 lower-case hexadecimal digits.");

  const slash = name.indexOf("/");
  if (slash <= 0) {
    problems.push("The platform's registry could not be determined, so the image cannot be completed. Reload the page and try again.");
    return problems;
  }

  const host = name.slice(0, slash);
  const hostName = (host.includes(":") ? host.slice(0, host.indexOf(":")) : host).toLowerCase();
  if (!hostPattern.test(host) || !hostName.includes(".") || ipv4Pattern.test(hostName) || hostName === "localhost" || hostName.endsWith(".localhost")) {
    problems.push(`The registry host '${host}' is not a registry host name such as myregistry.azurecr.io. Use the image reference that 'awid deploy push' prints.`);
  }

  const repository = name.slice(slash + 1);
  const components = repository.split("/");
  if (repository.length === 0 || repository.length > MAX_REPOSITORY || components.some((c) => !componentPattern.test(c))) {
    problems.push("Image repository must consist of lower-case path components (a-z, 0-9 and single '.', '_' or '-' separators). A tag is not allowed.");
  } else {
    if (components.length < 2) problems.push("Image repository must be <user-id>/<name>: it must sit under your own namespace.");
    if (!ownerId || components[0] !== ownerId) problems.push(`Image repository must sit under your own user ID namespace (yours is ${ownerId}); another user's namespace is not allowed.`);
  }

  return problems;
}

// ---- Name, environment ----------------------------------------------------------------------------------------------------------------

/** The syntax of a deployment name (it becomes the public subdomain). Reserved names are the server's to refuse. */
export function deploymentNameProblem(name: string): string | null {
  if (!name) return "Deployment name is required.";
  if (!/^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$/.test(name)) return "Use 1-63 characters of a-z, 0-9 and '-', starting and ending with a letter or digit.";
  if (name.length >= 4 && name[2] === "-" && name[3] === "-") return "A name must not have '--' in the third and fourth position (reserved for internationalised names).";
  return null;
}

const MAX_ENV_VARS = 128;
const envKeyPattern = /^[A-Za-z_][A-Za-z0-9_]{0,254}$/;

/**
 * Parses `KEY=VALUE` lines. Blank lines and lines starting with `#` are skipped. Problems never repeat a line's content, which may be a secret.
 */
export function parseEnv(text: string): { vars: Record<string, string>; problems: string[] } {
  const vars: Record<string, string> = {};
  const problems: string[] = [];
  text.split(/\r?\n/).forEach((line, index) => {
    if (line.trim() === "" || line.trimStart().startsWith("#")) return;
    const eq = line.indexOf("=");
    const key = eq > 0 ? line.slice(0, eq).trim() : "";
    if (!key) {
      problems.push(`Line ${index + 1}: use KEY=VALUE (the variable name is missing).`);
    } else if (!envKeyPattern.test(key)) {
      problems.push(`Line ${index + 1}: the variable name must start with a letter or underscore and contain only letters, digits and underscores.`);
    } else if (Object.hasOwn(vars, key)) {
      problems.push(`Line ${index + 1}: ${key} is already set on an earlier line.`);
    } else {
      vars[key] = line.slice(eq + 1);
    }
  });
  if (Object.keys(vars).length > MAX_ENV_VARS) problems.push(`At most ${MAX_ENV_VARS} environment variables are allowed.`);
  return { vars, problems };
}

// ---- The create form ------------------------------------------------------------------------------------------------------------------

export interface DeploymentFormValues {
  name: string; imageRef: string; port: string; memoryMb: string; cpuCores: string; diskMb: string; healthCheckPath: string; env: string;
}

/** The most one deployment may use: the account's plan, from `GET /api/me/deploy`. Values above it would be reduced silently by the server, so they are refused here. */
export interface DeploymentLimits { maxMemoryMb: number; maxCpuCores: number; maxDiskMb: number }

export type DeploymentFormErrors = Partial<Record<keyof DeploymentFormValues, string>>;

// The Runtime Manager's usual minimums (RuntimeOptions.MinMemoryMb, MinCpuCores, MinDiskMb); the server enforces its configured ones.
const minimums = { memoryMb: 32, cpuCores: 0.05, diskMb: 64 };
const MAX_HEALTH_PATH = 256;

/** The form's starting values: the CLI's defaults, lowered to what the plan allows. */
export function defaultFormValues(limits: DeploymentLimits): DeploymentFormValues {
  return {
    name: "", imageRef: "", port: "8080",
    memoryMb: String(Math.min(256, limits.maxMemoryMb)),
    cpuCores: String(Math.min(0.25, limits.maxCpuCores)),
    diskMb: String(Math.min(512, limits.maxDiskMb)),
    healthCheckPath: "/health", env: "",
  };
}

function wholeNumber(text: string): number | null {
  const n = Number(text);
  return text.trim() !== "" && Number.isInteger(n) ? n : null;
}

/**
 * Checks the form. `body` is set only when there is nothing to correct. `registry` is the platform's registry host (from the registry status, never shown): an image entered as
 * `<name>@sha256:…` is completed with it and the owner's namespace.
 */
export function validateDeploymentForm(values: DeploymentFormValues, ownerId: string, limits: DeploymentLimits, registry?: string | null): { errors: DeploymentFormErrors; body?: CreateDeployment } {
  const errors: DeploymentFormErrors = {};

  const name = values.name.trim();
  const nameProblem = deploymentNameProblem(name);
  if (nameProblem) errors.name = nameProblem;

  const imageRef = expandImageRef(values.imageRef, registry, ownerId);
  const imageProblems = imageRefProblems(imageRef, ownerId);
  if (imageProblems.length > 0) errors.imageRef = imageProblems.join(" ");

  const port = wholeNumber(values.port);
  if (port === null || port < 1 || port > 65535) errors.port = "Port must be a whole number between 1 and 65535.";

  const memoryMb = wholeNumber(values.memoryMb);
  if (memoryMb === null || memoryMb < minimums.memoryMb) errors.memoryMb = `Memory must be a whole number of at least ${minimums.memoryMb} MB.`;
  else if (memoryMb > limits.maxMemoryMb) errors.memoryMb = `Your plan allows at most ${limits.maxMemoryMb} MB of memory.`;

  const cpu = values.cpuCores.trim() === "" ? Number.NaN : Number(values.cpuCores);
  if (!Number.isFinite(cpu) || cpu < minimums.cpuCores) errors.cpuCores = `CPU must be a number of at least ${minimums.cpuCores} cores.`;
  else if (cpu > limits.maxCpuCores) errors.cpuCores = `Your plan allows at most ${cpuCoresText(limits.maxCpuCores)}.`;

  const diskMb = wholeNumber(values.diskMb);
  if (diskMb === null || diskMb < minimums.diskMb) errors.diskMb = `Disk must be a whole number of at least ${minimums.diskMb} MB.`;
  else if (diskMb > limits.maxDiskMb) errors.diskMb = `Your plan allows at most ${limits.maxDiskMb} MB of disk.`;

  const path = values.healthCheckPath;
  if (!path.startsWith("/") || path.length > MAX_HEALTH_PATH || /[\s\u0000-\u001f\u007f-\u009f]/.test(path)) {
    errors.healthCheckPath = "The health check path must start with '/' and contain no spaces or control characters.";
  }

  const env = parseEnv(values.env);
  if (env.problems.length > 0) errors.env = env.problems.join(" ");

  if (Object.keys(errors).length > 0) return { errors };
  return {
    errors,
    body: { name, imageRef, port: port!, memoryMb: memoryMb!, cpuCores: cpu, diskMb: diskMb!, healthCheckPath: path, envVars: env.vars },
  };
}

// ---- The update form ------------------------------------------------------------------------------------------------------------------

/**
 * The update form's starting values: what the deployment is configured with now. Null when the server did not send the configuration (an older server): the form is
 * then not offered, because an update replaces the WHOLE configuration and defaults would silently reset it. The environment variables start empty: their values
 * are secrets the platform never sends back.
 */
export function formFromDeployment(d: Deployment, ownerId = ""): DeploymentFormValues | null {
  if (!d.imageRef || typeof d.port !== "number" || typeof d.memoryMb !== "number" || typeof d.cpuCores !== "number" || typeof d.diskMb !== "number" || !d.healthCheckPath) return null;
  return {
    name: d.name, imageRef: shortImageRef(d.imageRef, ownerId), port: String(d.port), memoryMb: String(d.memoryMb), cpuCores: String(d.cpuCores), diskMb: String(d.diskMb),
    healthCheckPath: d.healthCheckPath, env: "",
  };
}

/**
 * Checks the update form like the create form, plus what an update does with the environment variables (their values cannot be shown, so the form can never prefill them):
 * an EMPTY box keeps the variables the deployment has (the request leaves `envVars` out); variables entered in the box are the deployment's complete new set and replace them all;
 * and "remove all" is the one way to clear them (an empty object). Entering variables AND choosing to remove them is a contradiction and is refused.
 */
export function validateUpdateForm(values: DeploymentFormValues, ownerId: string, limits: DeploymentLimits, current: { envNames: readonly string[]; removeEnv: boolean }, registry?: string | null): { errors: DeploymentFormErrors; body?: CreateDeployment } {
  const result = validateDeploymentForm(values, ownerId, limits, registry);
  const errors = { ...result.errors };
  const entered = parseEnv(values.env);
  const count = Object.keys(entered.vars).length;
  if (!errors.env && current.removeEnv && count > 0) errors.env = "You chose to remove all environment variables, but some are entered. Enter them, or clear the box.";
  if (Object.keys(errors).length > 0) return { errors };

  const { envVars: _entered, ...rest } = result.body!;
  return { errors, body: current.removeEnv ? { ...rest, envVars: {} } : count > 0 ? { ...rest, envVars: entered.vars } : rest };
}

/** An update whose answer was lost is checked against the deployment's own record; these are the waits (the same as the CLI's). */
export const updateSettleMs = 10_000;
export const updateConfirmForMs = 5 * 60_000;

export type UpdateResolution = "waiting" | "applied" | "not-applied" | "unconfirmed";

/**
 * What became of an update whose answer was lost, from the deployment's record. `before` is the record when the update was sent. The record's `updatedAt` moves only when
 * an update SUCCEEDS, so: moved = applied. Not "updating" and not moved for a while = it did not take effect (the previous version runs). Still "updating" - or nothing
 * decisive - after five minutes = not confirmed: neither success nor failure is claimed.
 */
export function resolveUnconfirmedUpdate(now: Pick<Deployment, "status" | "updatedAt">, before: Pick<Deployment, "updatedAt">, waited: { notUpdatingForMs: number; elapsedMs: number }): UpdateResolution {
  const time = (t: string | null | undefined) => (t ? Date.parse(t) : Number.NaN);
  if (!Number.isNaN(time(now.updatedAt)) && time(now.updatedAt) !== time(before.updatedAt)) return "applied";
  if (now.status.toLowerCase() !== "updating" && waited.notUpdatingForMs >= updateSettleMs) return "not-applied";
  return waited.elapsedMs >= updateConfirmForMs ? "unconfirmed" : "waiting";
}

// ---- Errors ---------------------------------------------------------------------------------------------------------------------------

/** What the user asked for when a request failed. */
export type DeployOperation = "create" | "delete" | "update" | "restart" | "stop" | "start";

export interface DeployErrorInfo {
  message: string;
  /** Each reason, when the server rejected the request as invalid (HTTP 400). */
  problems: string[];
  /**
   * The outcome is UNKNOWN: the request may or may not have taken effect (the connection was lost, or the gateway answered without a body after a timeout or an
   * unreachable service). The message then claims neither success nor failure, and the caller should refresh what the page shows.
   */
  ambiguous: boolean;
}

// The titles ASP.NET Core gives a problem when the code set none (Results.Problem(detail, statusCode)). They say nothing the status does not.
const genericTitles = new Set([
  "Bad Request", "Unauthorized", "Forbidden", "Not Found", "Not Acceptable", "Conflict", "Unsupported Media Type", "Unprocessable Entity",
  "An error occurred while processing your request.", "Internal Server Error", "Bad Gateway", "Service Unavailable", "Gateway Timeout", "Too Many Requests",
  // The Deploy API's plan refusals: their detail already says it in full.
  "Paid plan required", "Payment required",
]);

/** The server's explanation: its detail alone when the title is a generic default, otherwise "title: detail". */
/** Why Deploy is refused when the server's own words are not available. */
export const noPlanText = "AWID Deploy needs an active Starter, Pro or Business plan. Choose one in Plans and billing.";

function failureText(error: ApiError): string {
  if (!error.detail) return error.message;
  return genericTitles.has(error.message) ? error.detail : `${error.message}: ${error.detail}`;
}

function unknownOutcome(cause: string, operation: DeployOperation): DeployErrorInfo {
  const what = operation === "create"
    ? "The deployment may or may not have been created. Check the list of deployments before trying again."
    : operation === "update"
      ? "The update may or may not have been applied, and may still be running. Do not send it again: this page checks the deployment and says what happened."
      : operation === "restart"
        ? "The restart may or may not have been carried out, and may still be running. Do not send it again: this page checks the deployment and says what happened."
        : operation === "stop"
          ? "The stop may or may not have been carried out. This page checks the deployment; stopping again is safe."
          : operation === "start"
            ? "The start may or may not have been carried out, and may still be running. Do not send it again: this page checks the deployment."
            : "The deployment may or may not have been deleted. Check its current status before trying again.";
  return { message: `${cause} ${what}`, problems: [], ambiguous: true };
}

/**
 * What to tell the user about a failed create or delete. The server's own wording for "no access" talks about its internal rollout, so access refusals are worded
 * here. A failure whose outcome cannot be known is marked `ambiguous` and never described as "failed" or "done".
 */
export function describeDeployError(error: unknown, operation: DeployOperation): DeployErrorInfo {
  // Not an answer from the server at all: the connection dropped, or the response could not be read.
  if (!(error instanceof ApiError)) return unknownOutcome("The connection to AWID was lost before an answer arrived.", operation);
  if (error.code === "EMAIL_NOT_VERIFIED") return { message: `Verify your email address to ${operation === "update" || operation === "restart" || operation === "stop" || operation === "start" ? operation : "create or delete"} deployments. The banner at the top of the page can resend the email.`, problems: [], ambiguous: false };
  // Refusals that are about the account or the deployment, not about Deploy access: the server's own words say what to do.
  if (error.status === 403 && (error.message === "Account suspended" || error.message === "Stopped by an administrator")) return { message: failureText(error), problems: [], ambiguous: false };
  if (error.status === 401) return { message: "Your session has expired. Sign in again.", problems: [], ambiguous: false };
  // The server says why in words the user can act on: no paid plan, or a renewal whose payment failed. Anything else (an older server's wording): the plain reason.
  if (error.status === 403 && (error.message === "Paid plan required" || error.message === "Payment required")) return { message: failureText(error), problems: [], ambiguous: false };
  if (error.status === 403) return { message: noPlanText, problems: [], ambiguous: false };
  if (error.status === 400) {
    const problems = Object.values(error.fieldErrors).flat();
    return { message: operation === "update" ? "The update was not applied. Correct the following and try again." : "The deployment was not created. Correct the following and try again.", problems: problems.length > 0 ? problems : [error.message], ambiguous: false };
  }
  // An update the gateway forwarded but never heard back from (it outlived the gateway's wait), or one the Deploy API could not finish or undo yet: it may be running,
  // may have been applied, or may have been rolled back. (A problem WITH a body that says "unknown" is the gateway's own: it is not bodyless.)
  if ((operation === "update" || operation === "restart" || operation === "start" || operation === "stop") && (error.outcome === "unknown" || error.message === "Update did not finish")) {
    return unknownOutcome(error.detail ?? `The Deploy service did not confirm the ${operation}.`, operation);
  }
  // The gateway answers these without a body when the Deploy API did not answer in time (504) or could not be reached or understood (503, 502). A request
  // that reached the Deploy API may still have been carried out, so the outcome is unknown. (A problem WITH a body, such as "Runtime unavailable", is a real answer.)
  // A CDN in front of the gateway says the same in its own words: Cloudflare answers 524 (HTML) when the origin did not answer within its 125 seconds, and 520-523 and
  // 525-527 when it could not get a proper answer from it. None of them says whether the request took effect.
  // The Deploy API never answers 520-527, so those are the CDN's whatever the body is (an HTML page, a short "error code: 524" text - which api.ts turns into a title -, or JSON).
  if (error.status === 524 || (error.bodyless && error.status === 504)) return unknownOutcome("The Deploy service did not answer in time.", operation);
  if ((error.status >= 520 && error.status <= 527) || (error.bodyless && (error.status === 502 || error.status === 503))) return unknownOutcome("The Deploy service could not be reached or did not answer properly.", operation);
  return { message: failureText(error), problems: [], ambiguous: false };
}

/** What to tell the user when a page cannot load its Deploy data. */
export function describeLoadError(error: unknown, fallback: string): string {
  if (!(error instanceof ApiError)) return fallback;
  if (error.status === 404) return "Deploy is not available on this AWID server.";
  if (error.status === 504) return "The Deploy service did not answer in time. Try again shortly.";
  if (error.status === 502 || error.status === 503) return "The Deploy service is unavailable right now. Try again shortly.";
  if (error.status === 401) return "Your session has expired. Sign in again.";
  if (error.status === 403) return noPlanText;
  return failureText(error);
}

// ---- Guidance -----------------------------------------------------------------------------------------------------------------------------

/**
 * What the owner can DO about a deployment that failed, crash-loops or could not start, from its last error. Plain steps, never a guess presented as a fact: each hint names
 * what to check. Empty when the deployment is fine.
 */
export function failureHelp(d: Pick<Deployment, "status" | "lastError" | "healthCheckPath" | "port" | "stoppedSince">): string[] {
  const status = d.status.toLowerCase();
  if (!["failed", "crashlooping"].includes(status)) return [];
  const error = (d.lastError ?? "").toLowerCase();
  const hints: string[] = [];
  if (error.includes("pull") || error.includes("registry")) hints.push("The image could not be pulled: check that the image still exists in your registry namespace and that its digest is right, then push again (awid deploy push).");
  if (error.includes("health") || error.includes("did not answer") || error.includes("success status"))
    hints.push(`The app did not answer its health check: make sure it listens on 0.0.0.0:${d.port ?? 8080} (not localhost) and that ${d.healthCheckPath ?? "/health"} returns a 2xx status.`);
  if (error.includes("room") || error.includes("capacity")) hints.push("The platform had no room for it at that moment: try again in a few minutes.");
  if (error.includes("refused") || error.includes("not acceptable") || error.includes("volume")) hints.push("The image was refused: images must come from your own namespace, be pinned by digest and declare no VOLUME.");
  if (error.includes("environment")) hints.push("The environment variables could not be opened: this is a problem of the platform; try again later.");
  if (status === "crashlooping" || error.includes("stopped again") || error.includes("restart"))
    hints.push("The app keeps exiting: open the logs below, fix the error, and push a new version. Check that every environment variable it needs is set, and that it fits in its memory.");
  if (hints.length === 0) hints.push("Open the logs below to see what the app printed, then fix it and push a new version (or start it again).");
  return hints;
}

const eventWords: Record<string, string> = {
  created: "Created",
  create_failed: "Creation failed",
  updated: "Updated to a new version",
  update_failed: "Update failed",
  rolled_back: "Previous version restored",
  restarted: "Restarted",
  restart_failed: "Restart failed",
  environment_changed: "Environment variables changed",
  stop_requested: "Stop requested",
  stopped: "Stopped",
  stop_failed: "Stop not confirmed yet",
  start_requested: "Start requested",
  started: "Started",
  start_failed: "Start failed",
  recovered: "Recovered automatically",
  crashlooping: "Keeps crashing",
  failed: "Failed",
  delete_requested: "Deletion requested",
  deleted: "Deleted",
  taken_down: "Taken down by the platform",
  domain_added: "Custom domain added",
  domain_verified: "Custom domain ownership verified",
  domain_activated: "Custom domain connected",
  domain_deactivated: "Custom domain disconnected",
  domain_removed: "Custom domain removed",
  domain_suspended: "Custom domain suspended",
  domain_resumed: "Custom domain resumed",
};

/** The words for one history entry: what happened, and by whom when it was not the owner. */
export function eventText(e: Pick<DeploymentEvent, "type" | "actor">): string {
  const what = eventWords[e.type] ?? e.type.replace(/_/g, " ");
  return e.actor === "admin" ? `${what} by an administrator` : e.actor === "system" ? `${what} (automatic)` : what;
}

/**
 * The plan's two counts for a user's deployments: how many are KEPT (every deployment listed, running or stopped) and how many RUN. A creation needs room in both (a new
 * deployment is kept AND runs); a start needs room in the running count only. Mirrors the Deploy API's rule, which is what actually decides.
 */
export function planCounts(deployments: Deployment[], limits: { maxActiveDeployments?: number; maxSavedProjects?: number; maxDeployments?: number }) {
  const savedMax = limits.maxSavedProjects ?? limits.maxDeployments ?? 0;
  const runningMax = limits.maxActiveDeployments ?? savedMax;
  const saved = deployments.length;
  const running = deployments.filter((d) => !isStopped(d)).length;
  const savedQuota = quota(saved, savedMax);
  const runningQuota = quota(running, runningMax);
  const createBlockedBy: "saved" | "running" | null = savedQuota.atLimit ? "saved" : runningQuota.atLimit ? "running" : null;
  return { saved, savedMax, running, runningMax, savedQuota, runningQuota, createBlockedBy };
}

/** "1 deployment", "3 deployments". */
export function deploymentsText(n: number): string {
  return `${n} ${n === 1 ? "deployment" : "deployments"}`;
}

/** Why a new deployment cannot be created now, and what to do; null when it can. */
export function createBlockedText(by: "saved" | "running" | null, counts: { savedMax: number; runningMax: number }): string | null {
  if (by === "saved") return `Your plan keeps up to ${deploymentsText(counts.savedMax)} (running or stopped). Delete one you no longer need, or move to a larger plan.`;
  if (by === "running") return `Your plan runs up to ${deploymentsText(counts.runningMax)} at a time. Stop one to make room, or move to a larger plan.`;
  return null;
}

/** How many more deployments the plan allows (never negative), and whether a new one would be refused. */
export function quota(used: number, max: number): { remaining: number; atLimit: boolean; percent: number } {
  const remaining = Math.max(0, max - used);
  return { remaining, atLimit: max > 0 && used >= max, percent: max > 0 ? Math.min(100, Math.round((used / max) * 100)) : 0 };
}

/** A CHARGED price in the smallest unit as people read it: "$0", "$5", "$15", "$4.50" (plans are charged in USD); another currency as "12 EUR". */
export function priceText(amountMinor: number, currency = "USD"): string {
  const units = amountMinor / 100;
  const amount = Number.isInteger(units) ? String(units) : units.toFixed(2);
  return currency === "USD" ? `$${amount}` : `${amount} ${currency}`;
}

/** The APPROXIMATE dirham amount of a dollar price, rounded to the whole dirham. For display next to the dollar price only: never a charged amount. */
export function approximateMad(usdMinor: number, madPerUsd: number): number {
  return Math.round((usdMinor / 100) * madPerUsd);
}
