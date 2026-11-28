/**
 * Tests for the Turnstile CAPTCHA widget component and its integration into the auth forms.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { TurnstileWidget } from "./components/Turnstile";
import { LoginPage, RegisterPage } from "./pages/AuthPages";
import { AuthProvider } from "./auth";
import { api, ApiError } from "./api";
import type { PublicConfig, User } from "./api";

// ---- Test helpers ----------------------------------------------------------------

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  // Remove any injected script tags between tests.
  document.getElementById("cf-turnstile-script")?.remove();
  delete (window as Window & { turnstile?: unknown }).turnstile;
});

function mockTurnstile(autoToken: string | null = null) {
  const render = vi.fn((_container: HTMLElement, params: {
    sitekey: string;
    callback: (t: string) => void;
    "expired-callback"?: () => void;
    "error-callback"?: (c: string) => void;
  }) => {
    if (autoToken !== null) params.callback(autoToken);
    return "widget-id-1";
  });
  const reset = vi.fn();
  const remove = vi.fn();
  (window as Window & { turnstile: unknown }).turnstile = { render, reset, remove };
  return { render, reset, remove };
}

function stubConfig(config: PublicConfig) {
  vi.spyOn(api, "publicConfig").mockResolvedValue(config);
}

function stubLogin(result: User | Error) {
  vi.spyOn(api, "login").mockImplementation(() =>
    result instanceof Error ? Promise.reject(result) : Promise.resolve(result),
  );
}

function stubRegister(result: User | Error) {
  vi.spyOn(api, "register").mockImplementation(() =>
    result instanceof Error ? Promise.reject(result) : Promise.resolve(result),
  );
}

const fakeUser: User = { id: "u1", email: "user@example.com", displayName: null, createdAt: "2026-01-01T00:00:00Z", emailVerifiedAt: null };

function renderInRouter(element: React.ReactElement) {
  // AuthProvider calls api.me() on mount; stub it to return null (not signed in).
  vi.spyOn(api, "me").mockResolvedValue(null as unknown as User);
  return render(
    <MemoryRouter initialEntries={["/login"]}>
      <AuthProvider>{element}</AuthProvider>
    </MemoryRouter>,
  );
}

// ---- TurnstileWidget unit tests --------------------------------------------------

describe("TurnstileWidget", () => {
  it("renders a container div with accessible label", () => {
    mockTurnstile();
    render(<TurnstileWidget siteKey="1xABCD" onToken={vi.fn()} />);
    expect(screen.getByRole("group", { name: "Security check" })).toBeTruthy();
  });

  it("calls turnstile.render with the site key once the script is ready", () => {
    const { render: cfRender } = mockTurnstile();
    render(<TurnstileWidget siteKey="1xABCD" onToken={vi.fn()} />);
    expect(cfRender).toHaveBeenCalledOnce();
    expect(cfRender.mock.calls[0][1].sitekey).toBe("1xABCD");
  });

  it("fires onToken when Cloudflare calls the callback", () => {
    const onToken = vi.fn();
    mockTurnstile("cf-token-abc");
    render(<TurnstileWidget siteKey="1xABCD" onToken={onToken} />);
    expect(onToken).toHaveBeenCalledWith("cf-token-abc");
  });

  it("fires onExpire when the expired-callback is invoked", () => {
    const onExpire = vi.fn();
    const cfRender = vi.fn((_, params: { "expired-callback"?: () => void }) => {
      params["expired-callback"]?.();
      return "wid";
    });
    (window as Window & { turnstile: unknown }).turnstile = { render: cfRender, reset: vi.fn(), remove: vi.fn() };
    render(<TurnstileWidget siteKey="1xABCD" onToken={vi.fn()} onExpire={onExpire} />);
    expect(onExpire).toHaveBeenCalledOnce();
  });

  it("fires onError when the error-callback is invoked", () => {
    const onError = vi.fn();
    const cfRender = vi.fn((_, params: { "error-callback"?: (c: string) => void }) => {
      params["error-callback"]?.("110200");
      return "wid";
    });
    (window as Window & { turnstile: unknown }).turnstile = { render: cfRender, reset: vi.fn(), remove: vi.fn() };
    render(<TurnstileWidget siteKey="1xABCD" onToken={vi.fn()} onError={onError} />);
    expect(onError).toHaveBeenCalledWith("110200");
  });

  it("removes the widget when the component unmounts", () => {
    const { remove } = mockTurnstile();
    const { unmount } = render(<TurnstileWidget siteKey="1xABCD" onToken={vi.fn()} />);
    unmount();
    expect(remove).toHaveBeenCalledWith("widget-id-1");
  });

  it("injects the Cloudflare script tag when turnstile global is absent", () => {
    // Don't set window.turnstile — simulate script-not-yet-loaded.
    render(<TurnstileWidget siteKey="1xABCD" onToken={vi.fn()} />);
    const script = document.getElementById("cf-turnstile-script") as HTMLScriptElement;
    expect(script).toBeTruthy();
    // Regression: the script URL must use /v0/ — Cloudflare's /v1/ path returns 404.
    expect(script.src).toBe("https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit");
  });

  it("does not inject a second script tag if one is already in the DOM", () => {
    const existing = document.createElement("script");
    existing.id = "cf-turnstile-script";
    document.head.appendChild(existing);
    render(<TurnstileWidget siteKey="1xABCD" onToken={vi.fn()} />);
    expect(document.querySelectorAll("#cf-turnstile-script").length).toBe(1);
  });
});

// ---- LoginPage + Turnstile integration ------------------------------------------

describe("LoginPage — Turnstile disabled", () => {
  beforeEach(() => stubConfig({ turnstileEnabled: false, turnstileSiteKey: "" }));

  it("renders the sign-in button enabled without a CAPTCHA widget", async () => {
    renderInRouter(<LoginPage />);
    // Wait for config to load — button should be enabled once Turnstile is confirmed off.
    const btn = await waitFor(() => screen.getByRole("button", { name: /Sign in/ }));
    expect((btn as HTMLButtonElement).disabled).toBe(false);
    expect(screen.queryByRole("group", { name: "Security check" })).toBeNull();
  });

  it("submits without a turnstileToken", async () => {
    stubLogin(fakeUser);
    renderInRouter(<LoginPage />);
    await waitFor(() => screen.getByRole("button", { name: /Sign in/ }));
    fireEvent.change(screen.getByLabelText("Email"), { target: { value: "u@example.com" } });
    fireEvent.change(screen.getByLabelText("Password"), { target: { value: "hunter2hunter2" } });
    fireEvent.submit(screen.getByRole("button", { name: /Sign in/ }).closest("form")!);
    await waitFor(() => expect(api.login).toHaveBeenCalledWith("u@example.com", "hunter2hunter2", undefined));
  });
});

describe("LoginPage — Turnstile enabled", () => {
  beforeEach(() => stubConfig({ turnstileEnabled: true, turnstileSiteKey: "1xSITEKEY" }));

  it("renders the Turnstile widget and disables submit until a token is received", async () => {
    mockTurnstile(null); // no auto-token
    renderInRouter(<LoginPage />);
    await waitFor(() => screen.getByRole("group", { name: "Security check" }));
    const btn = screen.getByRole("button", { name: /Complete the security check/ });
    expect((btn as HTMLButtonElement).disabled).toBe(true);
  });

  it("enables submit and shows the normal label once a token arrives", async () => {
    mockTurnstile("cf-token-xyz"); // auto-fires callback on render
    renderInRouter(<LoginPage />);
    // 1. Confirm Turnstile is active (widget appeared = config loaded with turnstileEnabled=true).
    await waitFor(() => screen.getByRole("group", { name: "Security check" }));
    // 2. Wait for the auto-token state update to flush → button label becomes "Sign in", disabled=false.
    await waitFor(() => {
      const btn = screen.getByRole("button", { name: "Sign in" });
      if ((btn as HTMLButtonElement).disabled) throw new Error("button still disabled, waiting for token");
    });
  });

  it("passes the token to api.login on submit", async () => {
    mockTurnstile("my-token");
    stubLogin(fakeUser);
    renderInRouter(<LoginPage />);
    await waitFor(() => screen.getByRole("button", { name: /Sign in/ }));
    fireEvent.change(screen.getByLabelText("Email"), { target: { value: "u@example.com" } });
    fireEvent.change(screen.getByLabelText("Password"), { target: { value: "hunter2hunter2" } });
    fireEvent.submit(screen.getByRole("button", { name: /Sign in/ }).closest("form")!);
    await waitFor(() => expect(api.login).toHaveBeenCalledWith("u@example.com", "hunter2hunter2", "my-token"));
  });

  it("clears the token and shows an error on failed login", async () => {
    const { render: cfRender } = mockTurnstile("my-token");
    stubLogin(new ApiError(401, "Invalid email or password."));
    renderInRouter(<LoginPage />);
    await waitFor(() => screen.getByRole("button", { name: /Sign in/ }));
    fireEvent.change(screen.getByLabelText("Email"), { target: { value: "u@example.com" } });
    fireEvent.change(screen.getByLabelText("Password"), { target: { value: "wrongpassword1" } });
    fireEvent.submit(screen.getByRole("button", { name: /Sign in/ }).closest("form")!);
    await waitFor(() => screen.getByRole("alert"));
    expect(screen.getByRole("alert").textContent).toContain("Invalid email or password.");
    // Widget is re-mounted (key incremented) so Cloudflare render is called again.
    // The re-mount happens in an effect after the error is shown, so wait for it instead of asserting at once (this assertion was an unsynchronised race under load).
    await waitFor(() => expect(cfRender.mock.calls.length).toBeGreaterThan(1));
  });
});

// ---- RegisterPage + Turnstile integration ---------------------------------------

describe("RegisterPage — Turnstile disabled", () => {
  beforeEach(() => stubConfig({ turnstileEnabled: false, turnstileSiteKey: "" }));

  it("renders the create-account button enabled without a CAPTCHA widget", async () => {
    renderInRouter(<RegisterPage />);
    const btn = await waitFor(() => screen.getByRole("button", { name: /Create account/ }));
    expect((btn as HTMLButtonElement).disabled).toBe(false);
    expect(screen.queryByRole("group", { name: "Security check" })).toBeNull();
  });

  it("submits without a turnstileToken", async () => {
    stubRegister(fakeUser);
    renderInRouter(<RegisterPage />);
    await waitFor(() => screen.getByRole("button", { name: /Create account/ }));
    fireEvent.change(screen.getByLabelText("Email"), { target: { value: "new@example.com" } });
    fireEvent.change(screen.getByLabelText(/Password/), { target: { value: "hunter2hunter2" } });
    fireEvent.submit(screen.getByRole("button", { name: /Create account/ }).closest("form")!);
    await waitFor(() =>
      expect(api.register).toHaveBeenCalledWith("new@example.com", "hunter2hunter2", undefined, undefined),
    );
  });
});

describe("RegisterPage — Turnstile enabled", () => {
  beforeEach(() => stubConfig({ turnstileEnabled: true, turnstileSiteKey: "1xSITEKEY" }));

  it("disables the submit button until a token is received", async () => {
    mockTurnstile(null);
    renderInRouter(<RegisterPage />);
    await waitFor(() => screen.getByRole("group", { name: "Security check" }));
    const btn = screen.getByRole("button", { name: /Complete the security check/ });
    expect((btn as HTMLButtonElement).disabled).toBe(true);
  });

  it("passes the token to api.register on submit", async () => {
    mockTurnstile("reg-token");
    stubRegister(fakeUser);
    renderInRouter(<RegisterPage />);
    await waitFor(() => screen.getByRole("button", { name: /Create account/ }));
    fireEvent.change(screen.getByLabelText("Email"), { target: { value: "new@example.com" } });
    fireEvent.change(screen.getByLabelText(/Password/), { target: { value: "hunter2hunter2" } });
    fireEvent.submit(screen.getByRole("button", { name: /Create account/ }).closest("form")!);
    await waitFor(() =>
      expect(api.register).toHaveBeenCalledWith("new@example.com", "hunter2hunter2", undefined, "reg-token"),
    );
  });

  it("resets the widget and shows an error on failed registration", async () => {
    const { render: cfRender } = mockTurnstile("reg-token");
    stubRegister(new ApiError(400, "CAPTCHA verification failed. Please try again."));
    renderInRouter(<RegisterPage />);
    await waitFor(() => screen.getByRole("button", { name: /Create account/ }));
    fireEvent.change(screen.getByLabelText("Email"), { target: { value: "new@example.com" } });
    fireEvent.change(screen.getByLabelText(/Password/), { target: { value: "hunter2hunter2" } });
    fireEvent.submit(screen.getByRole("button", { name: /Create account/ }).closest("form")!);
    await waitFor(() => screen.getByRole("alert"));
    expect(screen.getByRole("alert").textContent).toContain("CAPTCHA");
    expect(cfRender.mock.calls.length).toBeGreaterThan(1);
  });
});

// ---- RegisterPage post-registration check-email screen --------------------------

describe("RegisterPage — check-email screen", () => {
  beforeEach(() => stubConfig({ turnstileEnabled: false, turnstileSiteKey: "" }));

  it("shows the check-email screen after successful registration", async () => {
    stubRegister(fakeUser);
    renderInRouter(<RegisterPage />);
    await waitFor(() => screen.getByRole("button", { name: /Create account/ }));
    fireEvent.change(screen.getByLabelText("Email"), { target: { value: "new@example.com" } });
    fireEvent.change(screen.getByLabelText(/Password/), { target: { value: "hunter2hunter2" } });
    fireEvent.submit(screen.getByRole("button", { name: /Create account/ }).closest("form")!);
    // After success the form is replaced by the check-email screen.
    await waitFor(() => screen.getByText("Check your email"));
    expect(screen.getByText(/new@example\.com/)).toBeTruthy();
    expect(screen.getByRole("button", { name: /Resend verification email/ })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Continue to dashboard" })).toBeTruthy();
  });

  it("resend button calls requestEmailVerification and shows confirmation", async () => {
    stubRegister(fakeUser);
    vi.spyOn(api, "requestEmailVerification").mockResolvedValue(undefined);
    renderInRouter(<RegisterPage />);
    await waitFor(() => screen.getByRole("button", { name: /Create account/ }));
    fireEvent.change(screen.getByLabelText("Email"), { target: { value: "new@example.com" } });
    fireEvent.change(screen.getByLabelText(/Password/), { target: { value: "hunter2hunter2" } });
    fireEvent.submit(screen.getByRole("button", { name: /Create account/ }).closest("form")!);
    await waitFor(() => screen.getByRole("button", { name: /Resend verification email/ }));
    fireEvent.click(screen.getByRole("button", { name: /Resend verification email/ }));
    await waitFor(() => expect(api.requestEmailVerification).toHaveBeenCalled());
    await waitFor(() => screen.getByText(/check your inbox/i));
  });
});
