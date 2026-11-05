import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Experience } from "./site/experience/Experience";

afterEach(cleanup);

// jsdom has no WebGL, so these run the demo without its 3D scene, on timers alone.
describe("landing demo", () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });

  const terminal = () => screen.getByLabelText("Demo terminal: type a command and press Enter");
  const type = (cmd: string) => {
    fireEvent.change(terminal(), { target: { value: cmd } });
    fireEvent.submit(terminal().closest("form")!);
  };
  const wait = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });

  it("says it is a simulation", () => {
    render(<Experience />);
    expect(screen.getByText(/simulated in your browser, nothing is connected/)).toBeTruthy();
    expect(screen.getByText("No public address yet")).toBeTruthy();
  });

  it("opens a tunnel from the terminal and serves a visitor through it", async () => {
    render(<Experience />);
    type("awid http 3000");
    await wait(3000);
    expect(screen.getByText("Tunnel status: online (temporary)")).toBeTruthy();
    expect(screen.getByText("https://random.awid.dev")).toBeTruthy();
    expect(screen.getByRole("status").textContent).toMatch(/simulation; nothing on your computer is connected/);

    fireEvent.click(screen.getByRole("button", { name: "Open the page" }));
    await wait(3000);
    expect(screen.getByText("Hello from localhost")).toBeTruthy();
    expect(screen.getByText("200 OK")).toBeTruthy();
    expect(screen.getByText(/GET {5}\/ +200/, { normalizer: (s) => s })).toBeTruthy();

    // Links inside the visitor's page are further requests through the tunnel.
    fireEvent.click(screen.getByRole("button", { name: "/api/health" }));
    await wait(3000);
    expect(screen.getByText(/"status": "ok"/)).toBeTruthy();
    expect(screen.getByRole("status").textContent).toMatch(/^GET \/api\/health returned 200 OK/);
  });

  it("uses the port you type", async () => {
    render(<Experience />);
    type("awid http 8080");
    await wait(3000);
    expect(screen.getByText("    -> http://localhost:8080", { normalizer: (s) => s })).toBeTruthy();
  });

  it("stops on Ctrl+C", async () => {
    render(<Experience />);
    type("awid http 3000");
    await wait(3000);
    fireEvent.keyDown(terminal(), { key: "c", ctrlKey: true });
    expect(screen.getByText("No public address yet")).toBeTruthy();
    expect(screen.getByRole("status").textContent).toMatch(/stopped/);
  });

  it("explains what it cannot do", () => {
    render(<Experience />);
    type("awid login");
    expect(screen.getByText(/not part of this demo/)).toBeTruthy();
    type("rm -rf /");
    expect(screen.getByText(/'rm -rf \/' is not part of this demo/)).toBeTruthy();
    type("help");
    expect(screen.getByText(/This is a simulated terminal/)).toBeTruthy();
  });
});
