import { render } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { AuthProvider } from "./auth";
import { DocsPage } from "./docs/DocsPage";
import { applyPageMeta } from "./seo";

const head = (selector: string, attr = "content") => document.head.querySelector(selector)?.getAttribute(attr);

describe("per-page search metadata", () => {
  beforeEach(() => { vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ title: "Unauthorized" }), { status: 401 })); });
  afterEach(() => { vi.restoreAllMocks(); });

  it("gives a docs page its own title, description and canonical URL", () => {
    render(<MemoryRouter initialEntries={["/docs/deploy"]}><AuthProvider><Routes><Route path="/docs/*" element={<DocsPage />} /></Routes></AuthProvider></MemoryRouter>);
    expect(document.title).toBe("AWID Deploy overview · AWID docs");
    expect(head('link[rel="canonical"]', "href")).toBe("https://awid.dev/docs/deploy");
    expect(head('meta[property="og:url"]')).toBe("https://awid.dev/docs/deploy");
    expect(head('meta[name="description"]')).toMatch(/^Run your app on AWID as a container/);
    expect(head('meta[name="robots"]')).toBe("index, follow");
  });

  it("asks search engines not to index private pages", () => {
    applyPageMeta({ title: "Overview · AWID", index: false });
    expect(head('meta[name="robots"]')).toBe("noindex, nofollow");
  });
});
