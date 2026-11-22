// Rules and wording for the Deploy pages, kept apart from the components so they can be tested directly.
// The server (the Deploy API and the Runtime Manager) is always the authority: these checks only catch mistakes before a request is sent,
// and they mirror the server's rules (Awid.Runtime.ImageReference, TenantNaming and RequestValidator) as they are today.

import { ApiError, type CreateDeployment } from "./api";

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
  starting: { label: "Starting", tone: "warning", inProgress: true, description: "The container is starting. It becomes Running once its health check passes." },
  running: { label: "Running", tone: "online", inProgress: false, description: "The container is running and answering its health check." },
  stopping: { label: "Stopping", tone: "warning", inProgress: true, description: "The container is being stopped." },
  deleting: { label: "Deleting", tone: "warning", inProgress: true, description: "The deletion is recorded but the platform has not confirmed it yet. It is not deleted yet; it completes automatically." },
  crashlooping: { label: "Crash looping", tone: "danger", inProgress: false, description: "The container keeps crashing and the platform has stopped restarting it. Check the logs, fix the problem and deploy again." },
  failed: { label: "Failed", tone: "danger", inProgress: false, description: "The deployment could not be started or has failed. See the last error and the logs." },
  stopped: { label: "Stopped", tone: "neutral", inProgress: false, description: "The container is not running." },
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

export const imageReferenceFormat = "<registry>/<your-user-id>/<name>@sha256:<64 hex digits>";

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
    problems.push("Image reference must start with the registry host, as printed by 'awid deploy push'.");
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

/** Checks the form. `body` is set only when there is nothing to correct. */
export function validateDeploymentForm(values: DeploymentFormValues, ownerId: string, limits: DeploymentLimits): { errors: DeploymentFormErrors; body?: CreateDeployment } {
  const errors: DeploymentFormErrors = {};

  const name = values.name.trim();
  const nameProblem = deploymentNameProblem(name);
  if (nameProblem) errors.name = nameProblem;

  const imageRef = values.imageRef.trim();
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

// ---- Errors ---------------------------------------------------------------------------------------------------------------------------

/** What the user asked for when a request failed. */
export type DeployOperation = "create" | "delete";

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
]);

/** The server's explanation: its detail alone when the title is a generic default, otherwise "title: detail". */
function failureText(error: ApiError): string {
  if (!error.detail) return error.message;
  return genericTitles.has(error.message) ? error.detail : `${error.message}: ${error.detail}`;
}

function unknownOutcome(cause: string, operation: DeployOperation): DeployErrorInfo {
  const what = operation === "create"
    ? "The deployment may or may not have been created. Check the list of deployments before trying again."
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
  if (error.code === "EMAIL_NOT_VERIFIED") return { message: "Verify your email address to create or delete deployments. The banner at the top of the page can resend the email.", problems: [], ambiguous: false };
  if (error.status === 401) return { message: "Your session has expired. Sign in again.", problems: [], ambiguous: false };
  if (error.status === 403) return { message: "Deploy is not enabled for your account.", problems: [], ambiguous: false };
  if (error.status === 400) {
    const problems = Object.values(error.fieldErrors).flat();
    return { message: "The deployment was not created. Correct the following and try again.", problems: problems.length > 0 ? problems : [error.message], ambiguous: false };
  }
  // The gateway answers these without a body when the Deploy API did not answer in time (504) or could not be reached or understood (503, 502). A request
  // that reached the Deploy API may still have been carried out, so the outcome is unknown. (A problem WITH a body, such as "Runtime unavailable", is a real answer.)
  if (error.bodyless && error.status === 504) return unknownOutcome("The Deploy service did not answer in time.", operation);
  if (error.bodyless && (error.status === 502 || error.status === 503)) return unknownOutcome("The Deploy service could not be reached or did not answer properly.", operation);
  return { message: failureText(error), problems: [], ambiguous: false };
}

/** What to tell the user when a page cannot load its Deploy data. */
export function describeLoadError(error: unknown, fallback: string): string {
  if (!(error instanceof ApiError)) return fallback;
  if (error.status === 404) return "Deploy is not available on this AWID server.";
  if (error.status === 504) return "The Deploy service did not answer in time. Try again shortly.";
  if (error.status === 502 || error.status === 503) return "The Deploy service is unavailable right now. Try again shortly.";
  if (error.status === 401) return "Your session has expired. Sign in again.";
  if (error.status === 403) return "Deploy is not enabled for your account.";
  return failureText(error);
}
