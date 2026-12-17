import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import type { Deployment } from "./api";
import { DeploymentPage } from "./pages/DeploymentPage";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const USER_ID = "a1b2c3d4-2222-3333-4444-555555555555";
const ID = "a1".repeat(16);
const SECRET = "LEAKED-SECRET-VALUE-123";
const slow = { timeout: 4000 };
const user = { id: USER_ID, email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" };
const dep = (over: Partial<Deployment> = {}): Deployment => ({ deploymentId: ID, name: "my-app", publicUrl: "https://my-app.awid.tech", status: "running", createdAt: "2026-11-20T10:00:00Z", updatedAt: null, ...over });
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
type Handler = (init?: RequestInit) => Response | Promise<Response>;

const envKey = `GET /api/deploy/deployments/${ID}/env`;
const postKey = `POST /api/deploy/deployments/${ID}/env`;
// A hostile or buggy server that sends a secret's value: the page must still never show it.
const initialEnv = () => json({ variables: [{ name: "DATABASE_URL", secret: true, value: SECRET }, { name: "LOG_LEVEL", secret: false, value: "info" }], max: 128 });

function gateway(extra: Record<string, Handler> = {}, deployment: () => Deployment = () => dep()) {
  const routes: Record<string, Handler> = {
    "GET /api/me": () => json(user),
    [`GET /api/deploy/deployments/${ID}`]: () => json(deployment()),
    [`GET /api/deploy/deployments/${ID}/logs?tail=100`]: () => new Response("", { status: 200 }),
    [envKey]: initialEnv,
    [`GET /api/deploy/deployments/${ID}/address`]: () => new Response(null, { status: 404 }),
    [`GET /api/deploy/deployments/${ID}/build-variables`]: () => new Response(null, { status: 404 }),
    [`GET /api/deploy/deployments/${ID}/domains`]: () => new Response(JSON.stringify({ title: "Not Found", status: 404 }), { status: 404, headers: { "Content-Type": "application/json" } }),
    ...extra,
  };
  return vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const key = `${init?.method ?? "GET"} ${String(input)}`;
    const handler = routes[key];
    if (!handler) throw new Error(`unexpected request: ${key}`);
    return handler(init);
  });
}
const posts = (spy: ReturnType<typeof gateway>) => spy.mock.calls.filter(([input, init]) => init?.method === "POST" && String(input).endsWith("/env"));
const sent = (spy: ReturnType<typeof gateway>) => JSON.parse(String(posts(spy)[0][1]?.body));

function renderPage() {
  return render(
    <MemoryRouter initialEntries={[`/dashboard/deploy/${ID}`]}>
      <AuthProvider><Routes><Route path="/dashboard/deploy/:id" element={<DeploymentPage />} /></Routes></AuthProvider>
    </MemoryRouter>,
  );
}
const nameInput = () => screen.getByLabelText(/^Name/) as HTMLInputElement;
const valueInput = () => screen.getByLabelText(/Value|New value/) as HTMLInputElement;

function lineUp(name: string, value: string) {
  fireEvent.change(nameInput(), { target: { value: name } });
  fireEvent.change(valueInput(), { target: { value } });
  fireEvent.click(screen.getByRole("button", { name: /Line up this (variable|change)/ }));
}

async function save() {
  const review = screen.getByRole("region", { name: "Changes to save" });
  fireEvent.click(within(review).getByRole("button", { name: "Save and restart" }));
  fireEvent.click(await within(review).findByRole("button", { name: "Save and restart" }));
}

describe("the Environment card", () => {
  it("shows names, kinds and plain values, and NEVER a secret's value even if the server sent one", async () => {
    gateway();
    renderPage();
    expect(await screen.findByText("DATABASE_URL", {}, slow)).toBeTruthy();
    expect(screen.getByText("info")).toBeTruthy();
    expect(screen.getAllByText(/\(hidden\)/).length).toBe(1);
    expect(document.body.textContent).not.toContain(SECRET);
    expect(screen.getByText(/Secret values are never shown/)).toBeTruthy();
  });

  it("says plainly when the platform has no environment API", async () => {
    gateway({ [envKey]: () => json({ title: "Not Found", status: 404 }, 404) });
    renderPage();
    expect(await screen.findByText(/cannot manage environment variables from the dashboard yet/, {}, slow)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Save and restart" })).toBeNull();
  });

  it("lines changes up, sends NOTHING until saved, then sends one request and says the deployment restarted once", async () => {
    let reads = 0;
    const spy = gateway({
      [envKey]: () => (reads++ === 0 ? initialEnv() : json({ variables: [{ name: "DATABASE_URL", secret: true }, { name: "STRIPE_KEY", secret: true }, { name: "FEATURE_ENABLED", secret: false, value: "yes" }], max: 128 })),
      [postKey]: () => json({ changed: true, added: ["STRIPE_KEY", "FEATURE_ENABLED"], updated: [], removed: ["LOG_LEVEL"], notFound: [], nowPlain: [], nowSecret: [], status: "starting" }),
    });
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);

    lineUp("STRIPE_KEY", "sk_live_abc");
    lineUp("FEATURE_ENABLED", "yes");
    fireEvent.click(screen.getByRole("button", { name: "Remove LOG_LEVEL" }));

    expect(posts(spy)).toHaveLength(0);
    const review = screen.getByRole("region", { name: "Changes to save" });
    expect(within(review).getByText("3 changes lined up")).toBeTruthy();
    expect(within(review).getByText("Add STRIPE_KEY (secret)")).toBeTruthy();
    expect(within(review).getByText("Add FEATURE_ENABLED (plain)")).toBeTruthy();
    expect(within(review).getByText("Remove LOG_LEVEL")).toBeTruthy();
    expect(review.textContent).not.toContain("sk_live_abc");
    expect(review.textContent).toMatch(/restarts "my-app" ONCE/);
    expect(review.textContent).toMatch(/45 seconds/);

    await save();

    expect(await screen.findByText(/saved and the deployment was restarted once/, {}, slow)).toBeTruthy();
    expect(posts(spy)).toHaveLength(1);
    expect(sent(spy)).toEqual({ set: [{ name: "STRIPE_KEY", value: "sk_live_abc", secret: true }, { name: "FEATURE_ENABLED", value: "yes", secret: false }], remove: ["LOG_LEVEL"] });
    expect(screen.queryByRole("region", { name: "Changes to save" })).toBeNull();
    expect(document.body.textContent).not.toContain("sk_live_abc");
  });

  it("masks the value box for a secret and shows it for a plain variable, following the name rule until the user decides", async () => {
    gateway();
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);

    fireEvent.change(nameInput(), { target: { value: "API_TOKEN" } });
    expect(valueInput().type).toBe("password");
    expect(screen.getByText(/the name contains 'TOKEN'/)).toBeTruthy();
    fireEvent.change(nameInput(), { target: { value: "NODE_ENV" } });
    expect(valueInput().type).toBe("text");
    fireEvent.click(screen.getByRole("checkbox", { name: /Secret/ }));
    expect(valueInput().type).toBe("password");
    fireEvent.change(nameInput(), { target: { value: "ANOTHER_PLAIN_ENV" } });
    expect(valueInput().type).toBe("password");
  });

  it("will not make a secret visible without its value", async () => {
    const spy = gateway();
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);

    fireEvent.click(screen.getByRole("button", { name: "Change DATABASE_URL" }));
    fireEvent.click(screen.getByRole("checkbox", { name: /Secret/ }));
    fireEvent.click(screen.getByRole("button", { name: /Line up this change/ }));

    expect(await screen.findByText(/enter its value again/)).toBeTruthy();
    expect(screen.queryByRole("region", { name: "Changes to save" })).toBeNull();
    expect(posts(spy)).toHaveLength(0);
  });

  it("pastes several, naming broken lines without repeating them", async () => {
    gateway();
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);

    fireEvent.click(screen.getByRole("button", { name: "Import from .env…" }));
    fireEvent.change(screen.getByLabelText(/Paste KEY=VALUE lines/), { target: { value: "A_KEY=1\nbroken line with PRIVATE-TEXT\nNODE_ENV=production" } });
    fireEvent.click(screen.getByRole("button", { name: "Line these up" }));

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toMatch(/Line 2/);
    expect(alert.textContent).not.toContain("PRIVATE-TEXT");
  });

  it("warns that build-time names do not change what the browser receives", async () => {
    gateway();
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);

    lineUp("NEXT_PUBLIC_API_URL", "https://x.example");

    expect(screen.getByText(/compiled into your browser code when the image is BUILT/)).toBeTruthy();
  });

  it("undoes a lined-up change and discards them all", async () => {
    gateway();
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);

    fireEvent.click(screen.getByRole("button", { name: "Remove LOG_LEVEL" }));
    expect(screen.getByText("will be removed")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Undo" }));
    expect(screen.queryByText("will be removed")).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Remove LOG_LEVEL" }));
    fireEvent.click(screen.getByRole("button", { name: "Discard changes" }));
    expect(screen.queryByRole("region", { name: "Changes to save" })).toBeNull();
  });

  it("shows the platform's refusal, reads the environment again after a conflict and keeps what was lined up", async () => {
    let reads = 0;
    const spy = gateway({
      [envKey]: () => { reads++; return initialEnv(); },
      [postKey]: () => json({ title: "Environment changed", detail: "The environment changed while you were editing it. Read it again and repeat your change.", status: 409 }, 409),
    });
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);
    lineUp("NEW_ONE_KEY", "v");

    await save();

    expect(await screen.findByText(/repeat your change/, {}, slow)).toBeTruthy();
    await waitFor(() => expect(reads).toBeGreaterThan(1));
    expect(screen.getByRole("region", { name: "Changes to save" })).toBeTruthy();
    expect(posts(spy)).toHaveLength(1);
  });

  it("does not claim success or failure when the answer is lost, and does not send it again", async () => {
    const spy = gateway({ [postKey]: () => new Response("", { status: 504 }) });
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);
    lineUp("NEW_ONE_KEY", "v");

    await save();

    expect(await screen.findByText(/did not confirm it/, {}, slow)).toBeTruthy();
    expect(posts(spy)).toHaveLength(1);
    expect(screen.queryByText(/was saved and the deployment was restarted/)).toBeNull();
  });

  it("cannot be edited while an update is running, or by an unverified user", async () => {
    gateway({}, () => dep({ status: "updating" }));
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);
    expect((screen.getByRole("button", { name: "Change DATABASE_URL" }) as HTMLButtonElement).disabled).toBe(true);
    expect(nameInput().disabled).toBe(true);
    cleanup();

    gateway({ "GET /api/me": () => json({ ...user, emailVerifiedAt: null }) });
    renderPage();
    await screen.findByText("DATABASE_URL", {}, slow);
    expect((screen.getByRole("button", { name: "Remove LOG_LEVEL" }) as HTMLButtonElement).disabled).toBe(true);
  });
});
