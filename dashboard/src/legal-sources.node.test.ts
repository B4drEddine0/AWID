import { spawnSync } from "node:child_process";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import { legalPaths } from "./routes";
import { legalDetails, missingLegalDetails, pendingConfirmations, policyVersion, retention } from "./site/legal";
import { legalLinks } from "./site/LegalLinks";

// These tests read files of the repository with Node, so this file is excluded from the application's type-check (tsconfig.json) and is run by vitest only.
// The tests run from the dashboard folder (npm test); the repository root is its parent.
const root = (path: string) => resolve(process.cwd(), "..", path);
const read = (path: string) => readFileSync(root(path), "utf-8");
const dashboard = (path: string) => resolve(process.cwd(), path);

describe("the facts the legal pages rest on", () => {
  it("names only what the repository itself states", () => {
    expect(read("NOTICE")).toContain(legalDetails.projectOwner);
    expect(read("README.md")).toContain(legalDetails.repositoryUrl.replace("https://", ""));
    expect(legalDetails.issuesUrl).toBe(`${legalDetails.repositoryUrl}/issues`);
    expect(legalDetails.securityReportUrl).toBe(`${legalDetails.repositoryUrl}/security/advisories/new`);
    expect(legalDetails.securityPolicyUrl).toBe(`${legalDetails.repositoryUrl}/blob/main/SECURITY.md`);
    expect(existsSync(root("SECURITY.md"))).toBe(true);
    expect(read("SECURITY.md")).toContain("Report a vulnerability");
    expect(read("LICENSE")).toContain("Apache License");
    expect(legalDetails.codeLicence).toBe("Apache License 2.0");
  });

  it("states the retention periods the code applies", () => {
    const options = read("Awid.ControlPlane/ControlPlaneOptions.cs");
    expect(Number(/UsageRetentionDays \{ get; set; \} = (\d+)/.exec(options)?.[1])).toBe(retention.usageDays);
    expect(Number(/AuditRetentionDays \{ get; set; \} = (\d+)/.exec(options)?.[1])).toBe(retention.auditDays);
    expect(Number(/SessionLifetime \{ get; set; \} = TimeSpan\.FromDays\((\d+)\)/.exec(options)?.[1])).toBe(retention.sessionLifetimeDays);
    const purge = read("Awid.ControlPlane/Services/UsageStore.cs");
    expect(Number(/UserSessions\.Where\(s => s\.ExpiresAt < now\.AddDays\(-(\d+)\)\)/.exec(purge)?.[1])).toBe(retention.sessionKeptAfterExpiryDays);
    expect(Number(/DeviceAuthorizations\.Where\(d => d\.ExpiresAt < now\.AddDays\(-(\d+)\)\)/.exec(purge)?.[1])).toBe(retention.loginCodeKeptAfterExpiryDays);
  });

  it("uses no analytics, advertising or tracking script, as the privacy page says", () => {
    const index = readFileSync(dashboard("index.html"), "utf-8");
    expect(index).not.toMatch(/google-analytics|googletagmanager|gtag\(|plausible|segment\.com|mixpanel|hotjar|posthog|matomo|fullstory/i);
    const manifest = JSON.parse(readFileSync(dashboard("package.json"), "utf-8")) as { dependencies?: Record<string, string> };
    expect(Object.keys(manifest.dependencies ?? {}).filter((n) => /analytics|tracking|mixpanel|segment|posthog|sentry/i.test(n))).toEqual([]);
  });

  it("describes the Merchant-of-Record payment flow the code implements", () => {
    // The checkout is Paddle's and cards are typed only there (CheckoutPage opens Paddle.js; the server never receives card data).
    expect(read("dashboard/src/pages/CheckoutPage.tsx")).toContain("AWID never sees your card details.");
    expect(read("Awid.Gateway/Billing/BillingService.cs")).toContain("a downgrade is scheduled for the end of the paid period");
  });
});

describe("the policy version a purchase is accepted under", () => {
  it("is the same in the dashboard and in the server, which refuses any other and records the one it accepted", () => {
    const server = read("Awid.Gateway/Billing/BillingPolicy.cs");
    expect(/public const string Version = "([^"]+)";/.exec(server)?.[1]).toBe(policyVersion);
    expect(/public const string Documents = "([^"]+)";/.exec(server)?.[1]).toBe("terms,refund-policy");
    const service = read("Awid.Gateway/Billing/BillingService.cs");
    // Both purchase paths (a first paid plan, and a charged upgrade) check the acceptance before anything is created or the provider is asked.
    expect(service.match(/AcceptanceRequired\(acceptedPolicyVersion\) is \{ \} notAccepted/g)?.length).toBe(2);
    expect(service).toContain("StringComparison.Ordinal");
    expect(read("Awid.Gateway/Billing/BillingEndpoints.cs")).toContain('"acceptance_required" => Results.ValidationProblem');
  });

  it("is sent by the billing page only with a purchase, and that page is the only place that starts one", () => {
    expect(read("dashboard/src/pages/BillingPage.tsx")).toContain("api.changePlan(plan.id, purchase ? policyVersion : undefined)");
    const callers = ["pages", "components", "site", "admin"].flatMap((dir) => readdirSync(dashboard(`src/${dir}`)).filter((f) => f.endsWith(".tsx")).map((f) => `src/${dir}/${f}`))
      .filter((f) => /\bapi\.changePlan\(/.test(readFileSync(dashboard(f), "utf-8")));
    expect(callers).toEqual(["src/pages/BillingPage.tsx"]);
  });
});

describe("the operator's details", () => {
  it("is what `npm run check:legal` reports", () => {
    const run = spawnSync(process.execPath, ["scripts/check-legal.mjs"], { cwd: dashboard(""), encoding: "utf-8" });
    const missing = missingLegalDetails();
    expect(run.status).toBe(missing.length === 0 && legalDetails.legalWordingConfirmed ? 0 : 1);
    for (const field of missing) expect(run.stdout).toContain(field);
    if (!legalDetails.legalWordingConfirmed) for (const item of pendingConfirmations) expect(run.stdout).toContain(item);
  });
});

describe("the links and routes", () => {
  it("are also in the signed-in dashboard, and the contact page is reachable in one click from every footer", () => {
    expect(read("dashboard/src/components/Layout.tsx")).toContain("<LegalLinks");
    expect(legalLinks.some((l) => l.to === "/contact")).toBe(true);
  });

  it("leads security.txt's contact address to a page that exists", () => {
    expect(read("Awid.Gateway/GatewayApplication.cs")).toContain("Contact: {baseUrl}/security");
    expect(legalPaths.security).toBe("/security");
    expect(read("dashboard/src/App.tsx")).toContain("legalPaths.security");
  });

  it("are listed in the sitemap and not hidden from crawlers", () => {
    const sitemap = readFileSync(dashboard("public/sitemap.xml"), "utf-8");
    for (const path of [legalPaths.terms, legalPaths.privacy, legalPaths.refunds, legalPaths.contact]) expect(sitemap).toContain(`<loc>https://awid.dev${path}</loc>`);
    expect(readFileSync(dashboard("public/robots.txt"), "utf-8")).not.toMatch(/Disallow:\s*\/(terms|privacy|refund-policy|contact)/);
  });
});
