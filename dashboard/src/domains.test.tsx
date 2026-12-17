import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import type { CustomDomain, DomainList } from "./api";
import { DomainsSection, httpsText } from "./components/Domains";

const ID = "a1".repeat(16);
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
type Handler = (init?: RequestInit) => Response | Promise<Response>;

function gateway(routes: Record<string, Handler>) {
  return vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const key = `${init?.method ?? "GET"} ${String(input)}`;
    const handler = routes[key];
    if (!handler) throw new Error(`unexpected request: ${key}`);
    return handler(init);
  });
}

const domain = (over: Partial<CustomDomain> = {}): CustomDomain => ({
  id: "d1", deploymentId: ID, hostname: "shop.example.com", status: "pending_verification", apex: false, createdAt: "2026-12-01T10:00:00Z", verifiedAt: null,
  activatedAt: null, lastCheckedAt: null, problem: null, certificateStatus: "none", certificateNotAfter: null, certificateCheckedAt: null, certificateDetail: null,
  httpsReady: false, url: null,
  records: [
    { purpose: "ownership", type: "TXT", name: "_awid-challenge.shop.example.com", value: "awid-domain-verification=tok123", note: "Proves the domain is yours." },
    { purpose: "routing", type: "CNAME", name: "shop.example.com", value: "my-app.awid.tech", note: null },
  ],
  ...over,
});
const list = (domains: CustomDomain[], over: Partial<DomainList> = {}): DomainList => ({ available: true, used: domains.length, max: 3, domains, ...over });
const listKey = `GET /api/deploy/deployments/${ID}/domains`;

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

describe("the Domains card", () => {
  it("shows the exact DNS records of a pending domain and what to fix", async () => {
    gateway({ [listKey]: () => json(list([domain({ problem: "No TXT record _awid-challenge.shop.example.com with the verification value was found yet." })])) });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    expect(await screen.findByText("Waiting for the TXT record")).toBeTruthy();
    expect(screen.getByText("_awid-challenge.shop.example.com")).toBeTruthy();
    expect(screen.getByText("awid-domain-verification=tok123")).toBeTruthy();
    expect(screen.getByText("my-app.awid.tech")).toBeTruthy();
    expect(screen.getByText(/No TXT record/)).toBeTruthy();
    expect(screen.getByText(/1 of 3 custom domains in use/)).toBeTruthy();
    expect(screen.queryByRole("link", { name: "shop.example.com" })).toBeNull();   // never a link before HTTPS is ready
  });

  it("links the domain only once a trusted certificate is served", async () => {
    gateway({ [listKey]: () => json(list([domain({ status: "active", certificateStatus: "pending", certificateDetail: "The certificate is being obtained; this usually takes under a minute." })])) });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    expect(await screen.findByText("Connected")).toBeTruthy();
    expect(screen.getByText(/being obtained/)).toBeTruthy();
    expect(screen.queryByRole("link", { name: "shop.example.com" })).toBeNull();
    expect(screen.queryByText("_awid-challenge.shop.example.com")).toBeNull();   // the records are only shown until connected
    cleanup();

    gateway({ [listKey]: () => json(list([domain({ status: "active", certificateStatus: "issued", certificateNotAfter: "2027-03-01T00:00:00Z", httpsReady: true, url: "https://shop.example.com" })])) });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    const link = await screen.findByRole("link", { name: "shop.example.com" });
    expect(link.getAttribute("href")).toBe("https://shop.example.com");
  });

  it("says what https means in every state and never calls an untrusted certificate ready", () => {
    expect(httpsText(domain())).toMatch(/Not yet/);
    expect(httpsText(domain({ status: "active", certificateStatus: "invalid", certificateDetail: "A browser would reject it: the certificate is not trusted." }))).toMatch(/would reject/);
    expect(httpsText(domain({ status: "active", certificateStatus: "issued" }))).toMatch(/^Ready/);
    expect(httpsText(domain({ status: "active", certificateStatus: "pending" }))).not.toMatch(/Ready/);
  });

  it("adds a domain and shows the server's refusal when the plan has no room", async () => {
    const posted: unknown[] = [];
    let domains: CustomDomain[] = [];
    gateway({
      [listKey]: () => json(list(domains)),
      [`POST /api/deploy/deployments/${ID}/domains`]: (init) => {
        posted.push(JSON.parse(String(init?.body)));
        if (posted.length > 1) return json({ title: "Custom domain limit reached", detail: "Your plan includes up to 1 custom domain, and you have reached it.", status: 409 }, 409);
        domains = [domain()];
        return json(domain(), 201);
      },
    });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    fireEvent.change(await screen.findByLabelText("Domain"), { target: { value: "shop.example.com" } });
    fireEvent.click(screen.getByRole("button", { name: "Add domain" }));
    expect(await screen.findByText("Waiting for the TXT record")).toBeTruthy();
    expect(posted).toEqual([{ hostname: "shop.example.com" }]);

    fireEvent.change(screen.getByLabelText("Domain"), { target: { value: "www.example.com" } });
    fireEvent.click(screen.getByRole("button", { name: "Add domain" }));
    expect(await screen.findByText(/up to 1 custom domain/)).toBeTruthy();
  });

  it("checks the DNS on request", async () => {
    let checks = 0;
    gateway({
      [listKey]: () => json(list([domain({ status: checks > 0 ? "active" : "pending_verification" })])),
      [`POST /api/deploy/deployments/${ID}/domains/d1/verify`]: () => { checks++; return json(domain({ status: "active" })); },
    });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    fireEvent.click(await screen.findByRole("button", { name: "Check DNS now" }));
    await waitFor(() => expect(checks).toBe(1));
    expect(await screen.findByText("Connected")).toBeTruthy();
  });

  it("shows why a domain is suspended, never links it, and resumes it on request", async () => {
    let resumed = 0;
    gateway({
      [listKey]: () => json(list([domain({
        status: resumed > 0 ? "active" : "suspended", verifiedAt: "2026-12-01T10:05:00Z", suspension: resumed > 0 ? null : "plan_limit",
        suspensionDetail: resumed > 0 ? null : "your plan includes fewer custom domains than you have. It is kept with all its settings; suspend another domain and resume this one, or move to a larger plan.",
      })])),
      [`POST /api/deploy/deployments/${ID}/domains/d1/resume`]: () => { resumed++; return json(domain({ status: "active" })); },
    });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    expect(await screen.findByText("Suspended (not served)")).toBeTruthy();
    expect(screen.getByText(/Beyond your plan's allowance/)).toBeTruthy();
    expect(screen.getByText(/kept with all its settings/)).toBeTruthy();
    expect(screen.getByText("Not served while the domain is suspended.")).toBeTruthy();
    expect(screen.queryByText("_awid-challenge.shop.example.com")).toBeNull();   // nothing to create: it is verified
    expect(screen.queryByRole("link", { name: "shop.example.com" })).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Resume" }));
    await waitFor(() => expect(resumed).toBe(1));
    expect(await screen.findByText("Connected")).toBeTruthy();
  });

  it("explains a refused resume in the platform's words and offers no resume for a lost ownership record", async () => {
    gateway({
      [listKey]: () => json(list([
        domain({ status: "suspended", verifiedAt: "2026-12-01T10:05:00Z", suspension: "owner", suspensionDetail: "suspended by you." }),
        domain({ id: "d2", hostname: "lost.example.com", status: "suspended", verifiedAt: "2026-12-01T10:05:00Z", suspension: "ownership_lost", suspensionDetail: "its ownership TXT record is missing." }),
      ])),
      [`POST /api/deploy/deployments/${ID}/domains/d1/resume`]: () => json({ title: "Custom domain limit reached", detail: "Your plan includes up to 1 custom domain, and that many are in use. Suspend or remove another one first; this one stays suspended.", status: 409 }, 409),
    });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    expect(await screen.findByText(/Suspended by you/)).toBeTruthy();
    expect(screen.getByText(/Ownership record missing/)).toBeTruthy();
    expect(screen.getAllByRole("button", { name: "Resume" })).toHaveLength(1);   // the missing record has to come back first
    fireEvent.click(screen.getByRole("button", { name: "Resume" }));
    expect(await screen.findByText(/Suspend or remove another one first/)).toBeTruthy();
  });

  it("lets the owner suspend a connected domain after confirming", async () => {
    const suspended: string[] = [];
    gateway({
      [listKey]: () => json(list([domain({ status: "active", verifiedAt: "2026-12-01T10:05:00Z" })])),
      [`POST /api/deploy/deployments/${ID}/domains/d1/suspend`]: () => { suspended.push("d1"); return json(domain({ status: "suspended", suspension: "owner" })); },
    });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    fireEvent.click(await screen.findByRole("button", { name: "Suspend" }));
    fireEvent.click(await screen.findByRole("button", { name: "Suspend domain" }));
    await waitFor(() => expect(suspended).toEqual(["d1"]));
  });

  it("explains a plan without custom domains, an unverified email and a platform without the feature", async () => {
    gateway({ [listKey]: () => json(list([], { max: 0, used: 0 })) });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    expect(await screen.findByText("Your plan does not include custom domains.")).toBeTruthy();
    expect((screen.getByRole("button", { name: "Add domain" }) as HTMLButtonElement).disabled).toBe(true);
    cleanup();

    gateway({ [listKey]: () => json(list([])) });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified={false} />);
    expect(await screen.findByText("Verify your email address to add a domain.")).toBeTruthy();
    cleanup();

    gateway({ [listKey]: () => json(list([], { available: false })) });
    render(<DomainsSection deploymentId={ID} publicUrl="https://my-app.awid.tech" emailVerified />);
    expect(await screen.findByText(/not available on this platform yet/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Add domain" })).toBeNull();
  });
});
