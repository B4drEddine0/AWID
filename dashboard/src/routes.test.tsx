import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router-dom";
import { App } from "./App";
import { AuthProvider } from "./auth";
import { installCommand } from "./routes";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const user = { id: "u1", email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z" };
const device = { userCode: "ABCD-EFGH", clientName: "awid on laptop", createdAt: "2026-11-04T10:00:00Z", expiresAt: "2026-11-04T10:10:00Z" };

/** Fakes the gateway API: signed in or not, with empty lists for everything else. */
function mockApi(signedIn: boolean) {
  let session = signedIn;
  return vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const url = String(input);
    const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status });
    if (url === "/api/me") return session ? json(user) : json({ title: "Unauthorized" }, 401);
    if (url === "/api/auth/login" && init?.method === "POST") { session = true; return json(user); }
    if (url.startsWith("/api/device/")) return json(device);
    if (url.startsWith("/api/usage")) return json([]);
    return json([]);
  });
}

function Where() {
  const location = useLocation();
  return <output data-testid="where">{location.pathname + location.search + location.hash}</output>;
}

function renderAt(path: string) {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <AuthProvider>
        <App />
        <Where />
      </AuthProvider>
    </MemoryRouter>,
  );
}

const where = () => screen.getByTestId("where").textContent;

describe("public landing page", () => {
  it("is public and offers sign-in to visitors", async () => {
    mockApi(false);
    renderAt("/");
    // The hero introduces both capabilities (a lazy chunk: slower on a busy machine).
    expect(await screen.findByRole("heading", { level: 1, name: "Share it from localhost. Run it on AWID." }, { timeout: 4000 })).toBeTruthy();
    expect(within(screen.getByRole("tablist", { name: "Product demos" })).getByRole("tab", { name: /AWID Deploy/ })).toBeTruthy();   // the Deploy demo, in the hero
    expect(where()).toBe("/");
    const header = screen.getByRole("navigation", { name: "Site" });
    expect(within(header).getByRole("link", { name: "Sign in" }).getAttribute("href")).toBe("/login");
    expect(within(header).getByRole("link", { name: "Get started" }).getAttribute("href")).toBe("#get-started");
    expect(screen.getByRole("link", { name: "Create a free account" }).getAttribute("href")).toBe("/register");
    expect(screen.getByText(/Tunnels free during the public preview/)).toBeTruthy();
    expect(screen.getByText("AWID Tunnel is currently available at no charge, and AWID Deploy runs on the paid plans. Usage limits and availability may change as the service evolves.")).toBeTruthy();
  });

  it("links signed-in users to their dashboard", async () => {
    mockApi(true);
    renderAt("/");
    const link = await screen.findByRole("link", { name: /Open dashboard/ });
    expect(link.getAttribute("href")).toBe("/dashboard");
    expect(where()).toBe("/");
  });
});

describe("dashboard routes", () => {
  it("sends signed-out visitors to sign in, remembering where they were going", async () => {
    mockApi(false);
    renderAt("/dashboard/tokens");
    await waitFor(() => expect(where()).toBe("/login?next=%2Fdashboard%2Ftokens"));
  });

  it("renders the overview at /dashboard for signed-in users", async () => {
    mockApi(true);
    renderAt("/dashboard");
    expect(await screen.findByRole("heading", { name: "Welcome, Dev" })).toBeTruthy();
    expect(screen.getByRole("link", { name: /Overview/ }).getAttribute("href")).toBe("/dashboard");
    expect(screen.getByRole("link", { name: /Access tokens/ }).getAttribute("href")).toBe("/dashboard/tokens");
  });

  it.each(["tunnels", "projects", "tokens", "usage", "account"])("redirects the old /%s address", async (page) => {
    mockApi(true);
    renderAt(`/${page}?ref=bookmark#top`);
    await waitFor(() => expect(where()).toBe(`/dashboard/${page}?ref=bookmark#top`));
  });

  it("redirects an old address through sign-in for signed-out visitors", async () => {
    mockApi(false);
    renderAt("/tokens");
    await waitFor(() => expect(where()).toBe("/login?next=%2Fdashboard%2Ftokens"));
  });

  it("sends unknown addresses to the landing page", async () => {
    mockApi(false);
    renderAt("/no-such-page");
    await waitFor(() => expect(where()).toBe("/"));
  });
});

describe("CLI browser login", () => {
  it("keeps /activate and its code through sign-in", async () => {
    mockApi(false);
    renderAt("/activate?code=ABCD-EFGH");
    await waitFor(() => expect(where()).toBe("/login?next=%2Factivate%3Fcode%3DABCD-EFGH"));
    fireEvent.change(screen.getByLabelText("Email"), { target: { value: "dev@example.test" } });
    fireEvent.change(screen.getByLabelText("Password"), { target: { value: "long enough password" } });
    fireEvent.click(screen.getByRole("button", { name: "Sign in" }));
    await waitFor(() => expect(where()).toBe("/activate?code=ABCD-EFGH"));
    expect(await screen.findByRole("heading", { name: "Authorize the CLI" })).toBeTruthy();
    // The code from the link is looked up at once, so the user can compare it; approving still takes a click.
    expect(await screen.findByText("ABCD-EFGH")).toBeTruthy();
    expect(screen.getByText("awid on laptop")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Approve" })).toBeTruthy();
  });
});

describe("sign in", () => {
  it("opens the dashboard when there is no next", async () => {
    mockApi(false);
    renderAt("/login");
    fireEvent.change(await screen.findByLabelText("Email"), { target: { value: "dev@example.test" } });
    fireEvent.change(screen.getByLabelText("Password"), { target: { value: "long enough password" } });
    fireEvent.click(screen.getByRole("button", { name: "Sign in" }));
    await waitFor(() => expect(where()).toBe("/dashboard"));
  });

  it("links to the forgot-password page", async () => {
    mockApi(false);
    renderAt("/login");
    const forgot = await screen.findByRole("link", { name: "Forgot password?" });
    expect(forgot.getAttribute("href")).toBe("/forgot-password");
  });

  it("installs from the official awid.dev installer", () => {
    expect(installCommand).toBe("irm https://awid.dev/install.ps1 | iex");
  });

  it("ignores an off-site next", async () => {
    mockApi(true);
    renderAt("/login?next=%2F%2Fevil.example");
    await waitFor(() => expect(where()).toBe("/dashboard"));
  });

  it("sends a signed-in visitor on to next", async () => {
    mockApi(true);
    renderAt("/register?next=%2Fdashboard%2Fprojects");
    await waitFor(() => expect(where()).toBe("/dashboard/projects"));
  });
});

describe("dashboard shell", () => {
  it("opens and closes the phone menu, and closes it on Escape", async () => {
    mockApi(true);
    renderAt("/dashboard");
    const button = await screen.findByRole("button", { name: "Menu" });
    expect(button.getAttribute("aria-expanded")).toBe("false");
    expect(button.getAttribute("aria-controls")).toBe("dashboard-menu");
    fireEvent.click(button);
    expect(screen.getByRole("button", { name: "Close" }).getAttribute("aria-expanded")).toBe("true");
    fireEvent.keyDown(document, { key: "Escape" });
    expect(screen.getByRole("button", { name: "Menu" }).getAttribute("aria-expanded")).toBe("false");
  });

  it("names the browser tab after the page and moves focus to its heading", async () => {
    mockApi(true);
    renderAt("/dashboard");
    await screen.findByRole("heading", { name: "Welcome, Dev" });
    expect(document.title).toBe("Overview · AWID");
    fireEvent.click(screen.getByRole("link", { name: /Access tokens/ }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Access tokens" });
    expect(document.title).toBe("Access tokens · AWID");
    await waitFor(() => expect(document.activeElement).toBe(heading));
  });
});
