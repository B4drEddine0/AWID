import { act, cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { AuthProvider } from "./auth";
import { DeployDemo } from "./site/deploy/DeployDemo";
import { demoId, demoUrl } from "./site/deploy/deployScript";
import { LandingPage } from "./site/LandingPage";
import { Steps } from "./site/Steps";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

// The Deploy demo runs on timers alone (no network, no 3D).
describe("the Deploy demo", () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });

  const terminal = () => screen.getByLabelText("Deploy demo terminal: type a command and press Enter");
  const type = (cmd: string) => {
    fireEvent.change(terminal(), { target: { value: cmd } });
    fireEvent.submit(terminal().closest("form")!);
  };
  const wait = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });
  const out = () => screen.getByRole("log", { name: "Deploy demo terminal output" }).textContent ?? "";
  const status = () => screen.getByTestId("deploy-demo-status").textContent;
  const dashboard = () => screen.getByRole("region", { name: /Demo dashboard/ });

  function renderDemo() { render(<MemoryRouter><DeployDemo /></MemoryRouter>); }

  async function deployed() {
    type("awid deploy init");
    type("awid deploy push");
    await wait(4000);   // the build lines
    await wait(3000);   // the health check
  }

  it("says it is a simulation and starts with an empty project folder", () => {
    renderDemo();
    expect(screen.getByText(/simulated in your browser, nothing is built, pushed or deployed/)).toBeTruthy();
    expect(status()).toBe("not created");
    expect(within(dashboard()).getByText("No deployment yet")).toBeTruthy();
  });

  it("refuses to push before init, with the CLI's own message", () => {
    renderDemo();
    type("awid deploy push");
    expect(out()).toContain("No awid.toml found in the current directory.");
    expect(out()).toContain("Run 'awid deploy init' to create one, or run from the project root.");
  });

  it("initialises, pushes, creates the deployment and shows it running in the dashboard", async () => {
    renderDemo();
    type("awid deploy init");
    expect(out()).toContain("Created Dockerfile, .dockerignore, awid.toml");
    expect(status()).toBe("not created");
    type("awid deploy push");
    await wait(4000);
    expect(out()).toContain("No deployment named 'my-app' yet: this push creates it.");
    expect(out()).toContain("Building <registry>.azurecr.io/<your-user-id>/my-app:latest for linux/amd64...");
    expect(out()).toContain("Deployment created!");
    expect(out()).toContain(`URL:    ${demoUrl}`);
    expect(status()).toBe("starting");
    await wait(3000);
    expect(status()).toBe("running");
    expect(within(dashboard()).getByText(demoUrl)).toBeTruthy();
    expect(within(dashboard()).getByText(/Health check passed/)).toBeTruthy();
    expect(screen.getAllByRole("status").some((s) => /simulation; nothing was deployed/.test(s.textContent ?? ""))).toBe(true);
  });

  it("reports status, lists, prints logs and keeps the registry a placeholder", async () => {
    renderDemo();
    await deployed();
    type("awid deploy status");
    expect(out()).toContain(`ID:            ${demoId}`);
    expect(out()).toContain("Status:        running");
    expect(out()).toContain("Running normally.");
    type("awid deploy list");
    expect(out()).toMatch(new RegExp(`${demoId}\\s+my-app\\s+running\\s+${demoUrl.replace(/\./g, "\\.")}`));
    type("awid deploy logs");
    expect(out()).toContain(`awid deploy logs needs the deployment's id: awid deploy logs ${demoId}`);
    type(`awid deploy logs ${demoId}`);
    expect(out()).toContain("Listening on port 8080");
    type("awid deploy status not-my-id");
    expect(out()).toContain("Error: Deployment 'not-my-id' not found.");
    expect(out()).not.toMatch(/[a-z0-9]+\.azurecr\.io/);   // never a real registry
  });

  it("pushes again as an update of the same deployment", async () => {
    renderDemo();
    await deployed();
    type("awid deploy push");
    await wait(4000);
    expect(out()).toContain(`Deployment 'my-app' exists (${demoId}): this push updates it in place (same id and URL).`);
    expect(out()).toContain("Deployment updated!");
    expect(status()).toBe("updating");
    type("awid deploy push");
    expect(out()).toContain("An update of 'my-app' is already in progress. Nothing was built or pushed.");
    await wait(3000);
    expect(status()).toBe("running");
  });

  it("sets a plain variable with --yes, restarting once, and never takes a secret on the command line", async () => {
    renderDemo();
    await deployed();
    type("awid deploy env set API_KEY");
    expect(out()).toContain("hidden prompt; this demo takes no secrets");
    type("awid deploy env set LOG_LEVEL=debug");
    expect(out()).toContain("NAME=VALUE is accepted only for a plain variable: add --plain");
    type("awid deploy env set LOG_LEVEL=debug --plain");
    expect(out()).toContain("Apply and restart now? [y/N]");
    expect(status()).toBe("running");   // not applied without --yes
    type("awid deploy env set LOG_LEVEL=debug --plain --yes");
    expect(out()).toContain("Environment saved. The deployment was restarted once with the new variables.");
    expect(status()).toBe("updating");
    await wait(3000);
    type("awid deploy env list");
    expect(out()).toMatch(/LOG_LEVEL\s+plain\s+debug/);
    expect(within(dashboard()).getByText("LOG_LEVEL (plain)")).toBeTruthy();
  });

  it("stops and starts from the CLI, and restarts, stops and starts from the dashboard", async () => {
    renderDemo();
    await deployed();
    type("awid deploy stop");
    expect(out()).toContain("Deployment 'my-app' stopped.");
    expect(status()).toBe("stopped");
    type("awid deploy push");
    expect(out()).toContain("A stopped deployment cannot be updated: start it first");
    type("awid deploy start");
    expect(out()).toContain("Deployment 'my-app' started.");
    await wait(3000);
    expect(status()).toBe("running");

    fireEvent.click(within(dashboard()).getByRole("button", { name: "Restart" }));
    expect(status()).toBe("updating");
    expect(within(dashboard()).getByRole("button", { name: "Restart" })).toHaveProperty("disabled", true);
    await wait(3000);
    expect(within(dashboard()).getByText("1")).toBeTruthy();   // restarts
    fireEvent.click(within(dashboard()).getByRole("button", { name: "Stop" }));
    expect(status()).toBe("stopped");
    expect(within(dashboard()).getByText(`${demoUrl} (not answering)`)).toBeTruthy();
    fireEvent.click(within(dashboard()).getByRole("button", { name: "Start" }));
    await wait(3000);
    expect(status()).toBe("running");
    expect(within(dashboard()).getByText("Started from the dashboard")).toBeTruthy();
  });

  it("simulates connecting a custom domain, saying first that it is not switched on for the hosted platform", async () => {
    renderDemo();
    await deployed();
    type("awid deploy domains list");
    expect(out()).toContain("Simulation: custom domains are built into AWID Deploy but not switched on for the hosted platform yet.");
    expect(out()).toContain("Custom domains are not available on this platform yet. 'my-app' is served at https://my-app.awid.tech.");   // what the real CLI says today
    expect(out()).toContain("Custom domains of 'my-app' (0 of 3 used on your plan):");
    type(`awid deploy domains list ${demoId}`);
    expect(out()).not.toContain("Error: Deployment 'list' not found.");

    type("awid deploy domains add app.example.com");
    expect(out()).toContain("Added app.example.com to 'my-app'. Create these DNS records at your DNS provider:");
    expect(out()).toMatch(/TXT {3}_awid-challenge\.app\.example\.com {2}-> {2}awid-domain-verification=[a-z2-7]{52}/);
    expect(out()).toContain("CNAME app.example.com  ->  my-app.awid.tech");
    expect(screen.getByTestId("deploy-demo-domain").textContent).toBe("app.example.com: waiting for DNS");

    type("awid deploy domains verify app.example.com");
    expect(out()).toContain("The demo pretends both DNS records now exist");
    expect(out()).toContain("app.example.com: connected");
    expect(out()).toContain("HTTPS: the certificate is being obtained");
    await wait(3000);
    type("awid deploy domains list");
    expect(out()).toContain("HTTPS: ready (https://app.example.com)");
    expect(screen.getByTestId("deploy-demo-domain").textContent).toBe("https://app.example.com");
    expect(within(dashboard()).getByText("simulated")).toBeTruthy();

    type("awid deploy domains add my-app.awid.tech");
    expect(out()).toContain("is not a domain you can add");
    type("awid deploy domains remove app.example.com --yes");
    expect(out()).toContain("Removed app.example.com from 'my-app'. You can now delete its DNS records.");
    expect(screen.getByTestId("deploy-demo-domain").textContent).toBe("none (1 of 3 on Pro)");
  });

  it("does not delete", async () => {
    renderDemo();
    await deployed();
    type(`awid deploy delete ${demoId}`);
    expect(out()).toContain("Deleting is permanent, so this demo does not do it.");
    expect(status()).toBe("running");
    type("rm -rf /");
    expect(out()).toContain("'rm -rf /' is not part of this demo.");
  });

  it("offers the next command as a button, and runs it", async () => {
    renderDemo();
    const suggested = within(screen.getByRole("group", { name: "Suggested commands" }));
    fireEvent.click(suggested.getByRole("button", { name: "awid deploy init" }));
    await wait(2000);
    expect(out()).toContain("Created Dockerfile, .dockerignore, awid.toml");
    expect(suggested.getByRole("button", { name: "awid deploy push" })).toBeTruthy();
  });
});

describe("the steps", () => {
  it("offer a Tunnel and a Deploy track behind accessible tabs", () => {
    render(<MemoryRouter><Steps /></MemoryRouter>);
    const tabs = screen.getAllByRole("tab");
    expect(tabs.map((t) => t.textContent)).toEqual(["AWID Tunnel", "AWID Deploy"]);
    expect(tabs[0].getAttribute("aria-selected")).toBe("true");
    const panel = () => screen.getByRole("tabpanel");
    expect(panel().textContent).toContain("awid http 3000 --subdomain my-app");
    fireEvent.click(tabs[1]);
    expect(screen.getByRole("tab", { name: "AWID Deploy" }).getAttribute("aria-selected")).toBe("true");
    expect(panel().getAttribute("aria-labelledby")).toBe("st-tab-deploy");
    for (const cmd of ["awid login", "awid deploy init", "awid deploy push", "awid deploy status"]) expect(panel().textContent).toContain(cmd);
    expect(screen.getByRole("heading", { level: 2 }).textContent).toBe("Five commands, folder to running app.");
    fireEvent.keyDown(screen.getByRole("tab", { name: "AWID Deploy" }), { key: "ArrowLeft" });
    expect(screen.getByRole("tab", { name: "AWID Tunnel" }).getAttribute("aria-selected")).toBe("true");
  });
});

describe("the landing page", () => {
  it("presents Tunnel and Deploy as one platform, each with its commands, docs and demo", async () => {
    vi.spyOn(globalThis, "fetch").mockImplementation(async () => new Response(JSON.stringify({ title: "Unauthorized" }), { status: 401 }));
    render(<MemoryRouter><AuthProvider><LandingPage /></AuthProvider></MemoryRouter>);
    expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("Share it from localhost. Run it on AWID.");
    const nav = screen.getByRole("navigation", { name: "Site" });
    expect(within(nav).getByRole("link", { name: "Tunnel" }).getAttribute("href")).toBe("#tunnel");
    expect(within(nav).getByRole("link", { name: "Deploy" }).getAttribute("href")).toBe("#deploy");

    const tunnel = screen.getByRole("article", { name: "Your local app, at a public HTTPS address" });
    const deploy = screen.getByRole("article", { name: "Your app running on AWID, even when your machine is off" });
    expect(within(tunnel).getByText("awid http 3000")).toBeTruthy();
    expect(within(tunnel).getByRole("link", { name: "Tunnel docs" }).getAttribute("href")).toBe("/docs/tunnels");
    expect(within(deploy).getAllByText("awid deploy push").length).toBeGreaterThan(0);
    expect(within(deploy).getByRole("link", { name: "Deploy docs" }).getAttribute("href")).toBe("/docs/deploy");
    expect(deploy.textContent).toMatch(/part of the Starter, Pro and Business plans/);
    expect(deploy.textContent).toMatch(/Your own domain, such as app\.example\.com, with automatic HTTPS/);
    expect(deploy.textContent).toMatch(/switched on for the hosted platform separately \(not yet\)/);   // never advertised as live
    expect(within(tunnel).getAllByRole("button", { name: /Copy command/ }).length).toBe(2);

    expect(screen.getByRole("region", { name: /Demo dashboard/ })).toBeTruthy();
    const footer = screen.getByRole("navigation", { name: "Footer" });
    expect(within(footer).getByRole("link", { name: "Deploy docs" }).getAttribute("href")).toBe("/docs/deploy");
    expect(screen.getByText(/do not open a tunnel, build, push or deploy anything/)).toBeTruthy();
  });
});
