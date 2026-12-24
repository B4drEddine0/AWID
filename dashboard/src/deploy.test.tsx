import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes, useLocation } from "react-router-dom";
import { App } from "./App";
import { AuthProvider } from "./auth";
import { api, ApiError, toError, type DeployStatus, type Deployment } from "./api";
import { DeployPage } from "./pages/DeployPage";
import { DeploymentPage } from "./pages/DeploymentPage";
import {
  cpuCoresText, defaultFormValues, deploymentNameProblem, describeDeployError, describeLoadError, imageRefProblems, parseEnv, pollInterval, statusInfo, validateDeploymentForm,
  type DeploymentFormValues,
} from "./deploy";
import { auditLabel } from "./format";
import { resetPlatformRegistryForTests } from "./registry";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const USER_ID = "a1b2c3d4-2222-3333-4444-555555555555";
const DIGEST = "a".repeat(64);
const REF = `registry.example.com/${USER_ID}/my-app@sha256:${DIGEST}`;
const slow = { timeout: 4000 };

const user = { id: USER_ID, email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" };
const plan: DeployStatus = { betaAccess: false, maxDeployments: 2, maxActiveDeployments: 2, maxSavedProjects: 2, maxMemoryMb: 256, maxCpuCores: 0.5, maxDiskMb: 512, access: "preview" };
const noAccess: DeployStatus = { betaAccess: false, maxDeployments: 0, maxActiveDeployments: 0, maxSavedProjects: 0, maxMemoryMb: 0, maxCpuCores: 0, maxDiskMb: 0, access: "none" };
const deployment = (over: Partial<Deployment> = {}): Deployment => ({
  deploymentId: "a1".repeat(16), name: "my-app", publicUrl: "https://my-app.awid.tech", status: "running", createdAt: "2026-11-20T10:00:00Z", ...over,
});

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const problem = (status: number, title: string, detail?: string, extra: Record<string, unknown> = {}) => json({ title, detail, status, ...extra }, status);

type Handler = (init?: RequestInit) => Response | Promise<Response>;

/** Fakes the gateway: every request must be one the test expects, so a stray or missing call fails loudly. */
function gateway(routes: Record<string, Handler>) {
  // A platform without the registry credential service answers 404 to GET /api/registry (the card is then absent): the default, so these tests are about the deployments.
  // registry.test.tsx is where the card is tested.
  const all: Record<string, Handler> = { "GET /api/registry": () => new Response(null, { status: 404 }), ...routes };
  return vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const key = `${init?.method ?? "GET"} ${String(input)}`;
    const handler = all[key];
    // A platform that predates the environment API (the Environment card says so quietly): these tests are about something else unless they route it.
    if (!handler && key.startsWith("GET ") && /\/api\/deploy\/deployments\/[^/]+\/(env|address|build-variables)$/.test(String(input))) return new Response(JSON.stringify({ title: "Not Found", status: 404 }), { status: 404, headers: { "Content-Type": "application/json" } });
    // Likewise a platform that predates custom domains (the Domains card says so quietly).
    if (!handler && key.startsWith("GET ") && /\/api\/deploy\/deployments\/[^/]+\/domains$/.test(String(input))) return new Response(JSON.stringify({ title: "Not Found", status: 404 }), { status: 404, headers: { "Content-Type": "application/json" } });
    if (!handler) throw new Error(`unexpected request: ${key}`);
    return handler(init);
  });
}

const calls = (spy: ReturnType<typeof gateway>, key: string) => spy.mock.calls.filter(([input, init]) => `${init?.method ?? "GET"} ${String(input)}` === key);

function Where() {
  const location = useLocation();
  return <output data-testid="where">{location.pathname}</output>;
}

function renderDeploy(path: string) {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <AuthProvider>
        <Routes>
          <Route path="/dashboard/deploy" element={<DeployPage />} />
          <Route path="/dashboard/deploy/:id" element={<DeploymentPage />} />
        </Routes>
        <Where />
      </AuthProvider>
    </MemoryRouter>,
  );
}

const where = () => screen.getByTestId("where").textContent;

const plain = (body: string, status = 200) => new Response(body, { status, headers: { "Content-Type": "text/plain" } });

/** What a browser does when a hidden tab becomes visible again: the page refreshes at once (see usePolling). */
function refreshNow() {
  Object.defineProperty(document, "visibilityState", { configurable: true, get: () => "visible" });
  fireEvent(document, new Event("visibilitychange"));
}

/** The answer ASP.NET Core gives for Results.Problem(detail, statusCode: 500): no title was set, so the framework's generic one is used. */
const genericProblem500 = () => json({
  type: "https://tools.ietf.org/html/rfc9110#section-15.6.1",
  title: "An error occurred while processing your request.",
  status: 500,
  detail: "Failed to start deployment. Please try again.",
}, 500);

/** Responses and failures after which the outcome of a create or delete is unknown. */
const unknownOutcomes: [string, () => Response][] = [
  ["a gateway timeout (504, no body)", () => new Response(null, { status: 504 })],
  ["an unreachable Deploy API (503, no body)", () => new Response(null, { status: 503 })],
  ["a bad gateway (502, no body)", () => new Response(null, { status: 502 })],
  ["a proxy's HTML error page (502)", () => new Response("<html>Bad gateway</html>", { status: 502 })],
  ["a lost connection", () => { throw new TypeError("Failed to fetch"); }],
];

// ---- API methods ----------------------------------------------------------------------------------------------------------------------

describe("deploy api", () => {
  it("reads the account's deploy status and the deployment list through the same-origin API", async () => {
    const spy = gateway({
      "GET /api/me/deploy": () => json(plan),
      "GET /api/deploy/deployments": () => json([deployment()]),
    });
    expect(await api.deployStatus()).toEqual(plan);
    expect(await api.deployments()).toHaveLength(1);
    const [, init] = spy.mock.calls[1];
    expect(init?.credentials).toBe("same-origin");
    expect((init?.headers as Record<string, string>)["X-Awid-Csrf"]).toBe("1");
  });

  it("creates a deployment with a JSON body", async () => {
    const spy = gateway({ "POST /api/deploy/deployments": () => json(deployment({ status: "starting" }), 201) });
    const body = { name: "my-app", imageRef: REF, port: 8080, memoryMb: 256, cpuCores: 0.25, diskMb: 512, healthCheckPath: "/health", envVars: { A: "1" } };
    expect((await api.createDeployment(body)).status).toBe("starting");
    const [, init] = spy.mock.calls[0];
    expect(JSON.parse(String(init?.body))).toEqual(body);
    expect((init?.headers as Record<string, string>)["Content-Type"]).toBe("application/json");
  });

  it("reports a delete as deleted only for HTTP 204, and as pending for HTTP 202", async () => {
    gateway({
      "DELETE /api/deploy/deployments/done": () => new Response(null, { status: 204 }),
      "DELETE /api/deploy/deployments/slow": () => json({ deploymentId: "slow", status: "deleting" }, 202),
    });
    expect(await api.deleteDeployment("done")).toBe("deleted");
    expect(await api.deleteDeployment("slow")).toBe("pending");
  });

  it("does not treat any other success status as a confirmed delete", async () => {
    gateway({ "DELETE /api/deploy/deployments/odd": () => json({}, 200) });
    await expect(api.deleteDeployment("odd")).rejects.toThrow(/Unexpected response \(200\)/);
  });

  it("throws the server's problem for a failed delete, and an ApiError 404 for an unknown deployment", async () => {
    gateway({
      "DELETE /api/deploy/deployments/missing": () => new Response(null, { status: 404 }),
      "DELETE /api/deploy/deployments/broken": () => problem(500, "Failed to start deployment. Please try again."),
    });
    await expect(api.deleteDeployment("missing")).rejects.toMatchObject({ status: 404 });
    await expect(api.deleteDeployment("broken")).rejects.toMatchObject({ status: 500, message: "Failed to start deployment. Please try again." });
  });

  it("reads logs as plain text with the requested tail", async () => {
    const spy = gateway({ "GET /api/deploy/deployments/abc/logs?tail=500": () => new Response("line 1\nline 2\n", { status: 200, headers: { "Content-Type": "text/plain" } }) });
    expect(await api.deploymentLogs("abc", 500)).toBe("line 1\nline 2\n");
    expect((spy.mock.calls[0][1]?.headers as Record<string, string>).Accept).toBe("text/plain");
  });

  it("fails a log request for a deployment without logs with an ApiError", async () => {
    gateway({ "GET /api/deploy/deployments/abc/logs?tail=100": () => new Response(null, { status: 404 }) });
    await expect(api.deploymentLogs("abc", 100)).rejects.toBeInstanceOf(ApiError);
  });

  it("escapes the deployment id in the path", async () => {
    const spy = gateway({ "GET /api/deploy/deployments/a%2Fb": () => json(deployment()) });
    await api.deployment("a/b");
    expect(String(spy.mock.calls[0][0])).toBe("/api/deploy/deployments/a%2Fb");
  });

  it("shows a plain-text error (the gateway's rate limit) instead of failing to parse it", async () => {
    gateway({ "POST /api/deploy/deployments": () => new Response("Deployment creation rate limit exceeded. Try again in a minute.", { status: 429, headers: { "Content-Type": "text/plain" } }) });
    const error = await api.createDeployment({ name: "x", imageRef: REF, port: 1, memoryMb: 32, cpuCores: 0.1, diskMb: 64, healthCheckPath: "/", envVars: {} }).catch((e) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect(error.status).toBe(429);
    expect(error.message).toBe("Deployment creation rate limit exceeded. Try again in a minute.");
  });

  it("does not show an HTML error page as a message", async () => {
    gateway({ "GET /api/deploy/deployments": () => new Response("<html>Bad gateway</html>", { status: 502 }) });
    await expect(api.deployments()).rejects.toMatchObject({ status: 502, message: "Request failed (502)." });
  });

  it("reads the machine-readable code and the detail from a problem", () => {
    expect(toError(403, { title: "Please verify your email address before deploying.", extensions: { code: "EMAIL_NOT_VERIFIED" } }).code).toBe("EMAIL_NOT_VERIFIED");
    expect(toError(403, { title: "x", code: "TOP" }).code).toBe("TOP");
    const refused = toError(409, { title: "Deployment limit reached", detail: "You have reached your limit of 2 deployment(s)." });
    expect(refused.detail).toBe("You have reached your limit of 2 deployment(s).");
  });
});

// ---- Rules ----------------------------------------------------------------------------------------------------------------------------

describe("image reference rules", () => {
  it("accepts a digest-pinned reference in the user's own namespace", () => {
    expect(imageRefProblems(REF, USER_ID)).toEqual([]);
    expect(imageRefProblems(`registry.example.com/${USER_ID}/team/my.app_v2@sha256:${DIGEST}`, USER_ID)).toEqual([]);
    expect(imageRefProblems(`registry.example.com:5000/${USER_ID}/app@sha256:${DIGEST}`, USER_ID)).toEqual([]);
  });

  it("requires a reference without whitespace and within 512 characters", () => {
    expect(imageRefProblems("", USER_ID)[0]).toMatch(/required/);
    expect(imageRefProblems(`${REF} `, USER_ID)[0]).toMatch(/whitespace/);
    expect(imageRefProblems(`registry.example.com/${USER_ID}/${"a".repeat(500)}@sha256:${DIGEST}`, USER_ID)[0]).toMatch(/512/);
  });

  it("refuses a tag, a name alone, and a second '@'", () => {
    expect(imageRefProblems(`registry.example.com/${USER_ID}/app:latest`, USER_ID)[0]).toMatch(/pinned by digest/);
    expect(imageRefProblems(`registry.example.com/${USER_ID}/app`, USER_ID)[0]).toMatch(/pinned by digest/);
    expect(imageRefProblems(`${REF}@sha256:${DIGEST}`, USER_ID)[0]).toMatch(/pinned by digest/);
  });

  it("refuses a tag together with a digest", () => {
    const problems = imageRefProblems(`registry.example.com/${USER_ID}/app:v1@sha256:${DIGEST}`, USER_ID);
    expect(problems.some((p) => /A tag is not allowed/.test(p))).toBe(true);
  });

  it("refuses a digest that is not 64 lower-case hex digits", () => {
    expect(imageRefProblems(`registry.example.com/${USER_ID}/app@sha256:${"a".repeat(63)}`, USER_ID).some((p) => /64 lower-case/.test(p))).toBe(true);
    expect(imageRefProblems(`registry.example.com/${USER_ID}/app@sha256:${"A".repeat(64)}`, USER_ID).some((p) => /64 lower-case/.test(p))).toBe(true);
    expect(imageRefProblems(`registry.example.com/${USER_ID}/app@sha512:${DIGEST}`, USER_ID).some((p) => /64 lower-case/.test(p))).toBe(true);
  });

  it("requires the user's own namespace, and a name inside it", () => {
    const other = "b9b9b9b9-2222-3333-4444-555555555555";
    expect(imageRefProblems(`registry.example.com/${other}/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/another user's namespace/);
    expect(imageRefProblems(`registry.example.com/${USER_ID}@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/<user-id>\/<name>/);
    expect(imageRefProblems(`registry.example.com/${USER_ID.toUpperCase()}/app@sha256:${DIGEST}`, USER_ID).length).toBeGreaterThan(0);
    expect(imageRefProblems(`registry.example.com/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/<user-id>\/<name>|namespace/);
  });

  it("refuses repository paths the registry would not accept", () => {
    for (const bad of ["My-App", "app/", "/app", "a..b", "-app", "app-", "a b"]) {
      expect(imageRefProblems(`registry.example.com/${USER_ID}/${bad}@sha256:${DIGEST}`, USER_ID).length, bad).toBeGreaterThan(0);
    }
  });

  it("refuses a missing host and a host that is not a registry name", () => {
    expect(imageRefProblems(`${USER_ID}/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/registry host/);
    expect(imageRefProblems(`10.0.0.1/${USER_ID}/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/not a registry host name/);
    expect(imageRefProblems(`localhost/${USER_ID}/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/not a registry host name/);
    expect(imageRefProblems(`localhost:5000/${USER_ID}/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/not a registry host name/);
    expect(imageRefProblems(`registry/${USER_ID}/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/not a registry host name/);
  });

  it("accepts an upper-case registry host, because the server compares hosts ignoring case", () => {
    expect(imageRefProblems(`Registry.Example.COM/${USER_ID}/app@sha256:${DIGEST}`, USER_ID)).toEqual([]);
    expect(imageRefProblems(`REGISTRY.EXAMPLE.COM:5000/${USER_ID}/app@sha256:${DIGEST}`, USER_ID)).toEqual([]);
    // The rest of the rules are unchanged: the repository stays lower-case, and a non-registry host is refused in any case.
    expect(imageRefProblems(`registry.example.com/${USER_ID}/App@sha256:${DIGEST}`, USER_ID).length).toBeGreaterThan(0);
    expect(imageRefProblems(`LOCALHOST/${USER_ID}/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/not a registry host name/);
    expect(imageRefProblems(`LocalHost:5000/${USER_ID}/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/not a registry host name/);
    expect(imageRefProblems(`Registry/${USER_ID}/app@sha256:${DIGEST}`, USER_ID).join(" ")).toMatch(/not a registry host name/);
  });

  it("never accepts a reference when the user id is unknown", () => {
    expect(imageRefProblems(REF, "").length).toBeGreaterThan(0);
  });
});

describe("name and environment rules", () => {
  it("validates deployment names like the server", () => {
    expect(deploymentNameProblem("my-app")).toBeNull();
    expect(deploymentNameProblem("a")).toBeNull();
    expect(deploymentNameProblem("")).toMatch(/required/);
    expect(deploymentNameProblem("My-App")).toMatch(/a-z, 0-9/);
    expect(deploymentNameProblem("-app")).not.toBeNull();
    expect(deploymentNameProblem("app-")).not.toBeNull();
    expect(deploymentNameProblem("a".repeat(64))).not.toBeNull();
    expect(deploymentNameProblem("a--b")).toBeNull();
    expect(deploymentNameProblem("ab--cd")).toMatch(/'--'/);
    expect(deploymentNameProblem("xn--abc")).toMatch(/'--'/);
  });

  it("parses KEY=VALUE lines, skipping blanks and comments, and keeping '=' inside values", () => {
    const parsed = parseEnv("# comment\n\nA=1\nB=x=y\r\nC=\n  # indented comment\n");
    expect(parsed.problems).toEqual([]);
    expect(parsed.vars).toEqual({ A: "1", B: "x=y", C: "" });
  });

  it("reports bad lines by number without echoing their content", () => {
    const parsed = parseEnv("A=1\nnoequals-secret-value\n=novalue\n1BAD=x\nA=2");
    expect(parsed.problems).toHaveLength(4);
    expect(parsed.problems.join(" ")).not.toMatch(/secret-value/);
    expect(parsed.problems[0]).toMatch(/Line 2/);
    expect(parsed.problems[3]).toMatch(/Line 5: 'A' is already set/);
  });

  it("allows at most 128 variables", () => {
    const many = Array.from({ length: 129 }, (_, i) => `K${i}=v`).join("\n");
    expect(parseEnv(many).problems.join(" ")).toMatch(/At most 128/);
  });
});

describe("CPU wording", () => {
  it("is singular only for exactly one core", () => {
    expect(cpuCoresText(1)).toBe("1 CPU core");
    expect(cpuCoresText(0.5)).toBe("0.5 CPU cores");
    expect(cpuCoresText(0.25)).toBe("0.25 CPU cores");
    expect(cpuCoresText(2)).toBe("2 CPU cores");
    expect(cpuCoresText(0)).toBe("0 CPU cores");
  });

  it("is used in the plan-limit message of the form", () => {
    const one = { maxMemoryMb: 256, maxCpuCores: 1, maxDiskMb: 512 };
    const values = { ...defaultFormValues(one), name: "my-app", imageRef: REF, cpuCores: "2" };
    expect(validateDeploymentForm(values, USER_ID, one).errors.cpuCores).toBe("Your plan allows at most 1 CPU core.");
    const half = { maxMemoryMb: 256, maxCpuCores: 0.5, maxDiskMb: 512 };
    expect(validateDeploymentForm({ ...values, cpuCores: "2" }, USER_ID, half).errors.cpuCores).toBe("Your plan allows at most 0.5 CPU cores.");
  });
});

describe("create form validation", () => {
  const limits = { maxMemoryMb: 256, maxCpuCores: 0.5, maxDiskMb: 512 };
  const valid = (over: Partial<DeploymentFormValues> = {}): DeploymentFormValues => ({ ...defaultFormValues(limits), name: "my-app", imageRef: REF, ...over });

  it("starts from the CLI's defaults, lowered to the plan", () => {
    expect(defaultFormValues(limits)).toMatchObject({ port: "8080", memoryMb: "256", cpuCores: "0.25", diskMb: "512", healthCheckPath: "/health" });
    expect(defaultFormValues({ maxMemoryMb: 128, maxCpuCores: 0.1, maxDiskMb: 100 })).toMatchObject({ memoryMb: "128", cpuCores: "0.1", diskMb: "100" });
  });

  it("builds the request from trimmed, typed values", () => {
    const { errors, body } = validateDeploymentForm(valid({ name: "  my-app ", imageRef: ` ${REF} `, env: "A=1\nB=two" }), USER_ID, limits);
    expect(errors).toEqual({});
    expect(body).toEqual({ name: "my-app", imageRef: REF, port: 8080, memoryMb: 256, cpuCores: 0.25, diskMb: 512, healthCheckPath: "/health", envVars: { A: "1", B: "two" } });
  });

  it("applies the image policy and returns no request when anything is wrong", () => {
    const { errors, body } = validateDeploymentForm(valid({ imageRef: `registry.example.com/${USER_ID}/app:latest` }), USER_ID, limits);
    expect(body).toBeUndefined();
    expect(errors.imageRef).toMatch(/pinned by digest/);
  });

  it("refuses values below the minimum and above the plan instead of letting the server change them silently", () => {
    const { errors } = validateDeploymentForm(valid({ memoryMb: "16", cpuCores: "2", diskMb: "9999" }), USER_ID, limits);
    expect(errors.memoryMb).toMatch(/at least 32/);
    expect(errors.cpuCores).toMatch(/at most 0.5/);
    expect(errors.diskMb).toMatch(/at most 512/);
  });

  it("checks the port, the health path and the number format", () => {
    expect(validateDeploymentForm(valid({ port: "0" }), USER_ID, limits).errors.port).toBeDefined();
    expect(validateDeploymentForm(valid({ port: "70000" }), USER_ID, limits).errors.port).toBeDefined();
    expect(validateDeploymentForm(valid({ port: "80.5" }), USER_ID, limits).errors.port).toBeDefined();
    expect(validateDeploymentForm(valid({ port: "" }), USER_ID, limits).errors.port).toBeDefined();
    expect(validateDeploymentForm(valid({ healthCheckPath: "health" }), USER_ID, limits).errors.healthCheckPath).toBeDefined();
    expect(validateDeploymentForm(valid({ healthCheckPath: "/he alth" }), USER_ID, limits).errors.healthCheckPath).toBeDefined();
    expect(validateDeploymentForm(valid({ cpuCores: "abc" }), USER_ID, limits).errors.cpuCores).toBeDefined();
    expect(validateDeploymentForm(valid({ cpuCores: "" }), USER_ID, limits).errors.cpuCores).toBeDefined();
  });
});

describe("status and error wording", () => {
  it("labels every runtime state, and marks the ones that change by themselves", () => {
    expect(statusInfo("running")).toMatchObject({ label: "Running", tone: "online", inProgress: false });
    expect(statusInfo("starting")).toMatchObject({ tone: "warning", inProgress: true });
    expect(statusInfo("deleting")).toMatchObject({ label: "Deleting", inProgress: true });
    expect(statusInfo("crashlooping")).toMatchObject({ label: "Crash looping", tone: "danger" });
    expect(statusInfo("failed").tone).toBe("danger");
    expect(statusInfo("stopped").tone).toBe("neutral");
    expect(statusInfo("something-new")).toMatchObject({ label: "Something-new", tone: "neutral", inProgress: false });
    expect(statusInfo("")).toMatchObject({ label: "Unknown" });
  });

  it("refreshes quickly only while a deployment is changing", () => {
    expect(pollInterval("starting")).toBe(3000);
    expect(pollInterval("deleting")).toBe(3000);
    expect(pollInterval("running")).toBe(15000);
    expect(pollInterval(undefined)).toBe(15000);
  });

  it("words create and delete failures in plain language", () => {
    const create = (e: unknown) => describeDeployError(e, "create");
    expect(create(toError(403, { title: "x", extensions: { code: "EMAIL_NOT_VERIFIED" } })).message).toMatch(/Verify your email/);
    expect(create(toError(403, { title: "Beta access required", detail: "Deploy is currently in private beta." })).message).toBe("AWID Deploy needs an active Starter, Pro or Business plan. Choose one in Plans and billing.");
    // The current server's own words, which say what to do, are kept.
    expect(create(toError(403, { title: "Paid plan required", detail: "AWID Deploy needs an active Starter, Pro or Business plan, and your account has none." })).message).toBe("AWID Deploy needs an active Starter, Pro or Business plan, and your account has none.");
    expect(create(toError(403, { title: "Payment required", detail: "The last payment for your plan did not go through." })).message).toBe("The last payment for your plan did not go through.");
    expect(create(toError(401, undefined)).message).toMatch(/Sign in again/);
    expect(create(toError(409, { title: "Deployment limit reached", detail: "You have reached your limit of 2 deployment(s)." })).message).toBe("Deployment limit reached: You have reached your limit of 2 deployment(s).");
    expect(create(toError(400, { title: "Invalid deployment request", errors: { request: ["Memory must be at least 32 MB (got 1).", "Port must be between 1 and 65535."] } })).problems).toEqual(["Memory must be at least 32 MB (got 1).", "Port must be between 1 and 65535."]);
    expect(create(toError(409, { title: "Deployment limit reached", detail: "x" })).ambiguous).toBe(false);
  });

  it("prefers the server's detail over ASP.NET's generic title", () => {
    const generic = toError(500, { type: "t", title: "An error occurred while processing your request.", status: 500, detail: "Failed to start deployment. Please try again." });
    expect(describeDeployError(generic, "create").message).toBe("Failed to start deployment. Please try again.");
    expect(describeDeployError(generic, "delete").message).toBe("Failed to start deployment. Please try again.");
    expect(describeDeployError(toError(409, { title: "Conflict", detail: "Name taken." }), "create").message).toBe("Name taken.");
    // Above the plan (a request the form's own check did not stop, for example after the plan changed): the platform's numbers, exactly.
    const overPlan = "Deployment configuration exceeds your Starter plan limits. Requested RAM: 1024 MB (maximum 512 MB). Reduce the requested resources or upgrade your plan. Your deployment was not changed.";
    expect(describeDeployError(toError(422, { title: "Plan limit exceeded", status: 422, code: "PLAN_LIMIT_EXCEEDED", detail: overPlan }), "update")).toEqual({ message: overPlan, problems: [], ambiguous: false });
    // An explicit title is kept: it adds something.
    expect(describeDeployError(toError(502, { title: "Image pull failed", detail: "The image could not be pulled." }), "create").message).toBe("Image pull failed: The image could not be pulled.");
    // Nothing to prefer: the title (or the status) is all there is.
    expect(describeDeployError(toError(500, { title: "An error occurred while processing your request." }), "create").message).toBe("An error occurred while processing your request.");
  });

  it("says the outcome is unknown, and neither done nor failed, when the gateway answered without a body", () => {
    for (const status of [502, 503, 504]) {
      const create = describeDeployError(toError(status, undefined), "create");
      expect(create.ambiguous, String(status)).toBe(true);
      expect(create.message).toMatch(/may or may not have been created\. Check the list of deployments before trying again\./);
      expect(create.message).not.toMatch(/was not created|could not create|failed|has been created|was created/i);

      const remove = describeDeployError(toError(status, undefined), "delete");
      expect(remove.ambiguous, String(status)).toBe(true);
      expect(remove.message).toMatch(/may or may not have been deleted\. Check its current status before trying again\./);
      expect(remove.message).not.toMatch(/was not deleted|could not delete|failed|was deleted/i);
    }
    expect(describeDeployError(toError(504, undefined), "create").message).toMatch(/did not answer in time/);
    expect(describeDeployError(toError(503, undefined), "create").message).toMatch(/could not be reached or did not answer properly/);
  });

  it("says the outcome is unknown when the connection was lost", () => {
    const lost = describeDeployError(new TypeError("Failed to fetch"), "delete");
    expect(lost.ambiguous).toBe(true);
    expect(lost.message).toMatch(/connection to AWID was lost/);
    expect(lost.message).toMatch(/may or may not have been deleted/);
  });

  it("treats a 502, 503 or 504 that carries a real answer as that answer", () => {
    const runtime = describeDeployError(toError(503, { title: "Runtime unavailable", detail: "The deployment runtime is temporarily unavailable. Please try again." }), "create");
    expect(runtime.ambiguous).toBe(false);
    expect(runtime.message).toBe("Runtime unavailable: The deployment runtime is temporarily unavailable. Please try again.");
    expect(describeDeployError(toError(429, { title: "Deployment creation rate limit exceeded." }), "create").ambiguous).toBe(false);
    // Plain text from the gateway is a real answer too.
    expect(describeDeployError(toError(503, { title: "Service is starting" }), "create").ambiguous).toBe(false);
  });

  it("words load failures", () => {
    expect(describeLoadError(toError(404, undefined), "f")).toMatch(/not available on this AWID server/);
    expect(describeLoadError(toError(503, undefined), "f")).toMatch(/unavailable right now/);
    expect(describeLoadError(toError(504, undefined), "f")).toMatch(/did not answer in time/);
    expect(describeLoadError(toError(500, { title: "Server error" }), "f")).toBe("Server error");
    expect(describeLoadError(toError(500, { title: "An error occurred while processing your request.", detail: "The Runtime Manager failed." }), "f")).toBe("The Runtime Manager failed.");
    expect(describeLoadError(new Error("boom"), "Could not load.")).toBe("Could not load.");
  });

  it("knows which failures carry no body", () => {
    expect(toError(504, undefined).bodyless).toBe(true);
    expect(toError(502, { title: "x" }).bodyless).toBe(false);
  });

  it("labels deploy events in the audit trail", () => {
    expect(auditLabel("deploy.created")).toBe("Deployment created");
    expect(auditLabel("deploy.deleted")).toBe("Deployment deleted");
    expect(auditLabel("deploy.delete_pending")).toBe("Deployment deletion pending");
  });
});

// ---- The Deploy page ------------------------------------------------------------------------------------------------------------------

describe("Deploy page", () => {
  const base = (extra: Record<string, Handler> = {}) => ({
    "GET /api/me": () => json(user),
    "GET /api/me/deploy": () => json(plan),
    "GET /api/deploy/deployments": () => json([]),
    ...extra,
  });

  it("shows a loading placeholder first, then the deployments with their states and links", async () => {
    gateway(base({
      "GET /api/deploy/deployments": () => json([deployment(), deployment({ deploymentId: "b2".repeat(16), name: "worker", publicUrl: "https://worker.awid.tech", status: "crashlooping" })]),
    }));
    renderDeploy("/dashboard/deploy");
    expect(screen.getByText("Loading…")).toBeTruthy();
    expect(await screen.findByText("Your deployments (2 of 2 kept)", {}, slow)).toBeTruthy();
    const row = screen.getByRole("link", { name: "my-app" });
    expect(row.getAttribute("href")).toBe(`/dashboard/deploy/${"a1".repeat(16)}`);
    expect(screen.getByText("Running")).toBeTruthy();
    expect(screen.getByText("Crash looping")).toBeTruthy();
    expect(screen.getByRole("link", { name: "https://my-app.awid.tech" }).getAttribute("href")).toBe("https://my-app.awid.tech");
    expect(screen.getByText(/up to 256 MB of memory, 0.5 CPU cores and 512 MB of disk/)).toBeTruthy();
  });

  it("says '1 CPU core' (never '1 CPU cores') for a plan of exactly one core", async () => {
    gateway(base({ "GET /api/me/deploy": () => json({ ...plan, maxCpuCores: 1 }) }));
    renderDeploy("/dashboard/deploy");
    expect(await screen.findByText(/up to 256 MB of memory, 1 CPU core and 512 MB of disk/, {}, slow)).toBeTruthy();
    expect(screen.queryByText(/1 CPU cores/)).toBeNull();
  });

  it("shows each address as a link that can wrap at its dots, with the copy button right after it", async () => {
    gateway(base({ "GET /api/deploy/deployments": () => json([deployment({ publicUrl: "https://my-long-app-name.awid.tech" })]) }));
    renderDeploy("/dashboard/deploy");
    const link = await screen.findByRole("link", { name: "https://my-long-app-name.awid.tech" }, slow);
    // The text is unchanged (copying, searching and screen readers see one address); break opportunities are added after dots, hyphens and single slashes only.
    expect(link.textContent).toBe("https://my-long-app-name.awid.tech");
    expect(link.querySelectorAll("wbr").length).toBe(6);
    expect(link.firstElementChild?.textContent).toBe("https://"); // never split inside the scheme
    const breaks = [...link.querySelectorAll("wbr")].map((w) => w.nextSibling?.textContent ?? "");
    expect(breaks.every((next) => next.length > 0)).toBe(true);
    expect(link.parentElement?.className).toBe("address");
    expect(link.nextElementSibling?.getAttribute("aria-label")).toBe("Copy URL: https://my-long-app-name.awid.tech");
  });

  it("says there are no deployments yet and still offers the form", async () => {
    gateway(base());
    renderDeploy("/dashboard/deploy");
    expect(await screen.findByText("No deployments yet", {}, slow)).toBeTruthy();
    expect(screen.getByText("Your deployments (0 of 2 kept)")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Create deployment" })).toBeTruthy();
  });

  it("explains that an image must be pushed with the AWID CLI first, without showing the registry or the user's namespace", async () => {
    gateway(base());
    renderDeploy("/dashboard/deploy");
    expect(await screen.findByText("Push your image first.", {}, slow)).toBeTruthy();
    expect(screen.getByText("A deployment runs an image that is already in the AWID registry.", { exact: false })).toBeTruthy();
    const form = screen.getByRole("button", { name: "Create deployment" }).closest("section")!;
    expect(within(form).getAllByText("awid deploy push", { exact: false }).length).toBeGreaterThan(0);
    expect(within(form).queryByText(USER_ID)).toBeNull();
    expect(form.textContent).not.toMatch(/azurecr|registry\.example/);
  });

  it("says Deploy is not enabled, and offers no form, when the account has no access and no deployments", async () => {
    const spy = gateway(base({ "GET /api/me/deploy": () => json(noAccess) }));
    renderDeploy("/dashboard/deploy");
    expect(await screen.findByText("AWID Deploy needs a paid plan", {}, slow)).toBeTruthy();
    expect(calls(spy, "GET /api/deploy/deployments")).toHaveLength(1);
    expect(screen.queryByRole("button", { name: "Create deployment" })).toBeNull();
    expect(screen.queryByText("Create a deployment")).toBeNull();
  });

  it("still lists the deployments of an account without access, and offers no way to create more", async () => {
    gateway(base({
      "GET /api/me/deploy": () => json(noAccess),
      "GET /api/deploy/deployments": () => json([deployment(), deployment({ deploymentId: "b2".repeat(16), name: "worker", publicUrl: "https://worker.awid.tech", status: "crashlooping" })]),
    }));
    renderDeploy("/dashboard/deploy");
    expect(await screen.findByText("Your deployments (2)", {}, slow)).toBeTruthy();
    expect(screen.getByRole("link", { name: "my-app" })).toBeTruthy();
    expect(screen.getByRole("link", { name: "worker" })).toBeTruthy();
    expect(screen.getByText(/Your account has no active Starter, Pro or Business plan, so deployments cannot be created/)).toBeTruthy();
    expect(screen.queryByText("AWID Deploy needs a paid plan")).toBeNull();
    expect(screen.queryByText(/Each deployment may use up to/)).toBeNull();
    expect(screen.queryByRole("button", { name: "Create deployment" })).toBeNull();
    expect(screen.queryByText("Create a deployment")).toBeNull();
  });

  it("lets an account without access open and delete an existing deployment", async () => {
    const id = "a1".repeat(16);
    let deployments = [deployment()];
    const spy = gateway(base({
      "GET /api/me/deploy": () => json(noAccess),
      "GET /api/deploy/deployments": () => json(deployments),
      [`GET /api/deploy/deployments/${id}`]: () => json(deployment()),
      [`GET /api/deploy/deployments/${id}/logs?tail=100`]: () => plain("serving\n"),
      [`DELETE /api/deploy/deployments/${id}`]: () => { deployments = []; return new Response(null, { status: 204 }); },
    }));
    renderDeploy("/dashboard/deploy");
    fireEvent.click(await screen.findByRole("link", { name: "my-app" }, slow));
    expect(await screen.findByRole("heading", { level: 1, name: "my-app" }, slow)).toBeTruthy();

    fireEvent.click(await screen.findByRole("button", { name: "Delete deployment" }, slow));
    fireEvent.click(screen.getAllByRole("button", { name: "Delete deployment" }).at(-1)!);

    await waitFor(() => expect(where()).toBe("/dashboard/deploy"), slow);
    expect(await screen.findByText('Deployment "my-app" was deleted.', {}, slow)).toBeTruthy();
    expect(calls(spy, `DELETE /api/deploy/deployments/${id}`)).toHaveLength(1);
    // Nothing left, and still no way to create: the plain "not enabled" state.
    expect(await screen.findByText("AWID Deploy needs a paid plan", {}, slow)).toBeTruthy();
  });

  it("keeps the page, and what was typed into the form, when a background refresh fails", async () => {
    let healthy = true;
    gateway(base({ "GET /api/me/deploy": () => (healthy ? json(plan) : problem(503, "Service Unavailable")) }));
    renderDeploy("/dashboard/deploy");
    await fillValid();
    fireEvent.change(screen.getByLabelText(/^Environment variables/), { target: { value: "KEEP=me" } });

    healthy = false;
    refreshNow();
    expect(await screen.findByText("Could not refresh.", {}, slow)).toBeTruthy();
    expect(screen.getByText(/The Deploy service is unavailable right now/)).toBeTruthy();
    // Nothing was replaced: the list, the form and every value in it are still there.
    expect(screen.getByText("No deployments yet")).toBeTruthy();
    expect((screen.getByLabelText(/^Name/) as HTMLInputElement).value).toBe("my-app");
    expect((screen.getByLabelText(/^Image/) as HTMLInputElement).value).toBe(REF);
    expect((screen.getByLabelText(/^Environment variables/) as HTMLTextAreaElement).value).toBe("KEEP=me");
    expect(screen.getByRole("button", { name: "Create deployment" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Retry" })).toBeNull();

    // It recovers on request, and still nothing is lost.
    healthy = true;
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    await waitFor(() => expect(screen.queryByText("Could not refresh.")).toBeNull());
    expect((screen.getByLabelText(/^Name/) as HTMLInputElement).value).toBe("my-app");
    expect((screen.getByLabelText(/^Environment variables/) as HTMLTextAreaElement).value).toBe("KEEP=me");
  });

  it("keeps the deployments listed when a refresh of the list fails", async () => {
    let healthy = true;
    gateway(base({ "GET /api/deploy/deployments": () => (healthy ? json([deployment()]) : new Response(null, { status: 504 })) }));
    renderDeploy("/dashboard/deploy");
    expect(await screen.findByRole("link", { name: "my-app" }, slow)).toBeTruthy();
    healthy = false;
    refreshNow();
    expect(await screen.findByText("Could not refresh.", {}, slow)).toBeTruthy();
    expect(screen.getByText(/did not answer in time/)).toBeTruthy();
    expect(screen.getByRole("link", { name: "my-app" })).toBeTruthy();
  });

  it("shows a load failure with a retry that works", async () => {
    let healthy = false;
    gateway(base({ "GET /api/me/deploy": () => (healthy ? json(plan) : problem(503, "Service Unavailable")) }));
    renderDeploy("/dashboard/deploy");
    expect(await screen.findByText("The Deploy service is unavailable right now. Try again shortly.", {}, slow)).toBeTruthy();
    healthy = true;
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    expect(await screen.findByText("No deployments yet", {}, slow)).toBeTruthy();
  });

  it("explains when Deploy is not part of this server", async () => {
    gateway(base({ "GET /api/me/deploy": () => new Response(null, { status: 404 }) }));
    renderDeploy("/dashboard/deploy");
    expect(await screen.findByText("Deploy is not available on this AWID server.", {}, slow)).toBeTruthy();
  });

  it("does not let an unverified account create a deployment", async () => {
    gateway(base({ "GET /api/me": () => json({ ...user, emailVerifiedAt: null }) }));
    renderDeploy("/dashboard/deploy");
    const button = await screen.findByRole("button", { name: "Create deployment" }, slow);
    await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(true));
    expect(screen.getByText("Verify your email address to create deployments.")).toBeTruthy();
  });

  it("does not let an account over its plan create a deployment", async () => {
    gateway(base({ "GET /api/deploy/deployments": () => json([deployment(), deployment({ deploymentId: "b2".repeat(16), name: "two" })]) }));
    renderDeploy("/dashboard/deploy");
    const button = await screen.findByRole("button", { name: "Create deployment" }, slow);
    await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(true));
    expect(screen.getAllByText(/keeps up to 2 deployments \(running or stopped\)/).length).toBeGreaterThan(0);   // 2 kept of 2: the saved limit is the one that applies
  });

  async function fillValid(name = "my-app", image = REF) {
    await screen.findByRole("button", { name: "Create deployment" }, slow);
    await waitFor(() => expect((screen.getByRole("button", { name: "Create deployment" }) as HTMLButtonElement).disabled).toBe(false));
    fireEvent.change(screen.getByLabelText(/^Name/), { target: { value: name } });
    fireEvent.change(screen.getByLabelText(/^Image/), { target: { value: image } });
  }

  it("checks the image reference before sending anything", async () => {
    const spy = gateway(base());
    renderDeploy("/dashboard/deploy");
    await fillValid("my-app", `registry.example.com/${USER_ID}/my-app:latest`);
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));
    const alert = await screen.findByText(/pinned by digest/, {}, slow);
    expect(alert.getAttribute("role")).toBe("alert");
    expect(calls(spy, "POST /api/deploy/deployments")).toHaveLength(0);
    expect(screen.getByLabelText(/^Image/).getAttribute("aria-invalid")).toBe("true");
  });

  it("refuses another user's namespace in the form", async () => {
    const spy = gateway(base());
    renderDeploy("/dashboard/deploy");
    await fillValid("my-app", `registry.example.com/b9b9b9b9-2222-3333-4444-555555555555/app@sha256:${DIGEST}`);
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));
    expect(await screen.findByText(/another user's namespace is not allowed/, {}, slow)).toBeTruthy();
    expect(calls(spy, "POST /api/deploy/deployments")).toHaveLength(0);
  });

  it("checks the image reference when the field is left", async () => {
    gateway(base());
    renderDeploy("/dashboard/deploy");
    await fillValid("my-app", "not-a-reference");
    fireEvent.blur(screen.getByLabelText(/^Image/));
    expect(await screen.findByText(/pinned by digest/, {}, slow)).toBeTruthy();
  });

  it("creates the deployment and opens its page", async () => {
    const id = "c3".repeat(16);
    const spy = gateway(base({
      "POST /api/deploy/deployments": () => json(deployment({ deploymentId: id, status: "starting" }), 201),
      [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ deploymentId: id, status: "starting" })),
      [`GET /api/deploy/deployments/${id}/logs?tail=100`]: () => new Response("", { status: 200 }),
    }));
    renderDeploy("/dashboard/deploy");
    await fillValid();
    fireEvent.change(screen.getByLabelText(/^Environment variables/), { target: { value: "GREETING=hello\n" } });
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));

    await waitFor(() => expect(where()).toBe(`/dashboard/deploy/${id}`), slow);
    const sent = JSON.parse(String(calls(spy, "POST /api/deploy/deployments")[0][1]?.body));
    expect(sent).toEqual({ name: "my-app", imageRef: REF, port: 8080, memoryMb: 256, cpuCores: 0.25, diskMb: 512, healthCheckPath: "/health", envVars: { GREETING: "hello" } });
    expect(await screen.findByText('Deployment "my-app" was created and is starting.', {}, slow)).toBeTruthy();
    expect(screen.getByRole("heading", { level: 1, name: "my-app" })).toBeTruthy();
  });

  it("takes the image as <name>@sha256:… and adds the platform's registry and the user's namespace itself", async () => {
    resetPlatformRegistryForTests();
    const id = "c4".repeat(16);
    const spy = gateway(base({
      "GET /api/registry": () => json({ registry: "registry.example.com", namespace: USER_ID, credentialLifetimeMinutes: 30, access: "full", paused: false, activeCredential: null, issuance: { usedLastHour: 0, limitPerHour: 6 } }),
      "POST /api/deploy/deployments": () => json(deployment({ deploymentId: id, status: "starting" }), 201),
      [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ deploymentId: id, status: "starting" })),
      [`GET /api/deploy/deployments/${id}/logs?tail=100`]: () => new Response("", { status: 200 }),
    }));
    renderDeploy("/dashboard/deploy");
    await waitFor(() => expect(calls(spy, "GET /api/registry").length).toBe(2), slow);   // the page's card, and the form's own (never shown) lookup
    await fillValid("my-app", `my-app@sha256:${DIGEST}`);
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));

    await waitFor(() => expect(calls(spy, "POST /api/deploy/deployments")).toHaveLength(1), slow);
    expect(JSON.parse(String(calls(spy, "POST /api/deploy/deployments")[0][1]?.body)).imageRef).toBe(REF);
  });

  it("lists every reason the server gives for rejecting a deployment", async () => {
    gateway(base({
      "POST /api/deploy/deployments": () => json({ title: "Invalid deployment request", status: 400, errors: { request: ["Images may only come from the registry registry.awid.tech (got 'registry.example.com').", "Deployment name 'api' is reserved."] } }, 400),
    }));
    renderDeploy("/dashboard/deploy");
    await fillValid("api");
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));
    expect(await screen.findByText("Images may only come from the registry registry.awid.tech (got 'registry.example.com').", {}, slow)).toBeTruthy();
    expect(screen.getByText("Deployment name 'api' is reserved.")).toBeTruthy();
    expect(where()).toBe("/dashboard/deploy");
  });

  it.each([
    ["the plan's deployment limit", problem(409, "Deployment limit reached", "You have reached your limit of 2 deployment(s). Delete an existing deployment to create a new one."), /Deployment limit reached: You have reached your limit of 2/],
    ["an image that cannot be pulled", problem(502, "Image pull failed", "The image could not be pulled from the registry. Check that it exists in your namespace and the digest is correct."), /Image pull failed: The image could not be pulled/],
    ["a missing entitlement, without the server's wording", problem(403, "Beta access required", "Deploy is currently in private beta."), /^AWID Deploy needs an active Starter, Pro or Business plan\. Choose one in Plans and billing\.$/],
    ["an unverified email", json({ title: "Please verify your email address before deploying.", status: 403, extensions: { code: "EMAIL_NOT_VERIFIED" } }, 403), /Verify your email address to create or delete deployments/],
    ["the gateway's rate limit", new Response("Deployment creation rate limit exceeded. Try again in a minute.", { status: 429 }), /rate limit exceeded/],
  ])("explains %s", async (_name, response, message) => {
    gateway(base({ "POST /api/deploy/deployments": () => response.clone() }));
    renderDeploy("/dashboard/deploy");
    await fillValid();
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));
    const banner = await screen.findByRole("alert", {}, slow);
    expect(banner.textContent).toMatch(message);
    expect(where()).toBe("/dashboard/deploy");
    expect((screen.getByRole("button", { name: "Create deployment" }) as HTMLButtonElement).disabled).toBe(false);
  });

  it.each(unknownOutcomes)("after %s on create, says the outcome is unknown, keeps the form and reloads the list", async (_name, outcome) => {
    const spy = gateway(base({ "POST /api/deploy/deployments": () => outcome() }));
    renderDeploy("/dashboard/deploy");
    await fillValid();
    const listBefore = calls(spy, "GET /api/deploy/deployments").length;
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));

    const banner = await screen.findByRole("alert", {}, slow);
    expect(banner.textContent).toMatch(/may or may not have been created\. Check the list of deployments before trying again\./);
    expect(banner.textContent).not.toMatch(/was not created|could not create|failed/i);
    await waitFor(() => expect(calls(spy, "GET /api/deploy/deployments").length).toBeGreaterThan(listBefore), slow);
    expect(where()).toBe("/dashboard/deploy");
    expect((screen.getByLabelText(/^Name/) as HTMLInputElement).value).toBe("my-app");
    expect((screen.getByRole("button", { name: "Create deployment" }) as HTMLButtonElement).disabled).toBe(false);
  });

  it("shows a deployment that was in fact created, after an unknown outcome, in the reloaded list", async () => {
    let created = false;
    gateway(base({
      "GET /api/deploy/deployments": () => json(created ? [deployment()] : []),
      "POST /api/deploy/deployments": () => { created = true; return new Response(null, { status: 504 }); },
    }));
    renderDeploy("/dashboard/deploy");
    await fillValid();
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));
    expect(await screen.findByRole("link", { name: "my-app" }, slow)).toBeTruthy();
    expect(screen.getByText(/may or may not have been created/)).toBeTruthy();
  });

  it("does not reload the list after a definite refusal", async () => {
    const spy = gateway(base({ "POST /api/deploy/deployments": () => problem(503, "Runtime unavailable", "The deployment runtime is temporarily unavailable. Please try again.") }));
    renderDeploy("/dashboard/deploy");
    await fillValid();
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));
    expect((await screen.findByRole("alert", {}, slow)).textContent).toBe("Runtime unavailable: The deployment runtime is temporarily unavailable. Please try again.");
    expect(calls(spy, "GET /api/deploy/deployments")).toHaveLength(1);
  });

  it("explains a generic 500 with the server's detail, not ASP.NET's generic title", async () => {
    gateway(base({ "POST /api/deploy/deployments": () => genericProblem500() }));
    renderDeploy("/dashboard/deploy");
    await fillValid();
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));
    const banner = await screen.findByRole("alert", {}, slow);
    expect(banner.textContent).toBe("Failed to start deployment. Please try again.");
  });

  it("accepts an image reference with an upper-case registry host and sends it as typed", async () => {
    const id = "c3".repeat(16);
    const upper = `Registry.Example.COM/${USER_ID}/my-app@sha256:${DIGEST}`;
    const spy = gateway(base({
      "POST /api/deploy/deployments": () => json(deployment({ deploymentId: id, status: "starting" }), 201),
      [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ deploymentId: id, status: "starting" })),
      [`GET /api/deploy/deployments/${id}/logs?tail=100`]: () => plain(""),
    }));
    renderDeploy("/dashboard/deploy");
    await fillValid("my-app", upper);
    fireEvent.click(screen.getByRole("button", { name: "Create deployment" }));
    await waitFor(() => expect(where()).toBe(`/dashboard/deploy/${id}`), slow);
    expect(JSON.parse(String(calls(spy, "POST /api/deploy/deployments")[0][1]?.body)).imageRef).toBe(upper);
  });

  it("shows a one-time notice handed over by another page", async () => {
    gateway(base());
    render(
      <MemoryRouter initialEntries={[{ pathname: "/dashboard/deploy", state: { notice: 'Deployment "old" was deleted.' } }]}>
        <AuthProvider><Routes><Route path="/dashboard/deploy" element={<DeployPage />} /></Routes></AuthProvider>
      </MemoryRouter>,
    );
    expect(await screen.findByText('Deployment "old" was deleted.', {}, slow)).toBeTruthy();
  });
});

// ---- The deployment page --------------------------------------------------------------------------------------------------------------

describe("Deployment page", () => {
  const id = "a1".repeat(16);
  const path = `/dashboard/deploy/${id}`;
  const logsUrl = (tail = 100) => `GET /api/deploy/deployments/${id}/logs?tail=${tail}`;
  const text = (body: string, status = 200) => new Response(body, { status, headers: { "Content-Type": "text/plain" } });

  const base = (extra: Record<string, Handler> = {}) => ({
    "GET /api/me": () => json(user),
    [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ restartCount: 2, lastError: "exit code 1" })),
    [logsUrl()]: () => text("listening on 8080\nGET /health 200\n"),
    "GET /api/me/deploy": () => json(plan),
    "GET /api/deploy/deployments": () => json([]),
    ...extra,
  });

  it("shows a loading placeholder, then the status, address, restarts, last error and logs", async () => {
    gateway(base());
    renderDeploy(path);
    expect(screen.getByText("Loading…")).toBeTruthy();
    expect(await screen.findByRole("heading", { level: 1, name: "my-app" }, slow)).toBeTruthy();
    expect(screen.getByText(`Deployment ${id}`)).toBeTruthy();
    expect(screen.getByText("Running")).toBeTruthy();
    expect(screen.getByRole("link", { name: "https://my-app.awid.tech" })).toBeTruthy();
    expect(screen.getByText("exit code 1")).toBeTruthy();
    expect(screen.getByText("Restarts")).toBeTruthy();
    const logs = await screen.findByRole("log", {}, slow);
    expect(logs.textContent).toBe("listening on 8080\nGET /health 200\n");
    expect(screen.getByRole("link", { name: /All deployments/ }).getAttribute("href")).toBe("/dashboard/deploy");
  });

  it("shows the address the same way on the details page", async () => {
    gateway(base());
    renderDeploy(path);
    const link = await screen.findByRole("link", { name: "https://my-app.awid.tech" }, slow);
    expect(link.textContent).toBe("https://my-app.awid.tech");
    expect(link.querySelectorAll("wbr").length).toBe(4);
    expect(link.parentElement?.className).toBe("address");
    expect(link.nextElementSibling?.getAttribute("aria-label")).toBe("Copy URL: https://my-app.awid.tech");
  });

  it("says when the deployment does not exist", async () => {
    gateway(base({ [`GET /api/deploy/deployments/${id}`]: () => new Response(null, { status: 404 }) }));
    renderDeploy(path);
    expect(await screen.findByText("Deployment not found", {}, slow)).toBeTruthy();
    expect(screen.queryByRole("log")).toBeNull();
  });

  it("shows a load failure with a retry", async () => {
    let healthy = false;
    gateway(base({ [`GET /api/deploy/deployments/${id}`]: () => (healthy ? json(deployment()) : problem(503, "Runtime unavailable")) }));
    renderDeploy(path);
    expect(await screen.findByText("The Deploy service is unavailable right now. Try again shortly.", {}, slow)).toBeTruthy();
    healthy = true;
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    expect(await screen.findByRole("heading", { level: 1, name: "my-app" }, slow)).toBeTruthy();
  });

  it("refreshes the logs on request and with another number of lines", async () => {
    let n = 0;
    const spy = gateway(base({
      [logsUrl()]: () => text(`first read ${++n}\n`),
      [logsUrl(500)]: () => text("five hundred lines\n"),
    }));
    renderDeploy(path);
    expect((await screen.findByRole("log", {}, slow)).textContent).toBe("first read 1\n");

    fireEvent.click(screen.getByRole("button", { name: "Refresh logs" }));
    await waitFor(() => expect(screen.getByRole("log").textContent).toBe("first read 2\n"));
    expect(calls(spy, logsUrl())).toHaveLength(2);

    fireEvent.change(screen.getByLabelText("Lines"), { target: { value: "500" } });
    await waitFor(() => expect(screen.getByRole("log").textContent).toBe("five hundred lines\n"));
    expect(screen.getByText(/last 500 lines/)).toBeTruthy();
  });

  it("says when there is no log output yet", async () => {
    gateway(base({ [logsUrl()]: () => text("") }));
    renderDeploy(path);
    expect(await screen.findByText("No log output yet", {}, slow)).toBeTruthy();
  });

  it("explains unavailable logs without hiding the rest of the page, and retries", async () => {
    let available = false;
    gateway(base({ [logsUrl()]: () => (available ? text("back\n") : new Response(null, { status: 404 })) }));
    renderDeploy(path);
    expect(await screen.findByText(/Logs are not available for this deployment/, {}, slow)).toBeTruthy();
    expect(screen.getByText("Running")).toBeTruthy();
    available = true;
    fireEvent.click(within(screen.getByRole("alert")).getByRole("button", { name: "Retry" }));
    expect((await screen.findByRole("log", {}, slow)).textContent).toBe("back\n");
  });

  it("checks the status again on request", async () => {
    let status = "starting";
    const spy = gateway(base({ [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ status })) }));
    renderDeploy(path);
    expect(await screen.findByText("Starting", {}, slow)).toBeTruthy();
    status = "running";
    fireEvent.click(screen.getByRole("button", { name: "Check again" }));
    expect(await screen.findByText("Running", {}, slow)).toBeTruthy();
    expect(calls(spy, `GET /api/deploy/deployments/${id}`).length).toBeGreaterThanOrEqual(2);
  });

  it("asks for confirmation before deleting, and returns to the list with a notice once the delete is confirmed", async () => {
    const spy = gateway(base({ [`DELETE /api/deploy/deployments/${id}`]: () => new Response(null, { status: 204 }) }));
    renderDeploy(path);
    fireEvent.click(await screen.findByRole("button", { name: "Delete deployment" }, slow));
    expect(calls(spy, `DELETE /api/deploy/deployments/${id}`)).toHaveLength(0);
    expect(screen.getByText('"my-app" is stopped and removed now.')).toBeTruthy();

    fireEvent.click(screen.getAllByRole("button", { name: "Delete deployment" }).at(-1)!);
    await waitFor(() => expect(where()).toBe("/dashboard/deploy"), slow);
    expect(await screen.findByText('Deployment "my-app" was deleted.', {}, slow)).toBeTruthy();
  });

  it("can back out of a delete", async () => {
    const spy = gateway(base());
    renderDeploy(path);
    fireEvent.click(await screen.findByRole("button", { name: "Delete deployment" }, slow));
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(calls(spy, `DELETE /api/deploy/deployments/${id}`)).toHaveLength(0);
    expect(screen.getByRole("button", { name: "Delete deployment" })).toBeTruthy();
  });

  it("never calls a delete that is only recorded 'deleted': it says pending, then deleted once the platform confirms", async () => {
    let status = "running";
    const spy = gateway(base({
      [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ status })),
      [`DELETE /api/deploy/deployments/${id}`]: () => { status = "deleting"; return json({ deploymentId: id, status: "deleting" }, 202); },
    }));
    renderDeploy(path);
    fireEvent.click(await screen.findByRole("button", { name: "Delete deployment" }, slow));
    fireEvent.click(screen.getAllByRole("button", { name: "Delete deployment" }).at(-1)!);

    // Pending: said plainly, not deleted, and it stays on the page.
    expect(await screen.findByText("Deletion is pending.", {}, slow)).toBeTruthy();
    expect(screen.getByText("not deleted yet")).toBeTruthy();
    expect(screen.getByText("Deleting")).toBeTruthy();
    expect(screen.queryByText(/was deleted/)).toBeNull();
    expect(where()).toBe(path);
    expect(screen.getByRole("button", { name: "Retry deletion" })).toBeTruthy();

    // The platform confirms: its record then reads "stopped".
    status = "stopped";
    fireEvent.click(screen.getByRole("button", { name: "Check again" }));
    expect(await screen.findByText(/The deployment was deleted\. The platform has confirmed that it is gone\./, {}, slow)).toBeTruthy();
    expect(screen.queryByText("Deletion is pending.")).toBeNull();
    expect(screen.queryByRole("button", { name: "Delete deployment" })).toBeNull();
    expect(calls(spy, `DELETE /api/deploy/deployments/${id}`)).toHaveLength(1);
  });

  it("retries a pending deletion with another delete request", async () => {
    let deletes = 0;
    gateway(base({
      [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ status: "deleting" })),
      [`DELETE /api/deploy/deployments/${id}`]: () => { deletes++; return json({ deploymentId: id, status: "deleting" }, 202); },
    }));
    renderDeploy(path);
    // A deployment that is "deleting" when the page opens is pending too, whoever asked.
    expect(await screen.findByText("Deletion is pending.", {}, slow)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Retry deletion" }));
    await waitFor(() => expect(deletes).toBe(1));
    expect(screen.getByText("Deletion is pending.")).toBeTruthy();
    expect(screen.queryByText(/was deleted/)).toBeNull();
  });

  it("treats a deployment that has disappeared after a pending delete as deleted", async () => {
    let gone = false;
    gateway(base({
      [`GET /api/deploy/deployments/${id}`]: () => (gone ? new Response(null, { status: 404 }) : json(deployment({ status: "deleting" }))),
      [`DELETE /api/deploy/deployments/${id}`]: () => json({ deploymentId: id, status: "deleting" }, 202),
    }));
    renderDeploy(path);
    fireEvent.click(await screen.findByRole("button", { name: "Retry deletion" }, slow));
    await screen.findByText("Deletion is pending.", {}, slow);
    gone = true;
    fireEvent.click(screen.getByRole("button", { name: "Check again" }));
    expect(await screen.findByText("The deployment was deleted.", {}, slow)).toBeTruthy();
  });

  it("shows a failed delete with the server's detail and keeps the deployment", async () => {
    gateway(base({ [`DELETE /api/deploy/deployments/${id}`]: () => genericProblem500() }));
    renderDeploy(path);
    fireEvent.click(await screen.findByRole("button", { name: "Delete deployment" }, slow));
    fireEvent.click(screen.getAllByRole("button", { name: "Delete deployment" }).at(-1)!);
    const banner = await screen.findByRole("alert", {}, slow);
    expect(banner.textContent).toBe("Failed to start deployment. Please try again.");
    expect(where()).toBe(path);
    expect(screen.getByText("Running")).toBeTruthy();
  });

  it.each(unknownOutcomes)("after %s on delete, refreshes the deployment BEFORE saying the outcome is unknown", async (_name, outcome) => {
    let detailReads = 0;
    let deleteAsked = false;
    const spy = gateway(base({
      // After the delete the refresh is slow, so the order of "refresh" and "warn" can be seen.
      [`GET /api/deploy/deployments/${id}`]: async () => { detailReads++; if (deleteAsked) await new Promise((r) => setTimeout(r, 250)); return json(deployment()); },
      [`DELETE /api/deploy/deployments/${id}`]: () => { deleteAsked = true; return outcome(); },
    }));
    renderDeploy(path);
    fireEvent.click(await screen.findByRole("button", { name: "Delete deployment" }, slow));
    const before = detailReads;
    fireEvent.click(screen.getAllByRole("button", { name: "Delete deployment" }).at(-1)!);

    // The details are being read again; nothing has been said about the outcome yet.
    await waitFor(() => expect(detailReads).toBeGreaterThan(before), slow);
    expect(screen.queryByRole("alert")).toBeNull();
    // The warning follows the refresh, so what is on the page is current when it says "check its current status".
    const banner = await screen.findByRole("alert", {}, slow);
    expect(banner.textContent).toMatch(/may or may not have been deleted\. Check its current status before trying again\./);
    expect(banner.textContent).not.toMatch(/was not deleted|could not delete|failed|was deleted/i);
    expect(calls(spy, `DELETE /api/deploy/deployments/${id}`)).toHaveLength(1);
    expect(where()).toBe(path);
    expect(screen.queryByText(/The deployment was deleted/)).toBeNull();
    expect(screen.getByRole("button", { name: "Delete deployment" })).toBeTruthy();
  });

  it("shows what the refresh found after an unknown delete outcome: the deployment is already being deleted", async () => {
    let status = "running";
    gateway(base({
      [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ status })),
      [`DELETE /api/deploy/deployments/${id}`]: () => { status = "deleting"; return new Response(null, { status: 504 }); },
    }));
    renderDeploy(path);
    fireEvent.click(await screen.findByRole("button", { name: "Delete deployment" }, slow));
    fireEvent.click(screen.getAllByRole("button", { name: "Delete deployment" }).at(-1)!);
    expect(await screen.findByText("Deletion is pending.", {}, slow)).toBeTruthy();
    expect(screen.getByText(/may or may not have been deleted/)).toBeTruthy();
    expect(screen.queryByText(/was deleted/)).toBeNull();
  });

  it("shows a delete answered 202 as pending even when the record still says failed", async () => {
    let deletes = 0;
    const spy = gateway(base({
      [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ status: "failed", lastError: "The image could not be pulled" })),
      [`DELETE /api/deploy/deployments/${id}`]: () => (++deletes === 1 ? json({ deploymentId: id, status: "failed" }, 202) : new Response(null, { status: 204 })),
    }));
    renderDeploy(path);
    expect(await screen.findByText("Failed", {}, slow)).toBeTruthy();
    expect(screen.queryByText("Deletion is pending.")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Delete deployment" }));
    fireEvent.click(screen.getAllByRole("button", { name: "Delete deployment" }).at(-1)!);

    expect(await screen.findByText("Deletion is pending.", {}, slow)).toBeTruthy();
    expect(screen.getByText("not deleted yet")).toBeTruthy();
    expect(screen.getByText("Failed")).toBeTruthy();                 // the record is unchanged...
    expect(screen.queryByText(/was deleted/)).toBeNull();             // ...and nothing claims it is gone
    expect(where()).toBe(path);

    // Asking again: once the platform has confirmed it, the repeated delete answers 204 and the page says so.
    fireEvent.click(screen.getByRole("button", { name: "Retry deletion" }));
    await waitFor(() => expect(where()).toBe("/dashboard/deploy"), slow);
    expect(await screen.findByText('Deployment "my-app" was deleted.', {}, slow)).toBeTruthy();
    expect(calls(spy, `DELETE /api/deploy/deployments/${id}`)).toHaveLength(2);
  });

  it("keeps the status and the logs on screen when a background refresh fails", async () => {
    let healthy = true;
    const spy = gateway(base({ [`GET /api/deploy/deployments/${id}`]: () => (healthy ? json(deployment()) : problem(503, "Service Unavailable")) }));
    renderDeploy(path);
    const logs = await screen.findByRole("log", {}, slow);
    expect(calls(spy, logsUrl())).toHaveLength(1);

    healthy = false;
    refreshNow();
    expect(await screen.findByText("Could not refresh.", {}, slow)).toBeTruthy();
    expect(screen.getByText(/The Deploy service is unavailable right now/)).toBeTruthy();
    // Not replaced, not reloaded: the very same log element, the status and the actions.
    expect(screen.getByRole("heading", { level: 1, name: "my-app" })).toBeTruthy();
    expect(screen.getByText("Running")).toBeTruthy();
    expect(screen.getByRole("log")).toBe(logs);
    expect(calls(spy, logsUrl())).toHaveLength(1);
    expect(screen.getByRole("button", { name: "Delete deployment" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Retry" })).toBeNull();

    healthy = true;
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    await waitFor(() => expect(screen.queryByText("Could not refresh.")).toBeNull());
    expect(screen.getByRole("log")).toBe(logs);
  });

  it("explains a failed deployment from its record", async () => {
    gateway(base({ [`GET /api/deploy/deployments/${id}`]: () => json(deployment({ status: "failed", lastError: "The image could not be pulled" })) }));
    renderDeploy(path);
    expect(await screen.findByText("Failed", {}, slow)).toBeTruthy();
    expect(screen.getByText("The image could not be pulled")).toBeTruthy();
    expect(screen.getByText(/could not be started or has failed/)).toBeTruthy();
  });
});

// ---- Inside the dashboard -------------------------------------------------------------------------------------------------------------

describe("Deploy in the dashboard", () => {
  function renderApp(path: string) {
    gateway({
      "GET /api/me": () => json(user),
      "GET /api/me/deploy": () => json(plan),
      "GET /api/deploy/deployments": () => json([deployment()]),
      [`GET /api/deploy/deployments/${"a1".repeat(16)}`]: () => json(deployment()),
      [`GET /api/deploy/deployments/${"a1".repeat(16)}/logs?tail=100`]: () => new Response("hello\n", { status: 200 }),
    });
    return render(<MemoryRouter initialEntries={[path]}><AuthProvider><App /></AuthProvider></MemoryRouter>);
  }

  it("adds Deploy to the navigation and names the browser tab", async () => {
    renderApp("/dashboard/deploy");
    expect(await screen.findByRole("heading", { level: 1, name: "Deploy" }, slow)).toBeTruthy();
    const nav = screen.getByRole("navigation", { name: "Dashboard" });
    const link = within(nav).getByRole("link", { name: /Deploy/ });
    expect(link.getAttribute("href")).toBe("/dashboard/deploy");
    expect(link.className).toContain("active");
    expect(document.title).toBe("Deploy · AWID");
  });

  it("opens a deployment from the list and names the tab after it", async () => {
    renderApp("/dashboard/deploy");
    fireEvent.click(await screen.findByRole("link", { name: "my-app" }, slow));
    expect(await screen.findByRole("heading", { level: 1, name: "my-app" }, slow)).toBeTruthy();
    expect(document.title).toBe("Deployment · AWID");
  });

  it("is reachable only when signed in", async () => {
    vi.spyOn(globalThis, "fetch").mockImplementation(async () => json({ title: "Unauthorized" }, 401));
    render(<MemoryRouter initialEntries={["/dashboard/deploy"]}><AuthProvider><App /><Where /></AuthProvider></MemoryRouter>);
    await waitFor(() => expect(where()).toBe("/login"), slow);
  });
});
