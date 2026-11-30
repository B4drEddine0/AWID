import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router-dom";
import { App } from "./App";
import { AuthProvider } from "./auth";
import { textOf } from "./docs/blocks";
import { searchDocs } from "./docs/DocsPage";
import { docPages } from "./docs/pages";
import { LandingPage } from "./site/LandingPage";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function signedOut() {
  vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ title: "Unauthorized" }), { status: 401 }));
}

function Where() {
  const l = useLocation();
  return <output data-testid="where">{l.pathname + l.hash}</output>;
}

function renderAt(path: string) {
  return render(<MemoryRouter initialEntries={[path]}><AuthProvider><App /><Where /></AuthProvider></MemoryRouter>);
}

const allText = docPages.map((p) => `${p.title} ${p.summary} ${p.sections.map((s) => `${s.title} ${textOf(s.body)}`).join(" ")}`).join(" ");

describe("documentation content", () => {
  it("has unique pages and section anchors", () => {
    const slugs = docPages.map((p) => p.slug);
    expect(new Set(slugs).size).toBe(slugs.length);
    for (const page of docPages) {
      const ids = page.sections.map((s) => s.id);
      expect(new Set(ids).size, page.title).toBe(ids.length);
    }
  });

  it("covers every required topic", () => {
    for (const slug of ["", "installation", "login", "tunnels", "temporary-tunnels", "subdomains", "access-tokens", "deploy", "configuration", "troubleshooting", "security", "limits"]) {
      expect(docPages.some((p) => p.slug === slug), slug).toBe(true);
    }
  });

  it("documents only real CLI commands and options", () => {
    const commands = [...allText.matchAll(/\bawid ([a-z][\w-]*)/g)].map((m) => m[1]);
    for (const c of new Set(commands)) expect(["http", "login", "logout", "status", "config", "version", "on", "at", "deploy", "update"], c).toContain(c);
    const options = new Set([...allText.matchAll(/(?<![\w-])--([a-z][a-z-]+)/g)].map((m) => m[1]));
    for (const o of options) expect(["subdomain", "anonymous", "https", "gateway", "token", "timeout", "no-browser", "paste", "version", "trust", "project", "add-source", "global", "name", "image", "tail", "build-arg", "tech", "print", "regenerate", "toml-only", "secret", "plain", "stdin", "from-env", "from-file", "yes", "allow-env-removal", "check"], o).toContain(o);
  });

  it("keeps internal infrastructure out of public pages", () => {
    const landing = render(<MemoryRouter><AuthProvider><LandingPage /></AuthProvider></MemoryRouter>).container.textContent ?? "";
    for (const text of [allText, landing]) {
      expect(text).not.toMatch(/sslip|operator|staging|\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b|\d{1,3}-\d{1,3}-\d{1,3}-\d{1,3}/i);
    }
  });

  it("states the availability exactly", () => {
    expect(allText).toContain("Free during the public preview. AWID is currently available at no charge. Usage limits and availability may change as the service evolves.");
  });
});

describe("documentation search", () => {
  const index = docPages.flatMap((page) => [{ page, title: page.title, text: page.summary }, ...page.sections.map((s) => ({ page, sectionId: s.id, title: s.title, text: textOf(s.body) }))]);

  it("finds sections containing every word", () => {
    const hits = searchDocs(index, "AWID_TOKEN ci");
    expect(hits[0].page.slug).toBe("access-tokens");
    expect(searchDocs(index, "websocket 501").some((h) => h.page.slug === "troubleshooting")).toBe(true);
    expect(searchDocs(index, "nothing-matches-this")).toEqual([]);
    expect(searchDocs(index, "   ")).toEqual([]);
  });
});

describe("documentation pages", () => {
  it("are public and navigable", async () => {
    signedOut();
    renderAt("/docs");
    expect(await screen.findByRole("heading", { level: 1, name: "Introduction" })).toBeTruthy();
    expect(screen.getByTestId("where").textContent).toBe("/docs");
    const nav = screen.getByRole("navigation", { name: "Documentation" });
    fireEvent.click(within(nav).getByRole("link", { name: "Access tokens and CI" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Access tokens and CI" })).toBeTruthy();
    expect(document.title).toBe("Access tokens and CI · AWID docs");
    expect(screen.getAllByRole("button", { name: /Copy command/ }).length).toBeGreaterThan(0);
  });

  it("search links to the matching section", async () => {
    signedOut();
    renderAt("/docs");
    fireEvent.change(await screen.findByLabelText("Search the documentation"), { target: { value: "dpapi" } });
    const result = await screen.findByRole("link", { name: /Login and authentication: Where the token is stored/ });
    fireEvent.click(result);
    await waitFor(() => expect(screen.getByTestId("where").textContent).toBe("/docs/login#storage"));
  });

  it("shows a not-found page for unknown addresses", async () => {
    signedOut();
    renderAt("/docs/no-such-page");
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeTruthy();
  });

  it("are linked from the landing page", async () => {
    signedOut();
    renderAt("/");
    const header = await screen.findByRole("navigation", { name: "Site" });
    expect(within(header).getByRole("link", { name: "Docs" }).getAttribute("href")).toBe("/docs");
  });
});
