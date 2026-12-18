import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router-dom";
import { App } from "./App";
import { AuthProvider } from "./auth";
import { textOf } from "./docs/blocks";
import { searchDocs } from "./docs/DocsPage";
import { docPages, docPath } from "./docs/pages";
import { renderToStaticMarkup } from "react-dom/server";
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
    const commands = [...allText.matchAll(/\bawid ([a-z][\w-]*)(?![\w-]|:\/\/)/g)].map((m) => m[1]);   // not "awid https://..." (a Scoop bucket or Homebrew tap name followed by its URL)
    for (const c of new Set(commands)) expect(["http", "login", "logout", "status", "config", "version", "on", "at", "deploy", "update"], c).toContain(c);
    const options = new Set([...allText.matchAll(/(?<![\w-])--([a-z][a-z-]+)/g)].map((m) => m[1]));
    for (const o of options) expect(["subdomain", "anonymous", "https", "gateway", "token", "timeout", "no-browser", "paste", "version", "trust", "project", "add-source", "global", "name", "image", "tail", "build-arg", "tech", "print", "regenerate", "toml-only", "secret", "plain", "stdin", "from-env", "from-file", "yes", "allow-env-removal", "check", "port", "memory", "cpu", "health-path", "tag", "no-cache", "build-secret", "save-source", "mount"], o).toContain(o);
  });

  it("keeps internal infrastructure out of public pages", () => {
    const landing = render(<MemoryRouter><AuthProvider><LandingPage /></AuthProvider></MemoryRouter>).container.textContent ?? "";
    for (const text of [allText, landing]) {
      expect(text).not.toMatch(/sslip|operator|staging|\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b|\d{1,3}-\d{1,3}-\d{1,3}-\d{1,3}/i);
    }
  });

  it("states the availability exactly", () => {
    // AWID Deploy requires a paid plan (Starter, Pro or Business): the availability statement must not suggest that everything is free.
    expect(allText).toContain("Free during the public preview: AWID Tunnel is currently available at no charge, and AWID Deploy runs on the paid plans. Usage limits and availability may change as the service evolves.");
    expect(allText).not.toContain("AWID is currently available at no charge");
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

  it("group Tunnel and Deploy in the navigation, with a breadcrumb on every page", async () => {
    signedOut();
    renderAt("/docs/deploy-manage#status");
    expect(await screen.findByRole("heading", { level: 1, name: "Managing deployments" })).toBeTruthy();
    const nav = screen.getByRole("navigation", { name: "Documentation" });
    const groups = within(nav).getAllByRole("list").filter((l) => l.getAttribute("aria-labelledby")?.startsWith("docs-group-"));
    const titles = groups.map((g) => document.getElementById(g.getAttribute("aria-labelledby")!)!.textContent);
    expect(titles).toEqual(["Get started", "AWID Tunnel", "AWID Deploy", "Reference"]);
    const deploy = groups[2];
    for (const name of ["AWID Deploy overview", "Projects and awid.toml", "Managing deployments", "Runtime and build variables", "Custom domains", "Plans and capacity"])
      expect(within(deploy).getByRole("link", { name })).toBeTruthy();
    for (const name of ["Starting and stopping tunnels", "Temporary tunnels", "Custom subdomains and projects", "Access tokens and CI"])
      expect(within(groups[1]).getByRole("link", { name })).toBeTruthy();
    const crumbs = screen.getByRole("navigation", { name: "Breadcrumb" });
    expect(within(crumbs).getByRole("link", { name: "AWID Deploy" }).getAttribute("href")).toBe("/docs/deploy");
    expect(within(crumbs).getByText("Managing deployments").getAttribute("aria-current")).toBe("page");
  });

  it("introduce both capabilities and route new visitors to each", async () => {
    signedOut();
    renderAt("/docs");
    expect(await screen.findByRole("heading", { level: 1, name: "Introduction" })).toBeTruthy();
    const intro = screen.getByRole("article");
    expect(within(intro).getByRole("columnheader", { name: "AWID Tunnel" })).toBeTruthy();
    expect(within(intro).getByRole("columnheader", { name: "AWID Deploy" })).toBeTruthy();
    expect(within(intro).getAllByRole("link", { name: "AWID Deploy overview" }).length).toBeGreaterThan(0);
  });

  it("show the Deploy plans exactly as the catalog has them, and custom domains as available on the hosted platform", () => {
    const plans = docPages.find((p) => p.slug === "deploy-plans")!;
    const text = plans.sections.map((s) => textOf(s.body)).join(" ");
    expect(text).toContain("$5 / month");
    expect(text).toContain("$15 / month");
    expect(text).toContain("$29 / month");
    const guide = docPages.find((p) => p.slug === "custom-domains")!;
    const domains = textOf(guide.sections.find((s) => s.id === "availability")!.body);
    expect(domains).toContain("available on the hosted platform");
    expect(domains).not.toContain("not switched on for the hosted platform");
    expect(guide.sections.map((s) => s.id)).toEqual(["availability", "address", "plans", "connect", "records", "verification", "https", "manage", "troubleshooting", "limits"]);
    const records = guide.sections.map((s) => textOf(s.body)).join(" ");
    for (const fact of ["_awid-challenge.app.example.com", "awid-domain-verification=", "<name>.awid.tech", "letsencrypt.org", "IPv4 only"]) expect(records).toContain(fact);
    expect(records).not.toMatch(/\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}/);   // no address is invented: an apex domain uses the A record(s) the dashboard shows
    expect(domains).toContain("Custom domains are not available on this platform yet.");
  });

  it("keep every internal documentation link pointing at a page and section that exist", () => {
    const anchors = new Set(docPages.flatMap((p) => [docPath(p), ...p.sections.map((s) => docPath(p, s.id))]));
    const links = [...allText.matchAll(/\/docs(?:\/[a-z-]+)?(?:#[a-z0-9-]+)?/g)].map((m) => m[0]);
    for (const page of docPages) for (const section of page.sections) {
      const html = renderToStaticMarkup(<MemoryRouter>{section.body}</MemoryRouter>);
      for (const m of html.matchAll(/href="(\/docs[^"]*)"/g)) links.push(m[1]);
    }
    expect(links.length).toBeGreaterThan(20);
    for (const link of links) expect(anchors.has(link) || anchors.has(link.replace(/#.*$/, "")) && !link.includes("#"), link).toBe(true);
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
