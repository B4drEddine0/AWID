import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { CommandBlock, ConfirmButton, CopyButton, ThemeToggle, usePolling } from "./components/ui";
import { applyTheme, readTheme, saveTheme } from "./theme";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  saveTheme("system");
});

function stubClipboard(writeText: (value: string) => Promise<void>) {
  Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true });
}

describe("CopyButton", () => {
  it("copies the value and announces it", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    stubClipboard(writeText);
    render(<CopyButton value="https://demo.awid.dev" />);
    fireEvent.click(screen.getByRole("button", { name: /Copy/ }));
    await waitFor(() => expect(screen.getAllByText("Copied").length).toBeGreaterThan(0));
    expect(writeText).toHaveBeenCalledWith("https://demo.awid.dev");
  });

  it("says so when the clipboard is unavailable", async () => {
    stubClipboard(() => Promise.reject(new Error("denied")));
    render(<CopyButton value="secret" />);
    fireEvent.click(screen.getByRole("button", { name: /Copy/ }));
    await waitFor(() => expect(screen.getAllByText("Copy failed").length).toBeGreaterThan(0));
  });
});

describe("CommandBlock", () => {
  it("copies the command without the prompt", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    stubClipboard(writeText);
    render(<CommandBlock command={"awid login\nawid http 3000"} />);
    fireEvent.click(screen.getByRole("button", { name: /Copy command/ }));
    await waitFor(() => expect(writeText).toHaveBeenCalledWith("awid login\nawid http 3000"));
  });
});

describe("ConfirmButton", () => {
  it("asks before acting and can be cancelled", async () => {
    const onConfirm = vi.fn();
    render(<ConfirmButton label="Stop" confirmLabel="Stop tunnel" message="The CLI will reconnect." onConfirm={onConfirm} />);
    fireEvent.click(screen.getByRole("button", { name: "Stop" }));
    expect(screen.getByText("The CLI will reconnect.")).toBeTruthy();
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "Stop tunnel" }));
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(onConfirm).not.toHaveBeenCalled();
    expect(screen.queryByText("The CLI will reconnect.")).toBeNull();
  });

  it("runs the action once confirmed", async () => {
    const onConfirm = vi.fn().mockResolvedValue(undefined);
    render(<ConfirmButton label="Revoke" message="Tunnels using it disconnect." onConfirm={onConfirm} />);
    fireEvent.click(screen.getByRole("button", { name: "Revoke" }));
    fireEvent.keyDown(screen.getByRole("group", { name: "Revoke" }), { key: "Escape" });
    expect(onConfirm).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Revoke" }));
    fireEvent.click(screen.getAllByRole("button", { name: "Revoke" }).at(-1)!);
    await waitFor(() => expect(onConfirm).toHaveBeenCalledTimes(1));
  });
});

describe("theme", () => {
  it("defaults to the system theme and remembers an explicit choice", () => {
    expect(readTheme()).toBe("system");
    saveTheme("dark");
    expect(readTheme()).toBe("dark");
    expect(document.documentElement.dataset.theme).toBe("dark");
    saveTheme("system");
    expect(document.documentElement.hasAttribute("data-theme")).toBe(false);
  });

  it("still applies when storage is unavailable", () => {
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new Error("blocked"); });
    saveTheme("light");
    expect(document.documentElement.dataset.theme).toBe("light");
    applyTheme("system");
  });

  it("marks the current choice as pressed", () => {
    render(<ThemeToggle />);
    fireEvent.click(screen.getByRole("button", { name: "Dark theme" }));
    expect(screen.getByRole("button", { name: "Dark theme" }).getAttribute("aria-pressed")).toBe("true");
    expect(screen.getByRole("button", { name: "Use system theme" }).getAttribute("aria-pressed")).toBe("false");
  });
});

describe("usePolling", () => {
  function Poller({ onTick }: { onTick: () => void }) {
    usePolling(onTick, 1000);
    return null;
  }

  it("pauses while the tab is hidden and refreshes when it returns", () => {
    vi.useFakeTimers();
    let state: DocumentVisibilityState = "visible";
    vi.spyOn(document, "visibilityState", "get").mockImplementation(() => state);
    const onTick = vi.fn();
    render(<Poller onTick={onTick} />);
    vi.advanceTimersByTime(3000);
    expect(onTick).toHaveBeenCalledTimes(3);

    state = "hidden";
    document.dispatchEvent(new Event("visibilitychange"));
    vi.advanceTimersByTime(5000);
    expect(onTick).toHaveBeenCalledTimes(3);

    state = "visible";
    document.dispatchEvent(new Event("visibilitychange"));
    expect(onTick).toHaveBeenCalledTimes(4);
    vi.advanceTimersByTime(1000);
    expect(onTick).toHaveBeenCalledTimes(5);
    vi.useRealTimers();
  });
});
