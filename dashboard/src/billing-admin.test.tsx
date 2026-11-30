import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import { BillingPage } from "./pages/BillingPage";
import { PricingTable, bundledPlans } from "./site/Pricing";
import { AdminLayout } from "./admin/AdminLayout";
import { AdminDeploymentPage, AdminSettingsPage } from "./admin/AdminPages";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const slow = { timeout: 4000 };
const user = { id: "a1b2c3d4-2222-3333-4444-555555555555", email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" };
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
type Handler = (init?: RequestInit) => Response | Promise<Response>;

function gateway(routes: Record<string, Handler>) {
  return vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const key = `${init?.method ?? "GET"} ${String(input)}`;
    const handler = routes[key];
    if (!handler) throw new Error(`unexpected request: ${key}`);
    return handler(init);
  });
}
const catalog = { plans: bundledPlans.map((p) => ({ ...p, available: p.id !== "business" })), paymentsAvailable: false, currency: "MAD" };   // business not offered: "coming soon"

describe("the pricing table", () => {
  it("shows the four launch plans in dirhams with their enforced limits and leads visitors to registration", async () => {
    gateway({ "GET /api/plans": () => json(catalog) });
    render(<MemoryRouter><PricingTable variant="site" /></MemoryRouter>);
    const cards = Array.from(document.querySelectorAll<HTMLElement>(".pricing-card"));
    expect(cards.map((c) => within(c).getByRole("heading").textContent)).toEqual(["Free", "Starter", "Pro", "Business"]);
    expect(cards.map((c) => c.querySelector(".pricing-amount")?.textContent)).toEqual(["0 DH", "49 DH", "149 DH", "399 DH"]);
    expect(within(cards[2]).getByText("6")).toBeTruthy();
    // Offered once the server says so (the bundled fallback offers no paid plan).
    expect((await within(cards[1]).findByRole("link", { name: "Choose Starter" }, slow)).getAttribute("href")).toBe("/register?plan=starter");
    expect(await within(cards[3]).findByText("Coming soon", {}, slow)).toBeTruthy();   // not offered (capacity) by the administrators' switch
    expect(screen.getByText(/Online payment is coming soon/)).toBeTruthy();
    expect(screen.getByText(/Not available yet/)).toBeTruthy();   // custom domains are not promised
  });
});

describe("the billing page", () => {
  it("says an upgrade is coming soon, changes nothing and never asks for payment details", async () => {
    const spy = gateway({
      "GET /api/me": () => json(user),
      "GET /api/billing": () => json({ access: "preview", plan: "free", limits: { maxDeployments: 2, maxMemoryMb: 256, maxCpuCores: 0.5, maxDiskMb: 512 }, subscription: null, invoices: [], catalog: { plans: [], paymentsAvailable: false, currency: "MAD" } }),
      "GET /api/plans": () => json(catalog),
      "POST /api/billing/plan": () => json({ kind: "coming_soon", message: "Online payment is coming soon. The Pro plan cannot be bought yet; no payment was taken and nothing was changed." }),
    });
    render(<MemoryRouter><AuthProvider><BillingPage /></AuthProvider></MemoryRouter>);
    fireEvent.click(await screen.findByRole("button", { name: "Pro: coming soon" }, slow));
    expect(await screen.findByText(/no payment was taken and nothing was changed/, {}, slow)).toBeTruthy();
    expect(document.querySelector("input[autocomplete^='cc'], input[name*='card']")).toBeNull();
    const posted = spy.mock.calls.filter(([, init]) => init?.method === "POST");
    expect(posted.map(([, init]) => JSON.parse(String(init?.body)))).toEqual([{ plan: "pro" }]);
  });
});

describe("the administration area", () => {
  it("shows nothing to a user who is not an administrator", async () => {
    gateway({ "GET /api/me": () => json({ ...user, isAdmin: false }) });
    render(<MemoryRouter initialEntries={["/admin"]}><AuthProvider><Routes><Route path="/admin" element={<AdminLayout />} /></Routes></AuthProvider></MemoryRouter>);
    expect(await screen.findByText("Not available", {}, slow)).toBeTruthy();
    expect(screen.queryByRole("navigation", { name: "Administration" })).toBeNull();
  });

  it("requires a reason before an action and the exact name before a permanent delete", async () => {
    const id = "c1".repeat(16);
    const spy = gateway({
      "GET /api/me": () => json({ ...user, isAdmin: true }),
      [`GET /api/admin/deployments/${id}`]: () => json({
        detail: { deployment: { deploymentId: id, name: "shop", userId: user.id, state: "running", publicUrl: "https://shop.awid.tech", imageRef: "r/x@sha256:" + "a".repeat(64), port: 8080, memoryMb: 512, cpuCores: 1, diskMb: 1024, healthCheckPath: "/", envVarCount: 3, createdAt: "2026-11-20T10:00:00Z", updatedAt: null, stoppedSince: null, stoppedBy: null, deletedAt: null, lastError: null, restartCount: 0 }, runtime: { status: "running" }, events: [] },
        owner: { id: user.id, email: "owner@example.test" }, adminActions: [],
      }),
      [`POST /api/admin/deployments/${id}/delete`]: () => json({ status: "removed" }),
    });
    render(<MemoryRouter initialEntries={[`/admin/deployments/${id}`]}><AuthProvider><Routes><Route path="/admin/deployments/:id" element={<AdminDeploymentPage />} /></Routes></AuthProvider></MemoryRouter>);

    expect(await screen.findByText(/3 variable\(s\)/, {}, slow)).toBeTruthy();   // counted, never shown
    fireEvent.click(screen.getByRole("button", { name: "Delete permanently" }));
    const dialog = screen.getByRole("group", { name: "Delete permanently" });
    const confirm = within(dialog).getByRole("button", { name: "Delete permanently" }) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "terms of service" } });
    fireEvent.change(within(dialog).getByLabelText(/to confirm/), { target: { value: "sho" } });
    expect(confirm.disabled).toBe(true);
    fireEvent.change(within(dialog).getByLabelText(/to confirm/), { target: { value: "shop" } });
    expect(confirm.disabled).toBe(false);
    fireEvent.click(confirm);
    await waitFor(() => expect(spy.mock.calls.some(([, init]) => init?.method === "POST")).toBe(true));
    const body = JSON.parse(String(spy.mock.calls.find(([, init]) => init?.method === "POST")![1]!.body));
    expect(body).toEqual({ confirmName: "shop", reason: "terms of service" });
  });

  it("changes a platform switch only with a reason", async () => {
    let value = "true";
    const spy = gateway({
      "GET /api/me": () => json({ ...user, isAdmin: true }),
      "GET /api/admin/settings": () => json({
        settings: [{ key: "registrations.open", kind: "bool", label: "New registrations", description: "d", default: "true", value }], configuration: { freePreviewEnabled: false, registryEnabled: false, administrators: 1 },
        capacity: { mode: "Enforced", maxTenants: 4, maxMemoryMb: 4096, maxCpuCores: 1, maxDiskMb: 61440, deployments: 1, reservedMemoryMb: 512, reservedCpuCores: 0.5 },
        planCapacity: [{ plan: "business", fits: false, deployments: 15, memoryMb: 7680, cpuCores: 15, diskMb: 30720, verdict: "Does not fit: CPU 15 > 1 vCPU" }],
      }),
      "PUT /api/admin/settings/registrations.open": (init) => { value = JSON.parse(String(init?.body)).value; return json({ key: "registrations.open", value }); },
    });
    render(<MemoryRouter><AuthProvider><AdminSettingsPage /></AuthProvider></MemoryRouter>);
    expect(await screen.findByText(/Does not fit: CPU 15 > 1 vCPU/, {}, slow)).toBeTruthy();   // the capacity check is shown
    fireEvent.click(await screen.findByRole("button", { name: "Turn off" }, slow));
    const dialog = screen.getByRole("group", { name: "Turn off" });
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "spam wave" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Turn off" }));
    await waitFor(() => expect(value).toBe("false"));
    const put = spy.mock.calls.find(([, init]) => init?.method === "PUT")!;
    expect(JSON.parse(String(put[1]!.body))).toEqual({ value: "false", reason: "spam wave" });
  });
});
