import { useEffect, useRef, useState } from "react";
import { Link, useNavigate, useSearchParams } from "react-router-dom";
import { api, type CheckoutConfig } from "../api";
import { Card, ErrorBanner, Loading, PageHeader, SuccessBanner, WarningBanner } from "../components/ui";
import { taxNotice } from "../site/legal";

/** The part of Paddle.js v2 this page uses. */
export interface PaddleEvent { name?: string; data?: unknown; error?: { detail?: string } | unknown }
export interface PaddleJs {
  Environment: { set: (environment: "sandbox") => void };
  Initialize: (options: { token: string; eventCallback: (event: PaddleEvent) => void; checkout?: { settings?: Record<string, unknown> } }) => void;
  Checkout: { open: (options: { transactionId: string; settings?: Record<string, unknown> }) => void; close: () => void };
}
declare global { interface Window { Paddle?: PaddleJs } }

/** Paddle.js, from Paddle's CDN only (Paddle requires it; this page's Content-Security-Policy allows exactly this script). */
export const paddleScriptUrl = "https://cdn.paddle.com/paddle/v2/paddle.js";
const transactionPattern = /^txn_[a-z0-9]{26}$/;
const reloadKey = "awid-checkout-reloaded";

type State =
  | { kind: "loading" }
  | { kind: "open" }
  | { kind: "completed" }
  | { kind: "closed" }
  | { kind: "failed"; message: string }
  | { kind: "error"; message: string };

function loadPaddle(): Promise<PaddleJs> {
  if (window.Paddle) return Promise.resolve(window.Paddle);
  return new Promise((resolve, reject) => {
    const script = document.createElement("script");
    script.src = paddleScriptUrl;
    script.async = true;
    script.onload = () => (window.Paddle ? resolve(window.Paddle) : reject(new Error("Paddle.js did not start.")));
    script.onerror = () => reject(new Error("Paddle.js could not be loaded."));
    document.head.appendChild(script);
  });
}

let initialized = false;   // Paddle.Initialize may run once per page

/** For tests: a fresh page, as after a full load. */
export function resetPaddleForTests() { initialized = false; }

/**
 * Opens Paddle's checkout (the sandbox's, or the live one when the server says production) for a transaction the AWID server created (the plan, the price and the owner were set by the server; nothing here can change them). Card details are
 * typed in Paddle's own frame, never in AWID's page. Completing the checkout is NOT proof of payment: the plan is activated only when the server receives Paddle's verified webhook, so
 * this page leads to the billing page, which waits for that confirmation.
 */
export function CheckoutPage() {
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const [state, setState] = useState<State>({ kind: "loading" });
  const [config, setConfig] = useState<CheckoutConfig | null>(null);
  const done = useRef(false);
  const explicit = params.get("transaction");
  const automatic = params.get("_ptxn");   // a payment link from Paddle (e.g. an email): Paddle.js opens it by itself
  const transaction = explicit ?? automatic;
  const valid = transaction !== null && transactionPattern.test(transaction);

  function open(paddle: PaddleJs | undefined = window.Paddle) {
    if (!paddle || !transaction) return;
    setState({ kind: "loading" });
    paddle.Checkout.open({ transactionId: transaction, settings: { displayMode: "overlay", variant: "one-page", allowLogout: false } });
  }

  useEffect(() => {
    if (!valid) return;
    let alive = true;
    (async () => {
      let cfg: CheckoutConfig;
      try {
        cfg = await api.checkoutConfig();
      } catch {
        if (alive) setState({ kind: "error", message: "Online payment is not available right now. Nothing was charged." });
        return;
      }
      if (!alive) return;
      setConfig(cfg);
      let paddle: PaddleJs;
      try {
        paddle = await loadPaddle();
      } catch {
        // Reached by navigating inside the app, the page still has the policy of the page before it, which does not allow Paddle: load it once, as a page of its own.
        try {
          if (!sessionStorage.getItem(reloadKey)) { sessionStorage.setItem(reloadKey, "1"); window.location.reload(); return; }
        } catch { /* storage unavailable: show the error */ }
        if (alive) setState({ kind: "error", message: "The payment page could not be loaded. Check your connection or browser extensions, then try again. Nothing was charged." });
        return;
      }
      try { sessionStorage.removeItem(reloadKey); } catch { /* not needed */ }
      if (!alive) return;
      if (!initialized) {
        if (cfg.environment === "sandbox") {
          paddle.Environment.set("sandbox");
        } else if (cfg.environment !== "production" || !cfg.clientToken.startsWith("live_")) {
          // Live is Paddle.js's default, so nothing is set for it; but a live checkout is opened only with a live client-side token (a sandbox one would fail confusingly).
          setState({ kind: "error", message: "Online payment is not available right now. Nothing was charged." });
          return;
        }
        paddle.Initialize({
          token: cfg.clientToken,
          eventCallback: (event) => {
            switch (event.name) {
              case "checkout.loaded":
                setState((s) => (s.kind === "failed" ? s : { kind: "open" }));
                break;
              case "checkout.completed":
                done.current = true;
                setState({ kind: "completed" });
                // Paddle took the payment; AWID activates the plan when Paddle's verified webhook arrives. The billing page waits for it.
                window.setTimeout(() => { try { window.Paddle?.Checkout.close(); } catch { /* already closed */ } navigate("/dashboard/billing?checkout=complete"); }, 2500);
                break;
              case "checkout.payment.failed":
              case "checkout.payment.error":
              case "checkout.error":
                setState({ kind: "failed", message: "The payment did not go through. You were not charged; check the card details or try another card in the checkout." });
                break;
              case "checkout.closed":
                if (!done.current) setState({ kind: "closed" });
                break;
            }
          },
          checkout: { settings: { displayMode: "overlay", variant: "one-page", allowLogout: false } },
        });
        initialized = true;
      }
      if (explicit) open(paddle);
    })();
    return () => { alive = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [transaction]);

  return (
    <>
      <PageHeader title="Payment" description="Pay securely on Paddle's checkout. AWID never sees your card details." />
      <Card>
        {!valid ? (
          <ErrorBanner message="This payment link is not valid. Start again from Plans and billing." />
        ) : state.kind === "loading" ? (
          <Loading lines={2} />
        ) : state.kind === "open" ? (
          <p>The checkout is open. Complete your payment in the Paddle window.</p>
        ) : state.kind === "completed" ? (
          <SuccessBanner>Payment submitted. AWID is waiting for Paddle to confirm it; your plan activates as soon as it does.</SuccessBanner>
        ) : state.kind === "closed" ? (
          <WarningBanner>The checkout was closed before the payment was completed. Nothing was charged.</WarningBanner>
        ) : state.kind === "failed" ? (
          <WarningBanner>{state.message}</WarningBanner>
        ) : (
          <ErrorBanner message={state.message} />
        )}
        {config?.environment === "sandbox" && (
          <p className="small muted">
            Test mode (Paddle sandbox): no real payment is taken. Use the test card 4242 4242 4242 4242 with any future date and any CVC; 4000 0000 0000 0002 is declined.
          </p>
        )}
        <p className="small muted">
          {taxNotice} Before you pay, read the <Link to="/terms">Terms and Conditions</Link> and the <Link to="/refund-policy">Refund and cancellation policy</Link>.
        </p>
        <div className="row">
          {valid && (state.kind === "closed" || state.kind === "failed") && config && (
            <button type="button" className="button button-primary" onClick={() => open()}>Reopen the checkout</button>
          )}
          <Link className="button" to="/dashboard/billing">Back to plans and billing</Link>
        </div>
      </Card>
    </>
  );
}
