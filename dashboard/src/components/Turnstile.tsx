/**
 * Cloudflare Turnstile CAPTCHA widget for browser authentication.
 *
 * The Cloudflare script is loaded lazily the first time a siteKey is provided; subsequent mounts
 * reuse the already-loaded global. The secret key never appears here — it lives only on the server.
 *
 * Usage:
 *   const [token, setToken] = useState<string | null>(null);
 *   const [widgetKey, setWidgetKey] = useState(0);
 *   // After a failed submission: setToken(null); setWidgetKey(k => k + 1);
 *   <TurnstileWidget key={widgetKey} siteKey="1x00..." onToken={setToken} onExpire={() => setToken(null)} />
 */
import { useEffect, useRef } from "react";

// Minimal type declarations for the Cloudflare Turnstile global — no npm package needed.
interface TurnstileInstance {
  render(container: HTMLElement, params: {
    sitekey: string;
    callback: (token: string) => void;
    "expired-callback"?: () => void;
    "error-callback"?: (errorCode: string) => void;
    theme?: "auto" | "light" | "dark";
    size?: "normal" | "compact" | "flexible";
  }): string;
  reset(widgetId: string): void;
  remove(widgetId: string): void;
}

declare global {
  interface Window {
    turnstile?: TurnstileInstance;
  }
}

const SCRIPT_ID = "cf-turnstile-script";
const SCRIPT_SRC = "https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit";

/** Load the Cloudflare Turnstile script once, then invoke onReady. */
function loadScript(onReady: () => void): void {
  if (window.turnstile) {
    onReady();
    return;
  }
  let el = document.getElementById(SCRIPT_ID) as HTMLScriptElement | null;
  if (!el) {
    el = document.createElement("script");
    el.id = SCRIPT_ID;
    el.src = SCRIPT_SRC;
    el.async = true;
    document.head.appendChild(el);
  }
  if (window.turnstile) {
    onReady();
  } else {
    el.addEventListener("load", onReady, { once: true });
  }
}

export interface TurnstileWidgetProps {
  /** The Cloudflare Turnstile site key (public). */
  siteKey: string;
  /** Called when Cloudflare issues a token. Pass this token to the server. */
  onToken: (token: string) => void;
  /** Called when the token expires before the user submits. Clear the held token. */
  onExpire?: () => void;
  /** Called when the widget encounters an unrecoverable error. */
  onError?: (errorCode: string) => void;
  theme?: "auto" | "light" | "dark";
}

/**
 * Renders a Cloudflare Turnstile CAPTCHA widget.
 *
 * To reset after a failed submission, change the `key` prop on the parent:
 *   <TurnstileWidget key={resetCount} ... />
 */
export function TurnstileWidget({ siteKey, onToken, onExpire, onError, theme = "auto" }: TurnstileWidgetProps) {
  const containerRef = useRef<HTMLDivElement>(null);
  const widgetIdRef = useRef<string | null>(null);

  // Keep callback refs so the widget is not re-rendered when the caller passes new arrow functions.
  const onTokenRef = useRef(onToken);
  onTokenRef.current = onToken;
  const onExpireRef = useRef(onExpire);
  onExpireRef.current = onExpire;
  const onErrorRef = useRef(onError);
  onErrorRef.current = onError;

  useEffect(() => {
    if (!siteKey || !containerRef.current) return;
    const container = containerRef.current;

    function render() {
      if (!container || !window.turnstile) return;
      widgetIdRef.current = window.turnstile.render(container, {
        sitekey: siteKey,
        callback: (token) => onTokenRef.current(token),
        "expired-callback": () => onExpireRef.current?.(),
        "error-callback": (code) => onErrorRef.current?.(code),
        theme,
      });
    }

    loadScript(render);

    return () => {
      if (widgetIdRef.current != null && window.turnstile) {
        window.turnstile.remove(widgetIdRef.current);
        widgetIdRef.current = null;
      }
    };
  }, [siteKey, theme]);

  return (
    <div
      ref={containerRef}
      className="turnstile-widget"
      role="group"
      aria-label="Security check"
    />
  );
}
