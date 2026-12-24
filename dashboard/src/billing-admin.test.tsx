import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import { BillingPage } from "./pages/BillingPage";
import { taxNotice } from "./site/legal";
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
const live = { currency: "MAD", symbol: "د.م.", approximate: true, perUsd: 10.0409, asOf: "2026-11-30T00:02:32Z", source: "ExchangeRate-API", sourceUrl: "https://www.exchangerate-api.com", live: true };
const fixed = { ...live, perUsd: 10, asOf: null, source: "fixed", sourceUrl: null, live: false };
// Charged in USD; the dirham amounts are the server's approximation. Business not offered: "coming soon".
const catalog = { plans: bundledPlans.map((p) => ({ ...p, available: p.id !== "business" })), paymentsAvailable: false, currency: "USD", display: live };

describe("the pricing table", () => {
  it("shows the four plans in dollars with their enforced limits and leads visitors to registration", async () => {
    gateway({ "GET /api/plans": () => json(catalog) });
    render(<MemoryRouter><PricingTable variant="site" /></MemoryRouter>);
    const cards = Array.from(document.querySelectorAll<HTMLElement>(".pricing-card"));
    expect(cards.map((c) => within(c).getByRole("heading").textContent)).toEqual(["Free", "Starter", "Pro", "Business"]);
    expect(cards.map((c) => c.querySelector(".pricing-amount")?.textContent)).toEqual(["$0", "$5", "$15", "$29"]);
    expect(within(cards[2]).getByText("2")).toBeTruthy();   // Pro: 2 running ...
    expect(within(cards[2]).getByText("5")).toBeTruthy();   // ... and 5 saved projects
    expect(within(cards[0]).getByText("No AWID Deploy")).toBeTruthy();   // Free: tunnels and the dashboard only
    expect(within(cards[0]).queryByText(/CPU|running deployment/)).toBeNull();
    expect(within(cards[1]).getByText(/custom domain, with automatic HTTPS/)).toBeTruthy();   // Starter: 1, available since 2026-12-11
    // Offered once the server says so (the bundled fallback offers no paid plan).
    expect((await within(cards[1]).findByRole("link", { name: "Choose Starter" }, slow)).getAttribute("href")).toBe("/register?plan=starter");
    expect(await within(cards[3]).findByText("Coming soon", {}, slow)).toBeTruthy();   // not offered (capacity) by the administrators' switch
    expect(screen.getByText(/Online payment is coming soon/)).toBeTruthy();
    expect(screen.getByText(/1 on Starter, 3 on Pro, 10 on Business/).textContent).toMatch(/Each deployment keeps its awid\.tech address as well/);
    expect(screen.getByText(/Running deployments keep running for 72 hours,\s+then are stopped, never deleted/)).toBeTruthy();
    expect(screen.getByText(taxNotice)).toBeTruthy();   // the pricing and tax disclosure sits with the prices
  });

  it("shows dirhams only as an approximation next to the charged dollar price, with the rate's source and date", async () => {
    gateway({ "GET /api/plans": () => json(catalog) });
    render(<MemoryRouter><PricingTable variant="site" /></MemoryRouter>);
    await waitFor(() => expect(document.querySelectorAll(".pricing-approx")).toHaveLength(3), slow);
    const cards = Array.from(document.querySelectorAll<HTMLElement>(".pricing-card"));
    expect(cards.map((c) => c.querySelector(".pricing-approx")?.textContent ?? null)).toEqual([
      null,   // nothing to convert for Free
      "≈ 50 د.م. (MAD) a month, approximate", "≈ 151 د.م. (MAD) a month, approximate", "≈ 291 د.م. (MAD) a month, approximate",
    ]);
    expect(cards.every((c) => c.querySelector(".pricing-amount")?.textContent?.startsWith("$"))).toBe(true);   // the price itself is always the charged USD amount
    expect(screen.getByText(/Plans are charged in US dollars \(USD\)/).textContent).toMatch(/never charged in dirhams.*1 USD ≈ 10\.04 MAD.*updated daily/);
    expect(screen.getByRole("link", { name: "Rates By Exchange Rate API" }).getAttribute("href")).toBe("https://www.exchangerate-api.com");
  });

  it("labels the configured fixed rate as such, and shows only dollars when the server gives no rate", async () => {
    gateway({ "GET /api/plans": () => json({ ...catalog, display: fixed }) });
    const { unmount } = render(<MemoryRouter><PricingTable variant="site" /></MemoryRouter>);
    expect((await screen.findByText(/fixed approximate rate of 1 USD ≈ 10\.00 MAD, not a live exchange rate/, {}, slow))).toBeTruthy();
    expect(screen.queryByRole("link", { name: "Rates By Exchange Rate API" })).toBeNull();
    unmount();
    cleanup();
    vi.restoreAllMocks();

    gateway({ "GET /api/plans": () => json({ ...catalog, display: null }) });
    render(<MemoryRouter><PricingTable variant="site" /></MemoryRouter>);
    expect(await screen.findAllByRole("link", { name: /Choose/ }, slow)).toHaveLength(2);   // the server answered
    expect(document.querySelector(".pricing-approx")).toBeNull();
    expect(screen.queryByText(/dirhams/)).toBeNull();
  });
});

describe("the billing page", () => {
  it("says an upgrade is coming soon, changes nothing and never asks for payment details", async () => {
    const spy = gateway({
      "GET /api/me": () => json(user),
      "GET /api/billing": () => json({ access: "preview", plan: "free", limits: { maxDeployments: 2, maxActiveDeployments: 2, maxSavedProjects: 2, maxMemoryMb: 256, maxCpuCores: 0.5, maxDiskMb: 512 }, subscription: null, invoices: [], catalog: { plans: [], paymentsAvailable: false, currency: "USD" } }),
      "GET /api/plans": () => json(catalog),
      "POST /api/billing/plan": () => json({ kind: "coming_soon", message: "Online payment is coming soon. The Pro plan cannot be bought yet; no payment was taken and nothing was changed." }),
    });
    render(<MemoryRouter><AuthProvider><BillingPage /></AuthProvider></MemoryRouter>);
    fireEvent.click(await screen.findByRole("button", { name: "Pro: coming soon" }, slow));
    expect(screen.getByText(taxNotice)).toBeTruthy();   // the pricing table on this page carries the tax disclosure
    expect(screen.getByRole("link", { name: "Terms and Conditions" }).getAttribute("href")).toBe("/terms");
    expect(screen.getByRole("link", { name: "Refund and cancellation policy" }).getAttribute("href")).toBe("/refund-policy");
    expect(await screen.findByText(/no payment was taken and nothing was changed/, {}, slow)).toBeTruthy();
    expect(document.querySelector("input[autocomplete^='cc'], input[name*='card']")).toBeNull();
    const posted = spy.mock.calls.filter(([, init]) => init?.method === "POST");
    expect(posted.map(([, init]) => JSON.parse(String(init?.body)))).toEqual([{ plan: "pro" }]);
  });
});

describe("plan changes of a paid plan", () => {
  it("says an accepted upgrade applies once the payment is confirmed, and a declined one changed nothing", async () => {
    let answer = { kind: "processing", message: "Your upgrade to Pro was accepted. It applies as soon as the payment provider confirms the payment for the rest of this period, usually within a minute." };
    gateway({
      "GET /api/me": () => json(user),
      "GET /api/billing": () => json({ access: "subscription", plan: "starter", limits: { maxDeployments: 3, maxActiveDeployments: 3, maxSavedProjects: 3, maxMemoryMb: 512, maxCpuCores: 0.5, maxDiskMb: 1024 }, subscription: { plan: "starter", status: "active", source: "payment", startsAt: "2026-11-01T00:00:00Z", endsAt: "2026-12-01T00:00:00Z", scheduledPlan: null }, invoices: [], catalog: { plans: [], paymentsAvailable: true, currency: "USD" } }),
      "GET /api/plans": () => json({ ...catalog, paymentsAvailable: true }),
      "POST /api/billing/plan": () => json(answer),
    });
    render(<MemoryRouter><AuthProvider><BillingPage /></AuthProvider></MemoryRouter>);
    fireEvent.click(await screen.findByRole("button", { name: "Upgrade to Pro" }, slow));
    fireEvent.click(await screen.findByRole("checkbox", { name: /accept the Terms and Conditions/ }, slow));   // a charged upgrade needs the acceptance (policy-acceptance.test.tsx)
    fireEvent.click(screen.getByRole("button", { name: "Confirm and Continue" }));
    expect((await screen.findByText(/applies as soon as the payment provider confirms/, {}, slow)).closest(".banner-success, [class*='success']")).toBeTruthy();

    answer = { kind: "declined", message: "Your card was declined. Nothing was changed." };
    fireEvent.click(screen.getByRole("button", { name: "Upgrade to Pro" }));
    fireEvent.click(await screen.findByRole("checkbox", { name: /accept the Terms and Conditions/ }, slow));   // each purchase is accepted on its own
    fireEvent.click(screen.getByRole("button", { name: "Confirm and Continue" }));
    expect((await screen.findByText("Your card was declined. Nothing was changed.", {}, slow)).closest("[class*='success']")).toBeNull();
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
