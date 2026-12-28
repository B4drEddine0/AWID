import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, within } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router-dom";
import { App } from "./App";
import { AuthProvider } from "./auth";
import { legalPaths } from "./routes";
import { isFinal, legalDetails, merchantOfRecordStatement, missingFor, missingLegalDetails, operatorFieldLabels, paragraphs, pendingConfirmations, policyVersion, requiredByPage, taxNotice, type LegalDetails, type LegalPageId } from "./site/legal";
import { LandingPage } from "./site/LandingPage";
import { legalLinks } from "./site/LegalLinks";
import { ContactPage, PrivacyPage, RefundPolicyPage, TermsPage } from "./site/LegalPages";

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

function signedOut() {
  vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ title: "Unauthorized" }), { status: 401 }));
}

function Where() {
  const l = useLocation();
  return <output data-testid="where">{l.pathname + l.hash}</output>;
}

function renderApp(path: string) {
  signedOut();
  return render(<MemoryRouter initialEntries={[path]}><AuthProvider><App /><Where /></AuthProvider></MemoryRouter>);
}

/** Obviously fake operator details, to show that supplied details are rendered as given and that the notice then disappears. */
const supplied: LegalDetails = {
  ...legalDetails,
  operatorName: "Test Operator (fixture)", registeredAddress: "1 Test Street, Testville", supportEmail: "support@example.test", governingLaw: "Test law applies.\n\nTest courts decide.",
  refundTerms: "Refund window: test fixture.", liabilityTerms: "Liability: test fixture.", dataProtectionStatement: "Controller: test fixture.", effectiveDate: "2030-01-01",
  operatorLocation: "Testville, Testland", legalWordingConfirmed: true,
};

type PageCase = { id: LegalPageId; name: string; render: (details?: LegalDetails) => ReturnType<typeof render> };
const pages: PageCase[] = [
  { id: "terms", name: "Terms and Conditions", render: (d) => { signedOut(); return render(<MemoryRouter><AuthProvider><TermsPage details={d} /></AuthProvider></MemoryRouter>); } },
  { id: "privacy", name: "Privacy Policy", render: (d) => { signedOut(); return render(<MemoryRouter><AuthProvider><PrivacyPage details={d} /></AuthProvider></MemoryRouter>); } },
  { id: "refunds", name: "Refund and cancellation policy", render: (d) => { signedOut(); return render(<MemoryRouter><AuthProvider><RefundPolicyPage details={d} /></AuthProvider></MemoryRouter>); } },
  { id: "contact", name: "Contact", render: (d) => { signedOut(); return render(<MemoryRouter><AuthProvider><ContactPage details={d} /></AuthProvider></MemoryRouter>); } },
];

describe("the operator's details", () => {
  it("reports exactly the required details that have not been supplied", () => {
    expect(missingLegalDetails(supplied)).toEqual([]);
    for (const id of Object.keys(requiredByPage) as LegalPageId[]) expect(missingFor(id, supplied)).toEqual([]);
    const blank: LegalDetails = { ...supplied, supportEmail: "   ", governingLaw: null };
    expect(missingLegalDetails(blank).sort()).toEqual(["governingLaw", "supportEmail"]);
    expect(missingFor("refunds", blank)).toEqual(["supportEmail"]);   // blank counts as not supplied, and only the pages that need it report it
    expect(Object.keys(operatorFieldLabels).sort()).toEqual([...new Set(Object.values(requiredByPage).flat())].sort());
  });

  it("splits supplied text into paragraphs at blank lines only", () => {
    expect(paragraphs("one\ntwo\n\n  three  \n\n\n")).toEqual(["one\ntwo", "three"]);
  });
});

describe.each(pages)("the $name page", (page) => {
  it("shows its headings and, until it is final, a NOT FINAL notice listing exactly what is missing and what is pending", async () => {
    page.render();
    expect(await screen.findByRole("heading", { level: 1, name: page.name })).toBeTruthy();
    const missing = missingFor(page.id);
    const notice = screen.queryByTestId("legal-incomplete");
    if (isFinal(page.id)) expect(notice).toBeNull();
    else {
      expect(notice?.textContent).toContain("NOT FINAL");
      const list = screen.queryByTestId("legal-missing");
      if (missing.length === 0) expect(list).toBeNull();
      else expect(within(list!).getAllByRole("listitem").map((li) => li.textContent)).toEqual(missing.map((m) => operatorFieldLabels[m]));
      if (!legalDetails.legalWordingConfirmed) expect(within(screen.getByTestId("legal-pending")).getAllByRole("listitem").map((li) => li.textContent)).toEqual([...pendingConfirmations]);
    }
  });

  it("invents nothing: with nothing supplied it contains no email address, address or operator identity", () => {
    const nothing: LegalDetails = { ...legalDetails, operatorName: null, registeredAddress: null, operatorLocation: null, supportEmail: null, governingLaw: null, refundTerms: null, liabilityTerms: null, dataProtectionStatement: null, effectiveDate: null, legalWordingConfirmed: false };
    const { container } = page.render(nothing);
    const text = container.textContent ?? "";
    expect(text).not.toMatch(/[\w.+-]+@[\w-]+\.[\w.]+/);
    expect(container.querySelector("a[href^='mailto:']")).toBeNull();
    expect(text).not.toMatch(/\b(Inc|Ltd|LLC|GmbH|S\.A\.R\.L|Limited)\b\.?/);
    expect(text).not.toMatch(/governed by|liability for|registered (office|address)|effective \d/i);
    expect(screen.getByTestId("legal-incomplete")).toBeTruthy();
  });

  it("keeps saying NOT FINAL, and labels the operator's wording as a draft, while that wording is not confirmed", () => {
    const { container } = page.render({ ...supplied, legalWordingConfirmed: false });
    expect(screen.getByTestId("legal-incomplete").textContent).toContain("NOT FINAL");
    expect(screen.queryByTestId("legal-missing")).toBeNull();
    const drafted = requiredByPage[page.id].filter((f) => ["governingLaw", "liabilityTerms", "dataProtectionStatement", "refundTerms"].includes(f)).length;
    expect(container.querySelectorAll("[data-testid='legal-draft']").length).toBe(drafted);
  });

  it("shows supplied details exactly as given and then no longer says it is not final", () => {
    const { container } = page.render(supplied);
    expect(screen.queryByTestId("legal-incomplete")).toBeNull();
    expect(container.querySelector("[data-testid='legal-draft']")).toBeNull();
    const text = container.textContent ?? "";
    for (const field of requiredByPage[page.id]) {
      if (field === "effectiveDate") expect(text).toContain("Effective 2030-01-01");
      else if (field === "operatorName" || field === "registeredAddress") expect(text).toContain(String(supplied[field]));
      else if (field === "supportEmail") expect(container.querySelector("a[href='mailto:support@example.test']")).not.toBeNull();
      else for (const p of paragraphs(String(supplied[field]))) expect(text).toContain(p);
    }
  });
});

describe("pages that state prices or payments", () => {
  it("carry the tax disclosure and link to the policies", () => {
    for (const page of pages.filter((p) => p.id === "terms" || p.id === "refunds")) {
      const { container } = page.render();
      expect(container.textContent).toContain(taxNotice);
      cleanup();
    }
    expect(taxNotice).toBe("Prices are in US dollars. Applicable taxes may be calculated at checkout, based on your location.");
  });

  it("explain cancellation and plan changes exactly as the billing code behaves", () => {
    const { container } = pages.find((p) => p.id === "refunds")!.render();
    const text = container.textContent ?? "";
    expect(text).toMatch(/choosing the Free plan/);
    expect(text).toMatch(/keep your paid plan until the end of the period/);
    expect(text).toMatch(/Upgrading.*immediately.*prorated.*only if the payment succeeds/);
    expect(text).toMatch(/Downgrading.*end of the period you paid for/);
    expect(text).toMatch(/full refund or a chargeback is approved, the paid plan ends/);
  });

  it("state backup retention and hosting regions as configured on the hosted platform (verified 2026-12-11)", () => {
    const { container } = pages.find((p) => p.id === "privacy")!.render();
    const text = container.textContent ?? "";
    expect(text).toMatch(/14 most recent daily backups/);   // AWID_BACKUP_KEEP default, deploy-vm/awid-db-backup.sh
    expect(text).toMatch(/deleted 45 days after they are made/);   // storage lifecycle rule expire-45-days
    expect(text).toMatch(/recover a deleted copy for 14 days/);   // blob soft delete, 14 days
    expect(text).toMatch(/up to 59 days/);
    expect(text).toMatch(/Denmark East region.*Germany West Central region/);
  });
});

describe("Paddle's Merchant of Record statement and the policy version", () => {
  // Pinned here as a literal, independent of legal.ts: it is Paddle's wording (seller handbook, "Our policies"), and a change to it must be a deliberate edit of this test too.
  const paddleStatement = "Our order process is conducted by our online reseller Paddle.com. Paddle.com is the Merchant of Record for all our orders. Paddle provides all customer service inquiries and handles returns.";

  it("is on the Terms page word for word, in a paragraph of its own", () => {
    expect(merchantOfRecordStatement).toBe(paddleStatement);
    pages[0].render();
    expect(screen.getByTestId("merchant-of-record").textContent).toBe(paddleStatement);
    expect(screen.getByTestId("merchant-of-record").tagName).toBe("P");
  });

  it("is on the Terms page whether or not the operator's details are supplied", () => {
    for (const details of [undefined, supplied]) {
      pages[0].render(details);
      expect(screen.getByTestId("merchant-of-record").textContent).toBe(paddleStatement);
      cleanup();
    }
  });

  it("shows the version a purchase is accepted under on the Terms and the Refund policy, and says that acceptance is recorded", () => {
    expect(policyVersion).toMatch(/^\d{4}-\d{2}-\d{2}(\.\d+)?$/);   // the date of the version, with .2, .3 ... for a second revision on the same day
    for (const id of ["terms", "refunds"] as const) {
      pages.find((p) => p.id === id)!.render();
      expect(screen.getByTestId("policy-version").textContent).toBe(`Version ${policyVersion}`);
      cleanup();
    }
    for (const id of ["privacy", "contact"] as const) {
      pages.find((p) => p.id === id)!.render();
      expect(screen.queryByTestId("policy-version")).toBeNull();
      cleanup();
    }
    const terms = pages[0].render().container.textContent ?? "";
    expect(terms).toMatch(/you are asked to accept these Terms and the Refund and cancellation policy; payment cannot start until you do/);
    expect(terms).toMatch(/records the version you accepted and the time/);
    expect(pages[1].render().container.textContent).toMatch(/Acceptance of the Terms:.*the version you accepted, the plan and the time/);
  });

  it("publishes the operator's details as final: nothing missing, no NOT FINAL notice or draft labels, and the effective date shown", () => {
    expect(missingLegalDetails()).toEqual([]);
    expect(legalDetails.legalWordingConfirmed).toBe(true);
    expect(legalDetails.effectiveDate).toBe("2026-12-28");
    for (const page of pages) {
      const { container } = page.render();
      expect(screen.queryByTestId("legal-incomplete")).toBeNull();
      expect(screen.queryByTestId("legal-draft")).toBeNull();
      expect(container.textContent).not.toMatch(/NOT FINAL/);
      expect(container.textContent).toContain("Effective 2026-12-28");
      expect(container.textContent).not.toContain("Massaalkhayr");   // the website names the owner by the name the operator chose to publish
      cleanup();
    }
    const contact = pages[3].render().container;
    expect(contact.textContent).toContain("Badreddine (an individual, trading as AWID), Avenue Bouregrag, Sala Al Jadida, Morocco");
    expect(contact.querySelector("a[href='mailto:support@awid.dev']")).not.toBeNull();
    cleanup();
    const terms = pages[0].render().container.textContent ?? "";
    expect(terms).toMatch(/governed by the law of the Kingdom of Morocco/);
    expect(terms).toMatch(/cannot legally be limited or excluded/);
    cleanup();
    const refunds = pages[2].render().container.textContent ?? "";
    expect(refunds).toMatch(/Law No\. 31-08/);
    expect(refunds).not.toMatch(/no refunds/i);
    cleanup();
    const privacy = pages[1].render().container.textContent ?? "";
    expect(privacy).toMatch(/Law No\. 09-08/);
    expect(privacy).toMatch(/CNDP/);
    expect(privacy).not.toMatch(/GDPR[- ]compliant|compliant with the GDPR/i);
  });
});

describe("the links", () => {
  it("lists the four pages, once, with the addresses the router serves", () => {
    expect(legalLinks.map((l) => l.to)).toEqual([legalPaths.terms, legalPaths.privacy, legalPaths.refunds, legalPaths.contact]);
    expect(legalLinks.map((l) => l.label)).toEqual(["Terms and Conditions", "Privacy Policy", "Refund and cancellation policy", "Contact"]);
  });

  it("appear in the footer of the landing page and of the public pages, and on the sign-in page", async () => {
    signedOut();
    const landing = render(<MemoryRouter><AuthProvider><LandingPage /></AuthProvider></MemoryRouter>);
    const footer = landing.container.querySelector("footer")!;
    for (const link of legalLinks) expect(within(footer as HTMLElement).getByRole("link", { name: link.label }).getAttribute("href")).toBe(link.to);
    expect(within(footer as HTMLElement).getByRole("link", { name: "GitHub" }).getAttribute("href")).toBe("https://github.com/B4drEddine0/AWID");
    cleanup();

    const terms = pages[0].render();
    const publicFooter = terms.container.querySelector("footer")!;
    for (const link of legalLinks) expect(within(publicFooter as HTMLElement).getByRole("link", { name: link.label }).getAttribute("href")).toBe(link.to);
    expect(within(publicFooter as HTMLElement).getByRole("link", { name: "GitHub" }).getAttribute("href")).toBe("https://github.com/B4drEddine0/AWID");
    cleanup();

    renderApp("/login");
    const legal = await screen.findByRole("navigation", { name: "Legal" });
    for (const link of legalLinks) expect(within(legal).getByRole("link", { name: link.label }).getAttribute("href")).toBe(link.to);
  });
});

describe("the routes", () => {
  it.each([
    [legalPaths.terms, "Terms and Conditions"], [legalPaths.privacy, "Privacy Policy"], [legalPaths.refunds, "Refund and cancellation policy"], [legalPaths.contact, "Contact"],
  ])("serves %s publicly, without signing in", async (path, title) => {
    renderApp(path);
    expect(await screen.findByRole("heading", { level: 1, name: title })).toBeTruthy();
    expect(screen.getByTestId("where").textContent).toBe(path);
  });

  it("leads /security, the address security.txt advertises, to the security section of the contact page", async () => {
    renderApp(legalPaths.security);
    expect(await screen.findByRole("heading", { level: 2, name: "Report a security problem" })).toBeTruthy();
    expect(screen.getByTestId("where").textContent).toBe("/contact#security");
    const link = screen.getByRole("link", { name: /private vulnerability reporting/ });
    expect(link.getAttribute("href")).toBe(legalDetails.securityReportUrl);
  });
});
