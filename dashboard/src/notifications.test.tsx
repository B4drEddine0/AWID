import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { api, type DeploymentEvent } from "./api";
import { Notifications } from "./components/Notifications";

const events: DeploymentEvent[] = [
  { id: 2, deploymentId: "a1".repeat(16), deploymentName: "shop", type: "update_failed", actor: "system", message: "Health check failed", createdAt: new Date().toISOString(), severity: "error" },
  { id: 1, deploymentId: "b2".repeat(16), deploymentName: "blog", type: "started", actor: "owner", message: null, createdAt: new Date().toISOString(), severity: "success" },
];

function renderInSidebar() {
  return render(
    <MemoryRouter>
      <aside className="sidebar" data-testid="sidebar"><Notifications /></aside>
    </MemoryRouter>,
  );
}

describe("notifications", () => {
  afterEach(() => {
    cleanup();
    vi.restoreAllMocks();
    localStorage.clear();
  });

  it("opens its panel OUTSIDE the sidebar (rendered into the body), as a labelled dialog, and closes with Escape back to the button", async () => {
    vi.spyOn(api, "recentEvents").mockResolvedValue(events);
    renderInSidebar();

    const button = await screen.findByRole("button", { name: /Notifications/ });
    await waitFor(() => expect(screen.getByLabelText("2 new")).toBeTruthy());
    fireEvent.click(button);

    const panel = screen.getByRole("dialog", { name: "Notifications" });
    expect(screen.getByTestId("sidebar").contains(panel)).toBe(false);   // not clipped by, nor coloured by, the rail
    expect(panel.parentElement).toBe(document.body);
    expect(button.getAttribute("aria-expanded")).toBe("true");
    expect(panel.textContent).toContain("shop");
    expect(panel.textContent).toContain("Health check failed");
    expect(panel.querySelectorAll(".notification.is-new")).toHaveLength(2);
    expect(screen.queryByLabelText("2 new")).toBeNull();                 // opening marks them seen

    fireEvent.keyDown(document, { key: "Escape" });
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(document.activeElement).toBe(button);
  });

  it("has a close button and a clear empty state", async () => {
    vi.spyOn(api, "recentEvents").mockResolvedValue([]);
    renderInSidebar();

    fireEvent.click(await screen.findByRole("button", { name: /Notifications/ }));
    expect(screen.getByText("You are all caught up.")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Close notifications" }));
    expect(screen.queryByRole("dialog")).toBeNull();
  });
});
