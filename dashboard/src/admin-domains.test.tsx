import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import { AdminLayout } from "./admin/AdminLayout";
import { AdminDomainPage, AdminDomainsPage } from "./admin/AdminDomains";
import type { AdminDomain } from "./api";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const slow = { timeout: 4000 };
const user = { id: "a1b2c3d4-2222-3333-4444-555555555555", email: "admin@example.test", displayName: "Admin", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" };
const owner = "b1b2c3d4-2222-3333-4444-555555555555";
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

const ID = "0193c2a4-0000-7000-8000-000000000001";
const domain = (over: Partial<AdminDomain> = {}): AdminDomain => ({
  id: ID, hostname: "shop.example.com", deploymentId: "c1".repeat(16), deploymentName: "shop", deploymentState: "running", userId: owner, status: "active",
  suspension: null, suspendedAt: null, createdAt: "2026-11-20T10:00:00Z", verifiedAt: "2026-11-20T10:05:00Z", activatedAt: "2026-11-20T10:06:00Z",
  ownershipConfirmedAt: "2026-12-01T09:00:00Z", ownershipLostSince: null, routingConfirmedAt: "2026-12-01T09:00:00Z", lastCheckedAt: "2026-12-01T09:00:00Z", problem: null,
  certificateStatus: "issued", certificateNotAfter: "2027-02-01T00:00:00Z", certificateCheckedAt: "2026-12-01T09:00:00Z", certificateDetail: null, httpsReady: true,
  removedAt: null, removedReason: null, ...over,
});
const row = (d: AdminDomain, email: string | null = "owner@example.test") => ({ domain: d, ownerEmail: email, ownerStatus: "active" });
const me = { "GET /api/me": () => json({ ...user, isAdmin: true }) };

function renderAt(path: string) {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <AuthProvider>
        <Routes>
          <Route path="/admin" element={<AdminLayout />}>
            <Route path="domains" element={<AdminDomainsPage />} />
            <Route path="domains/:id" element={<AdminDomainPage />} />
          </Route>
        </Routes>
      </AuthProvider>
    </MemoryRouter>,
  );
}

describe("custom domains in the administration area", () => {
  it("shows nothing to a user who is not an administrator and never asks the server for the domains", async () => {
    const spy = gateway({ "GET /api/me": () => json({ ...user, isAdmin: false }) });
    renderAt("/admin/domains");
    expect(await screen.findByText("Not available", {}, slow)).toBeTruthy();
    expect(spy.mock.calls.some(([input]) => String(input).startsWith("/api/admin/"))).toBe(false);
  });

  it("explains an answer the server refuses (an administrator whose rights were removed gets 404, like everyone else)", async () => {
    gateway({ ...me, "GET /api/admin/domains?offset=0&limit=50": () => json({ title: "Not Found", status: 404 }, 404) });
    renderAt("/admin/domains");
    expect(await screen.findByText("This area is for AWID administrators.", {}, slow)).toBeTruthy();
    cleanup();
    gateway({ ...me, "GET /api/admin/domains?offset=0&limit=50": () => json({ title: "Forbidden", status: 403 }, 403) });
    renderAt("/admin/domains");
    expect(await screen.findByText("Only AWID administrators can do this.", {}, slow)).toBeTruthy();
    cleanup();
    gateway({ ...me, "GET /api/admin/domains?offset=0&limit=50": () => json({ title: "Unauthorized", status: 401 }, 401) });
    renderAt("/admin/domains");
    expect(await screen.findByText("Your session has ended. Sign in again.", {}, slow)).toBeTruthy();
  });

  it("lists every domain with its owner, deployment, state and suspension, searches by name and status, and pages", async () => {
    const page1 = Array.from({ length: 50 }, (_, i) => row(domain({ id: `0193c2a4-0000-7000-8000-${String(i).padStart(12, "0")}`, hostname: `s${i}.example.com` })));
    const spy = gateway({
      ...me,
      "GET /api/admin/domains?offset=0&limit=50": () => json({ hostname: null, total: 51, offset: 0, limit: 50, items: page1 }),
      "GET /api/admin/domains?offset=50&limit=50": () => json({ hostname: null, total: 51, offset: 50, limit: 50, items: [row(domain({ hostname: "last.example.com" }))] }),
      "GET /api/admin/domains?q=shop&offset=0&limit=50": () => json({
        hostname: null, total: 1, offset: 0, limit: 50,
        items: [row(domain({ status: "suspended", suspension: "plan_limit", httpsReady: false, certificateStatus: "none" }))],
      }),
      "GET /api/admin/domains?q=shop&status=suspended&offset=0&limit=50": () => json({ hostname: null, total: 0, offset: 0, limit: 50, items: [] }),
    });
    renderAt("/admin/domains");
    expect(await screen.findByRole("link", { name: "s0.example.com" }, slow)).toBeTruthy();
    expect(screen.getByText(/51 domains, 1–50 shown/)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    expect(await screen.findByRole("link", { name: "last.example.com" }, slow)).toBeTruthy();

    fireEvent.change(screen.getByLabelText(/Domain \(or part of it\)/), { target: { value: "SHOP" } });
    fireEvent.click(screen.getByRole("button", { name: "Search" }));
    const link = await screen.findByRole("link", { name: "shop.example.com" }, slow);
    expect(link.getAttribute("href")).toBe(`/admin/domains/${ID}`);
    const tableRow = link.closest("tr")!;
    expect(within(tableRow).getByRole("link", { name: "owner@example.test" }).getAttribute("href")).toBe(`/admin/users/${owner}`);
    expect(within(tableRow).getByRole("link", { name: "shop" }).getAttribute("href")).toBe(`/admin/deployments/${"c1".repeat(16)}`);
    expect(within(tableRow).getByText("beyond the plan's allowance")).toBeTruthy();

    fireEvent.change(screen.getByLabelText("Status"), { target: { value: "suspended" } });
    expect(await screen.findByText("No custom domains match", {}, slow)).toBeTruthy();
    expect(spy.mock.calls.map(([input]) => String(input))).toContain("/api/admin/domains?q=shop&status=suspended&offset=0&limit=50");
  });

  it("says so when there are no domains, and offers a retry when the list cannot be loaded", async () => {
    let fail = true;
    gateway({
      ...me,
      "GET /api/admin/domains?offset=0&limit=50": () => {
        if (fail) { fail = false; return json({ title: "Service Unavailable", status: 503 }, 503); }
        return json({ hostname: null, total: 0, offset: 0, limit: 50, items: [] });
      },
    });
    renderAt("/admin/domains");
    expect(await screen.findByText(/The Deploy service is unavailable right now/, {}, slow)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: /Try again|Retry/ }));
    expect(await screen.findByText("No custom domains yet", {}, slow)).toBeTruthy();
  });

  it("shows a claim's ownership, routing and certificate state, never a verification value", async () => {
    gateway({
      ...me,
      [`GET /api/admin/domains/${ID}`]: () => json({
        domain: domain({
          status: "suspended", suspension: "ownership_lost", ownershipLostSince: "2026-11-30T08:00:00Z", activatedAt: null, httpsReady: false, certificateStatus: "none",
          problem: "shop.example.com is no longer served: its ownership TXT record _awid-challenge.shop.example.com has been missing since 2026-11-30 08:00 UTC.",
        }),
        owner: { id: owner, email: "owner@example.test" },
        adminActions: [],
      }),
    });
    renderAt(`/admin/domains/${ID}`);
    expect(await screen.findByRole("heading", { name: "shop.example.com" }, slow)).toBeTruthy();
    expect(screen.getByText("ownership record missing")).toBeTruthy();
    expect(screen.getByText(/The ownership record has been missing since/)).toBeTruthy();
    expect(screen.getByText(/is no longer served: its ownership TXT record/)).toBeTruthy();
    expect(screen.getByRole("link", { name: "owner@example.test" }).getAttribute("href")).toBe(`/admin/users/${owner}`);
    expect(screen.getByText("The verification value is never shown to administrators.")).toBeTruthy();
    expect(document.body.textContent).not.toMatch(/awid-domain-verification=/);
    expect(screen.getByRole("button", { name: "Release domain" })).toBeTruthy();
  });

  it("explains an unknown claim", async () => {
    gateway({ ...me, [`GET /api/admin/domains/${ID}`]: () => json({ title: "Not Found", status: 404 }, 404) });
    renderAt(`/admin/domains/${ID}`);
    expect(await screen.findByText("No custom domain claim has this id.", {}, slow)).toBeTruthy();
  });

  it("releases only after the consequences are read and a reason is given, and reports what the server confirmed after refreshing", async () => {
    let released = false;
    let answer: (r: Response) => void = () => {};
    const spy = gateway({
      ...me,
      [`GET /api/admin/domains/${ID}`]: () => json({
        domain: released ? domain({ status: "active", removedAt: "2026-12-01T12:00:00Z", removedReason: "released by an administrator", httpsReady: false }) : domain(),
        owner: { id: owner, email: "owner@example.test" },
        adminActions: released ? [{ id: 7, createdAt: "2026-12-01T12:00:00Z", adminEmail: user.email, action: "domain.release", changes: "shop.example.com released", reason: "ticket #88", outcome: "succeeded" }] : [],
      }),
      [`POST /api/admin/domains/${ID}/release`]: () => new Promise<Response>((resolve) => { answer = resolve; }),
    });
    renderAt(`/admin/domains/${ID}`);
    fireEvent.click(await screen.findByRole("button", { name: "Release domain" }, slow));
    const dialog = screen.getByRole("group", { name: "Release domain" });
    expect(within(dialog).getByText(/becomes claimable/)).toBeTruthy();
    expect(within(dialog).getByText(/stops being served/)).toBeTruthy();
    const confirm = within(dialog).getByRole("button", { name: "Release domain" }) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);                                                       // a reason is required
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "   " } });
    expect(confirm.disabled).toBe(true);                                                       // and blank is not one
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "ticket #88" } });
    expect(confirm.disabled).toBe(false);
    fireEvent.click(confirm);

    await waitFor(() => expect(spy.mock.calls.some(([, init]) => init?.method === "POST")).toBe(true));
    expect(JSON.parse(String(spy.mock.calls.find(([, init]) => init?.method === "POST")![1]!.body))).toEqual({ reason: "ticket #88" });
    expect(screen.queryByText(/was released/)).toBeNull();                                     // nothing is claimed before the server answers
    released = true;
    answer(json({ released: domain({ removedAt: "2026-12-01T12:00:00Z", removedReason: "released by an administrator" }), routeUpdated: true }));

    expect(await screen.findByText(/shop\.example\.com was released at .*Its deployment no longer serves it\./, {}, slow)).toBeTruthy();
    expect(await screen.findByText(/Released or removed .*released by an administrator/, {}, slow)).toBeTruthy();   // the refreshed state
    expect(screen.getByText("ticket #88")).toBeTruthy();                                                             // the audit entry
    expect(screen.queryByRole("button", { name: "Release domain" })).toBeNull();
  });

  it("says when the route change is not confirmed yet instead of claiming it is done", async () => {
    gateway({
      ...me,
      [`GET /api/admin/domains/${ID}`]: () => json({ domain: domain(), owner: { id: owner, email: "owner@example.test" }, adminActions: [] }),
      [`POST /api/admin/domains/${ID}/release`]: () => json({ released: domain({ removedAt: "2026-12-01T12:00:00Z" }), routeUpdated: false }, 202),
    });
    renderAt(`/admin/domains/${ID}`);
    fireEvent.click(await screen.findByRole("button", { name: "Release domain" }, slow));
    const dialog = screen.getByRole("group", { name: "Release domain" });
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "registrar transfer" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Release domain" }));
    expect(await screen.findByText(/has not confirmed the route change yet; it keeps retrying/, {}, slow)).toBeTruthy();
    expect(screen.queryByText(/no longer serves it/)).toBeNull();
  });

  it.each([
    [404, { title: "Not Found", status: 404 }, /no longer open: it was already released or removed, perhaps by someone else/],
    [400, { title: "One or more validation errors occurred.", errors: { reason: ["A reason is required for this action (it is recorded in the audit trail)."] }, status: 400 }, /A reason is required/],
    [403, { title: "Forbidden", status: 403 }, /Only AWID administrators can do this/],
    [503, { title: "Service Unavailable", status: 503 }, /unavailable right now, so nothing was changed/],
    [504, { title: "Gateway Timeout", status: 504 }, /the outcome is unknown/],
  ])("explains a refused release (%i) and shows the current state", async (status, body, text) => {
    let reads = 0;
    gateway({
      ...me,
      [`GET /api/admin/domains/${ID}`]: () => { reads++; return json({ domain: domain(), owner: { id: owner, email: "owner@example.test" }, adminActions: [] }); },
      [`POST /api/admin/domains/${ID}/release`]: () => json(body, status),
    });
    renderAt(`/admin/domains/${ID}`);
    fireEvent.click(await screen.findByRole("button", { name: "Release domain" }, slow));
    const dialog = screen.getByRole("group", { name: "Release domain" });
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "x" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Release domain" }));
    expect(await screen.findByText(text, {}, slow)).toBeTruthy();
    expect(screen.queryByText(/was released/)).toBeNull();
    await waitFor(() => expect(reads).toBe(2));   // refreshed after the attempt
  });

  it("never reports success when the request did not reach the server", async () => {
    gateway({
      ...me,
      [`GET /api/admin/domains/${ID}`]: () => json({ domain: domain(), owner: { id: owner, email: "owner@example.test" }, adminActions: [] }),
      [`POST /api/admin/domains/${ID}/release`]: () => { throw new TypeError("Failed to fetch"); },
    });
    renderAt(`/admin/domains/${ID}`);
    fireEvent.click(await screen.findByRole("button", { name: "Release domain" }, slow));
    const dialog = screen.getByRole("group", { name: "Release domain" });
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "x" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Release domain" }));
    expect(await screen.findByText(/could not be reached. Nothing is known to have changed/, {}, slow)).toBeTruthy();
    expect(screen.queryByText(/was released/)).toBeNull();
  });
});
