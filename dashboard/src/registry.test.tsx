import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import { api, ApiError, type DeployStatus, type RegistryStatus } from "./api";
import { DeployPage } from "./pages/DeployPage";
import { RegistryCard } from "./components/RegistryCard";
import { Breakable } from "./components/ui";
import { activeCredentialOf, credentialPollMs, credentialSummary } from "./registry";
import { expandImageRef, registryOf, shortImageRef } from "./deploy";
import { formatRemaining } from "./format";
import contract from "./registry-contract.json";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.useRealTimers();
});

const slow = { timeout: 4000 };
const USER_ID = "a1b2c3d4-2222-3333-4444-555555555555";

// The bodies the real Gateway sends: registry-contract.json is checked against the real endpoint by Awid.Tests/Gateway/RegistryApiContractTests.cs.
const idle = contract.idle as unknown as RegistryStatus;
const active = contract.active as unknown as RegistryStatus;
const pending = contract.pending as unknown as RegistryStatus;
const paused = contract.paused as unknown as RegistryStatus;

const user = { id: USER_ID, email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" };
const plan: DeployStatus = { betaAccess: true, maxDeployments: 2, maxActiveDeployments: 2, maxSavedProjects: 2, maxMemoryMb: 256, maxCpuCores: 0.5, maxDiskMb: 512, access: "beta" };
const noAccess: DeployStatus = { betaAccess: false, maxDeployments: 0, maxActiveDeployments: 0, maxSavedProjects: 0, maxMemoryMb: 0, maxCpuCores: 0, maxDiskMb: 0, access: "none" };

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
type Handler = (init?: RequestInit) => Response | Promise<Response>;

/** Fakes the gateway: every request must be one the test expects. The registry route is the one under test; the rest is the Deploy page's own. */
function gateway(registry: Handler, over: Record<string, Handler> = {}) {
  const routes: Record<string, Handler> = {
    "GET /api/me": () => json(user),
    "GET /api/me/deploy": () => json(plan),
    "GET /api/deploy/deployments": () => json([]),
    "GET /api/registry": registry,
    ...over,
  };
  return vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const key = `${init?.method ?? "GET"} ${String(input)}`;
    const handler = routes[key];
    if (!handler) throw new Error(`unexpected request: ${key}`);
    return handler(init);
  });
}

const registryCalls = (spy: ReturnType<typeof gateway>) => spy.mock.calls.filter(([input]) => String(input).startsWith("/api/registry"));

function renderDeploy() {
  return render(
    <MemoryRouter initialEntries={["/dashboard/deploy"]}>
      <AuthProvider>
        <Routes>
          <Route path="/dashboard/deploy" element={<DeployPage />} />
        </Routes>
      </AuthProvider>
    </MemoryRouter>,
  );
}

const card = async () => (await screen.findByRole("heading", { name: "Push your image" }, slow)).closest("section") as HTMLElement;

// ---- the API client --------------------------------------------------------------------------------------------------------------------

describe("registry api", () => {
  it("reads the account's registry status from the same-origin API", async () => {
    const spy = gateway(() => json(idle));

    expect(await api.registry()).toEqual(idle);

    const [, init] = spy.mock.calls.find(([input]) => String(input) === "/api/registry")!;
    expect(init?.credentials).toBe("same-origin");
    expect(init?.method).toBe("GET");
  });

  it("treats a 404 as 'the platform has no registry credential service', not as an error", async () => {
    gateway(() => new Response(null, { status: 404 }));

    expect(await api.registry()).toBeNull();
  });

  it("passes every other failure on", async () => {
    gateway(() => json({ title: "boom" }, 500));

    await expect(api.registry()).rejects.toMatchObject({ status: 500 });
    await expect(api.registry()).rejects.toBeInstanceOf(ApiError);
  });

  it("has no way to issue, revoke or otherwise change a credential: the read is the only registry function there is", () => {
    const names = Object.keys(api).filter((name) => /registry|credential/i.test(name));   // (revokeToken is the unrelated access-token API)

    expect(names).toEqual(["registry"]);
  });
});

// ---- the pure helpers ------------------------------------------------------------------------------------------------------------------

describe("registry helpers", () => {
  const now = new Date("2026-11-22T12:10:00Z");

  it("describes the three states of a push credential, always in words", () => {
    expect(credentialSummary(idle, now)).toMatchObject({ tone: "neutral", label: "None active" });
    expect(credentialSummary(active, now)).toEqual({ tone: "online", label: "Active", detail: "Expires in 20 min." });
    expect(credentialSummary(pending, now)).toMatchObject({ tone: "warning", label: "Being created" });
  });

  it("does not call a credential past its expiry active, whatever the janitor has not yet cleaned up", () => {
    const later = new Date("2026-11-22T12:31:00Z");

    expect(activeCredentialOf(active, now)).not.toBeNull();
    expect(activeCredentialOf(active, later)).toBeNull();
    expect(credentialSummary(active, later).label).toBe("None active");
    expect(activeCredentialOf(pending, later)).not.toBeNull();   // a pending credential has no expiry yet
  });

  it("says how long is left in the unit a person thinks in", () => {
    const at = (seconds: number) => new Date(new Date("2026-11-22T12:00:00Z").getTime() + seconds * 1000).toISOString();
    const base = new Date("2026-11-22T12:00:00Z");

    expect(formatRemaining(at(-1), base)).toBe("expired");
    expect(formatRemaining(at(0), base)).toBe("expired");
    expect(formatRemaining(at(30), base)).toBe("less than a minute");
    expect(formatRemaining(at(60), base)).toBe("1 min");
    expect(formatRemaining(at(29 * 60), base)).toBe("29 min");
    expect(formatRemaining(at(89 * 60), base)).toBe("89 min");
    expect(formatRemaining(at(2 * 3600), base)).toBe("2 h");
    expect(formatRemaining(null, base)).toBe("unknown");
  });

  it("shows an image without the registry host and namespace, and completes a short one with them", () => {
    const digest = "sha256:" + "a".repeat(64);
    const full = `awiddeploy.azurecr.io/${USER_ID}/my-app@${digest}`;
    expect(shortImageRef(full, USER_ID)).toBe(`my-app@${digest}`);
    expect(shortImageRef(`other.azurecr.io/someone-else/my-app@${digest}`, USER_ID)).toBe(`other.azurecr.io/someone-else/my-app@${digest}`);   // not ours: shown as it is
    expect(expandImageRef(` my-app@${digest} `, idle.registry, USER_ID)).toBe(full);
    expect(expandImageRef(full, idle.registry, USER_ID)).toBe(full);                     // a full reference is kept
    expect(expandImageRef(`my-app@${digest}`, null, USER_ID)).toBe(`my-app@${digest}`);   // no registry known: unchanged (the form then says so)
    expect(registryOf(full)).toBe("awiddeploy.azurecr.io");
    expect(registryOf(`my-app@${digest}`)).toBeNull();
  });
});

describe("breakable values", () => {
  it("adds break opportunities after dots, hyphens and single slashes and leaves the text exactly as it was", () => {
    const { container } = render(<Breakable text="awiddeploy.azurecr.io/a1b2-c3/<name>" />);

    expect(container.textContent).toBe("awiddeploy.azurecr.io/a1b2-c3/<name>");
    expect(container.querySelectorAll("wbr").length).toBeGreaterThanOrEqual(5);
    expect(container.querySelector("code")?.className).toBe("breakable");
  });

  it("never splits a double slash", () => {
    const { container } = render(<Breakable text="https://host.example" />);

    expect(container.querySelector("code")?.firstElementChild?.textContent).toBe("https://");
  });
});

// ---- the card --------------------------------------------------------------------------------------------------------------------------

describe("registry card", () => {
  beforeEach(() => {
    Object.defineProperty(navigator, "clipboard", { value: { writeText: vi.fn().mockResolvedValue(undefined) }, configurable: true });
  });

  it("shows the push command and the credential state, and never the registry host or the user's namespace", async () => {
    gateway(() => json(idle));
    renderDeploy();

    const c = within(await card());

    // The registry host and the namespace are platform details that 'awid deploy push' fills in itself: nothing to configure, so nothing is shown.
    const text = (await card()).textContent ?? "";
    expect(text).not.toContain("awiddeploy.azurecr.io");
    expect(text).not.toContain(USER_ID);
    expect(text).toMatch(/There is nothing to configure/);
    expect(c.getAllByText("awid deploy push").length).toBeGreaterThan(0);   // the command, and again in the sentence that says what it prints
    expect(c.getByText("None active")).toBeTruthy();
    expect(c.getByText(/0 of 6 credential requests used in the last hour/)).toBeTruthy();
    expect(c.getByText(/about 30 minutes/)).toBeTruthy();
    expect(c.queryByText("awid deploy registry revoke")).toBeNull();   // nothing to revoke
  });

  it("sits between the deployments and the create form, in the page's own card style", async () => {
    gateway(() => json(idle));
    renderDeploy();

    const headings = (await screen.findAllByRole("heading", { level: 2 }, slow)).map((h) => h.textContent);

    await card();
    expect(headings.indexOf("Push your image")).toBeGreaterThan(headings.findIndex((h) => h?.startsWith("Your deployments")));
    expect(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent).indexOf("Push your image"))
      .toBeLessThan(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent).indexOf("Create a deployment"));
    expect((await card()).className).toBe("card");
  });

  it("shows an active credential with its expiry and how to remove it from the terminal, and never a password", async () => {
    gateway(() => json({ ...active, activeCredential: { ...active.activeCredential!, expiresAt: new Date(Date.now() + 12 * 60_000).toISOString() } }));
    renderDeploy();

    const c = within(await card());

    expect(c.getByText("Active")).toBeTruthy();
    expect(c.getByText(/Expires in 12 min/)).toBeTruthy();
    expect(c.getByText("awid deploy registry revoke")).toBeTruthy();
    expect(c.getByText(/Only one push credential can exist at a time/)).toBeTruthy();
    expect(document.body.textContent).not.toMatch(/password|secret/i);
  });

  it("says a credential is being created while a push is still requesting it, without offering to revoke anything", async () => {
    gateway(() => json(pending));
    renderDeploy();

    const c = within(await card());

    expect(c.getByText("Being created")).toBeTruthy();
    expect(c.queryByText("awid deploy registry revoke")).toBeNull();
  });

  it("describes an expired credential as none active", async () => {
    gateway(() => json({ ...active, activeCredential: { ...active.activeCredential!, expiresAt: new Date(Date.now() - 60_000).toISOString() } }));
    renderDeploy();

    const c = within(await card());

    expect(c.getByText("None active")).toBeTruthy();
    expect(c.queryByText("awid deploy registry revoke")).toBeNull();
  });

  it("warns when the operator has paused pushing and says running deployments are unaffected", async () => {
    gateway(() => json(paused));
    renderDeploy();

    const c = within(await card());

    const warning = c.getByRole("status");
    expect(warning.textContent).toMatch(/Pushing is paused/);
    expect(warning.textContent).toMatch(/running\s+deployments are not affected/);
  });

  it("is absent, and says nothing about it, when the platform has no registry credential service", async () => {
    const spy = gateway(() => new Response(null, { status: 404 }));
    renderDeploy();

    await screen.findByText("Create a deployment", {}, slow);

    expect(screen.queryByRole("heading", { name: "Push your image" })).toBeNull();
    expect(registryCalls(spy)).toHaveLength(1);
  });

  it("is absent for an account without Deploy access, which sees the empty state instead", async () => {
    gateway(() => json({ ...idle, access: "none" }), { "GET /api/me/deploy": () => json(noAccess) });
    renderDeploy();

    expect(await screen.findByText("AWID Deploy needs a paid plan", {}, slow)).toBeTruthy();

    expect(screen.queryByRole("heading", { name: "Push your image" })).toBeNull();
  });

  it("does not let a failing registry take the deployments or the create form with it, and recovers on retry", async () => {
    let healthy = false;
    gateway(() => (healthy ? json(idle) : json({ title: "registry down" }, 500)));
    renderDeploy();

    expect(await screen.findByText("Create a deployment", {}, slow)).toBeTruthy();   // the rest of the page is intact
    expect(await screen.findByText("Your deployments (0 of 2 kept)", {}, slow)).toBeTruthy();
    const c = within(await card());
    expect(c.getByRole("alert").textContent).toMatch(/registry down/);   // the server's own explanation, shown in the card only

    healthy = true;
    fireEvent.click(c.getByRole("button", { name: "Retry" }));

    expect(await screen.findByText("None active", {}, slow)).toBeTruthy();
    expect(screen.queryByText(/Could not load your registry details/)).toBeNull();
  });

  it("keeps the card and says it may be out of date when a refresh fails after it has loaded", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    let fail = false;
    gateway(() => (fail ? json({ title: "blip" }, 503) : json({ ...active, activeCredential: { ...active.activeCredential!, expiresAt: new Date(Date.now() + 25 * 60_000).toISOString() } })));
    renderDeploy();
    await card();

    fail = true;
    await act(async () => { await vi.advanceTimersByTimeAsync(credentialPollMs + 100); });

    expect(await screen.findByText(/Could not refresh/, {}, slow)).toBeTruthy();
    expect(screen.getByText("Active")).toBeTruthy();   // what was known stays on screen
  });

  it("re-reads the status every 30 seconds while a credential exists, so a revoke or an expiry from the terminal shows up", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    let revoked = false;
    const spy = gateway(() => json(revoked ? idle : { ...active, activeCredential: { ...active.activeCredential!, expiresAt: new Date(Date.now() + 25 * 60_000).toISOString() } }));
    renderDeploy();
    await card();
    expect(registryCalls(spy)).toHaveLength(1);

    revoked = true;                                                                // the user ran `awid deploy registry revoke`
    await act(async () => { await vi.advanceTimersByTimeAsync(credentialPollMs + 100); });

    expect(await screen.findByText("None active", {}, slow)).toBeTruthy();
    expect(registryCalls(spy)).toHaveLength(2);
    await act(async () => { await vi.advanceTimersByTimeAsync(5 * credentialPollMs); });
    expect(registryCalls(spy)).toHaveLength(2);                                    // nothing to watch any more: it stopped polling
  });

  it("does not poll at all when there is no credential", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const spy = gateway(() => json(idle));
    renderDeploy();
    await card();

    await act(async () => { await vi.advanceTimersByTimeAsync(10 * credentialPollMs); });

    expect(registryCalls(spy)).toHaveLength(1);
  });
});

// ---- read-only, by test ----------------------------------------------------------------------------------------------------------------

describe("the card never changes anything", () => {
  beforeEach(() => {
    Object.defineProperty(navigator, "clipboard", { value: { writeText: vi.fn().mockResolvedValue(undefined) }, configurable: true });
  });

  it.each([["idle", idle], ["active", active], ["pending", pending], ["paused", paused]] as const)(
    "in the %s state it makes no request except one GET, has no control that issues or revokes, and pressing everything it has changes nothing",
    async (_name, status) => {
      const spy = gateway(() => json({ ...status, activeCredential: status.activeCredential && status.activeCredential.expiresAt ? { ...status.activeCredential, expiresAt: new Date(Date.now() + 20 * 60_000).toISOString() } : status.activeCredential }));
      renderDeploy();
      const c = within(await card());

      // Every button is a copy button ("Copy command: awid deploy registry revoke" copies the text of a command; it does not run it): nothing issues, revokes or changes anything.
      const buttons = c.queryAllByRole("button");
      expect(buttons.length).toBeGreaterThan(0);
      expect(buttons.filter((b) => !/^Copy/.test(b.getAttribute("aria-label") ?? b.textContent ?? ""))).toEqual([]);
      for (const button of buttons) {
        fireEvent.click(button);
        await waitFor(() => expect(button.isConnected).toBe(true));
      }

      // The only registry request there ever was is the status read, and nothing the page did was a mutation of any kind.
      expect(registryCalls(spy).map(([input, init]) => `${init?.method ?? "GET"} ${String(input)}`)).toEqual(["GET /api/registry"]);
      expect(spy.mock.calls.filter(([, init]) => init?.method && init.method !== "GET")).toEqual([]);
      expect(document.body.textContent).not.toMatch(/password|secret/i);
    },
  );

  it("copies the command, never a host name, a namespace or anything secret (the page never receives a secret)", async () => {
    gateway(() => json(active));
    renderDeploy();
    await card();
    const copied: string[] = [];
    (navigator.clipboard.writeText as ReturnType<typeof vi.fn>).mockImplementation(async (text: string) => { copied.push(text); });

    for (const button of within(await card()).getAllByRole("button")) fireEvent.click(button);

    await waitFor(() => expect(copied.length).toBeGreaterThan(0));
    expect(copied).toContain("awid deploy push");
    expect(copied.join(" ")).not.toMatch(/azurecr|a1b2/);
    expect(copied).not.toContain(USER_ID);
    expect(copied.join(" ")).not.toMatch(/password|secret/i);
  });

  it("renders from a status that carries a password field it should never have: the field is not shown", () => {
    const hostile = { ...idle, password: "super-secret-registry-password" } as unknown as RegistryStatus;

    render(<RegistryCard status={hostile} />);

    expect(document.body.textContent).not.toContain("super-secret-registry-password");
  });
});
