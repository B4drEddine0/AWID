import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { AuthProvider } from "./auth";
import { BillingPage } from "./pages/BillingPage";
import { policyVersion } from "./site/legal";
import { bundledPlans } from "./site/Pricing";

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

const limits = { maxDeployments: 3, maxActiveDeployments: 3, maxSavedProjects: 3, maxMemoryMb: 512, maxCpuCores: 0.5, maxDiskMb: 1024 };
const catalog = (paymentsAvailable: boolean) => ({
  plans: bundledPlans.map((p) => ({ ...p, available: true })), paymentsAvailable, currency: "USD",
  display: { currency: "MAD", symbol: "د.م.", approximate: true, perUsd: 10, asOf: null, source: "fixed", sourceUrl: null, live: false },
});
/** The account's billing as the server returns it: a free account, or a paying Starter account. */
function billing(kind: "free" | "starter", opts: { paymentsAvailable?: boolean; pendingPlan?: string } = {}) {
  const paymentsAvailable = opts.paymentsAvailable ?? true;
  return {
    access: kind === "free" ? "preview" : "subscription", plan: kind, limits,
    subscription: kind === "free" ? null : { plan: "starter", status: "active", source: "payment", startsAt: "2026-11-01T00:00:00Z", endsAt: "2026-12-01T00:00:00Z", scheduledPlan: null },
    invoices: [], pendingCheckout: opts.pendingPlan ? { plan: opts.pendingPlan, createdAt: "2026-12-01T10:00:00Z" } : null,
    catalog: catalog(paymentsAvailable), policy: { version: policyVersion, documents: ["terms", "refund-policy"] },
  };
}

function setup(account: ReturnType<typeof billing>, answer: Handler = () => json({ kind: "declined", message: "Nothing was changed." })) {
  const spy = gateway({
    "GET /api/me": () => json(user),
    "GET /api/billing": () => json(account),
    "GET /api/plans": () => json(catalog(account.catalog.paymentsAvailable)),
    "POST /api/billing/plan": answer,
  });
  render(<MemoryRouter><AuthProvider><BillingPage /></AuthProvider></MemoryRouter>);
  const posted = () => spy.mock.calls.filter(([, init]) => init?.method === "POST").map(([, init]) => JSON.parse(String(init?.body)) as Record<string, unknown>);
  return { spy, posted };
}

const dialog = () => screen.findByRole("dialog", {}, slow);
const acceptance = () => screen.findByRole("checkbox", { name: /accept the Terms and Conditions/ }, slow);
const confirmButton = () => screen.getByRole("button", { name: "Confirm and Continue" });

async function open(button: string) {
  fireEvent.click(await screen.findByRole("button", { name: button }, slow));
  return dialog();
}

describe("confirming a purchase and accepting the Terms and the Refund policy", () => {
  it("opens a dialog with the plan, its price, the monthly billing and what it includes, before anything is sent", async () => {
    const { posted } = setup(billing("free"));
    const d = await open("Upgrade to Starter");
    expect(d.getAttribute("aria-modal")).toBe("true");
    expect(d.getAttribute("aria-labelledby")).toBeTruthy();
    expect(screen.getByRole("heading", { name: "Subscribe to Starter" })).toBeTruthy();
    const text = d.textContent!;
    const starter = bundledPlans.find((p) => p.id === "starter")!;
    expect(text).toContain(`$${starter.prices.USD / 100}`);
    expect(text).toContain("/ month");
    expect(text).toMatch(/Monthly, in US dollars, renewed automatically/);
    expect(text).toContain(`Up to ${starter.limits.maxMemoryMb} MB memory`);
    expect(text).toMatch(/Nothing is charged until you complete the payment there/);
    expect(text).toMatch(/Prices are in US dollars/);
    expect(posted()).toEqual([]);
    expect(document.activeElement).toBe(d);   // focus moved into the dialog
  });

  it("offers an unchecked box that names both documents and the version, with links that open them in a new tab", async () => {
    setup(billing("free"));
    await open("Upgrade to Starter");
    const box = (await acceptance()) as HTMLInputElement;
    expect(box.checked).toBe(false);
    const label = box.closest("label")!;
    expect(label.textContent).toContain(`version ${policyVersion}`);
    const terms = label.querySelector("a[href='/terms']")!;
    const refunds = label.querySelector("a[href='/refund-policy']")!;
    expect([terms.getAttribute("target"), refunds.getAttribute("target")]).toEqual(["_blank", "_blank"]);   // reading them does not lose the page
    expect(terms.getAttribute("rel")).toContain("noopener");
  });

  it("sends nothing and says why when Confirm is pressed without ticking it", async () => {
    const { posted } = setup(billing("free"));
    await open("Upgrade to Starter");
    const box = await acceptance();
    fireEvent.click(confirmButton());
    expect((await screen.findByRole("alert")).textContent).toMatch(/Tick the box to accept the Terms and Conditions and the Refund and cancellation policy/);
    expect(posted()).toEqual([]);   // no request at all: the server would refuse it, and the browser does not try
    expect(box.getAttribute("aria-invalid")).toBe("true");
    expect(document.activeElement).toBe(box);

    fireEvent.click(box);   // ticking it clears the complaint
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("sends the accepted version once, and asks again for the next purchase", async () => {
    const { posted } = setup(billing("free"));
    await open("Upgrade to Starter");
    fireEvent.click(await acceptance());
    const button = confirmButton();
    fireEvent.click(button);
    fireEvent.click(button);   // a double click sends nothing more
    await waitFor(() => expect(posted()).toEqual([{ plan: "starter", acceptedPolicyVersion: policyVersion }]));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());   // "declined": the dialog closes and the page says so

    await open("Upgrade to Pro");
    expect(((await acceptance()) as HTMLInputElement).checked).toBe(false);   // never kept for the next purchase
    fireEvent.click(confirmButton());
    expect(await screen.findByRole("alert")).toBeTruthy();
    expect(posted()).toHaveLength(1);
  });

  it("disables both buttons while the request is on its way, and keeps the dialog while the browser goes to the checkout", async () => {
    let release: (r: Response) => void = () => {};
    const assign = vi.fn();
    vi.stubGlobal("location", { ...window.location, assign });
    const { posted } = setup(billing("free"), () => new Promise<Response>((resolve) => { release = resolve; }));
    await open("Upgrade to Starter");
    fireEvent.click(await acceptance());
    fireEvent.click(confirmButton());
    await waitFor(() => expect(screen.getByRole("button", { name: "Continuing…" }).hasAttribute("disabled")).toBe(true));
    expect(screen.getByRole("button", { name: "Cancel" }).hasAttribute("disabled")).toBe(true);
    fireEvent.keyDown(screen.getByRole("dialog"), { key: "Escape" });   // cannot be closed while it is sending
    expect(screen.getByRole("dialog")).toBeTruthy();

    release(json({ kind: "checkout", redirectUrl: "/dashboard/billing/checkout?txn=txn_01test", message: "" }));
    await waitFor(() => expect(assign).toHaveBeenCalledWith("/dashboard/billing/checkout?txn=txn_01test"));
    expect(screen.getByRole("button", { name: "Continuing…" }).hasAttribute("disabled")).toBe(true);
    expect(posted()).toHaveLength(1);
    vi.unstubAllGlobals();
  });

  it("closes with Cancel or Escape, sends nothing, and gives focus back to the plan's button", async () => {
    const { posted } = setup(billing("free"));
    const opener = await screen.findByRole("button", { name: "Upgrade to Starter" }, slow);
    opener.focus();
    fireEvent.click(opener);
    await dialog();
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(document.activeElement).toBe(opener);

    fireEvent.click(opener);
    fireEvent.keyDown(await dialog(), { key: "Escape" });
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(posted()).toEqual([]);
  });

  it("says an upgrade of a paid plan is charged the difference now", async () => {
    setup(billing("starter"));
    const d = await open("Upgrade to Pro");
    expect(screen.getByRole("heading", { name: "Upgrade to Pro" })).toBeTruthy();
    expect(d.textContent).toMatch(/difference for the rest of the current period is charged now/);
  });

  it("also confirms before continuing an unfinished payment", async () => {
    const { posted } = setup(billing("free", { pendingPlan: "starter" }));
    await open("Continue to payment");
    fireEvent.click(confirmButton());
    expect(await screen.findByRole("alert")).toBeTruthy();
    expect(posted()).toEqual([]);

    fireEvent.click(await acceptance());
    fireEvent.click(confirmButton());
    await waitFor(() => expect(posted()).toEqual([{ plan: "starter", acceptedPolicyVersion: policyVersion }]));
  });

  it("does not ask for anything to cancel or to move to a cheaper plan: they charge nothing", async () => {
    const { posted } = setup(billing("starter"), () => json({ kind: "scheduled", message: "Your plan changes to Free at the end of the period you paid for." }));
    fireEvent.click(await screen.findByRole("button", { name: "Switch to Free" }, slow));
    expect(await screen.findByText(/Your plan changes to Free/, {}, slow)).toBeTruthy();
    expect(posted()).toEqual([{ plan: "free" }]);   // no version, no dialog
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("shows the server's refusal in the dialog, in its own words, when the version is not accepted there", async () => {
    const refusal = "The Terms and Conditions or the Refund and cancellation policy changed. Reload the page, read them and accept the current version before you pay. Nothing was changed and nothing was charged.";
    const { posted } = setup(billing("free"), () => json({ title: "One or more validation errors occurred.", status: 400, errors: { acceptedPolicyVersion: [refusal] } }, 400));
    await open("Upgrade to Starter");
    fireEvent.click(await acceptance());
    fireEvent.click(confirmButton());
    expect((await screen.findByRole("alert", {}, slow)).textContent).toContain(refusal);
    expect(screen.getByRole("dialog")).toBeTruthy();
    expect(posted()).toHaveLength(1);
  });

  it("has no dialog where nothing can be bought yet, only the links to read", async () => {
    setup(billing("free", { paymentsAvailable: false }));
    expect((await screen.findAllByText(/Online payment is coming soon/, {}, slow)).length).toBeGreaterThan(0);
    expect(screen.queryByRole("checkbox")).toBeNull();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.getByRole("link", { name: "Terms and Conditions" }).getAttribute("href")).toBe("/terms");
  });
});
