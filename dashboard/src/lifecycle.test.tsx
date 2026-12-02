import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import type { Deployment, DeploymentEvent } from "./api";
import { DeploymentPage } from "./pages/DeploymentPage";
import { DeployPage } from "./pages/DeployPage";
import { displayStatus, eventText, failureHelp, priceText, quota, approximateMad } from "./deploy";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const ID = "b1".repeat(16);
const slow = { timeout: 4000 };
const user = { id: "a1b2c3d4-2222-3333-4444-555555555555", email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" };
const dep = (over: Partial<Deployment> = {}): Deployment => ({ deploymentId: ID, name: "my-app", publicUrl: "https://my-app.awid.tech", status: "running", createdAt: "2026-11-20T10:00:00Z", updatedAt: null, ...over });
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const event = (over: Partial<DeploymentEvent>): DeploymentEvent => ({ id: 1, deploymentId: ID, deploymentName: "my-app", type: "created", actor: "owner", message: null, createdAt: "2026-11-20T10:00:00Z", severity: "success", ...over });
type Handler = (init?: RequestInit) => Response | Promise<Response>;

function gateway(routes: Record<string, Handler>) {
  return vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const key = `${init?.method ?? "GET"} ${String(input)}`;
    const handler = routes[key] ?? (key.startsWith("GET /api/deploy/deployments/") && key.endsWith("/env") ? () => json({ variables: [], max: 128 }) : undefined);
    if (!handler) throw new Error(`unexpected request: ${key}`);
    return handler(init);
  });
}

function renderDeployment() {
  return render(
    <MemoryRouter initialEntries={[`/dashboard/deploy/${ID}`]}>
      <AuthProvider><Routes><Route path="/dashboard/deploy/:id" element={<DeploymentPage />} /></Routes></AuthProvider>
    </MemoryRouter>,
  );
}

describe("Stop and Start on the deployment page", () => {
  it("stops a running deployment with one confirmed request to /stop (never a delete) and says nothing was deleted", async () => {
    let current = dep();
    const spy = gateway({
      "GET /api/me": () => json(user),
      [`GET /api/deploy/deployments/${ID}`]: () => json(current),
      [`GET /api/deploy/deployments/${ID}/logs?tail=100`]: () => new Response("hello", { status: 200 }),
      [`GET /api/deploy/deployments/${ID}/events`]: () => json([event({})]),
      [`POST /api/deploy/deployments/${ID}/stop`]: () => {
        current = dep({ status: "stopped", stoppedSince: "2026-11-29T10:00:00Z", stoppedBy: "owner" });
        return json(current);
      },
    });
    renderDeployment();

    const card = (await screen.findByRole("heading", { name: "Stop this deployment" }, slow)).closest(".card") as HTMLElement;
    fireEvent.click(within(card).getByRole("button", { name: "Stop deployment" }));
    expect(within(card).getByText(/Nothing is deleted/)).toBeTruthy();
    fireEvent.click(within(card).getByRole("button", { name: "Stop deployment" }));

    expect(await screen.findByText(/is stopped\. Nothing was deleted/, {}, slow)).toBeTruthy();
    const calls = spy.mock.calls.map(([input, init]) => `${init?.method ?? "GET"} ${String(input)}`);
    expect(calls.filter((c) => c.startsWith("POST"))).toEqual([`POST /api/deploy/deployments/${ID}/stop`]);
    expect(calls.some((c) => c.startsWith("DELETE"))).toBe(false);
    expect(await screen.findByRole("heading", { name: "Start this deployment" }, slow)).toBeTruthy();
    // A stopped deployment cannot be restarted or updated until it is started; its logs are not asked for.
    expect(screen.queryByRole("heading", { name: "Restart this deployment" })).toBeNull();
  });

  it("starts a stopped deployment and shows the reason and what to do when the start fails", async () => {
    gateway({
      "GET /api/me": () => json(user),
      [`GET /api/deploy/deployments/${ID}`]: () => json(dep({ status: "failed", stoppedSince: "2026-11-29T10:00:00Z", stoppedBy: "owner", lastError: "The image could not be pulled from the registry. Check that it still exists, then start the deployment again." })),
      [`GET /api/deploy/deployments/${ID}/events`]: () => json([]),
      [`POST /api/deploy/deployments/${ID}/start`]: () => json({ title: "Start failed", status: 502, detail: "The image could not be pulled from the registry. The deployment is still stopped." }, 502),
    });
    renderDeployment();

    expect(await screen.findByText("Start failed", {}, slow)).toBeTruthy();   // the badge: stopped, and its last start failed
    expect(screen.getByText(/check that the image still exists in your registry namespace/i)).toBeTruthy();   // guidance
    const heading = screen.getByRole("heading", { name: "Start this deployment" });
    const card = heading.closest(".card") as HTMLElement;
    fireEvent.click(within(card).getByRole("button", { name: "Start deployment" }));
    fireEvent.click(within(card).getByRole("button", { name: "Start deployment" }));
    expect(await within(card).findByText(/still stopped/, {}, slow)).toBeTruthy();
  });

  it("does not offer Start to an owner when an administrator stopped the deployment", async () => {
    gateway({
      "GET /api/me": () => json(user),
      [`GET /api/deploy/deployments/${ID}`]: () => json(dep({ status: "stopped", stoppedSince: "2026-11-29T10:00:00Z", stoppedBy: "admin" })),
      [`GET /api/deploy/deployments/${ID}/events`]: () => json([event({ id: 2, type: "stopped", actor: "admin", severity: "warning" })]),
    });
    renderDeployment();
    expect(await screen.findByText(/cannot be started from here/, {}, slow)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Start deployment" })).toBeNull();
    expect(await screen.findByText("Stopped by an administrator", {}, slow)).toBeTruthy();   // the activity
  });

  it("shows the activity history in order, with what happened and the message", async () => {
    gateway({
      "GET /api/me": () => json(user),
      [`GET /api/deploy/deployments/${ID}`]: () => json(dep()),
      [`GET /api/deploy/deployments/${ID}/logs?tail=100`]: () => new Response("", { status: 200 }),
      [`GET /api/deploy/deployments/${ID}/events`]: () => json([
        event({ id: 3, type: "rolled_back", message: "The update failed (health check); the previous version was restored.", severity: "warning" }),
        event({ id: 2, type: "updated" }),
        event({ id: 1, type: "created" }),
      ]),
    });
    renderDeployment();
    const list = await screen.findByRole("list", { name: "Deployment activity" }, slow);
    const items = within(list).getAllByRole("listitem").map((li) => li.textContent ?? "");
    expect(items[0]).toMatch(/Previous version restored.*previous version was restored/);
    expect(items[1]).toMatch(/Updated to a new version/);
    expect(items[2]).toMatch(/Created/);
  });
});

describe("the Deploy page: plan, quota and the first deployment", () => {
  it("shows the plan, what is used and what is left, explains the limit, and guides the first deployment", async () => {
    gateway({
      "GET /api/me": () => json(user),
      "GET /api/me/deploy": () => json({ betaAccess: false, maxDeployments: 3, maxActiveDeployments: 1, maxSavedProjects: 3, maxMemoryMb: 512, maxCpuCores: 0.25, maxDiskMb: 1024, access: "subscription", plan: "starter", planName: "Starter" }),
      "GET /api/deploy/deployments": () => json([]),
      "GET /api/registry": () => json({ title: "Not Found" }, 404),
    });
    render(<MemoryRouter initialEntries={["/dashboard/deploy"]}><AuthProvider><Routes><Route path="/dashboard/deploy" element={<DeployPage />} /></Routes></AuthProvider></MemoryRouter>);
    expect(await screen.findByText("Starter", {}, slow)).toBeTruthy();
    expect(screen.getByText(/0 of 1 running/)).toBeTruthy();   // Starter: 1 running ...
    expect(screen.getByText(/0 of 3 saved/)).toBeTruthy();     // ... and 3 saved projects
    expect(screen.getByRole("heading", { name: "Your first deployment" })).toBeTruthy();
    expect(screen.getByText("awid deploy init")).toBeTruthy();
  });

  it("says why nothing new can be created at the limit, and that a stopped deployment keeps its slot", async () => {
    gateway({
      "GET /api/me": () => json(user),
      "GET /api/me/deploy": () => json({ betaAccess: false, maxDeployments: 2, maxActiveDeployments: 1, maxSavedProjects: 2, maxMemoryMb: 256, maxCpuCores: 0.1, maxDiskMb: 512, access: "preview", plan: "free", planName: "Free" }),
      "GET /api/deploy/deployments": () => json([
        dep({ status: "stopped", stoppedSince: "2026-11-29T10:00:00Z", stoppedBy: "owner" }),
        dep({ deploymentId: "c3".repeat(16), name: "second", status: "stopped", stoppedSince: "2026-11-29T11:00:00Z", stoppedBy: "owner" }),
      ]),
      "GET /api/registry": () => json({ title: "Not Found" }, 404),
    });
    render(<MemoryRouter initialEntries={["/dashboard/deploy"]}><AuthProvider><Routes><Route path="/dashboard/deploy" element={<DeployPage />} /></Routes></AuthProvider></MemoryRouter>);
    // Free keeps 2: both are stopped, nothing runs, and still nothing new can be created (a stopped deployment keeps its slot until it is deleted).
    expect(await screen.findAllByText(/keeps up to 2 deployments \(running or stopped\)/, {}, slow)).not.toHaveLength(0);
    expect(screen.getByText(/0 running, 2 stopped/)).toBeTruthy();
    expect(screen.getByText(/0 of 1 running/)).toBeTruthy();
    expect(screen.getByText(/Nothing is stopped or deleted for you/)).toBeTruthy();
    expect((screen.getByRole("button", { name: "Create deployment" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("says that the running limit, not the saved one, blocks a new deployment while one runs, and what to do", async () => {
    gateway({
      "GET /api/me": () => json(user),
      "GET /api/me/deploy": () => json({ betaAccess: false, maxDeployments: 2, maxActiveDeployments: 1, maxSavedProjects: 2, maxMemoryMb: 256, maxCpuCores: 0.1, maxDiskMb: 512, access: "preview", plan: "free", planName: "Free" }),
      "GET /api/deploy/deployments": () => json([dep()]),
      "GET /api/registry": () => json({ title: "Not Found" }, 404),
    });
    render(<MemoryRouter initialEntries={["/dashboard/deploy"]}><AuthProvider><Routes><Route path="/dashboard/deploy" element={<DeployPage />} /></Routes></AuthProvider></MemoryRouter>);
    expect(await screen.findAllByText(/runs up to 1 deployment at a time/, {}, slow)).not.toHaveLength(0);
    expect(screen.getAllByText(/Stop one to make room/).length).toBeGreaterThan(0);
    expect(screen.getByText(/1 of 1 running/)).toBeTruthy();
    expect(screen.getByText(/1 of 2 saved/)).toBeTruthy();
    expect((screen.getByRole("button", { name: "Create deployment" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("tells a suspended account why, and offers nothing that would be refused", async () => {
    gateway({
      "GET /api/me": () => json(user),
      "GET /api/me/deploy": () => json({ betaAccess: false, maxDeployments: 0, maxActiveDeployments: 0, maxSavedProjects: 0, maxMemoryMb: 0, maxCpuCores: 0, maxDiskMb: 0, access: "suspended", suspensionReason: "Unpaid invoice" }),
      "GET /api/deploy/deployments": () => json([dep()]),
      "GET /api/registry": () => json({ title: "Not Found" }, 404),
    });
    render(<MemoryRouter initialEntries={["/dashboard/deploy"]}><AuthProvider><Routes><Route path="/dashboard/deploy" element={<DeployPage />} /></Routes></AuthProvider></MemoryRouter>);
    expect(await screen.findByText(/Your account is suspended/, {}, slow)).toBeTruthy();
    expect(screen.getByText(/Unpaid invoice/)).toBeTruthy();
    await waitFor(() => expect(screen.queryByRole("heading", { name: "Create a deployment" })).toBeNull());
  });
});

describe("rules and wording", () => {
  it("shows a stopped deployment whose start failed as 'start-failed', and anything else as it is", () => {
    expect(displayStatus({ status: "failed", stoppedSince: "x" })).toBe("start-failed");
    expect(displayStatus({ status: "failed", stoppedSince: null })).toBe("failed");
    expect(displayStatus({ status: "stopped", stoppedSince: "x" })).toBe("stopped");
  });

  it("gives guidance only for failures, matching the reason", () => {
    expect(failureHelp({ status: "running", lastError: null, healthCheckPath: "/", port: 8080, stoppedSince: null })).toEqual([]);
    expect(failureHelp({ status: "failed", lastError: "did not answer /healthz with a success status", healthCheckPath: "/healthz", port: 3000, stoppedSince: null })[0]).toMatch(/0\.0\.0\.0:3000.*\/healthz/);
    expect(failureHelp({ status: "crashlooping", lastError: "It stopped again after 3 automatic restarts.", healthCheckPath: "/", port: 8080, stoppedSince: null }).join(" ")).toMatch(/logs/);
  });

  it("names who did something when it was not the owner", () => {
    expect(eventText({ type: "stopped", actor: "admin" })).toBe("Stopped by an administrator");
    expect(eventText({ type: "recovered", actor: "system" })).toBe("Recovered automatically (automatic)");
    expect(eventText({ type: "started", actor: "owner" })).toBe("Started");
  });

  it("counts quota and prices in dollars, with dirhams only as an approximation", () => {
    expect(quota(2, 2)).toEqual({ remaining: 0, atLimit: true, percent: 100 });
    expect(quota(1, 3)).toEqual({ remaining: 2, atLimit: false, percent: 33 });
    expect(quota(4, 2).remaining).toBe(0);   // over a reduced limit: never negative
    expect([priceText(0), priceText(500), priceText(1500), priceText(2900), priceText(450)]).toEqual(["$0", "$5", "$15", "$29", "$4.50"]);
    expect(priceText(1200, "EUR")).toBe("12 EUR");
    expect([500, 1500, 2900].map((usd) => approximateMad(usd, 10.040897))).toEqual([50, 151, 291]);   // whole dirhams
  });
});
