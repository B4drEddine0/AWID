import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { AuthProvider } from "./auth";
import { LandingPage } from "./site/LandingPage";
import { PublicLayout } from "./site/PublicLayout";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const signedOut = () => vi.spyOn(globalThis, "fetch").mockImplementation(async () => new Response(JSON.stringify({ title: "Unauthorized" }), { status: 401 }));
const signedIn = () => vi.spyOn(globalThis, "fetch").mockImplementation(async (input) =>
  String(input) === "/api/me"
    ? new Response(JSON.stringify({ id: "u1", email: "dev@example.test", displayName: "Dev", createdAt: "2026-11-01T10:00:00Z", emailVerifiedAt: "2026-11-01T10:05:00Z" }), { status: 200, headers: { "Content-Type": "application/json" } })
    : new Response("{}", { status: 404 }));

describe("the Pricing link", () => {
  it("is in the landing header whether signed in or not, next to Docs, and leads to the plans on the page", async () => {
    signedIn();
    render(<MemoryRouter><AuthProvider><LandingPage /></AuthProvider></MemoryRouter>);
    const nav = screen.getByRole("navigation", { name: "Site" });
    expect(within(nav).getByRole("link", { name: "Pricing" }).getAttribute("href")).toBe("#pricing");   // also while the session is being read
    expect(await within(nav).findByRole("link", { name: /Open dashboard/ })).toBeTruthy();
    const links = within(nav).getAllByRole("link").map((l) => l.textContent);
    expect(links.slice(0, 2)).toEqual(["Docs", "Pricing"]);
    expect(document.getElementById("pricing")?.getAttribute("aria-labelledby")).toBeTruthy();
  });

  it("is in the header of the docs and legal pages, and leads to the plans on the home page", () => {
    signedOut();
    render(<MemoryRouter initialEntries={["/terms"]}><AuthProvider><Routes><Route path="/terms" element={<PublicLayout><p>Terms</p></PublicLayout>} /></Routes></AuthProvider></MemoryRouter>);
    expect(within(screen.getByRole("navigation", { name: "Site" })).getByRole("link", { name: "Pricing" }).getAttribute("href")).toBe("/#pricing");
  });

  it("scrolls to the plans when the home page is opened at /#pricing", async () => {
    signedOut();
    const scrolled: string[] = [];
    const original = Element.prototype.scrollIntoView;
    Element.prototype.scrollIntoView = function (this: Element) { scrolled.push(this.id); };
    try {
      render(<MemoryRouter initialEntries={["/#pricing"]}><AuthProvider><LandingPage /></AuthProvider></MemoryRouter>);
      await waitFor(() => expect(scrolled).toContain("pricing"));
    } finally {
      Element.prototype.scrollIntoView = original;
    }
  });
});
