// Typed client for the gateway's control-plane API. Uses the same-origin session cookie and
// always sends the CSRF header the API requires on state-changing requests.

export interface User {
  id: string; email: string; displayName: string | null; createdAt: string; emailVerifiedAt: string | null;
  /** True for a platform administrator. It only decides whether the dashboard SHOWS the administration link: every /api/admin request is checked on the server. */
  isAdmin?: boolean;
  /** A message the administrators show every user (maintenance, incidents); absent when there is none. */
  announcement?: string | null;
}
export interface Token {
  id: string; name: string; prefix: string; createdAt: string;
  expiresAt: string | null; lastUsedAt: string | null; revokedAt: string | null; active: boolean;
}
export interface CreatedToken { token: Token; secret: string }
export interface Subdomain { id: string; subdomain: string; publicUrl: string; online: boolean }
export interface Project { id: string; name: string; createdAt: string; subdomains: Subdomain[] }
export interface Tunnel {
  tunnelId: string; subdomain: string; publicUrl: string; connectedAt: string;
  requests: number; inFlight: number; tokenId: string | null;
}
export interface Usage { day: string; subdomain: string; requests: number; errors: number; bytesIn: number; bytesOut: number }
export interface AuditEvent { type: string; createdAt: string; ipAddress: string | null; detail: string | null }
export interface DeviceRequest { userCode: string; clientName: string | null; createdAt: string; expiresAt: string }
export interface PublicConfig { turnstileEnabled: boolean; turnstileSiteKey: string }

/** Where a user's Deploy access comes from ("none": no access, and the limits are all zero). */
/** "subscription" (an active Starter, Pro or Business plan) is the only access that grants Deploy; "payment_due" is a failed renewal. "beta" and "preview" are no longer sent. */
export type DeployAccess = "beta" | "subscription" | "preview" | "suspended" | "payment_due" | "none";
/**
 * `GET /api/me/deploy`: what the account may deploy. The same decision the Deploy API enforces. Two counts: `maxActiveDeployments` may RUN at once, `maxSavedProjects` may be
 * KEPT (running or stopped); `maxDeployments` is the older single count and equals `maxSavedProjects`.
 */
export interface DeployStatus {
  betaAccess: boolean; maxDeployments: number; maxActiveDeployments: number; maxSavedProjects: number; maxCustomDomains?: number; maxMemoryMb: number; maxCpuCores: number; maxDiskMb: number; access: DeployAccess;
  /** The plan id (free, starter, pro, business) or "beta"; absent without access. */
  plan?: string | null; planName?: string | null;
  /** Why the account is suspended (only when access is "suspended"). */
  suspensionReason?: string | null;
}
/** A deployment as the Deploy API reports it (through the gateway at /api/deploy). The status is the lower-case runtime state. */
export interface Deployment {
  deploymentId: string; name: string; publicUrl: string; status: string; createdAt: string;
  restartCount?: number | null; lastError?: string | null;
  /** When the last in-place update COMPLETED (null: never updated). It moves only when an update succeeds, so it is how an update whose answer was lost is confirmed. */
  updatedAt?: string | null;
  /**
   * What the deployment is configured to run, read-only (absent from a server that predates it). The values of the environment variables are never sent: only their names.
   * While an update is in progress this is the configuration being applied.
   */
  imageRef?: string | null; port?: number | null; memoryMb?: number | null; cpuCores?: number | null; diskMb?: number | null;
  healthCheckPath?: string | null; envVarNames?: string[] | null;
  /** The NAMES (never values) of the build-time variables the last CLI push reported; null/absent when it reported none. Not runtime variables. */
  buildVariables?: BuildVariables | null;
  /** Set while the deployment is STOPPED (it still exists; Start runs it again). */
  stoppedSince?: string | null;
  /** Who stopped it: "owner" or "admin" (an owner cannot start what an administrator stopped). */
  stoppedBy?: string | null;
}

/** One entry of a deployment's activity history. `severity` is how the dashboard shows it. Never holds a secret. */
export interface DeploymentEvent {
  id: number; deploymentId: string; deploymentName: string; type: string; actor: "owner" | "admin" | "system" | string;
  message: string | null; createdAt: string; severity: "error" | "warning" | "success" | "info";
}

/** One plan as the platform defines and ENFORCES it (`GET /api/plans`, or the bundled plans.json). Prices are what is CHARGED, in the smallest unit (cents for USD). */
export interface Plan {
  id: string; name: string; audience: string; paid: boolean;
  prices: Record<string, number>;
  /** `maxActiveDeployments` run at once; `maxSavedProjects` are kept (running or stopped). The JSON from the API also carries the older `maxDeployments` (= saved). */
  limits: { maxActiveDeployments: number; maxSavedProjects: number; maxDeployments?: number; maxMemoryMb: number; maxCpuCores: number; maxDiskMb: number; maxCustomDomains?: number };
  support: string; logs: string; traffic: string; builds: string; customDomains: string;
  /** False when the administrators do not offer the plan right now. */
  available?: boolean;
}
/**
 * How to show an APPROXIMATE Moroccan dirham amount next to a dollar price. For information only: plans are charged in USD and never in MAD. `live` false: the configured fixed
 * approximation (no recently published rate); `asOf` is when the source published the rate.
 */
export interface MadDisplay { currency: "MAD"; symbol: string; approximate: true; perUsd: number; asOf: string | null; source: string; sourceUrl: string | null; live: boolean }
export interface PlanCatalogView { plans: Plan[]; paymentsAvailable: boolean; currency: string; display?: MadDisplay | null }
export interface BillingView {
  access: DeployAccess; plan: string | null;
  limits: { maxActiveDeployments: number; maxSavedProjects: number; maxDeployments?: number; maxMemoryMb: number; maxCpuCores: number; maxDiskMb: number } | null;
  subscription: { plan: string; status: string; source: string; startsAt: string; endsAt: string; scheduledPlan: string | null } | null;
  invoices: { number: string; status: string; plan: string; amountMinor: number; currency: string; periodStart: string; periodEnd: string; createdAt: string; paidAt: string | null }[];
  /** A checkout started and not paid yet: it grants nothing until the payment provider confirms a payment. */
  pendingCheckout?: { plan: string; createdAt: string } | null;
  /** The version of the Terms and the Refund policy a purchase must be accepted under (older gateways omit it). */
  policy?: { version: string; documents: string[] };
  catalog: { plans: (Omit<Plan, "prices" | "support" | "logs" | "traffic" | "builds" | "customDomains"> & { prices: { currency: string; amountMinor: number }[] })[]; paymentsAvailable: boolean; currency: string };
}
/** One DNS record a user must create for a custom domain (ownership: the TXT record; routing: a CNAME, or A records for an apex domain). */
export interface DnsRecordInstruction { purpose: "ownership" | "routing"; type: string; name: string; value: string; note?: string | null }
/**
 * A custom domain of a deployment. `status`: pending_verification (the TXT record is not seen yet), verified (ownership proven; the routing record is not pointing to AWID
 * yet) or active (routed). `httpsReady` is true ONLY when a trusted certificate is served; only then is `url` given.
 */
export interface CustomDomain {
  id: string; deploymentId: string; hostname: string; status: "pending_verification" | "verified" | "active" | "suspended"; apex: boolean | null;
  /** Why it is not served although it could be (older platforms omit it). */
  suspension?: "plan_limit" | "plan_lapsed" | "owner" | "ownership_lost" | null; suspensionDetail?: string | null; ownershipLostSince?: string | null;
  createdAt: string; verifiedAt: string | null; activatedAt: string | null; lastCheckedAt: string | null; problem: string | null;
  certificateStatus: string; certificateNotAfter: string | null; certificateCheckedAt: string | null; certificateDetail: string | null;
  httpsReady: boolean; url: string | null; records: DnsRecordInstruction[];
}
/** `available`: the platform offers custom domains; `used` / `max`: the account's allowance (max null when it could not be read). */
export interface DomainList { available: boolean; used: number; max: number | null; domains: CustomDomain[] }

export interface CheckoutConfig { provider: "paddle"; environment: "sandbox" | "production"; clientToken: string }
export interface PlanChangeResult { kind: "coming_soon" | "checkout" | "processing" | "declined" | "scheduled" | "unchanged" | "unavailable" | "invalid"; message: string; redirectUrl?: string | null }
export interface BuildVariables { args: string[]; secrets: string[] }
export interface CreateDeployment {
  name: string; imageRef: string; port: number; memoryMb: number; cpuCores: number; diskMb: number;
  healthCheckPath: string;
  /**
   * The deployment's COMPLETE set of environment variables. Left OUT of an update, the deployment keeps the variables it has; an object replaces them all and `{}` removes them all.
   * (A creation without it has none.)
   */
  envVars?: Record<string, string>;
  /** Names only. Omitted: what the platform has recorded stays. The dashboard never sets it (only a CLI push knows what was built). */
  buildVariables?: BuildVariables;
}
/**
 * One runtime environment variable of a deployment. `value` is present ONLY for a plain variable (the owner chose to be able to see it); a secret's value is never sent by the platform,
 * so nothing in the dashboard can show it.
 */
export interface EnvironmentVariable { name: string; secret: boolean; value?: string | null }
export interface EnvironmentView { variables: EnvironmentVariable[]; max: number; deploymentName?: string }
/**
 * A change to a deployment's environment, applied as ONE update (one restart, health-checked, rolled back when it fails). `set` entries: `value` is required for a new variable, for a changed
 * value, and when a secret is made plain; `secret` omitted keeps an existing variable's flag (a new one is secret).
 */
export interface EnvironmentChange { set?: { name: string; value?: string; secret?: boolean }[]; remove?: string[] }
/** The public address of a deployment. The previous one keeps serving the app until `previousUntil` after a change. */
export interface DeploymentAddressInfo { subdomain: string; publicUrl: string; domain: string; previousUrl: string | null; previousUntil: string | null }
export interface SubdomainAvailability { subdomain: string; available: boolean; reason: string | null }

export interface ImageBuild { id: string; status: "queued" | "building" | "deploying" | "succeeded" | "failed" | "canceled"; error: string | null; createdAt: string; startedAt: string | null; finishedAt: string | null }
/** `used`: the Dockerfile of the saved source declares it (null: not known). `overridesPush`: it replaces a value the last push was built with. */
export interface BuildVariable extends EnvironmentVariable { used: boolean | null; overridesPush: boolean }
/** `automatic`: whether a change builds the image by itself, and why not. `pending`: the running image does not have the latest variables. */
export interface BuildVariablesInfo {
  variables: BuildVariable[]; max: number; automatic: { state: "ready" | "no_source" | "stale_source" | "missing_secrets" | "stopped" | "unavailable"; message: string | null };
  pending: boolean; source: { savedAt: string; sizeBytes: number } | null; builds: ImageBuild[];
}
export interface BuildVariablesChangeResult { changed: boolean; buildId: string | null; message: string }
export interface EnvironmentChangeResult {
  changed: boolean; added: string[]; updated: string[]; removed: string[]; notFound: string[]; nowPlain: string[]; nowSecret: string[]; status?: string; message?: string | null;
}
/** A push credential the platform has issued for this account (never the password: the API does not send it to the dashboard, and nothing here could show it). */
export interface RegistryActiveCredential { credentialId: string; state: string; createdAt: string; expiresAt: string | null }
/** `GET /api/registry`: this account's place in the platform's container registry and the state of its push credential. Read-only here: the CLI issues and revokes. */
export interface RegistryStatus {
  registry: string; namespace: string; credentialLifetimeMinutes: number; access: DeployAccess; paused: boolean;
  activeCredential: RegistryActiveCredential | null;
  issuance: { limitPerHour: number; usedLastHour: number };
}
/** "deleted": the platform confirmed the teardown (HTTP 204). "pending": recorded but NOT confirmed yet (HTTP 202). */
export type DeleteOutcome = "deleted" | "pending";

export class ApiError extends Error {
  /**
   * `detail` is the problem's longer explanation (the Deploy API sends one with most refusals). `bodyless` means the response carried nothing usable (empty, HTML or
   * unparseable), which is what a proxy or gateway answers when it could not reach, or did not hear from, the service behind it.
   * `outcome` is "unknown" when the gateway says it sent a request on but never saw the answer (an update that outlived its timeout): the request may have taken effect.
   */
  constructor(public readonly status: number, message: string, public readonly fieldErrors: Record<string, string[]> = {}, public readonly code?: string, public readonly detail?: string, public readonly bodyless = false, public readonly outcome?: string) {
    super(message);
  }
}

function apiFetch(method: string, path: string, body?: unknown, accept?: string): Promise<Response> {
  return fetch(`/api${path}`, {
    method,
    credentials: "same-origin",
    headers: {
      "X-Awid-Csrf": "1",
      ...(accept ? { Accept: accept } : {}),
      ...(body === undefined ? {} : { "Content-Type": "application/json" }),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
}

function parseJson(text: string): unknown {
  try {
    return JSON.parse(text);
  } catch {
    return undefined;
  }
}

/**
 * The error for a failed response. The body is usually JSON problem details; the gateway's rate limiter answers in plain
 * text, which is shown as it is (when short) instead of failing to parse.
 */
function errorFrom(status: number, text: string): ApiError {
  const data = text ? parseJson(text) : undefined;
  if (data !== undefined) return toError(status, data);
  const plain = text.trim();
  return toError(status, plain && plain.length <= 200 && !plain.startsWith("<") ? { title: plain } : undefined);
}

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  const response = await apiFetch(method, path, body);

  if (response.status === 204) return undefined as T;
  const text = await response.text();
  if (!response.ok) throw errorFrom(response.status, text);
  return (text ? JSON.parse(text) : undefined) as T;
}

/** A plain-text response (deployment logs). */
async function requestText(path: string): Promise<string> {
  const response = await apiFetch("GET", path, undefined, "text/plain");
  const text = await response.text();
  if (!response.ok) throw errorFrom(response.status, text);
  return text;
}

export function toError(status: number, data: unknown): ApiError {
  const problem = (data ?? {}) as { title?: string; detail?: string; errors?: Record<string, string[]>; code?: string; outcome?: string; extensions?: { code?: string } };
  const fieldErrors = problem.errors ?? {};
  const first = Object.values(fieldErrors)[0]?.[0];
  const fallback = status === 401 ? "Please sign in." : status === 429 ? "Too many requests. Try again shortly." : `Request failed (${status}).`;
  // The gateway's own refusals nest the code under "extensions"; problems from ASP.NET Core put it at the top level.
  return new ApiError(status, first ?? problem.title ?? fallback, fieldErrors, problem.code ?? problem.extensions?.code, problem.detail, data === undefined || data === null, typeof problem.outcome === "string" ? problem.outcome : undefined);
}

export const api = {
  me: () => request<User>("GET", "/me"),
  publicConfig: () => request<PublicConfig>("GET", "/config"),
  register: (email: string, password: string, displayName?: string, turnstileToken?: string) =>
    request<User>("POST", "/auth/register", { email, password, displayName, turnstileToken }),
  login: (email: string, password: string, turnstileToken?: string) =>
    request<User>("POST", "/auth/login", { email, password, turnstileToken }),
  logout: () => request<void>("POST", "/auth/logout"),
  changePassword: (currentPassword: string, newPassword: string) => request<void>("POST", "/account/password", { currentPassword, newPassword }),

  tokens: () => request<Token[]>("GET", "/tokens"),
  createToken: (name: string, expiresInDays: number | null) => request<CreatedToken>("POST", "/tokens", { name, expiresInDays }),
  revokeToken: (id: string) => request<void>("DELETE", `/tokens/${encodeURIComponent(id)}`),

  projects: () => request<Project[]>("GET", "/projects"),
  createProject: (name: string) => request<Project>("POST", "/projects", { name }),
  deleteProject: (id: string) => request<void>("DELETE", `/projects/${encodeURIComponent(id)}`),
  reserveSubdomain: (projectId: string, subdomain: string) => request<Subdomain>("POST", `/projects/${encodeURIComponent(projectId)}/subdomains`, { subdomain }),
  releaseSubdomain: (projectId: string, id: string) => request<void>("DELETE", `/projects/${encodeURIComponent(projectId)}/subdomains/${encodeURIComponent(id)}`),

  tunnels: () => request<Tunnel[]>("GET", "/tunnels"),
  stopTunnel: (tunnelId: string) => request<void>("DELETE", `/tunnels/${encodeURIComponent(tunnelId)}`),
  usage: (days: number) => request<Usage[]>("GET", `/usage?days=${days}`),
  audit: () => request<AuditEvent[]>("GET", "/audit"),

  device: (code: string) => request<DeviceRequest>("GET", `/device/${encodeURIComponent(code)}`),
  approveDevice: (code: string) => request<void>("POST", `/device/${encodeURIComponent(code)}/approve`),
  denyDevice: (code: string) => request<void>("POST", `/device/${encodeURIComponent(code)}/deny`),

  requestPasswordReset: (email: string) =>
    request<void>("POST", "/auth/password-reset/request", { email }),
  confirmPasswordReset: (token: string, newPassword: string) =>
    request<void>("POST", "/auth/password-reset/confirm", { token, newPassword }),
  // AWID Deploy: /api/me/deploy is answered by the gateway; the rest is the Deploy API behind the gateway's /api/deploy proxy (same session cookie, same CSRF header).
  deployStatus: () => request<DeployStatus>("GET", "/me/deploy"),
  deployments: () => request<Deployment[]>("GET", "/deploy/deployments"),
  deployment: (id: string) => request<Deployment>("GET", `/deploy/deployments/${encodeURIComponent(id)}`),
  createDeployment: (body: CreateDeployment) => request<Deployment>("POST", "/deploy/deployments", body),
  /**
   * Updates a deployment IN PLACE (the same id, name and address): its container is replaced with one built from this configuration, which replaces the whole previous
   * one, environment variables included. A failed update restores the previous version. It can take longer than the gateway waits: see `describeDeployError`
   * ("update") for the answers that leave the outcome unknown.
   */
  updateDeployment: (id: string, body: CreateDeployment) => request<Deployment>("PUT", `/deploy/deployments/${encodeURIComponent(id)}`, body),
  /** The names, flags and plain values of a deployment's environment (404: the deployment is not yours, or this platform version has no environment API). */
  deploymentEnvironment: (id: string) => request<EnvironmentView>("GET", `/deploy/deployments/${encodeURIComponent(id)}/env`),
  /** Applies a change to the environment as ONE update. The same answers, and the same unknown outcome, as an update. */
  changeDeploymentEnvironment: (id: string, change: EnvironmentChange) => request<EnvironmentChangeResult>("POST", `/deploy/deployments/${encodeURIComponent(id)}/env`, change),
  deploymentAddress: (id: string) => request<DeploymentAddressInfo>("GET", `/deploy/deployments/${encodeURIComponent(id)}/address`),
  /** Moves a deployment to another subdomain: routing only, nothing is rebuilt or restarted. */
  changeDeploymentAddress: (id: string, subdomain: string) => request<DeploymentAddressInfo>("PUT", `/deploy/deployments/${encodeURIComponent(id)}/address`, { subdomain }),
  subdomainAvailability: (name: string, deploymentId: string) =>
    request<SubdomainAvailability>("GET", `/deploy/subdomains/${encodeURIComponent(name)}?deployment=${encodeURIComponent(deploymentId)}`),
  buildVariables: (id: string) => request<BuildVariablesInfo>("GET", `/deploy/deployments/${encodeURIComponent(id)}/build-variables`),
  /** Saves build variables; when the platform has the source it also builds the image and deploys it (`buildId`). */
  changeBuildVariables: (id: string, change: EnvironmentChange) => request<BuildVariablesChangeResult>("POST", `/deploy/deployments/${encodeURIComponent(id)}/build-variables`, change),
  startBuild: (id: string) => request<{ buildId: string }>("POST", `/deploy/deployments/${encodeURIComponent(id)}/builds`),
  imageBuild: (id: string, buildId: string) => request<{ build: ImageBuild; log: string | null }>("GET", `/deploy/deployments/${encodeURIComponent(id)}/builds/${encodeURIComponent(buildId)}`),
  cancelBuild: (id: string, buildId: string) => request<void>("DELETE", `/deploy/deployments/${encodeURIComponent(id)}/builds/${encodeURIComponent(buildId)}`),
  removeSource: (id: string) => request<void>("DELETE", `/deploy/deployments/${encodeURIComponent(id)}/source`),
  /** Restarts a deployment: a new container from the same image and settings (environment variables kept). The same answers, and the same unknown outcome, as an update. */
  restartDeployment: (id: string) => request<Deployment>("POST", `/deploy/deployments/${encodeURIComponent(id)}/restart`),
  /** Stops a deployment WITHOUT deleting it ("stopping": recorded, the platform is completing it). Start runs it again with the same configuration. */
  stopDeployment: async (id: string): Promise<{ deployment: Deployment | null; pending: boolean }> => {
    const response = await apiFetch("POST", `/deploy/deployments/${encodeURIComponent(id)}/stop`);
    const text = await response.text();
    if (!response.ok) throw errorFrom(response.status, text);
    return response.status === 202 ? { deployment: null, pending: true } : { deployment: JSON.parse(text) as Deployment, pending: false };
  },
  /** Starts a stopped deployment from its saved configuration and environment. A failed start leaves it stopped (status "failed"), with the reason. */
  startDeployment: (id: string) => request<Deployment>("POST", `/deploy/deployments/${encodeURIComponent(id)}/start`),
  /** The custom domains of a deployment, with their DNS records and status, and the account's allowance. */
  deploymentDomains: (id: string) => request<DomainList>("GET", `/deploy/deployments/${encodeURIComponent(id)}/domains`),
  /** Claims a host name for a deployment; it is routed only after its DNS proves ownership and points to AWID. */
  addDomain: (id: string, hostname: string) => request<CustomDomain>("POST", `/deploy/deployments/${encodeURIComponent(id)}/domains`, { hostname }),
  /** Checks a domain's DNS now (the platform also checks every few minutes). */
  verifyDomain: (id: string, domainId: string) => request<CustomDomain>("POST", `/deploy/deployments/${encodeURIComponent(id)}/domains/${encodeURIComponent(domainId)}/verify`),
  /** Removes a domain; it stops being served at once. */
  removeDomain: (id: string, domainId: string) => request<void>("DELETE", `/deploy/deployments/${encodeURIComponent(id)}/domains/${encodeURIComponent(domainId)}`),
  /** Stops serving a domain, keeping everything about it. */
  suspendDomain: (id: string, domainId: string) => request<CustomDomain>("POST", `/deploy/deployments/${encodeURIComponent(id)}/domains/${encodeURIComponent(domainId)}/suspend`),
  /** Serves a suspended domain again, if the plan has room (409 otherwise). */
  resumeDomain: (id: string, domainId: string) => request<CustomDomain>("POST", `/deploy/deployments/${encodeURIComponent(id)}/domains/${encodeURIComponent(domainId)}/resume`),
  /** The deployment's activity history, newest first. */
  deploymentEvents: (id: string, before?: number) => request<DeploymentEvent[]>("GET", `/deploy/deployments/${encodeURIComponent(id)}/events${before ? `?before=${before}` : ""}`),
  /** The account's NOTABLE events of the last 30 days (failures, updates, stops, starts, recoveries), newest first; `after`: only newer ones. The notifications are made of these. */
  recentEvents: (after?: number) => request<DeploymentEvent[]>("GET", `/deploy/events${after ? `?after=${after}` : ""}`),
  /** "deleted" only for HTTP 204 (confirmed). HTTP 202 is "pending": recorded, not yet confirmed, never reported as deleted. */
  deleteDeployment: async (id: string): Promise<DeleteOutcome> => {
    const response = await apiFetch("DELETE", `/deploy/deployments/${encodeURIComponent(id)}`);
    if (response.status === 204) return "deleted";
    const text = await response.text();
    if (response.status === 202) return "pending";
    if (!response.ok) throw errorFrom(response.status, text);
    throw new ApiError(response.status, `Unexpected response (${response.status}) to the delete request.`);
  },
  deploymentLogs: (id: string, tail: number) => requestText(`/deploy/deployments/${encodeURIComponent(id)}/logs?tail=${tail}`),

  /**
   * The account's registry status, or null when the platform does not issue registry credentials (HTTP 404: the feature is off). This is the ONLY registry call the
   * dashboard has, and it only reads: issuing and revoking a push credential belong to the CLI, so there is deliberately no method for either here.
   */
  registry: async (): Promise<RegistryStatus | null> => {
    try {
      return await request<RegistryStatus>("GET", "/registry");
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) return null;
      throw e;
    }
  },

  plans: () => request<PlanCatalogView>("GET", "/plans"),
  billing: () => request<BillingView>("GET", "/billing"),
  /** `acceptedPolicyVersion`: the version of the Terms and the Refund policy the customer accepted. The server REQUIRES it (and refuses anything but its current version) for a purchase: a first paid plan or a charged upgrade. */
  changePlan: (plan: string, acceptedPolicyVersion?: string) => request<PlanChangeResult>("POST", "/billing/plan", acceptedPolicyVersion ? { plan, acceptedPolicyVersion } : { plan }),
  /** What the checkout page needs to open the provider's checkout: public values (the environment and Paddle's client-side token). */
  checkoutConfig: () => request<CheckoutConfig>("GET", "/billing/checkout-config"),

  requestEmailVerification: () => request<void>("POST", "/account/email/verify/request"),
  confirmEmailVerification: (token: string) =>
    request<void>("POST", "/account/email/verify/confirm", { token }),
};

// ---- Administration (/api/admin): answered only for administrators; every change needs a reason and is audited on the server. ----------------------------------------------

/** One subscription as the administrators see it. `managedBy`: "manual" (an administrator set it, no payment) or the payment provider ("paddle"). `endsAt` null: no end date. */
export interface AdminSubscriptionView {
  id: string; plan: string; state: "active" | "past_due" | "canceled" | "expired" | "pending" | "scheduled" | "none"; managedBy: string;
  startsAt: string; endsAt: string | null; endedAt: string | null; scheduledPlan: string | null; legacy: boolean;
}
/** The subscription that decides the account's plan, and the running manual and Paddle ones apart (an account can hold both). */
export interface AdminSubscriptionSummary {
  state: AdminSubscriptionView["state"]; plan: string | null; managedBy: string | null;
  current: AdminSubscriptionView | null; manual: AdminSubscriptionView | null; provider: AdminSubscriptionView | null;
}
export interface AdminUserRow {
  id: string; email: string; displayName: string | null; createdAt: string; emailVerifiedAt: string | null; status: string;
  access: DeployAccess; plan: string | null; isAdmin: boolean; subscription: AdminSubscriptionSummary;
  deployments: { deployments: number; running: number; stopped: number; failed: number; memoryMb: number; cpuCores: number; diskMb: number } | null;
}
export interface AdminDeploymentView {
  deploymentId: string; name: string; userId: string; state: string; publicUrl: string; imageRef: string; port: number; memoryMb: number; cpuCores: number; diskMb: number;
  healthCheckPath: string; envVarCount: number | null; createdAt: string; updatedAt: string | null; stoppedSince: string | null; stoppedBy: string | null;
  deletedAt: string | null; lastError: string | null; restartCount: number;
}
export interface AdminDeploymentRow { deployment: AdminDeploymentView; ownerEmail: string | null; ownerStatus: string | null; ownerPlan: string | null }
export interface AdminAction { id: number; createdAt: string; adminEmail: string; action: string; changes?: string | null; reason: string | null; outcome: string; targetType?: string; targetId?: string }
export interface AdminSetting { key: string; kind: "bool" | "text"; label: string; description: string; default: string; value: string }
export type AdminOverview = any;
export type AdminUserDetail = any;
export type AdminDeploymentDetail = { detail: { deployment: AdminDeploymentView; runtime: any; events: (DeploymentEvent & { userId?: string })[] }; owner: { id: string; email: string } | null; adminActions: AdminAction[] };
/** A custom domain claim as an administrator sees it. The server never sends its verification value. */
export interface AdminDomain {
  id: string; hostname: string; deploymentId: string; deploymentName: string | null; deploymentState: string | null; userId: string;
  status: "pending_verification" | "verified" | "active" | "suspended";
  suspension: "plan_limit" | "plan_lapsed" | "owner" | "ownership_lost" | null; suspendedAt: string | null;
  createdAt: string; verifiedAt: string | null; activatedAt: string | null; ownershipConfirmedAt: string | null; ownershipLostSince: string | null;
  routingConfirmedAt: string | null; lastCheckedAt: string | null; problem: string | null;
  certificateStatus: string; certificateNotAfter: string | null; certificateCheckedAt: string | null; certificateDetail: string | null; httpsReady: boolean;
  removedAt: string | null; removedReason: string | null;
}
export interface AdminDomainRow { domain: AdminDomain; ownerEmail: string | null; ownerStatus: string | null }
export interface AdminDomainList { hostname: string | null; total: number; offset: number; limit: number; items: AdminDomainRow[] }
export interface AdminDomainDetail { domain: AdminDomain; owner: { id: string; email: string } | null; adminActions: AdminAction[] }

function query(params: Record<string, string | number | boolean | undefined | null>): string {
  const entries = Object.entries(params).filter(([, v]) => v !== undefined && v !== null && v !== "");
  return entries.length === 0 ? "" : `?${entries.map(([k, v]) => `${encodeURIComponent(k)}=${encodeURIComponent(String(v))}`).join("&")}`;
}

export const adminApi = {
  overview: () => request<AdminOverview>("GET", "/admin/overview"),
  users: (p: { q?: string; status?: string; plan?: string; offset?: number; limit?: number }) => request<{ total: number; items: AdminUserRow[] }>("GET", `/admin/users${query(p)}`),
  user: (id: string) => request<AdminUserDetail>("GET", `/admin/users/${encodeURIComponent(id)}`),
  userAction: (id: string, action: "deactivate" | "reactivate" | "suspend" | "unsuspend" | "ban" | "unban", reason: string, stopDeployments?: boolean) =>
    request<{ status: string; stoppedDeployments: { deploymentId: string; ok: boolean; problem: string | null }[] }>("POST", `/admin/users/${encodeURIComponent(id)}/${action}`, { reason, stopDeployments }),
  /** Manual subscriptions only: the server never changes a Paddle subscription. `months` 0: until it is deactivated. */
  activateSubscription: (id: string, plan: string, months: number, reason: string) =>
    request<{ subscription: AdminSubscriptionSummary; capacityWarning: string | null }>("POST", `/admin/users/${encodeURIComponent(id)}/subscription/activate`, { plan, months, reason }),
  deactivateSubscription: (id: string, reason: string, stopDeployments: boolean) =>
    request<{ subscription: AdminSubscriptionSummary; stoppedDeployments: { deploymentId: string; ok: boolean; problem: string | null }[] }>("POST", `/admin/users/${encodeURIComponent(id)}/subscription/deactivate`, { confirm: true, reason, stopDeployments }),
  deployments: (p: { userId?: string; state?: string; q?: string; plan?: string; includeDeleted?: boolean; offset?: number; limit?: number }) =>
    request<{ total: number; items: AdminDeploymentRow[] }>("GET", `/admin/deployments${query(p)}`),
  deployment: (id: string) => request<AdminDeploymentDetail>("GET", `/admin/deployments/${encodeURIComponent(id)}`),
  deploymentAction: (id: string, action: "stop" | "start" | "restart", reason: string) => request<unknown>("POST", `/admin/deployments/${encodeURIComponent(id)}/${action}`, { reason }),
  deleteDeployment: (id: string, confirmName: string, reason: string) => request<unknown>("POST", `/admin/deployments/${encodeURIComponent(id)}/delete`, { confirmName, reason }),
  logs: (p: { source: "account" | "admin" | "deployment" | "billing"; q?: string; type?: string; userId?: string; before?: number; limit?: number; attention?: boolean }) => request<Record<string, unknown>[]>("GET", `/admin/logs${query(p)}`),
  resolveBillingEvent: (id: number, reason: string) => request<unknown>("POST", `/admin/billing/events/${id}/resolve`, { reason }),
  /** Custom domain claims: `hostname` looks up exactly one name; otherwise `q` (part of a name), `status`, `offset`, `limit` page through all of them. */
  domains: (p: { hostname?: string; q?: string; status?: string; offset?: number; limit?: number }) => request<AdminDomainList>("GET", `/admin/domains${query(p)}`),
  domain: (id: string) => request<AdminDomainDetail>("GET", `/admin/domains/${encodeURIComponent(id)}`),
  /** Releases a claim. 200: the Runtime confirmed the route change; 202: released, route update still pending (the platform retries). */
  releaseDomain: (id: string, reason: string) => request<{ released: AdminDomain; routeUpdated: boolean }>("POST", `/admin/domains/${encodeURIComponent(id)}/release`, { reason }),
  settings: () => request<{
    settings: AdminSetting[];
    configuration: { freePreviewEnabled: boolean; registryEnabled: boolean; administrators: number };
    capacity: { mode: string; maxTenants: number | null; maxMemoryMb: number | null; maxCpuCores: number | null; maxDiskMb: number | null; deployments: number; reservedMemoryMb: number; reservedCpuCores: number } | null;
    planCapacity: { plan: string; fits: boolean; deployments: number; memoryMb: number; cpuCores: number; diskMb: number; verdict: string }[];
  }>("GET", "/admin/settings"),
  changeSetting: (key: string, value: string, reason: string) => request<{ key: string; value: string }>("PUT", `/admin/settings/${encodeURIComponent(key)}`, { value, reason }),
};
