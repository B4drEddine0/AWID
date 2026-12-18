import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import { docPages } from "./docs/pages";
import { legalPaths } from "./routes";

// Reads the static files search engines fetch first. Excluded from the app's type-check (tsconfig.json), run by vitest only.
const read = (path: string) => readFileSync(resolve(process.cwd(), path), "utf-8");

describe("what search engines are given", () => {
  it("lists every docs page and every legal page in the sitemap, and nothing private", () => {
    const locs = [...read("public/sitemap.xml").matchAll(/<loc>https:\/\/awid\.dev([^<]*)<\/loc>/g)].map((m) => m[1]);
    const expected = ["/", ...docPages.map((p) => (p.slug ? `/docs/${p.slug}` : "/docs")), legalPaths.terms, legalPaths.privacy, legalPaths.refunds, legalPaths.contact];
    expect([...locs].sort()).toEqual([...expected].sort());
    expect(locs.some((l) => /^\/(dashboard|admin|login|register)/.test(l))).toBe(false);
  });

  it("keeps crawlers out of the private areas and points them at the sitemap", () => {
    const robots = read("public/robots.txt");
    for (const path of ["/dashboard", "/admin", "/api/"]) expect(robots).toContain(`Disallow: ${path}`);
    expect(robots).toContain("Sitemap: https://awid.dev/sitemap.xml");
  });

  it("describes both products in the HTML shell, with valid structured data", () => {
    const html = read("index.html");
    expect(html).toMatch(/<meta name="description" content="[^"]*public HTTPS address[^"]*container[^"]*"/);
    const ld = JSON.parse(/<script type="application\/ld\+json">([\s\S]*?)<\/script>/.exec(html)?.[1] ?? "{}");
    expect(ld["@graph"].map((n: { "@type": string }) => n["@type"])).toEqual(["Organization", "WebSite", "SoftwareApplication"]);
  });
});

describe("the HTML the build writes for each public page", () => {
  it("covers every page in the sitemap except the home page (index.html), each with its own title and description", async () => {
    const { prerenderedPages } = await import("./prerender");
    const pages = prerenderedPages();
    const locs = [...read("public/sitemap.xml").matchAll(/<loc>https:\/\/awid\.dev([^<]*)<\/loc>/g)].map((m) => m[1]);
    expect(pages.map((p) => p.path).sort()).toEqual(locs.filter((l) => l !== "/").sort());
    expect(new Set(pages.map((p) => p.title)).size).toBe(pages.length);
    for (const page of pages) {
      expect(page.description.length).toBeGreaterThan(20);
      expect(page.body).toContain("<h1>");
    }
  });
});
