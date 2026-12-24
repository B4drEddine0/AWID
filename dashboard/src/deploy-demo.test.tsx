import { act, cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { AuthProvider } from "./auth";
import { DeployDemo } from "./site/deploy/DeployDemo";
import { demoId, demoUrl } from "./site/deploy/deployScript";
import { LandingPage } from "./site/LandingPage";
import { HeroVideo } from "./site/HeroVideo";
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

  /** 'awid login', simulated: the code is shown, then approved. */
  async function signIn() {
    type("awid login");
    await wait(2000);
  }

  async function deployed() {
    await signIn();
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

  it("signs in with the CLI's own words, and refuses what talks to AWID until then", async () => {
    renderDemo();
    type("awid deploy init");
    expect(out()).toContain("Created Dockerfile, .dockerignore, awid.toml");   // init only writes files: no sign-in needed
    type("awid deploy push");
    expect(out()).toContain("Not logged in. Run 'awid login' first, or use --token <token>.");
    expect(out()).not.toContain("Building");
    type("awid deploy status");
    expect(out().match(/Not logged in\./g)?.length).toBe(2);
    type("awid login");
    expect(out()).toContain("To sign in, confirm this code in your browser:");
    expect(out()).toContain("Waiting for approval (Ctrl+C to cancel)...");
    await wait(2000);
    expect(out()).toContain("Logged in as you@example.com.");
    type("awid login");
    expect(out()).toContain("This demo is already signed in as you@example.com.");
    // Signed in: the registry station is no longer locked.
    const registry = within(screen.getByRole("group", { name: "What AWID is doing" })).getByText(/^AWID registry/, { selector: ".hs-name" });
    expect(registry.closest("li")?.className).not.toContain("is-locked");
    expect(registry.textContent).toBe("AWID registry: empty");
  });

  it("initialises, pushes, creates the deployment and shows it running in the dashboard", async () => {
    renderDemo();
    await signIn();
    type("awid deploy init");
    expect(out()).toContain("Created Dockerfile, .dockerignore, awid.toml");
    expect(status()).toBe("not created");
    type("awid deploy push");
    await wait(4000);
    expect(out()).toContain("No deployment named 'my-app' yet: this push creates it.");
    expect(out()).toContain("Building 'my-app' for linux/amd64...");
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
    expect(out()).not.toMatch(/azurecr/);   // never a real registry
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

  it("simulates connecting a custom domain, saying first that it is a simulation", async () => {
    renderDemo();
    await deployed();
    type("awid deploy domains list");
    expect(out()).toContain("Simulation: nothing is sent and no DNS is checked. The real command works the same with a domain you own");
    expect(out()).not.toContain("not available on this platform");   // available on the hosted platform since 2026-12-11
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
    await signIn();
    const suggested = within(screen.getByRole("group", { name: "Suggested commands" }));
    fireEvent.click(suggested.getByRole("button", { name: "awid deploy init" }));
    await wait(2000);
    expect(out()).toContain("Created Dockerfile, .dockerignore, awid.toml");
    expect(suggested.getByRole("button", { name: "awid deploy push" })).toBeTruthy();
  });
});

describe("the Deploy walkthrough", () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });
  const wait = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });
  const out = () => screen.getByRole("log", { name: "Deploy demo terminal output" }).textContent ?? "";
  const steps = () => within(screen.getByRole("group", { name: "What AWID is doing" }));
  const station = (label: string) => steps().getByText(new RegExp(`^${label}`), { selector: ".hs-name" });
  const state = (label: string) => station(label).closest("li")?.className ?? "";

  it("signs in, describes the project, pushes, checks and pushes an update, showing what AWID is doing", async () => {
    render(<MemoryRouter><DeployDemo autoplay /></MemoryRouter>);   // jsdom has no IntersectionObserver: it starts at once
    expect(state("Your machine")).toContain("is-todo");
    expect(state("AWID registry")).toContain("is-locked");
    for (const label of ["Your container", "Live on HTTPS"]) expect(state(label)).toContain("is-todo");
    for (let i = 0; i < 30 && !out().includes("Running version 2") && !(screen.getByRole("group", { name: "What AWID is doing" }).textContent ?? "").includes("Running version 2"); i++) await wait(1000);
    expect(out().indexOf("awid login")).toBeLessThan(out().indexOf("awid deploy init"));
    expect(out()).toContain("Deployment created!");
    expect(out()).toContain("Deployment updated!");
    expect(out().indexOf("Deployment created!")).toBeLessThan(out().indexOf("Status:        running"));
    expect(out().indexOf("Status:        running")).toBeLessThan(out().indexOf("Deployment updated!"));
    // Image in the registry, version 2 running and answering; the machine that pushed it is free to be switched off.
    for (const label of ["AWID registry", "Your container", "Live on HTTPS"]) expect(state(label)).toContain("is-done");
    expect(state("Your machine")).toContain("is-rest");
    expect(station("Your container").textContent).toBe("Your container: running");
    expect(station("Live on HTTPS").textContent).toBe("Live on HTTPS: answering");
    expect(steps().getByText("version 2 · running · 256 MB, 0.25 CPU")).toBeTruthy();
    expect(steps().getByText("can be off now: the app runs on AWID")).toBeTruthy();
    for (const command of ["awid deploy init", "awid deploy push", "awid deploy status", "my-app.awid.tech"]) expect(steps().getByText(command)).toBeTruthy();
    expect(screen.getByText("Running version 2. Push again to update it in place.")).toBeTruthy();
    await wait(2000);   // the walkthrough's last pause
    expect(screen.getByRole("button", { name: "Replay the walkthrough" })).toHaveProperty("disabled", false);
  });

  it("stops when the visitor takes over", async () => {
    render(<MemoryRouter><DeployDemo autoplay /></MemoryRouter>);
    await wait(800);
    const terminal = screen.getByLabelText("Deploy demo terminal: type a command and press Enter");
    fireEvent.keyDown(terminal, { key: "h" });
    await wait(30000);
    expect(out()).not.toContain("Deployment created!");
  });
});

describe("the hero's video", () => {
  it("downloads and plays nothing until the visitor presses play, then hands over to the browser's controls", () => {
    const play = vi.spyOn(HTMLMediaElement.prototype, "play").mockResolvedValue(undefined);
    const { container } = render(<HeroVideo />);
    const video = container.querySelector("video")!;
    expect(video.getAttribute("preload")).toBe("none");
    expect(video.autoplay).toBe(false);
    expect(video.controls).toBe(false);
    expect(video.getAttribute("src")).toContain("awid-showcase");
    expect(video.getAttribute("poster")).toContain("awid-showcase-poster");
    expect(play).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Play the AWID video, 3 minutes, with sound" }));
    expect(play).toHaveBeenCalledTimes(1);
    expect(video.controls).toBe(true);
    expect(document.activeElement).toBe(video);
    expect(screen.queryByRole("button", { name: /Play the AWID video/ })).toBeNull();
  });

  it("offers the Moroccan Darija film, switching film and poster without downloading either", () => {
    vi.spyOn(HTMLMediaElement.prototype, "play").mockResolvedValue(undefined);
    const { container } = render(<HeroVideo />);
    const video = container.querySelector("video")!;
    const english = screen.getByRole("button", { name: "English" });
    const darija = screen.getByRole("button", { name: "الدارجة" });
    expect(english.getAttribute("aria-pressed")).toBe("true");
    fireEvent.click(darija);
    expect(darija.getAttribute("aria-pressed")).toBe("true");
    expect(english.getAttribute("aria-pressed")).toBe("false");
    expect(video.getAttribute("src")).toContain("awid-showcase-darija");
    expect(video.getAttribute("poster")).toContain("awid-showcase-darija-poster");
    expect(video.getAttribute("preload")).toBe("none");
    expect(screen.getByRole("button", { name: "Play the AWID video in Moroccan Darija, 4 minutes, with sound" })).toBeTruthy();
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
  it("welcomes with three ways in, then gives the demos their own section, behind accessible tabs, with a short header and a full footer", async () => {
    vi.spyOn(globalThis, "fetch").mockImplementation(async () => new Response(JSON.stringify({ title: "Unauthorized" }), { status: 401 }));
    render(<MemoryRouter><AuthProvider><LandingPage /></AuthProvider></MemoryRouter>);
    expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("Share it from localhost. Run it on AWID.");

    const nav = screen.getByRole("navigation", { name: "Site" });
    expect(within(nav).getByRole("link", { name: "Docs" }).getAttribute("href")).toBe("/docs");
    expect(await within(nav).findByRole("link", { name: "Sign in" })).toBeTruthy();
    expect(within(nav).getByRole("link", { name: "Get started" }).getAttribute("href")).toBe("#get-started");
    expect(within(nav).getByRole("link", { name: "Pricing" }).getAttribute("href")).toBe("#pricing");   // to the plans on this page
    expect(document.getElementById("pricing")?.tagName).toBe("SECTION");
    expect(within(nav).getAllByRole("link").length).toBe(4);

    const hero = within(screen.getByRole("region", { name: "Share it from localhost. Run it on AWID." }));
    expect(hero.getByRole("link", { name: /Get started/ }).getAttribute("href")).toBe("#get-started");
    expect(hero.getByRole("link", { name: "Explore the demos" }).getAttribute("href")).toBe("#demo");
    expect(hero.getByRole("link", { name: "Documentation" }).getAttribute("href")).toBe("/docs");
    expect(hero.getByRole("button", { name: /Play the AWID video/ })).toBeTruthy();
    expect(hero.queryByRole("table")).toBeNull();
    expect(hero.queryByRole("tablist")).toBeNull();   // the demos are in their own section, not the hero

    const demoSection = within(screen.getByRole("region", { name: "Try AWID in your browser" }));
    expect(document.getElementById("demo")).toBeTruthy();
    expect(demoSection.getByText("Simulated in your browser: nothing is connected")).toBeTruthy();   // the notice stays with the demo
    const demos = within(demoSection.getByRole("tablist", { name: "Product demos" }));
    expect(demos.getByRole("tab", { name: /AWID Tunnel/ }).textContent).toContain("awid http 3000");
    expect(demos.getByRole("tab", { name: /AWID Deploy/ }).textContent).toContain("awid deploy push");
    const tunnelTab = demos.getByRole("tab", { name: /AWID Tunnel/ });
    const deployTab = demos.getByRole("tab", { name: /AWID Deploy/ });
    expect(tunnelTab.id).toBe("tunnel");
    expect(deployTab.id).toBe("deploy");
    expect(tunnelTab.getAttribute("aria-selected")).toBe("true");
    expect(document.getElementById("hd-panel-tunnel")?.hidden).toBe(false);
    expect(document.getElementById("hd-panel-deploy")?.hidden).toBe(true);
    expect(screen.getByText("Simulated in your browser: nothing is connected")).toBeTruthy();
    fireEvent.keyDown(tunnelTab, { key: "ArrowRight" });
    expect(deployTab.getAttribute("aria-selected")).toBe("true");
    expect(document.activeElement).toBe(deployTab);
    expect(document.getElementById("hd-panel-deploy")?.hidden).toBe(false);
    expect(document.getElementById("hd-panel-tunnel")?.hidden).toBe(true);   // hidden, not unmounted: the Tunnel demo keeps its state
    expect(screen.getByRole("region", { name: /Demo dashboard/ })).toBeTruthy();
    expect(screen.getByText("Simulated in your browser: nothing is built, pushed or deployed")).toBeTruthy();
    expect(within(screen.getByRole("region", { name: "Try AWID in your browser" })).getByRole("link", { name: "Deploy docs" }).getAttribute("href")).toBe("/docs/deploy");
    fireEvent.keyDown(deployTab, { key: "Home" });
    expect(tunnelTab.getAttribute("aria-selected")).toBe("true");

    expect(document.getElementById("get-started")?.textContent).toContain("Five commands");
    expect(document.getElementById("pricing")).toBeTruthy();
    expect(screen.getByRole("heading", { level: 2, name: "Tunnels free during the public preview" })).toBeTruthy();
    expect(screen.queryByRole("article")).toBeNull();   // the old platform cards are gone; their facts live in the steps and the docs

    const footer = screen.getByRole("navigation", { name: "Footer" });
    for (const group of ["Product", "Resources", "Account", "Project", "Legal"]) expect(within(footer).getByRole("heading", { level: 2, name: group })).toBeTruthy();
    expect(within(footer).getByRole("link", { name: "AWID Deploy" }).getAttribute("href")).toBe("#deploy");
    expect(within(footer).getByRole("link", { name: "Deploy docs" }).getAttribute("href")).toBe("/docs/deploy");
    expect(within(footer).getByRole("link", { name: "Report an issue" }).getAttribute("href")).toBe("https://github.com/B4drEddine0/AWID/issues");
    expect(screen.getByText(/do not open a tunnel, build, push or deploy anything/)).toBeTruthy();
  });

  it("opens the Deploy tab from #deploy", () => {
    vi.spyOn(globalThis, "fetch").mockImplementation(async () => new Response(JSON.stringify({ title: "Unauthorized" }), { status: 401 }));
    window.history.replaceState(null, "", "/#deploy");
    try {
      render(<MemoryRouter><AuthProvider><LandingPage /></AuthProvider></MemoryRouter>);
      expect(within(screen.getByRole("tablist", { name: "Product demos" })).getByRole("tab", { name: /AWID Deploy/ }).getAttribute("aria-selected")).toBe("true");
    } finally { window.history.replaceState(null, "", "/"); }
  });
});
