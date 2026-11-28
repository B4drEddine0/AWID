import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import type { Deployment } from "./api";
import { DeploymentPage } from "./pages/DeploymentPage";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const ID = "a1".repeat(16);
const slow = { timeout: 4000 };
const user = { id: "a1b2c3d4-2222-3333-4444-555555555555", email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" };
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const dep = (over: Partial<Deployment> = {}): Deployment => ({
  deploymentId: ID, name: "my-app", publicUrl: "https://my-app.awid.tech", status: "running", createdAt: "2026-11-20T10:00:00Z", updatedAt: null,
  imageRef: `registry.example.com/u/my-app@sha256:${"a".repeat(64)}`, port: 8080, memoryMb: 256, cpuCores: 0.25, diskMb: 512, healthCheckPath: "/health", envVarNames: ["RUNTIME_ONLY"], ...over,
});

function render_(deployment: Deployment) {
  vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const key = `${init?.method ?? "GET"} ${String(input)}`;
    if (key === "GET /api/me") return json(user);
    if (key === `GET /api/deploy/deployments/${ID}`) return json(deployment);
    if (key === `GET /api/deploy/deployments/${ID}/logs?tail=100`) return new Response("", { status: 200 });
    if (key === `GET /api/deploy/deployments/${ID}/env`) return json({ variables: [{ name: "RUNTIME_ONLY", secret: true }], max: 128 });
    throw new Error(`unexpected request: ${key}`);
  });
  return render(
    <MemoryRouter initialEntries={[`/dashboard/deploy/${ID}`]}>
      <AuthProvider><Routes><Route path="/dashboard/deploy/:id" element={<DeploymentPage />} /></Routes></AuthProvider>
    </MemoryRouter>,
  );
}

const card = async () => {
  const heading = await screen.findByRole("heading", { name: "Build-time variables" }, slow);
  return within(heading.closest("section, div.card, article, div")!.parentElement ?? heading.parentElement!);
};

describe("the Build-time variables card", () => {
  it("shows the reported names apart from the runtime environment and says they need a rebuild", async () => {
    render_(dep({ buildVariables: { args: ["NEXT_PUBLIC_API_URL", "NODE_ENV"], secrets: ["NPM_TOKEN"] } }));
    await card();

    expect(within(screen.getByRole("list", { name: "Build arguments" })).getByText("NEXT_PUBLIC_API_URL")).toBeTruthy();
    expect(within(screen.getByRole("list", { name: "Build arguments" })).getByText("NODE_ENV")).toBeTruthy();
    expect(within(screen.getByRole("list", { name: "Build secrets" })).getByText("NPM_TOKEN")).toBeTruthy();
    expect(screen.getByText(/changing one needs a new/)).toBeTruthy();
    expect(screen.getByText(/their values never leave your machine/)).toBeTruthy();
    // They are not listed among the runtime variables.
    const runtime = screen.getByRole("heading", { name: "Environment variables" }).parentElement!;
    expect(within(runtime).queryByText("NPM_TOKEN")).toBeNull();
    expect(within(runtime).queryByText("NEXT_PUBLIC_API_URL")).toBeNull();
  });

  it("explains that NEXT_PUBLIC_* and VITE_* values are embedded in the frontend and need a rebuild", async () => {
    render_(dep({ buildVariables: { args: ["NEXT_PUBLIC_API_URL", "VITE_TITLE"], secrets: [] } }));
    await card();

    expect(screen.getByText(/embedded in the frontend assets/)).toBeTruthy();
    expect(screen.getByText(/only takes effect after a rebuild|a change\s+only takes effect after a rebuild/)).toBeTruthy();
    expect(screen.getAllByText(/public: compiled into the frontend/).length).toBe(2);
  });

  it("does not make the frontend claim when no public name is reported", async () => {
    render_(dep({ buildVariables: { args: ["NODE_ENV"], secrets: [] } }));
    await card();

    expect(screen.queryByText(/embedded in the frontend assets/)).toBeNull();
  });

  it("says plainly when the CLI that deployed it reported nothing", async () => {
    render_(dep({ buildVariables: null }));
    await card();

    expect(screen.getByText(/did not report its build-time variables/)).toBeTruthy();
  });

  it("says when the last push used none", async () => {
    render_(dep({ buildVariables: { args: [], secrets: [] } }));
    await card();

    expect(screen.getByText(/used no build-time variables/)).toBeTruthy();
  });

  it("is not shown for a deployment the platform cannot describe", async () => {
    render_(dep({ imageRef: null }));
    await screen.findByRole("heading", { name: "Environment variables" }, slow);

    expect(screen.queryByRole("heading", { name: "Build-time variables" })).toBeNull();
  });
});
