import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { stopMessage, TunnelTable } from "./pages/TunnelsPage";
import { TokensPage } from "./pages/TokensPage";
import { subdomainError } from "./pages/ProjectsPage";
import { api, ApiError, toError, type Token } from "./api";
import { dailyTotals, formatBytes, formatRelative } from "./format";
import { safeNext } from "./pages/AuthPages";
import { summarize, UsagePage } from "./pages/UsagePage";
import { RequestsChart } from "./components/RequestsChart";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("format", () => {
  it("formats bytes", () => {
    expect(formatBytes(512)).toBe("512 B");
    expect(formatBytes(1536)).toBe("1.5 KB");
    expect(formatBytes(20 * 1024 * 1024)).toBe("20 MB");
  });

  it("formats relative times", () => {
    const now = new Date("2026-10-28T12:00:00Z");
    expect(formatRelative(null, now)).toBe("never");
    expect(formatRelative("2026-10-28T11:59:30Z", now)).toBe("just now");
    expect(formatRelative("2026-10-28T11:00:00Z", now)).toBe("1 h ago");
    expect(formatRelative("2026-10-28T11:45:00Z", now)).toBe("15 min ago");
  });

  it("fills missing days with zero and sums subdomains", () => {
    const totals = dailyTotals(
      [
        { day: "2026-10-27", requests: 2 },
        { day: "2026-10-27", requests: 3 },
        { day: "2026-10-25", requests: 1 },
      ],
      4,
      new Date("2026-10-28T09:00:00Z"),
    );
    expect(totals).toEqual([
      { day: "2026-10-25", requests: 1 },
      { day: "2026-10-26", requests: 0 },
      { day: "2026-10-27", requests: 5 },
      { day: "2026-10-28", requests: 0 },
    ]);
  });
});

describe("safeNext", () => {
  it("only allows same-site relative paths", () => {
    expect(safeNext("/tokens")).toBe("/tokens");
    expect(safeNext("/activate?code=ABCD-EFGH")).toBe("/activate?code=ABCD-EFGH");
    expect(safeNext("/dashboard/tokens")).toBe("/dashboard/tokens");
    expect(safeNext("//evil.example")).toBe("/dashboard");
    expect(safeNext("/\\evil.example")).toBe("/dashboard");
    expect(safeNext("https://evil.example")).toBe("/dashboard");
    expect(safeNext(null)).toBe("/dashboard");
  });
});

describe("api", () => {
  it("sends the CSRF header and JSON body", async () => {
    const fetchMock = vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ id: "1" }), { status: 201 }));
    await api.createProject("Site");
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("/api/projects");
    expect(init?.method).toBe("POST");
    expect((init?.headers as Record<string, string>)["X-Awid-Csrf"]).toBe("1");
    expect(init?.credentials).toBe("same-origin");
    expect(init?.body).toBe(JSON.stringify({ name: "Site" }));
  });

  it("surfaces the first validation message", async () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValue(
      new Response(JSON.stringify({ title: "One or more validation errors occurred.", errors: { email: ["An account with this email already exists."] } }), { status: 400 }),
    );
    const error = await api.register("a@example.com", "long enough!").catch((e) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect(error.message).toBe("An account with this email already exists.");
    expect(error.fieldErrors.email).toHaveLength(1);
  });

  it("maps status codes to friendly messages", () => {
    expect(toError(401, undefined).message).toBe("Please sign in.");
    expect(toError(429, {}).message).toMatch(/Too many requests/);
  });
});

describe("usage", () => {
  it("summarizes per subdomain, busiest first", () => {
    const rows = summarize([
      { day: "2026-10-27", subdomain: "a", requests: 1, errors: 0, bytesIn: 1, bytesOut: 2 },
      { day: "2026-10-28", subdomain: "b", requests: 5, errors: 1, bytesIn: 1, bytesOut: 2 },
      { day: "2026-10-28", subdomain: "a", requests: 2, errors: 1, bytesIn: 1, bytesOut: 2 },
    ]);
    expect(rows.map((r) => [r.subdomain, r.requests, r.errors])).toEqual([["b", 5, 1], ["a", 3, 1]]);
  });

  it("renders one accessible bar per day", () => {
    render(<RequestsChart points={[{ day: "2026-10-27", requests: 3 }, { day: "2026-10-28", requests: 0 }]} />);
    expect(screen.getByRole("button", { name: "2026-10-27: 3 requests" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "2026-10-28: 0 requests" })).toBeTruthy();
  });
});

describe("tunnels", () => {
  it("explains that a running CLI reconnects unless its token is revoked", () => {
    const tunnel = { tunnelId: "t1", subdomain: "demo", publicUrl: "https://demo.awid.dev", connectedAt: "2026-11-04T10:00:00Z", requests: 3, inFlight: 0, tokenId: "k1" };
    const token = { id: "k1", name: "laptop", prefix: "mt_abc", createdAt: "", expiresAt: null, lastUsedAt: null, revokedAt: null, active: true };
    expect(stopMessage(tunnel, token)).toMatch(/reconnects within seconds, because the access token "laptop" is still valid/);
    expect(stopMessage(tunnel, token)).toMatch(/revoke the token/);
    expect(stopMessage({ ...tunnel, tokenId: null }, undefined)).toMatch(/because its access token is still valid/);
  });

  it("stops a tunnel only after inline confirmation", async () => {
    const onStop = vi.fn().mockResolvedValue(undefined);
    const tunnel = { tunnelId: "t1", subdomain: "demo", publicUrl: "https://demo.awid.dev", connectedAt: "2026-11-04T10:00:00Z", requests: 3, inFlight: 0, tokenId: null };
    render(<TunnelTable tunnels={[tunnel]} onStop={onStop} />);
    fireEvent.click(screen.getByRole("button", { name: "Stop" }));
    expect(onStop).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Stop tunnel" }));
    await waitFor(() => expect(onStop).toHaveBeenCalledWith(tunnel));
  });
});

describe("tokens page", () => {
  it("shows a new secret once, then lists active and revoked tokens apart", async () => {
    const active = { id: "k1", name: "laptop", prefix: "mt_abc", createdAt: "2026-11-01T10:00:00Z", expiresAt: null, lastUsedAt: null, revokedAt: null, active: true };
    const revoked = { ...active, id: "k2", name: "old-ci", revokedAt: "2026-11-02T10:00:00Z", active: false };
    let list: Token[] = [revoked];
    vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
      if (String(input) === "/api/tokens" && init?.method === "POST") { list = [active, revoked]; return new Response(JSON.stringify({ token: active, secret: "mt_abc_secretvalue" }), { status: 201 }); }
      return new Response(JSON.stringify(list), { status: 200 });
    });
    render(<TokensPage />);
    expect(await screen.findByText("Revoked and expired (1)")).toBeTruthy();
    fireEvent.change(screen.getByLabelText(/^Name/), { target: { value: "laptop" } });
    fireEvent.click(screen.getByRole("button", { name: "Create token" }));
    expect(await screen.findByText("mt_abc_secretvalue")).toBeTruthy();
    expect(await screen.findByText("Active tokens (1)")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "I have stored it" }));
    expect(screen.queryByText("mt_abc_secretvalue")).toBeNull();
  });
});

describe("projects", () => {
  it("validates subdomain names like the API", () => {
    expect(subdomainError("my-app")).toBeNull();
    expect(subdomainError("ab")).toMatch(/3-63/);
    expect(subdomainError("-app")).toMatch(/hyphen/);
    expect(subdomainError("My_App")).not.toBeNull();
  });
});

describe("usage page", () => {
  it("reloads for the chosen period", async () => {
    const fetchMock = vi.spyOn(globalThis, "fetch").mockImplementation(async () => new Response(JSON.stringify([{ day: "2026-11-04", subdomain: "demo", requests: 4, errors: 1, bytesIn: 10, bytesOut: 2048 }]), { status: 200 }));
    render(<UsagePage />);
    expect(await screen.findByRole("rowheader", { name: "demo" })).toBeTruthy();
    expect(String(fetchMock.mock.calls[0][0])).toBe("/api/usage?days=30");
    fireEvent.click(screen.getByLabelText("90 days"));
    await waitFor(() => expect(String(fetchMock.mock.calls.at(-1)![0])).toBe("/api/usage?days=90"));
  });
});

describe("api error code", () => {
  it("extracts machine-readable code from problem extensions", () => {
    const error = toError(403, { title: "Email verification required.", code: "EMAIL_NOT_VERIFIED" });
    expect(error.code).toBe("EMAIL_NOT_VERIFIED");
    expect(error.status).toBe(403);
  });

  it("code is undefined when absent from the problem details", () => {
    const error = toError(400, { title: "Bad request." });
    expect(error.code).toBeUndefined();
  });
});
