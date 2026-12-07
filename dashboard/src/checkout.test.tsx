import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes, useLocation } from "react-router-dom";
import { AuthProvider } from "./auth";
import { CheckoutPage, resetPaddleForTests, type PaddleEvent, type PaddleJs } from "./pages/CheckoutPage";
import { BillingPage } from "./pages/BillingPage";
import { AdminLogsPage } from "./admin/AdminPages";

const slow = { timeout: 8000 };
const user = { id: "a1b2c3d4-2222-3333-4444-555555555555", email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" };
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
type Handler = (init?: RequestInit) => Response | Promise<Response>;
const transaction = "txn_01kabc0000000000000000000z";

function gateway(routes: Record<string, Handler>) {
  return vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const key = `${init?.method ?? "GET"} ${String(input)}`;
    const handler = routes[key];
    if (!handler) throw new Error(`unexpected request: ${key}`);
    return handler(init);
  });
}

/** A stand-in for Paddle.js: records what the page asks and lets the test send Paddle's events. */
function fakePaddle() {
  let callback: ((e: PaddleEvent) => void) | null = null;
  const paddle = {
    Environment: { set: vi.fn() },
    Initialize: vi.fn((options: { eventCallback: (e: PaddleEvent) => void }) => { callback = options.eventCallback; }),
    Checkout: { open: vi.fn(), close: vi.fn() },
  };
  window.Paddle = paddle as unknown as PaddleJs;
  return { paddle, send: (name: string) => callback?.({ name }) };
}

function Where() {
  const location = useLocation();
  return <p data-testid="where">{location.pathname}{location.search}</p>;
}

function renderCheckout(search: string) {
  render(
    <MemoryRouter initialEntries={[`/dashboard/checkout${search}`]}>
      <AuthProvider>
        <Routes>
          <Route path="/dashboard/checkout" element={<CheckoutPage />} />
          <Route path="/dashboard/billing" element={<Where />} />
        </Routes>
      </AuthProvider>
    </MemoryRouter>,
  );
}

beforeEach(() => { resetPaddleForTests(); });
afterEach(() => { cleanup(); vi.restoreAllMocks(); delete window.Paddle; });

describe("the checkout page", () => {
  it("opens the LIVE checkout without selecting the sandbox, and shows no test-mode banner", async () => {
    gateway({ "GET /api/me": () => json(user), "GET /api/billing/checkout-config": () => json({ provider: "paddle", environment: "production", clientToken: "live_fake_client_token" }) });
    const { paddle } = fakePaddle();
    renderCheckout(`?transaction=${transaction}`);

    await waitFor(() => expect(paddle.Checkout.open).toHaveBeenCalledWith(expect.objectContaining({ transactionId: transaction })), slow);
    expect(paddle.Environment.set).not.toHaveBeenCalled();   // Paddle.js talks to the live environment unless it is told otherwise
    expect(paddle.Initialize).toHaveBeenCalledWith(expect.objectContaining({ token: "live_fake_client_token" }));
    expect(screen.queryByText(/Test mode/)).toBeNull();
  });

  it("refuses to open a live checkout with a token that is not a live one", async () => {
    gateway({ "GET /api/me": () => json(user), "GET /api/billing/checkout-config": () => json({ provider: "paddle", environment: "production", clientToken: "test_fake_client_token" }) });
    const { paddle } = fakePaddle();
    renderCheckout(`?transaction=${transaction}`);

    expect(await screen.findByText(/Online payment is not available right now. Nothing was charged./, {}, slow)).toBeTruthy();
    expect(paddle.Initialize).not.toHaveBeenCalled();
    expect(paddle.Checkout.open).not.toHaveBeenCalled();
  });

  it("opens Paddle's sandbox checkout for the server's transaction, and reports a failed payment without charging", async () => {
    gateway({ "GET /api/me": () => json(user), "GET /api/billing/checkout-config": () => json({ provider: "paddle", environment: "sandbox", clientToken: "test_fake_client_token" }) });
    const { paddle, send } = fakePaddle();
    renderCheckout(`?transaction=${transaction}`);

    await waitFor(() => expect(paddle.Checkout.open).toHaveBeenCalledWith(expect.objectContaining({ transactionId: transaction })), slow);
    expect(paddle.Environment.set).toHaveBeenCalledWith("sandbox");
    expect(paddle.Initialize).toHaveBeenCalledWith(expect.objectContaining({ token: "test_fake_client_token" }));
    expect(screen.getByText(/Test mode \(Paddle sandbox\)/)).toBeTruthy();
    expect(screen.getByText(/Applicable taxes may be calculated at checkout, based on your location\./)).toBeTruthy();   // before paying: the tax disclosure and the policies
    expect(screen.getByRole("link", { name: "Terms and Conditions" }).getAttribute("href")).toBe("/terms");
    expect(screen.getByRole("link", { name: "Refund and cancellation policy" }).getAttribute("href")).toBe("/refund-policy");

    send("checkout.loaded");
    expect(await screen.findByText(/The checkout is open/)).toBeTruthy();
    send("checkout.payment.failed");
    expect(await screen.findByText(/The payment did not go through. You were not charged/)).toBeTruthy();
    send("checkout.closed");
    expect(await screen.findByText(/closed before the payment was completed. Nothing was charged/)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Reopen the checkout" }));
    expect(paddle.Checkout.open).toHaveBeenCalledTimes(2);
  });

  it("after a completed checkout, leads to the billing page to WAIT for the server's confirmation (the redirect proves nothing)", async () => {
    gateway({ "GET /api/me": () => json(user), "GET /api/billing/checkout-config": () => json({ provider: "paddle", environment: "sandbox", clientToken: "test_x" }) });
    const { send } = fakePaddle();
    renderCheckout(`?transaction=${transaction}`);
    await waitFor(() => expect(window.Paddle!.Checkout.open).toHaveBeenCalled(), slow);
    send("checkout.completed");
    expect(await screen.findByText(/waiting for Paddle to confirm it/)).toBeTruthy();
    expect((await screen.findByTestId("where", {}, slow)).textContent).toBe("/dashboard/billing?checkout=complete");
  });

  it("refuses an invalid link, says so when payment is unavailable, and lets Paddle open its own payment links", async () => {
    const spy = gateway({ "GET /api/me": () => json(user), "GET /api/billing/checkout-config": () => json({ title: "Not Found" }, 404) });
    fakePaddle();
    renderCheckout("?transaction=txn_<script>");
    expect(await screen.findByText(/This payment link is not valid/)).toBeTruthy();
    expect(spy.mock.calls.some(([input]) => String(input).includes("checkout-config"))).toBe(false);
    cleanup();

    renderCheckout(`?transaction=${transaction}`);
    expect(await screen.findByText(/Online payment is not available right now. Nothing was charged/, {}, slow)).toBeTruthy();
    cleanup();
    vi.restoreAllMocks();

    gateway({ "GET /api/me": () => json(user), "GET /api/billing/checkout-config": () => json({ provider: "paddle", environment: "sandbox", clientToken: "test_x" }) });
    const { paddle } = fakePaddle();
    resetPaddleForTests();
    renderCheckout(`?_ptxn=${transaction}`);
    await waitFor(() => expect(paddle.Initialize).toHaveBeenCalled(), slow);
    expect(paddle.Checkout.open).not.toHaveBeenCalled();   // Paddle.js opens a _ptxn link itself
  });
});

describe("the billing page after a payment", () => {
  it("waits for the verified confirmation before saying the plan is active", async () => {
    const pending = { access: "preview", plan: "free", limits: null, subscription: null, invoices: [], pendingCheckout: { plan: "starter", createdAt: "2026-11-30T12:00:00Z" }, catalog: { plans: [], paymentsAvailable: true, currency: "USD" } };
    const active = { ...pending, access: "subscription", plan: "starter", pendingCheckout: null, subscription: { plan: "starter", status: "active", source: "payment", startsAt: "2026-11-30T12:00:00Z", endsAt: "2026-12-30T12:00:00Z", scheduledPlan: null } };
    let calls = 0;
    gateway({
      "GET /api/me": () => json(user),
      "GET /api/billing": () => json(++calls < 3 ? pending : active),
      "GET /api/plans": () => json({ plans: [], paymentsAvailable: true, currency: "USD", display: null }),
    });
    render(<MemoryRouter initialEntries={["/dashboard/billing?checkout=complete"]}><AuthProvider><Routes><Route path="/dashboard/billing" element={<BillingPage />} /></Routes></AuthProvider></MemoryRouter>);
    expect(await screen.findByText(/Waiting for its confirmation before activating your plan/, {}, slow)).toBeTruthy();
    expect(screen.queryByText(/Payment confirmed/)).toBeNull();
    expect(await screen.findByText("Payment confirmed: your Starter plan is active.", {}, { timeout: 12000 })).toBeTruthy();
  }, 20000);

  it("shows an unpaid checkout, which grants nothing, with a way to continue", async () => {
    gateway({
      "GET /api/me": () => json(user),
      "GET /api/billing": () => json({ access: "preview", plan: "free", limits: null, subscription: null, invoices: [], pendingCheckout: { plan: "pro", createdAt: "2026-11-30T12:00:00Z" }, catalog: { plans: [], paymentsAvailable: true, currency: "USD" } }),
      "GET /api/plans": () => json({ plans: [], paymentsAvailable: true, currency: "USD", display: null }),
    });
    render(<MemoryRouter initialEntries={["/dashboard/billing"]}><AuthProvider><Routes><Route path="/dashboard/billing" element={<BillingPage />} /></Routes></AuthProvider></MemoryRouter>);
    expect(await screen.findByText(/A payment for the Pro plan was started .* and is not complete; it grants nothing until it is paid/, {}, slow)).toBeTruthy();
    expect(screen.getByRole("button", { name: "Continue to payment" })).toBeTruthy();
  });
});

describe("the administrators' billing log", () => {
  it("shows what each payment event did and resolves a problem only with a reason", async () => {
    const spy = gateway({
      "GET /api/me": () => json({ ...user, isAdmin: true }),
      "GET /api/admin/logs?source=billing&limit=100&attention=true": () => json([
        { id: 7, provider: "paddle", eventId: "evt_late", eventType: "transaction.completed", outcome: "problem", detail: "DUPLICATE: refund this payment", userId: user.id, providerTransactionRef: "txn_1", amountMinor: 500, currency: "USD", receivedAt: "2026-11-30T12:00:00Z", resolvedAt: null },
      ]),
      "POST /api/admin/billing/events/7/resolve": () => json({ id: 7 }),
    });
    render(<MemoryRouter initialEntries={["/admin/logs?source=billing&attention=1"]}><AuthProvider><Routes><Route path="/admin/logs" element={<AdminLogsPage />} /></Routes></AuthProvider></MemoryRouter>);
    expect(await screen.findByText(/DUPLICATE: refund this payment/, {}, slow)).toBeTruthy();
    expect(screen.getByText(/txn_1 · 5.00 USD/)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Mark resolved" }));
    const dialog = screen.getByRole("group", { name: "Mark resolved" });
    const confirm = within(dialog).getByRole("button", { name: "Mark resolved" }) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "refunded in Paddle" } });
    fireEvent.click(confirm);
    await waitFor(() => expect(spy.mock.calls.some(([input, init]) => String(input) === "/api/admin/billing/events/7/resolve" && JSON.parse(String(init?.body)).reason === "refunded in Paddle")).toBe(true), slow);
  });
});
