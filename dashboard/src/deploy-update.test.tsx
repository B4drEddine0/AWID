import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes, useLocation } from "react-router-dom";
import { AuthProvider } from "./auth";
import { api, ApiError, toError, type DeployStatus, type Deployment } from "./api";
import { DeployPage } from "./pages/DeployPage";
import { DeploymentPage } from "./pages/DeploymentPage";
import { OverviewPage } from "./pages/OverviewPage";
import {
  defaultFormValues, describeDeployError, formFromDeployment, pollInterval, resolveUnconfirmedUpdate, resourcesText, statusInfo, updateConfirmForMs, updateSettleMs, validateUpdateForm,
  type DeploymentFormValues,
} from "./deploy";
import { formatDate } from "./format";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const USER_ID = "a1b2c3d4-2222-3333-4444-555555555555";
const OLD_REF = `registry.example.com/${USER_ID}/my-app@sha256:${"a".repeat(64)}`;
const NEW_REF = `registry.example.com/${USER_ID}/my-app@sha256:${"b".repeat(64)}`;
const OLD_SHORT = `my-app@sha256:${"a".repeat(64)}`;   // how the dashboard shows OLD_REF: no registry host, no namespace
const ID = "a1".repeat(16);
const slow = { timeout: 4000 };

const user = { id: USER_ID, email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" };
const unverifiedUser = { ...user, emailVerifiedAt: null };
const plan: DeployStatus = { betaAccess: false, maxDeployments: 2, maxActiveDeployments: 2, maxSavedProjects: 2, maxMemoryMb: 512, maxCpuCores: 1, maxDiskMb: 1024, access: "preview" };
const noAccess: DeployStatus = { betaAccess: false, maxDeployments: 0, maxActiveDeployments: 0, maxSavedProjects: 0, maxMemoryMb: 0, maxCpuCores: 0, maxDiskMb: 0, access: "none" };

/** A deployment as a current server reports it: with its configuration (and the NAMES of its environment variables). */
const configured = (over: Partial<Deployment> = {}): Deployment => ({
  deploymentId: ID, name: "my-app", publicUrl: "https://my-app.awid.tech", status: "running", createdAt: "2026-11-20T10:00:00Z", updatedAt: null,
  imageRef: OLD_REF, port: 8080, memoryMb: 256, cpuCores: 0.25, diskMb: 512, healthCheckPath: "/health", envVarNames: [], ...over,
});
/** The same deployment as an older server reports it: no configuration. */
const bare = (over: Partial<Deployment> = {}): Deployment => ({ deploymentId: ID, name: "my-app", publicUrl: "https://my-app.awid.tech", status: "running", createdAt: "2026-11-20T10:00:00Z", ...over });

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const problem = (status: number, title: string, detail?: string, extra: Record<string, unknown> = {}) => json({ title, detail, status, ...extra }, status);

type Handler = (init?: RequestInit) => Response | Promise<Response>;

function gateway(routes: Record<string, Handler>) {
  return vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const key = `${init?.method ?? "GET"} ${String(input)}`;
    const handler = routes[key];
    // A platform that predates the environment API (the Environment card says so quietly): these tests are about something else unless they route it.
    if (!handler && key.startsWith("GET ") && /\/api\/deploy\/deployments\/[^/]+\/(env|address|build-variables)$/.test(String(input))) return new Response(JSON.stringify({ title: "Not Found", status: 404 }), { status: 404, headers: { "Content-Type": "application/json" } });
    // Likewise a platform that predates custom domains (the Domains card says so quietly).
    if (!handler && key.startsWith("GET ") && /\/api\/deploy\/deployments\/[^/]+\/domains$/.test(String(input))) return new Response(JSON.stringify({ title: "Not Found", status: 404 }), { status: 404, headers: { "Content-Type": "application/json" } });
    if (!handler) throw new Error(`unexpected request: ${key}`);
    return handler(init);
  });
}

const calls = (spy: ReturnType<typeof gateway>, key: string) => spy.mock.calls.filter(([input, init]) => `${init?.method ?? "GET"} ${String(input)}` === key);

/** Answers each request in turn with the next response; the last one repeats. */
function sequence(...responses: (() => Response)[]): Handler {
  let n = 0;
  return () => responses[Math.min(n++, responses.length - 1)]();
}

function Where() {
  const location = useLocation();
  return <output data-testid="where">{location.pathname}</output>;
}

function renderPage(path: string) {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <AuthProvider>
        <Routes>
          <Route path="/dashboard" element={<OverviewPage />} />
          <Route path="/dashboard/deploy" element={<DeployPage />} />
          <Route path="/dashboard/deploy/:id" element={<DeploymentPage />} />
        </Routes>
        <Where />
      </AuthProvider>
    </MemoryRouter>,
  );
}

/** What a browser does when a hidden tab becomes visible again: the page refreshes at once (see usePolling). */
function refreshNow() {
  Object.defineProperty(document, "visibilityState", { configurable: true, get: () => "visible" });
  fireEvent(document, new Event("visibilitychange"));
}

// ---- the logic ------------------------------------------------------------------------------------------------------------------------

describe("the updating state", () => {
  it("is a state that changes by itself, said plainly, and refreshed quickly", () => {
    const info = statusInfo("updating");
    expect(info).toMatchObject({ label: "Updating", tone: "warning", inProgress: true });
    expect(info.description).toMatch(/previous version is restored automatically/);
    expect(pollInterval("updating")).toBe(3000);
    expect(statusInfo("UPDATING").label).toBe("Updating");
  });

  it("keeps crash-looping, failed and unknown states as they were", () => {
    expect(statusInfo("crashlooping")).toMatchObject({ label: "Crash looping", tone: "danger", inProgress: false });
    expect(statusInfo("failed")).toMatchObject({ label: "Failed", tone: "danger" });
    expect(statusInfo("unknown").label).toBe("Unknown");
    expect(statusInfo("something-new").label).toBe("Something-new");
  });
});

describe("resources", () => {
  it("are one line of what the deployment is set to use, or nothing when the server did not say", () => {
    expect(resourcesText(configured())).toBe("256 MB memory · 0.25 CPU cores · 512 MB disk");
    expect(resourcesText(configured({ cpuCores: 1 }))).toBe("256 MB memory · 1 CPU core · 512 MB disk");
    expect(resourcesText(bare())).toBeNull();
  });
});

describe("the update form's rules", () => {
  const limits = { maxMemoryMb: 512, maxCpuCores: 1, maxDiskMb: 1024 };
  const values = (over: Partial<DeploymentFormValues> = {}): DeploymentFormValues => ({ ...formFromDeployment(configured())!, imageRef: NEW_REF, ...over });

  it("starts from what the deployment runs now, with the environment empty and the name unchanged", () => {
    expect(formFromDeployment(configured())).toEqual({ name: "my-app", imageRef: OLD_REF, port: "8080", memoryMb: "256", cpuCores: "0.25", diskMb: "512", healthCheckPath: "/health", env: "" });
  });

  it("is not offered when the server does not send the configuration: it would have to guess", () => {
    expect(formFromDeployment(bare())).toBeNull();
    expect(formFromDeployment(configured({ imageRef: null }))).toBeNull();
    expect(formFromDeployment(configured({ port: undefined }))).toBeNull();
  });

  it("builds the request from a valid form, with the same name", () => {
    const { errors, body } = validateUpdateForm(values({ port: "9090", env: "MODE=new" }), USER_ID, limits, { envNames: [], removeEnv: false });
    expect(errors).toEqual({});
    expect(body).toEqual({ name: "my-app", imageRef: NEW_REF, port: 9090, memoryMb: 256, cpuCores: 0.25, diskMb: 512, healthCheckPath: "/health", envVars: { MODE: "new" } });
  });

  it("applies the image policy and the plan like the create form", () => {
    expect(validateUpdateForm(values({ imageRef: `registry.example.com/${USER_ID}/my-app:latest` }), USER_ID, limits, { envNames: [], removeEnv: false }).errors.imageRef).toMatch(/pinned by digest/);
    expect(validateUpdateForm(values({ imageRef: `registry.example.com/b9b9/app@sha256:${"a".repeat(64)}` }), USER_ID, limits, { envNames: [], removeEnv: false }).errors.imageRef).toMatch(/own user ID namespace/);
    expect(validateUpdateForm(values({ memoryMb: "9999" }), USER_ID, limits, { envNames: [], removeEnv: false }).errors.memoryMb).toMatch(/at most 512 MB/);
  });

  it("reads an empty environment box as 'keep them': the request leaves the environment out, and never sends an empty one", () => {
    const empty = validateUpdateForm(values(), USER_ID, limits, { envNames: ["API_KEY", "DB_URL"], removeEnv: false });
    expect(empty.errors).toEqual({});
    expect(empty.body).toBeDefined();
    expect("envVars" in empty.body!).toBe(false);                                                // omitted, not {}
    expect(JSON.stringify(empty.body)).not.toContain("envVars");
  });

  it("accepts entered variables, or an explicit removal, but not both", () => {
    expect(validateUpdateForm(values({ env: "API_KEY=x\nDB_URL=y" }), USER_ID, limits, { envNames: ["API_KEY", "DB_URL"], removeEnv: false }).body?.envVars).toEqual({ API_KEY: "x", DB_URL: "y" });
    expect(validateUpdateForm(values(), USER_ID, limits, { envNames: ["API_KEY"], removeEnv: true }).body?.envVars).toEqual({});
    expect(validateUpdateForm(values({ env: "A=1" }), USER_ID, limits, { envNames: ["API_KEY"], removeEnv: true }).errors.env).toMatch(/remove all environment variables, but some are entered/);
  });

  it("leaves the environment out as well when the deployment has none (nothing to lose, nothing to say)", () => {
    const result = validateUpdateForm(values(), USER_ID, limits, { envNames: [], removeEnv: false });
    expect(result.body).toBeDefined();
    expect("envVars" in result.body!).toBe(false);
  });

  it("sends an empty set only for an explicit 'remove all', and the complete entered set otherwise", () => {
    expect(validateUpdateForm(values(), USER_ID, limits, { envNames: ["A"], removeEnv: true }).body?.envVars).toEqual({});
    expect(validateUpdateForm(values({ env: "B=2" }), USER_ID, limits, { envNames: ["A"], removeEnv: false }).body?.envVars).toEqual({ B: "2" });   // replaces A
  });

  it("still starts a create form from the plan defaults (unchanged)", () => {
    expect(defaultFormValues(limits).port).toBe("8080");
  });
});

describe("what became of an update whose answer was lost", () => {
  const before = { updatedAt: "2026-11-20T10:00:00Z" };
  const at = (notUpdatingForMs: number, elapsedMs: number) => ({ notUpdatingForMs, elapsedMs });

  it("is 'applied' as soon as the last-updated time moved", () => {
    expect(resolveUnconfirmedUpdate({ status: "starting", updatedAt: "2026-11-24T12:00:00Z" }, before, at(0, 1000))).toBe("applied");
    expect(resolveUnconfirmedUpdate({ status: "updating", updatedAt: "2026-11-24T12:00:00Z" }, before, at(0, 1000))).toBe("applied");
    expect(resolveUnconfirmedUpdate({ status: "starting", updatedAt: "2026-11-24T12:00:00Z" }, { updatedAt: null }, at(0, 1000))).toBe("applied");   // the first update ever
  });

  it("waits while it is still updating", () => {
    expect(resolveUnconfirmedUpdate({ status: "updating", updatedAt: before.updatedAt }, before, at(0, 60_000))).toBe("waiting");
  });

  it("is 'not-applied' only after the deployment has stayed not-updating and unchanged for a while", () => {
    expect(resolveUnconfirmedUpdate({ status: "running", updatedAt: before.updatedAt }, before, at(updateSettleMs - 1, 20_000))).toBe("waiting");
    expect(resolveUnconfirmedUpdate({ status: "running", updatedAt: before.updatedAt }, before, at(updateSettleMs, 20_000))).toBe("not-applied");
    expect(resolveUnconfirmedUpdate({ status: "running", updatedAt: null }, { updatedAt: null }, at(updateSettleMs, 20_000))).toBe("not-applied");
  });

  it("is 'unconfirmed' - neither applied nor failed - when it is still not decided after five minutes", () => {
    expect(resolveUnconfirmedUpdate({ status: "updating", updatedAt: before.updatedAt }, before, at(0, updateConfirmForMs))).toBe("unconfirmed");
    expect(resolveUnconfirmedUpdate({ status: "updating", updatedAt: before.updatedAt }, before, at(0, updateConfirmForMs - 1))).toBe("waiting");
  });

  it("waits the same times as the CLI: ten seconds before 'did not take effect', five minutes before giving up", () => {
    expect(updateSettleMs).toBe(10_000);
    expect(updateConfirmForMs).toBe(300_000);
  });

  it("compares moments, not text", () => {
    expect(resolveUnconfirmedUpdate({ status: "running", updatedAt: "2026-11-20T10:00:00.000Z" }, before, at(updateSettleMs, 20_000))).toBe("not-applied");
  });
});

describe("update failures", () => {
  it("reads the gateway's 'outcome: unknown' (a problem WITH a body) as an unknown outcome", () => {
    const e = toError(504, { title: "The update is taking longer than expected", status: 504, detail: "The update was sent and is still being applied.", outcome: "unknown" });
    expect(e.outcome).toBe("unknown");
    expect(e.bodyless).toBe(false);
    const info = describeDeployError(e, "update");
    expect(info.ambiguous).toBe(true);
    expect(info.message).toMatch(/may or may not have been applied, and may still be running/);
    expect(info.message).toMatch(/Do not send it again/);
  });

  it("reads the Deploy API's 'Update did not finish' as an unknown outcome", () => {
    const info = describeDeployError(toError(500, { title: "Update did not finish", status: 500, detail: "The update did not finish. The previous version is being restored automatically." }), "update");
    expect(info.ambiguous).toBe(true);
    expect(info.message).toMatch(/being restored automatically/);
  });

  it("reads a CDN's error page (Cloudflare 520-527, which has no problem document) as unknown for every operation, but a real answer with a body as that answer", () => {
    for (const status of [520, 521, 522, 523, 524, 525, 526, 527]) {
      for (const operation of ["update", "create", "delete"] as const) {
        expect(describeDeployError(new ApiError(status, `Request failed (${status}).`, {}, undefined, undefined, true), operation).ambiguous, `${status} ${operation}`).toBe(true);
      }
    }
    expect(describeDeployError(new ApiError(524, "Request failed (524).", {}, undefined, undefined, true), "update").message).toMatch(/did not answer in time/);
    expect(describeDeployError(new ApiError(528, "Request failed (528).", {}, undefined, undefined, true), "update").ambiguous).toBe(false);          // not a CDN status
    // The Deploy API never answers 52x, so a body does not make it an answer: Cloudflare's short plain text ("error code: 524", which api.ts turns into a title) and a JSON error body are still the CDN's.
    expect(describeDeployError(new ApiError(524, "error code: 524", {}, undefined, undefined, false), "update").ambiguous).toBe(true);
    expect(describeDeployError(new ApiError(522, "Connection timed out", {}, undefined, "Cloudflare could not reach the origin", false), "update").ambiguous).toBe(true);
    // A 5xx the Deploy API itself answers (it always sends a problem document) stays a definite answer.
    expect(describeDeployError(new ApiError(500, "Update failed", {}, undefined, "The update failed. Your previous version was restored.", false), "update").ambiguous).toBe(false);
  });

  it("reads a lost connection and a bodyless gateway error as unknown, and never as failed or done", () => {
    expect(describeDeployError(new TypeError("Failed to fetch"), "update")).toMatchObject({ ambiguous: true });
    expect(describeDeployError(new ApiError(503, "Request failed (503).", {}, undefined, undefined, true), "update").ambiguous).toBe(true);
    expect(describeDeployError(new ApiError(504, "Request failed (504).", {}, undefined, undefined, true), "update").ambiguous).toBe(true);
  });

  it("says what a definite refusal means, with the server's reasons", () => {
    const refused = describeDeployError(toError(400, { title: "Invalid deployment request", status: 400, errors: { name: ["The name of a deployment cannot be changed (it is 'my-app')."] } }), "update");
    expect(refused).toMatchObject({ ambiguous: false, message: "The update was not applied. Correct the following and try again." });
    expect(refused.problems).toEqual(["The name of a deployment cannot be changed (it is 'my-app')."]);

    const busy = describeDeployError(toError(409, { title: "Update in progress", status: 409, detail: "Another update of this deployment is still in progress." }), "update");
    expect(busy).toMatchObject({ ambiguous: false, message: "Update in progress: Another update of this deployment is still in progress." });

    const image = describeDeployError(toError(422, { title: "Update refused", status: 422, detail: "The image declares VOLUME (/data). Your previous version was restored and is running." }), "update");
    expect(image.message).toMatch(/previous version was restored/);

    expect(describeDeployError(toError(403, { title: "x", status: 403, extensions: { code: "EMAIL_NOT_VERIFIED" } }), "update").message).toMatch(/Verify your email address to update deployments/);
    expect(describeDeployError(toError(401, undefined), "update").message).toMatch(/session has expired/);
  });

  it("leaves the create and delete wording as it was", () => {
    expect(describeDeployError(toError(400, { title: "Invalid", status: 400, errors: { x: ["bad"] } }), "create").message).toBe("The deployment was not created. Correct the following and try again.");
    expect(describeDeployError(toError(403, { title: "x", status: 403, extensions: { code: "EMAIL_NOT_VERIFIED" } }), "delete").message).toMatch(/to create or delete deployments/);
    // An 'unknown' outcome marker means nothing for a create: the existing rules apply.
    expect(describeDeployError(toError(500, { title: "Update did not finish", status: 500 }), "create").ambiguous).toBe(false);
  });
});

describe("update api", () => {
  it("sends a PUT with the whole configuration, the CSRF header and a JSON body, to the deployment's own path", async () => {
    const spy = gateway({ [`PUT /api/deploy/deployments/${ID}`]: () => json(configured({ status: "starting" })) });
    const body = { name: "my-app", imageRef: NEW_REF, port: 8080, memoryMb: 256, cpuCores: 0.25, diskMb: 512, healthCheckPath: "/health", envVars: { A: "1" } };

    expect((await api.updateDeployment(ID, body)).status).toBe("starting");

    const [, init] = spy.mock.calls[0];
    expect(init?.method).toBe("PUT");
    expect(JSON.parse(String(init?.body))).toEqual(body);
    expect(init?.credentials).toBe("same-origin");
    expect((init?.headers as Record<string, string>)["X-Awid-Csrf"]).toBe("1");
    expect((init?.headers as Record<string, string>)["Content-Type"]).toBe("application/json");
  });

  it("escapes the id in the path, and throws the server's problem for a refusal", async () => {
    gateway({
      "PUT /api/deploy/deployments/a%2Fb": () => problem(409, "Update in progress", "busy"),
    });
    await expect(api.updateDeployment("a/b", { name: "n", imageRef: NEW_REF, port: 1, memoryMb: 1, cpuCores: 1, diskMb: 1, healthCheckPath: "/", envVars: {} })).rejects.toMatchObject({ status: 409, detail: "busy" });
  });
});

// ---- the deployment page ---------------------------------------------------------------------------------------------------------------

describe("Deployment page: configuration and state", () => {
  const path = `/dashboard/deploy/${ID}`;
  const base = (dep: () => Deployment, extra: Record<string, Handler> = {}) => ({
    "GET /api/me": () => json(user),
    [`GET /api/deploy/deployments/${ID}`]: () => json(dep()),
    [`GET /api/deploy/deployments/${ID}/logs?tail=100`]: () => new Response("hello\n", { status: 200 }),
    "GET /api/me/deploy": () => json(plan),
    ...extra,
  });

  it("shows when it was last updated, what it runs, its resources and the NAMES of its environment variables, never their values", async () => {
    gateway(base(() => configured({ updatedAt: "2026-11-23T15:30:00Z", envVarNames: ["API_KEY", "DB_URL"] })));
    renderPage(path);

    expect(await screen.findByRole("heading", { level: 1, name: "my-app" }, slow)).toBeTruthy();
    expect(screen.getByText("Last updated")).toBeTruthy();
    expect(screen.getByText(new RegExp(formatDate("2026-11-23T15:30:00Z").replace(/[.*+?^${}()|[\]\\]/g, "\\$&")))).toBeTruthy();
    const card = screen.getByRole("heading", { name: "Configuration" }).closest("section")!;
    expect(within(card).getByText("256 MB memory · 0.25 CPU cores · 512 MB disk")).toBeTruthy();
    expect(within(card).getByText("8080")).toBeTruthy();
    expect(within(card).getByText("/health")).toBeTruthy();
    expect(card.textContent).toContain(OLD_SHORT);
    expect(card.textContent).not.toContain("registry.example.com");                            // the registry host is an internal detail
    expect(card.textContent).not.toContain(USER_ID);
    expect(within(card).getByText("API_KEY")).toBeTruthy();
    expect(within(card).getByText("DB_URL")).toBeTruthy();
    expect(within(card).getByText(/values are never shown/)).toBeTruthy();
  });

  it("says when there are no environment variables, and omits the configuration an older server did not send", async () => {
    gateway(base(() => configured()));
    renderPage(path);
    expect(await screen.findByText("None.", {}, slow)).toBeTruthy();
    cleanup();

    gateway(base(() => bare()));
    renderPage(path);
    await screen.findByRole("heading", { level: 1, name: "my-app" }, slow);
    expect(screen.queryByRole("heading", { name: "Configuration" })).toBeNull();
    expect(screen.queryByText("Last updated")).toBeNull();
  });

  it("explains an update in progress, shows the configuration as being applied, and offers no second update", async () => {
    gateway(base(() => configured({ status: "updating" })));
    renderPage(path);

    expect(await screen.findByText("An update is in progress.", {}, slow)).toBeTruthy();
    expect(screen.getByText("Updating")).toBeTruthy();
    expect(screen.getByRole("heading", { name: "Configuration being applied" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: /Update or redeploy/ }));
    expect(await screen.findByText("Another update is in progress.", {}, slow)).toBeTruthy();
    expect((screen.getByRole("button", { name: "Update deployment" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("warns, when deleting during an update, that the update is cancelled", async () => {
    gateway(base(() => configured({ status: "updating" })));
    renderPage(path);
    fireEvent.click(await screen.findByRole("button", { name: "Delete deployment" }, slow));
    expect(screen.getByText('"my-app" is stopped and removed now. The update in progress is cancelled.')).toBeTruthy();
  });

  it("shows failed and crash-looping states with their explanation and last error", async () => {
    gateway(base(() => configured({ status: "crashlooping", restartCount: 5, lastError: "exit code 137" })));
    renderPage(path);
    expect(await screen.findByText("Crash looping", {}, slow)).toBeTruthy();
    expect(screen.getByText(/The container keeps crashing/)).toBeTruthy();
    expect(screen.getByText("exit code 137")).toBeTruthy();
  });

  it("shows an unknown state as unknown", async () => {
    gateway(base(() => configured({ status: "unknown" })));
    renderPage(path);
    expect(await screen.findByText("Unknown", {}, slow)).toBeTruthy();
    expect(screen.getByText(/cannot report the state/)).toBeTruthy();
  });
});

describe("Deployment page: updating a deployment", () => {
  const path = `/dashboard/deploy/${ID}`;
  const putKey = `PUT /api/deploy/deployments/${ID}`;
  const base = (dep: Handler, extra: Record<string, Handler> = {}) => ({
    "GET /api/me": () => json(user),
    [`GET /api/deploy/deployments/${ID}`]: dep,
    [`GET /api/deploy/deployments/${ID}/logs?tail=100`]: () => new Response("hello\n", { status: 200 }),
    "GET /api/me/deploy": () => json(plan),
    ...extra,
  });

  async function openForm() {
    fireEvent.click(await screen.findByRole("button", { name: /Update or redeploy/ }, slow));
    return screen.findByRole("button", { name: "Update deployment" }, slow);
  }

  const field = (label: RegExp) => screen.getByLabelText(label) as HTMLInputElement | HTMLTextAreaElement;
  const sentBody = (spy: ReturnType<typeof gateway>) => JSON.parse(String(calls(spy, putKey)[0][1]?.body));

  it("is closed until asked for, loads the plan only then, and starts from what the deployment runs", async () => {
    const spy = gateway(base(() => json(configured({ port: 3000, healthCheckPath: "/ready" }))));
    renderPage(path);
    await screen.findByRole("button", { name: /Update or redeploy/ }, slow);
    expect(screen.queryByRole("button", { name: "Update deployment" })).toBeNull();
    expect(calls(spy, "GET /api/me/deploy")).toHaveLength(0);

    await openForm();

    expect(calls(spy, "GET /api/me/deploy")).toHaveLength(1);
    expect(field(/^Name/).value).toBe("my-app");
    expect(field(/^Name/).readOnly).toBe(true);                                                 // the name cannot change (the address can, elsewhere on the page)
    expect(screen.getByText(/The name cannot be changed. The address can/)).toBeTruthy();
    expect(field(/^Image/).value).toBe(OLD_SHORT);
    expect(field(/^Port/).value).toBe("3000");
    expect(field(/^Health check path/).value).toBe("/ready");
    expect(field(/^Environment variables/).value).toBe("");
    expect(screen.getByText(/Your app is briefly unavailable while the container is replaced, and if the new version cannot start or does not become healthy within 45 seconds, the previous one is restored/)).toBeTruthy();
  });

  it("sends the whole new configuration, for the same deployment, then says it was applied and reads the deployment again", async () => {
    const reads = sequence(() => json(configured()), () => json(configured({ status: "starting", imageRef: NEW_REF, updatedAt: "2026-11-24T12:00:00Z" })));
    const spy = gateway(base(reads, { [putKey]: () => json(configured({ status: "starting", imageRef: NEW_REF, updatedAt: "2026-11-24T12:00:00Z" })) }));
    renderPage(path);
    await openForm();

    fireEvent.change(field(/^Image/), { target: { value: NEW_REF } });
    fireEvent.change(field(/^Port/), { target: { value: "9090" } });
    fireEvent.change(field(/^Environment variables/), { target: { value: "MODE=new" } });
    fireEvent.click(screen.getByRole("button", { name: "Update deployment" }));

    expect(await screen.findByText('The update was applied: "my-app" is starting the new version.', {}, slow)).toBeTruthy();
    expect(sentBody(spy)).toEqual({ name: "my-app", imageRef: NEW_REF, port: 9090, memoryMb: 256, cpuCores: 0.25, diskMb: 512, healthCheckPath: "/health", envVars: { MODE: "new" } });
    expect(calls(spy, putKey)).toHaveLength(1);
    expect(await screen.findByText("Last updated", {}, slow)).toBeTruthy();                      // the page read the deployment again
    expect(screen.queryByRole("button", { name: "Update deployment" })).toBeNull();               // the form closed
  });

  it("checks the form before sending anything: image policy, plan limits", async () => {
    const spy = gateway(base(() => json(configured())));
    renderPage(path);
    await openForm();

    fireEvent.change(field(/^Image/), { target: { value: `registry.example.com/${USER_ID}/my-app:latest` } });
    fireEvent.change(field(/^Memory/), { target: { value: "9999" } });
    fireEvent.click(screen.getByRole("button", { name: "Update deployment" }));

    expect(await screen.findByText(/pinned by digest/, {}, slow)).toBeTruthy();
    expect(screen.getByText(/at most 512 MB/)).toBeTruthy();
    expect(calls(spy, putKey)).toHaveLength(0);
  });

  it("keeps the environment variables by default: an update with the box left empty does not send an environment, and removing them all is an explicit choice", async () => {
    const spy = gateway(base(() => json(configured({ envVarNames: ["API_KEY", "DB_URL"] })), { [putKey]: () => json(configured({ status: "starting" })) }));
    renderPage(path);
    await openForm();
    expect(screen.getByText(/Currently set: API_KEY, DB_URL\. Their values are never shown\. Leave this empty to keep them as they are\. Entering variables here replaces ALL of them \(and makes them all secret\)/)).toBeTruthy();

    fireEvent.change(field(/^Image/), { target: { value: NEW_REF } });
    fireEvent.click(screen.getByRole("button", { name: "Update deployment" }));
    await waitFor(() => expect(calls(spy, putKey)).toHaveLength(1), slow);
    expect("envVars" in sentBody(spy)).toBe(false);                                              // omitted: the platform keeps them
  });

  it("removes every environment variable only when the user chooses to, by sending an empty set", async () => {
    const spy = gateway(base(() => json(configured({ envVarNames: ["API_KEY", "DB_URL"] })), { [putKey]: () => json(configured({ status: "starting" })) }));
    renderPage(path);
    await openForm();
    fireEvent.change(field(/^Image/), { target: { value: NEW_REF } });
    fireEvent.click(screen.getByRole("checkbox", { name: /Remove all 2 environment variables/ }));
    expect((field(/^Environment variables/) as HTMLTextAreaElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole("button", { name: "Update deployment" }));
    await waitFor(() => expect(calls(spy, putKey)).toHaveLength(1), slow);
    expect(sentBody(spy).envVars).toEqual({});                                                   // explicitly removed, not silently lost
  });

  it("keeps the variables the user types again, with their values", async () => {
    const spy = gateway(base(() => json(configured({ envVarNames: ["API_KEY"] })), { [putKey]: () => json(configured({ status: "starting" })) }));
    renderPage(path);
    await openForm();
    fireEvent.change(field(/^Environment variables/), { target: { value: "API_KEY=secret\nEXTRA=1" } });
    fireEvent.click(screen.getByRole("button", { name: "Update deployment" }));
    await waitFor(() => expect(calls(spy, putKey)).toHaveLength(1), slow);
    expect(sentBody(spy).envVars).toEqual({ API_KEY: "secret", EXTRA: "1" });
  });

  it.each([
    ["another update is running", problem(409, "Update in progress", "Another update of this deployment is still in progress. Check its status and try again."), /Update in progress: Another update of this deployment is still in progress/],
    ["the image is refused and the previous version restored", problem(422, "Update refused", "The image declares VOLUME (/data). Your previous version was restored and is running."), /Your previous version was restored and is running/],
    ["the new version could not start and the previous one was restored", problem(502, "Image pull failed", "The image could not be pulled. Your previous version was restored and is running."), /The image could not be pulled/],
    ["too many updates", new Response("Deployment update rate limit exceeded. Try again in a minute.", { status: 429, headers: { "Content-Type": "text/plain" } }), /rate limit exceeded/],
  ])("shows a definite refusal once, with the server's reason, when %s, keeps the form, and does not look for an unknown outcome", async (_why, response, expected) => {
    const spy = gateway(base(() => json(configured()), { [putKey]: () => response.clone() }));
    renderPage(path);
    await openForm();
    fireEvent.change(field(/^Image/), { target: { value: NEW_REF } });
    fireEvent.click(screen.getByRole("button", { name: "Update deployment" }));

    expect(await screen.findByText(expected, {}, slow)).toBeTruthy();
    expect(screen.getByRole("button", { name: "Update deployment" })).toBeTruthy();                // still open, nothing lost
    expect(field(/^Image/).value).toBe(NEW_REF);
    expect(calls(spy, putKey)).toHaveLength(1);
    expect(screen.queryByText(/did not confirm it/)).toBeNull();
    expect(calls(spy, `GET /api/deploy/deployments/${ID}`)).toHaveLength(1);                       // no extra reading: nothing is uncertain
  });

  it("lists every reason the server gives for a rejected update", async () => {
    gateway(base(() => json(configured()), { [putKey]: () => json({ title: "Invalid deployment request", status: 400, errors: { request: ["Port must be between 1 and 65535.", "Health check path must start with '/'."] } }, 400) }));
    renderPage(path);
    await openForm();
    fireEvent.change(field(/^Image/), { target: { value: NEW_REF } });
    fireEvent.click(screen.getByRole("button", { name: "Update deployment" }));

    expect(await screen.findByText("The update was not applied. Correct the following and try again.", {}, slow)).toBeTruthy();
    expect(screen.getByText("Port must be between 1 and 65535.")).toBeTruthy();
    expect(screen.getByText("Health check path must start with '/'.")).toBeTruthy();
  });

  it("does not let an unverified account update", async () => {
    const spy = gateway({ ...base(() => json(configured())), "GET /api/me": () => json(unverifiedUser) });
    renderPage(path);
    await openForm();
    expect((screen.getByRole("button", { name: "Update deployment" }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText("Verify your email address to update deployments.")).toBeTruthy();
    expect(calls(spy, putKey)).toHaveLength(0);
  });

  it("explains an account without Deploy access instead of offering a form", async () => {
    gateway({ ...base(() => json(configured())), "GET /api/me/deploy": () => json(noAccess) });
    renderPage(path);
    fireEvent.click(await screen.findByRole("button", { name: /Update or redeploy/ }, slow));
    expect(await screen.findByText(/AWID Deploy needs an active Starter, Pro or Business plan, so its deployments cannot be updated/, {}, slow)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Update deployment" })).toBeNull();
  });

  it("shows a plan that cannot be loaded with a retry", async () => {
    let plans = 0;
    gateway({ ...base(() => json(configured())), "GET /api/me/deploy": () => (plans++ === 0 ? problem(503, "Unavailable", "down") : json(plan)) });
    renderPage(path);
    fireEvent.click(await screen.findByRole("button", { name: /Update or redeploy/ }, slow));
    fireEvent.click(await screen.findByRole("button", { name: "Retry" }, slow));
    expect(await screen.findByRole("button", { name: "Update deployment" }, slow)).toBeTruthy();
  });

  it("offers the CLI instead when the platform does not send the configuration", async () => {
    gateway(base(() => json(bare())));
    renderPage(path);
    expect(await screen.findByText(/cannot show the deployment's configuration here/, {}, slow)).toBeTruthy();
    expect(screen.queryByRole("button", { name: /Update or redeploy/ })).toBeNull();
  });

  it("can be cancelled without sending anything", async () => {
    const spy = gateway(base(() => json(configured())));
    renderPage(path);
    await openForm();
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(screen.queryByRole("button", { name: "Update deployment" })).toBeNull();
    expect(calls(spy, putKey)).toHaveLength(0);
  });

  it("is not offered for a deployment that is being deleted", async () => {
    gateway(base(() => json(configured({ status: "deleting" }))));
    renderPage(path);
    await openForm();
    expect(screen.getAllByText("This deployment is being deleted.").length).toBeGreaterThan(0);   // in the update form, and in the restart card
    expect((screen.getByRole("button", { name: "Update deployment" }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.queryByRole("button", { name: "Restart deployment" })).toBeNull();
  });
});

describe("Deployment page: restarting a deployment", () => {
  const path = `/dashboard/deploy/${ID}`;
  const readKey = `GET /api/deploy/deployments/${ID}`;
  const restartKey = `POST /api/deploy/deployments/${ID}/restart`;
  const before = "2026-11-20T10:00:00Z";
  const after = "2026-11-24T12:00:00Z";

  const routes = (reads: Handler, restart: Handler, who: unknown = user): Record<string, Handler> => ({
    "GET /api/me": () => json(who),
    [readKey]: reads,
    [`GET /api/deploy/deployments/${ID}/logs?tail=100`]: () => new Response("hello\n", { status: 200 }),
    "GET /api/me/deploy": () => json(plan),
    [restartKey]: restart,
  });

  async function restart() {
    fireEvent.click(await screen.findByRole("button", { name: "Restart deployment" }, slow));
    fireEvent.click(await screen.findByRole("button", { name: "Restart deployment" }, slow));   // the confirmation: nothing is restarted by one click
  }

  it("asks first, then restarts with one POST and no body, and says so", async () => {
    const spy = gateway(routes(sequence(() => json(configured({ updatedAt: before })), () => json(configured({ status: "starting", updatedAt: after }))), () => json(configured({ status: "starting", updatedAt: after }))));
    renderPage(path);
    fireEvent.click(await screen.findByRole("button", { name: "Restart deployment" }, slow));
    expect(screen.getByText(/is restarted now and is briefly unavailable/)).toBeTruthy();
    expect(calls(spy, restartKey)).toHaveLength(0);                                              // asked, not done
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(calls(spy, restartKey)).toHaveLength(0);

    await restart();

    expect(await screen.findByText(/"my-app" was restarted: the new container is starting\./, {}, slow)).toBeTruthy();
    expect(calls(spy, restartKey)).toHaveLength(1);
    expect(calls(spy, restartKey)[0][1]?.body).toBeUndefined();
    expect((calls(spy, restartKey)[0][1]?.headers as Record<string, string>)["X-Awid-Csrf"]).toBe("1");
  });

  it("shows a definite refusal once, with the server's reason", async () => {
    const spy = gateway(routes(() => json(configured()), () => problem(409, "Update in progress", "Another update or restart of this deployment is still in progress. Check its status and try again.")));
    renderPage(path);
    await restart();
    expect(await screen.findByText(/Another update or restart of this deployment is still in progress/, {}, slow)).toBeTruthy();
    expect(calls(spy, restartKey)).toHaveLength(1);
    expect(screen.queryByText(/did not confirm it/)).toBeNull();
  });

  it("does not offer a restart to someone who has not verified their email address", async () => {
    gateway(routes(() => json(configured()), () => json(configured()), unverifiedUser));
    renderPage(path);
    expect(await screen.findByText("Verify your email address to restart deployments.", {}, slow)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Restart deployment" })).toBeNull();
  });

  it("does not offer a restart while an update is running", async () => {
    gateway(routes(() => json(configured({ status: "updating" })), () => json(configured())));
    renderPage(path);
    expect(await screen.findByText("Another update is in progress.", {}, slow)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Restart deployment" })).toBeNull();
  });

  it("after a lost answer, does not claim success, does not send the restart again, and confirms it from the record", async () => {
    const spy = gateway(routes(
      sequence(() => json(configured({ updatedAt: before })), () => json(configured({ status: "updating", updatedAt: before })), () => json(configured({ status: "starting", updatedAt: after }))),
      () => problem(504, "The restart is taking longer than expected", "The restart was sent and is still being applied, or has just finished.", { outcome: "unknown" })));
    renderPage(path);
    await restart();

    expect(await screen.findByText(/The restart was sent, but the platform did not confirm it/, {}, slow)).toBeTruthy();
    expect(screen.getByText(/Do not send the restart again/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Restart deployment" })).toBeNull();            // blocked until it is known
    expect(screen.getByText("The previous restart has not been confirmed yet.")).toBeTruthy();

    refreshNow();                                                                                // the record moved
    expect(await screen.findByText("The restart was carried out: the new container is starting.", {}, slow)).toBeTruthy();
    expect(calls(spy, restartKey)).toHaveLength(1);                                              // sent once, ever
  });
});

describe("Deployment page: an update whose outcome is unknown", () => {
  const path = `/dashboard/deploy/${ID}`;
  const putKey = `PUT /api/deploy/deployments/${ID}`;
  const readKey = `GET /api/deploy/deployments/${ID}`;
  const before = "2026-11-20T10:00:00Z";
  const after = "2026-11-24T12:00:00Z";

  const unknownOutcomes: [string, () => Response][] = [
    ["the gateway's own timeout answer (504 with a body that says 'unknown')", () => problem(504, "The update is taking longer than expected", "The update was sent and is still being applied, or has just finished.", { outcome: "unknown" })],
    ["the gateway not reaching the Deploy API (503 with 'unknown')", () => problem(503, "The Deploy API could not be reached", "The update may or may not have been applied.", { outcome: "unknown" })],
    ["the Deploy API's 'Update did not finish'", () => problem(500, "Update did not finish", "The update did not finish. The previous version is being restored automatically; check the deployment's status.")],
    ["a bodyless gateway timeout", () => new Response(null, { status: 504 })],
    ["Cloudflare's 524 page (the origin outlived its 125-second wait)", () => new Response("<!DOCTYPE html><html><body>524: A timeout occurred</body></html>", { status: 524 })],
    ["Cloudflare's 522 page (the origin could not be reached)", () => new Response("<html><body>Error code 522</body></html>", { status: 522 })],
    ["Cloudflare's plain-text 'error code: 524'", () => new Response("error code: 524", { status: 524, headers: { "Content-Type": "text/plain" } })],
    ["a lost connection", () => { throw new TypeError("Failed to fetch"); }],
  ];

  async function submitUpdate() {
    fireEvent.click(await screen.findByRole("button", { name: /Update or redeploy/ }, slow));
    await screen.findByRole("button", { name: "Update deployment" }, slow);
    fireEvent.change(screen.getByLabelText(/^Image/), { target: { value: NEW_REF } });
    fireEvent.click(screen.getByRole("button", { name: "Update deployment" }));
  }

  const routes = (reads: Handler, put: Handler): Record<string, Handler> => ({
    "GET /api/me": () => json(user),
    [readKey]: reads,
    [`GET /api/deploy/deployments/${ID}/logs?tail=100`]: () => new Response("hello\n", { status: 200 }),
    "GET /api/me/deploy": () => json(plan),
    [putKey]: put,
  });

  it.each(unknownOutcomes)("after %s, does not claim success or failure, does not send the update again, and confirms it from the record", async (_why, answer) => {
    const reads = sequence(
      () => json(configured({ updatedAt: before })),                       // the page, before the update
      () => json(configured({ status: "updating", updatedAt: before })),   // the reading right after the lost answer
      () => json(configured({ status: "starting", updatedAt: after, imageRef: NEW_REF })),   // the update completed
    );
    const spy = gateway(routes(reads, answer));
    renderPage(path);
    await submitUpdate();

    expect(await screen.findByText(/The update was sent, but the platform did not confirm it/, {}, slow)).toBeTruthy();
    expect(screen.getByText(/Do not send the update again/)).toBeTruthy();
    expect(screen.queryByText(/did not take effect/)).toBeNull();
    expect(screen.queryByText(/The update was applied/)).toBeNull();
    // While it is not confirmed a second update cannot be started from here.
    expect(screen.queryByRole("button", { name: "Update deployment" })).toBeNull();               // the form closed; reopening shows why it is blocked
    fireEvent.click(screen.getByRole("button", { name: /Update or redeploy/ }));
    expect(await screen.findByText("The previous update has not been confirmed yet.", {}, slow)).toBeTruthy();
    expect((screen.getByRole("button", { name: "Update deployment" }) as HTMLButtonElement).disabled).toBe(true);

    refreshNow();                                                                                // the next reading: the record moved
    expect(await screen.findByText("The update was applied: the new version is starting.", {}, slow)).toBeTruthy();
    expect(screen.queryByText(/did not confirm it/)).toBeNull();
    expect(calls(spy, putKey)).toHaveLength(1);                                                  // sent once, ever
  });

  it("says the update did not take effect once the record has stayed unchanged for a while, with the platform's reason, and allows another try", async () => {
    const reads = sequence(
      () => json(configured({ updatedAt: before })),
      () => json(configured({ updatedAt: before, lastError: "The update failed (the image declares VOLUME); the previous version was restored." })),
    );
    const spy = gateway(routes(reads, () => new Response(null, { status: 504 })));
    renderPage(path);
    await submitUpdate();
    expect(await screen.findByText(/did not confirm it/, {}, slow)).toBeTruthy();               // not yet: it might still be on its way
    await waitFor(() => expect(calls(spy, readKey)).toHaveLength(2), slow);                       // the first reading after the lost answer has been made ...
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.getByText(/did not confirm it/)).toBeTruthy();                                  // ... and it still does NOT say 'did not take effect': the request might still be on its way
    expect(screen.queryByText(/The update did not take effect/)).toBeNull();

    vi.spyOn(Date, "now").mockReturnValue(Date.now() + updateSettleMs + 1000);
    refreshNow();

    expect(await screen.findByText(/The update did not take effect: the previous version is still the one deployed\. The update failed \(the image declares VOLUME\); the previous version was restored\. You can update again\./, {}, slow)).toBeTruthy();
    expect(screen.queryByText(/did not confirm it/)).toBeNull();
    expect(calls(spy, putKey)).toHaveLength(1);
    fireEvent.click(screen.getByRole("button", { name: /Update or redeploy/ }));
    expect((await screen.findByRole("button", { name: "Update deployment" }, slow) as HTMLButtonElement).disabled).toBe(false);
  });

  it("says it still cannot confirm after five minutes of 'updating' - and still claims neither success nor failure", async () => {
    const reads = sequence(() => json(configured({ updatedAt: before })), () => json(configured({ status: "updating", updatedAt: before })));
    const spy = gateway(routes(reads, () => problem(504, "The update is taking longer than expected", "Still being applied.", { outcome: "unknown" })));
    renderPage(path);
    await submitUpdate();
    await screen.findByText(/did not confirm it/, {}, slow);

    vi.spyOn(Date, "now").mockReturnValue(Date.now() + updateConfirmForMs + 1000);
    refreshNow();

    expect(await screen.findByText(/The outcome of the update is still not confirmed/, {}, slow)).toBeTruthy();
    expect(screen.getByText(/Do not send it again until the status is no longer Updating/)).toBeTruthy();
    expect(screen.queryByText(/did not take effect/)).toBeNull();
    expect(screen.queryByText(/The update was applied/)).toBeNull();
    expect(calls(spy, putKey)).toHaveLength(1);
  });

  it("keeps the page and the unknown-outcome notice when a refresh fails while waiting", async () => {
    let reading = 0;
    gateway(routes(() => (++reading <= 1 ? json(configured({ updatedAt: before })) : reading === 2 ? json(configured({ status: "updating", updatedAt: before })) : new Response(null, { status: 502 })), () => new Response(null, { status: 504 })));
    renderPage(path);
    await submitUpdate();
    await screen.findByText(/did not confirm it/, {}, slow);

    refreshNow();

    expect(await screen.findByText(/Could not refresh/, {}, slow)).toBeTruthy();
    expect(screen.getByText(/did not confirm it/)).toBeTruthy();
    expect(screen.getByRole("heading", { level: 1, name: "my-app" })).toBeTruthy();
  });
});

// ---- the list and the overview ---------------------------------------------------------------------------------------------------------

describe("Deploy page: the list", () => {
  const base = (list: Deployment[]) => ({
    "GET /api/me": () => json(user),
    "GET /api/me/deploy": () => json(plan),
    "GET /api/deploy/deployments": () => json(list),
    "GET /api/registry": () => new Response(null, { status: 404 }),
  });

  it("shows each deployment's resources and when it was last updated, 'Never' when it has not been", async () => {
    gateway(base([
      configured({ updatedAt: "2026-11-23T15:30:00Z", status: "starting" }),
      configured({ deploymentId: "b2".repeat(16), name: "worker", publicUrl: "https://worker.awid.tech", memoryMb: 128, cpuCores: 1, diskMb: 256, status: "updating" }),
      bare({ deploymentId: "c3".repeat(16), name: "old-server" }),
    ]));
    renderPage("/dashboard/deploy");

    expect(await screen.findByText("Your deployments (3 of 2 kept)", {}, slow)).toBeTruthy();
    expect(screen.getByRole("columnheader", { name: "Resources" })).toBeTruthy();
    expect(screen.getByRole("columnheader", { name: "Last updated" })).toBeTruthy();
    expect(screen.getByText("256 MB memory · 0.25 CPU cores · 512 MB disk")).toBeTruthy();
    expect(screen.getByText("128 MB memory · 1 CPU core · 256 MB disk")).toBeTruthy();
    expect(screen.getByText(formatDate("2026-11-23T15:30:00Z"))).toBeTruthy();
    expect(screen.getAllByText("Never")).toHaveLength(2);
    expect(screen.getByText("Updating")).toBeTruthy();
    expect(screen.getByText("Starting")).toBeTruthy();
    expect(screen.getByText("—")).toBeTruthy();                                                  // a server that does not send resources
  });

  it("tells the create form's reader that push updates the same deployment", async () => {
    gateway(base([]));
    renderPage("/dashboard/deploy");
    expect(await screen.findByText(/updates that same deployment on later pushes/, {}, slow)).toBeTruthy();
  });
});

describe("Overview: Tunnel and Deploy together", () => {
  const base = (deployments: Handler, extra: Record<string, Handler> = {}) => ({
    "GET /api/me": () => json(user),
    "GET /api/tunnels": () => json([]),
    "GET /api/usage?days=14": () => json([]),
    "GET /api/deploy/deployments": deployments,
    ...extra,
  });

  it("shows the deployments next to the tunnels, with counts and what needs attention", async () => {
    gateway(base(() => json([
      configured(),
      configured({ deploymentId: "b2".repeat(16), name: "worker", status: "updating" }),
      configured({ deploymentId: "c3".repeat(16), name: "broken", status: "failed" }),
      configured({ deploymentId: "d4".repeat(16), name: "looping", status: "crashlooping" }),
    ])));
    renderPage("/dashboard");

    expect(await screen.findByRole("heading", { name: "Deployments" }, slow)).toBeTruthy();
    const card = screen.getByRole("heading", { name: "Deployments" }).closest("section")!;
    const stat = (label: string) => [...card.querySelectorAll(".stat")].find((s) => s.querySelector(".stat-label")?.textContent === label)?.textContent;
    await waitFor(() => expect(stat("Deployments")).toBe("Deployments4"), slow);
    expect(stat("Running")).toBe("Running1");
    expect(stat("Updating")).toBe("Updating1");
    expect(stat("Need attention")).toBe("Need attention2");
    expect(within(card).getByText(/2 deployments have failed or keep crashing/)).toBeTruthy();
    expect(within(card).getByRole("link", { name: "worker" }).getAttribute("href")).toBe(`/dashboard/deploy/${"b2".repeat(16)}`);
    expect(screen.getByRole("link", { name: "Manage deployments" }).getAttribute("href")).toBe("/dashboard/deploy");
    expect(screen.getByRole("heading", { name: "Online tunnels" })).toBeTruthy();                // the tunnel half is untouched
    expect(screen.getByText("Your tunnels, deployments and traffic at a glance.")).toBeTruthy();
  });

  it("invites a first deployment when there are none", async () => {
    gateway(base(() => json([])));
    renderPage("/dashboard");
    expect(await screen.findByText("No deployments yet", {}, slow)).toBeTruthy();
    expect(screen.getByRole("link", { name: "Deploy" }).getAttribute("href")).toBe("/dashboard/deploy");
  });

  it("shows only five, and says how many there are", async () => {
    const many = Array.from({ length: 7 }, (_, i) => configured({ deploymentId: String(i).repeat(32), name: `app-${i}` }));
    gateway(base(() => json(many)));
    renderPage("/dashboard");
    expect(await screen.findByText("Showing 5 of 7.", { exact: false }, slow)).toBeTruthy();
    expect(screen.getAllByRole("link", { name: /^app-/ })).toHaveLength(5);
  });

  it("never lets a Deploy problem touch the tunnel overview", async () => {
    gateway(base(() => problem(503, "Unavailable", "down")));
    renderPage("/dashboard");
    expect(await screen.findByText(/Your deployments cannot be shown right now/, {}, slow)).toBeTruthy();
    expect(screen.getByRole("heading", { name: "Online tunnels" })).toBeTruthy();
    expect(screen.queryByRole("alert")).toBeNull();                                              // not an error banner: the tunnels are fine
  });
});
