import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import type { BuildVariablesInfo, Deployment } from "./api";
import { DeploymentPage } from "./pages/DeploymentPage";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const ID = "a1".repeat(16);
const SECRET = "LEAKED-SECRET-VALUE-123";
const slow = { timeout: 4000 };
const at = "2026-12-01T10:00:00Z";
const user = { id: "a1b2c3d4-2222-3333-4444-555555555555", email: "dev@example.test", displayName: "Dev", createdAt: at, emailVerifiedAt: at };
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const dep = (over: Partial<Deployment> = {}): Deployment => ({
  deploymentId: ID, name: "my-app", publicUrl: "https://my-app.awid.tech", status: "running", createdAt: at, updatedAt: null,
  imageRef: `registry.example.com/u/my-app@sha256:${"a".repeat(64)}`, port: 8080, memoryMb: 256, cpuCores: 0.25, diskMb: 512, healthCheckPath: "/health", envVarNames: ["RUNTIME_ONLY"], ...over,
});
const info = (over: Partial<BuildVariablesInfo> = {}): BuildVariablesInfo => ({
  variables: [{ name: "VITE_TITLE", secret: false, value: "Hello", used: true, overridesPush: false }, { name: "NPM_TOKEN", secret: true, value: SECRET, used: false, overridesPush: true }],
  max: 128, automatic: { state: "ready", message: null }, pending: false, source: { savedAt: at, sizeBytes: 2 * 1024 * 1024 }, builds: [], ...over,
});
type Handler = (init?: RequestInit) => Response | Promise<Response>;
const key = `GET /api/deploy/deployments/${ID}/build-variables`;

function open(extra: Record<string, Handler> = {}, deployment = dep()) {
  const routes: Record<string, Handler> = {
    "GET /api/me": () => json(user),
    [`GET /api/deploy/deployments/${ID}`]: () => json(deployment),
    [`GET /api/deploy/deployments/${ID}/logs?tail=100`]: () => new Response("", { status: 200 }),
    [`GET /api/deploy/deployments/${ID}/env`]: () => json({ variables: [{ name: "RUNTIME_ONLY", secret: true }], max: 128 }),
    [key]: () => json(info()),
    ...extra,
  };
  const spy = vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => routes[`${init?.method ?? "GET"} ${String(input)}`]?.(init) ?? new Response(null, { status: 404 }));
  render(
    <MemoryRouter initialEntries={[`/dashboard/deploy/${ID}`]}>
      <AuthProvider><Routes><Route path="/dashboard/deploy/:id" element={<DeploymentPage />} /></Routes></AuthProvider>
    </MemoryRouter>,
  );
  return spy;
}
const sentTo = (spy: ReturnType<typeof open>, method: string, path: string) => spy.mock.calls.filter(([input, init]) => (init?.method ?? "GET") === method && String(input).endsWith(path));

const card = async (title = "Build variables") => within((await screen.findByRole("heading", { name: title }, slow)).closest("section")!);
async function lineUp(name: string, value: string) {
  const form = within(await screen.findByRole("form", { name: "Add or change a build variable" }, slow));
  fireEvent.change(form.getByLabelText(/^Name/), { target: { value: name } });
  fireEvent.change(form.getByLabelText(/^(Value|New value)/), { target: { value } });
  fireEvent.click(form.getByRole("button", { name: /Line up this/ }));
}

describe("the Build variables card", () => {
  it("is explained apart from the runtime variables, in the agreed words", async () => {
    open();

    expect(await (await card()).findByText(/Used when your application is built\. Changes require a new image build and deployment\./)).toBeTruthy();
    expect(await (await card("Runtime variables")).findByText(/Used when your application starts\. Changes restart the running container and do not require rebuilding the image\./)).toBeTruthy();
    expect((await card("Runtime variables")).queryByText("VITE_TITLE")).toBeNull();
  });

  it("shows plain values, never a secret one, and says what the Dockerfile and the push do with each", async () => {
    open();

    const build = await card();
    expect(await build.findByText("Hello")).toBeTruthy();
    expect(document.body.innerHTML).not.toContain(SECRET);
    expect(build.getByText(/Public: compiled into the code your visitors download/)).toBeTruthy();
    expect(build.getByText(/no step mounts the secret NPM_TOKEN.*Replaces the value from awid\.toml/)).toBeTruthy();
  });

  it("saves a change as a build, never as a restart, and shows the build", async () => {
    let saved = false;
    const spy = open({
      [key]: () => json(info(saved ? { builds: [{ id: "b1", status: "building", error: null, createdAt: at, startedAt: at, finishedAt: null }] } : {})),
      [`POST /api/deploy/deployments/${ID}/build-variables`]: () => { saved = true; return json({ changed: true, buildId: "b1", message: "Saved. A new image is being built with these variables." }); },
      [`GET /api/deploy/deployments/${ID}/builds/b1`]: () => json({ build: {}, log: "Step one" }),
    });
    await lineUp("VITE_TITLE", "Bye");
    const review = within(screen.getByRole("region", { name: "Build changes to save" }));
    fireEvent.click(review.getByRole("button", { name: "Save, build and deploy" }));
    fireEvent.click(review.getByRole("button", { name: "Save, build and deploy" }));

    expect(await screen.findByText(/A new image is being built with these variables/)).toBeTruthy();
    expect(JSON.parse(String(sentTo(spy, "POST", "/build-variables")[0][1]?.body))).toEqual({ set: [{ name: "VITE_TITLE", value: "Bye" }] });
    expect(sentTo(spy, "POST", "/restart")).toEqual([]);
    expect(sentTo(spy, "POST", "/env")).toEqual([]);
    expect(await screen.findByText("Building the image")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Show build log" }));
    expect((await screen.findByRole("log", { name: "Build log" })).textContent).toBe("Step one");
  });

  it("without the source, saves for the next push and says which command builds it", async () => {
    open({
      [key]: () => json(info({ automatic: { state: "no_source", message: "AWID does not have your source." }, source: null, pending: true })),
      [`POST /api/deploy/deployments/${ID}/build-variables`]: () => json({ changed: true, buildId: null, message: "Saved. AWID does not have your source." }),
    });
    await lineUp("API_URL", "https://x.example");

    expect(screen.getByText(/The running image does not have your latest build variables yet/)).toBeTruthy();
    expect(await (await card()).findByText(/awid deploy push --save-source/)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    expect(await screen.findByText("Saved. AWID does not have your source.")).toBeTruthy();
  });

  it("shows why a build failed, and that the previous version still runs", async () => {
    open({ [key]: () => json(info({ builds: [{ id: "b1", status: "failed", error: "npm run build exited with 1.", createdAt: at, startedAt: at, finishedAt: at }] })) });

    expect(await screen.findByText(/npm run build exited with 1\..*The version that was running before still runs/, {}, slow)).toBeTruthy();
  });

  it("shows the server's reason when a variable is refused, and keeps what was lined up", async () => {
    open({ [`POST /api/deploy/deployments/${ID}/build-variables`]: () => json({ title: "Invalid build variables", status: 400, errors: { request: ["'DB_PASSWORD' looks like a credential."] } }, 400) });
    await lineUp("DB_PASSWORD", SECRET);
    for (let i = 0; i < 2; i++) fireEvent.click(screen.getByRole("button", { name: "Save, build and deploy" }));

    expect(await screen.findByText("'DB_PASSWORD' looks like a credential.")).toBeTruthy();
    expect(screen.getByRole("region", { name: "Build changes to save" })).toBeTruthy();
    expect(document.body.textContent).not.toContain(SECRET);
  });

  it("says so on a platform that keeps no build variables, and is absent for a deployment it cannot describe", async () => {
    open({ [key]: () => new Response(null, { status: 404 }) });
    expect(await (await card()).findByText(/cannot manage build variables from the dashboard yet/)).toBeTruthy();
    cleanup();

    open({}, dep({ imageRef: null }));
    await card("Runtime variables");
    expect(screen.queryByRole("heading", { name: "Build variables" })).toBeNull();
  });
});

describe("the Public address card", () => {
  const addressKey = `GET /api/deploy/deployments/${ID}/address`;
  const address = (subdomain: string, previousUrl: string | null = null) => ({ subdomain, publicUrl: `https://${subdomain}.awid.tech`, domain: "awid.tech", previousUrl, previousUntil: previousUrl ? "2099-01-01T00:00:00Z" : null });
  const check = (name: string, available: boolean, reason: string | null = null): Record<string, Handler> => ({ [`GET /api/deploy/subdomains/${name}?deployment=${ID}`]: () => json({ subdomain: name, available, reason }) });
  async function type(name: string) {
    fireEvent.click(await screen.findByRole("button", { name: "Change subdomain…" }, slow));
    fireEvent.change(screen.getByLabelText(/^New subdomain/), { target: { value: name } });
  }

  it("can confirm only a name the platform said is free, then shows the new address everywhere", async () => {
    let now = "my-app";
    const spy = open({
      [`GET /api/deploy/deployments/${ID}`]: () => json(dep({ publicUrl: `https://${now}.awid.tech` })),
      [addressKey]: () => json(now === "my-app" ? address(now) : address(now, "https://my-app.awid.tech")),
      ...check("shop", true),
      [`PUT /api/deploy/deployments/${ID}/address`]: () => { now = "shop"; return json(address("shop", "https://my-app.awid.tech")); },
    });
    await type("https://Shop.awid.tech/");
    expect((screen.getByRole("button", { name: "Change subdomain" }) as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(await screen.findByRole("button", { name: "Move to shop.awid.tech" }, slow));

    expect(await screen.findByText(/Your app is now at https:\/\/shop\.awid\.tech/)).toBeTruthy();
    expect(JSON.parse(String(sentTo(spy, "PUT", "/address")[0][1]?.body))).toEqual({ subdomain: "shop" });
    await waitFor(() => expect(screen.getAllByRole("link", { name: "https://shop.awid.tech" }).length).toBe(2));
    expect(screen.queryByRole("link", { name: "https://my-app.awid.tech" })).toBeNull();
    expect(screen.getByText(/keeps working until/)).toBeTruthy();
  });

  it("refuses a name in use, and a name that cannot be one without asking", async () => {
    const spy = open({ [addressKey]: () => json(address("my-app")), ...check("taken", false, "taken.awid.tech is already in use.") });
    await type("taken");

    expect(await screen.findByText("taken.awid.tech is already in use.", {}, slow)).toBeTruthy();
    expect((screen.getByRole("button", { name: "Change subdomain" }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText(/^New subdomain/), { target: { value: "-no" } });
    expect(await screen.findByText(/Use 3-63 characters/)).toBeTruthy();
    expect(spy.mock.calls.filter(([input]) => String(input).includes("/subdomains/")).length).toBe(1);
  });

  it("shows why a change was refused: someone else took the name in between", async () => {
    open({
      [addressKey]: () => json(address("my-app")), ...check("shop", true),
      [`PUT /api/deploy/deployments/${ID}/address`]: () => json({ title: "Subdomain unavailable", detail: "That address is already in use. Choose another one. Nothing was changed.", status: 409 }, 409),
    });
    await type("shop");
    fireEvent.click(await screen.findByRole("button", { name: "Move to shop.awid.tech" }, slow));

    expect(await screen.findByText(/That address is already in use/)).toBeTruthy();
    expect(screen.getAllByRole("link", { name: "https://my-app.awid.tech" }).length).toBe(2);
  });
});
