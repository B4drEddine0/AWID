import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import { AdminUserPage, AdminUsersPage } from "./admin/AdminPages";
import type { AdminSubscriptionSummary, AdminSubscriptionView } from "./api";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const slow = { timeout: 4000 };
const id = "a1b2c3d4-2222-3333-4444-555555555555";
const email = "customer@example.test";
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

const view = (o: Partial<AdminSubscriptionView>): AdminSubscriptionView =>
  ({ id: "s1", plan: "pro", state: "active", managedBy: "manual", startsAt: "2026-12-01T00:00:00Z", endsAt: null, endedAt: null, scheduledPlan: null, legacy: false, ...o });
const summary = (manual: AdminSubscriptionView | null, provider: AdminSubscriptionView | null, current = manual ?? provider): AdminSubscriptionSummary =>
  ({ state: current?.state ?? "none", plan: current?.plan ?? null, managedBy: current?.managedBy ?? null, current, manual, provider });
const none = summary(null, null);
const paddle = (o: Partial<AdminSubscriptionView> = {}) => view({ id: "s2", managedBy: "paddle", endsAt: "2027-01-01T00:00:00Z", ...o });

/** A Gateway holding one account; the two actions change what the next read answers, as the real one does. */
function gateway(initial: AdminSubscriptionSummary, refuse?: string) {
  const state = { sub: initial };
  const posts: { url: string; body: any }[] = [];
  vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const url = String(input);
    if (init?.method === "POST") {
      const body = JSON.parse(String(init.body));
      posts.push({ url, body });
      if (refuse) return json({ title: refuse }, 409);
      state.sub = url.endsWith("/activate") ? summary(view({ plan: body.plan }), state.sub.provider) : summary(null, state.sub.provider, state.sub.provider ?? view({ state: "canceled", endedAt: "2026-12-15T10:00:00Z" }));
      return json({ subscription: state.sub, capacityWarning: null, stoppedDeployments: [] });
    }
    const user = { id, email, displayName: null, createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z", status: "active", isAdmin: false };
    if (url.startsWith("/api/admin/users?")) return json({ total: 1, items: [{ ...user, access: state.sub.state === "active" ? "subscription" : "none", plan: state.sub.plan, subscription: state.sub, deployments: null }] });
    if (url === `/api/admin/users/${id}`) return json({
      user, entitlement: { access: "none", plan: null, limits: null }, subscription: state.sub, subscriptions: [], beta: [], sessions: { active: 0, lastSeenAt: null }, tokens: { active: 0 },
      usage30d: null, deployments: null, deploymentsProblem: null, activity: [], adminActions: [],
    });
    if (url === "/api/me") return json({ ...user, isAdmin: true });
    throw new Error(`unexpected request: ${url}`);
  });
  return { posts };
}
const list = () => render(<MemoryRouter><AuthProvider><AdminUsersPage /></AuthProvider></MemoryRouter>);
const page = () => render(<MemoryRouter initialEntries={[`/admin/users/${id}`]}><AuthProvider><Routes><Route path="/admin/users/:id" element={<AdminUserPage />} /></Routes></AuthProvider></MemoryRouter>);

describe("subscription controls in the administration area", () => {
  it("activates the chosen plan from the user list, with a reason, and shows it", async () => {
    const { posts } = gateway(none);
    list();
    expect(await screen.findByText("no subscription", {}, slow)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: `Activate subscription for ${email}` }));
    const dialog = screen.getByRole("group", { name: `Activate subscription: ${email}` });
    const plan = within(dialog).getByLabelText("Plan") as HTMLSelectElement;
    expect(Array.from(plan.options).map((o) => o.textContent)).toEqual(["Starter", "Pro", "Business"]);
    fireEvent.change(plan, { target: { value: "business" } });
    const confirm = within(dialog).getByRole("button", { name: "Activate Business" }) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);   // no reason yet
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "partner" } });
    fireEvent.click(confirm);
    expect(await screen.findByText(`Business is active for ${email}.`, {}, slow)).toBeTruthy();
    expect(posts).toEqual([{ url: `/api/admin/users/${id}/subscription/activate`, body: { plan: "business", months: 0, reason: "partner" } }]);
    expect(await screen.findByText("Manual", {}, slow)).toBeTruthy();
    expect(screen.getByRole("button", { name: `Deactivate subscription for ${email}` })).toBeTruthy();
  });

  it("deactivates only after a confirmation, and cancelling sends nothing", async () => {
    const { posts } = gateway(summary(view({}), null));
    page();
    fireEvent.click(await screen.findByRole("button", { name: `Deactivate subscription for ${email}` }, slow));
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(posts).toEqual([]);
    fireEvent.click(screen.getByRole("button", { name: `Deactivate subscription for ${email}` }));
    const dialog = screen.getByRole("group", { name: `Deactivate subscription: ${email}` });
    fireEvent.change(within(dialog).getByLabelText(/Reason/), { target: { value: "ended" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Deactivate Pro" }));
    await waitFor(() => expect(posts).toEqual([{ url: `/api/admin/users/${id}/subscription/deactivate`, body: { confirm: true, reason: "ended", stopDeployments: false } }]));
    expect(await screen.findByText("canceled", {}, slow)).toBeTruthy();
  });

  it("marks a Paddle subscription as such and offers no way to end it", async () => {
    gateway(summary(null, paddle()));
    page();
    expect(await screen.findByText(/managed by Paddle\. Cancel or refund it in the Paddle dashboard/, {}, slow)).toBeTruthy();
    expect(screen.queryByRole("button", { name: /Deactivate subscription/ })).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: `Activate subscription for ${email}` }));
    expect(Array.from((screen.getByLabelText("Plan") as HTMLSelectElement).options).map((o) => o.value)).toEqual(["business"]);   // only what is above the paid plan
    expect(screen.getByText(/The Paddle subscription \(Pro\) is not changed/)).toBeTruthy();
  });

  it.each([["past_due", "past due"], ["expired", "expired"], ["canceled", "canceled"]] as const)("shows a %s subscription in words and lets a manual one cover it", async (state, words) => {
    const ended = state === "past_due" ? null : "2026-12-10T00:00:00Z";
    const p = paddle({ state, endedAt: ended });
    gateway(summary(null, ended ? null : p, p));
    list();
    expect(await screen.findByText(words, {}, slow)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: `Activate subscription for ${email}` }));
    expect((within(screen.getByRole("group")).getByLabelText("Plan") as HTMLSelectElement).options).toHaveLength(3);
  });

  it("keeps the form open and says why when the server refuses", async () => {
    gateway(none, "The account already has the Pro plan through paddle. Nothing was changed.");
    list();
    fireEvent.click(await screen.findByRole("button", { name: `Activate subscription for ${email}` }, slow));
    fireEvent.change(screen.getByLabelText(/Reason/), { target: { value: "x" } });
    fireEvent.click(screen.getByRole("button", { name: "Activate Starter" }));
    expect((await screen.findByRole("alert", {}, slow)).textContent).toMatch(/Nothing was changed/);
  });
});
