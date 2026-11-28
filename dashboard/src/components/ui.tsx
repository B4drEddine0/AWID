import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { Icon } from "./Icon";
import { readTheme, saveTheme, type ThemeChoice } from "../theme";
import { statusInfo } from "../deploy";

/** Loads data with explicit loading/error states and a reload function. */
export function useAsync<T>(load: () => Promise<T>, deps: unknown[] = []) {
  const [data, setData] = useState<T | undefined>();
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);

  const reload = useCallback(async () => {
    setLoading(true);
    try {
      setData(await load());
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setLoading(false);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, deps);

  useEffect(() => {
    void reload();
  }, [reload]);

  return { data, error, loading, reload };
}

export function PageHeader({ title, description, actions }: { title: string; description?: string; actions?: ReactNode }) {
  return (
    <header className="page-header">
      <div>
        <h1>{title}</h1>
        {description && <p className="muted">{description}</p>}
      </div>
      {actions && <div className="page-actions">{actions}</div>}
    </header>
  );
}

export function Card({ title, children, actions }: { title?: string; children: ReactNode; actions?: ReactNode }) {
  return (
    <section className="card">
      {(title || actions) && (
        <div className="card-header">
          {title && <h2>{title}</h2>}
          {actions}
        </div>
      )}
      {children}
    </section>
  );
}

/** Placeholder lines in the shape of the content that is loading. */
export function Loading({ label = "Loading…", lines = 3 }: { label?: string; lines?: number }) {
  return (
    <div className="skeleton" role="status">
      <span className="visually-hidden">{label}</span>
      {Array.from({ length: lines }, (_, i) => <span key={i} className="skeleton-line" aria-hidden="true" />)}
    </div>
  );
}

export function ErrorBanner({ message, onRetry }: { message: string; onRetry?: () => void }) {
  return (
    <div className="banner banner-error" role="alert">
      <span className="banner-body"><Icon name="alert" /><span>{message}</span></span>
      {onRetry && <button type="button" className="button button-small" onClick={onRetry}>Retry</button>}
    </div>
  );
}

export function SuccessBanner({ children }: { children: ReactNode }) {
  return (
    <div className="banner banner-success" role="status">
      <span className="banner-body"><Icon name="check" /><span>{children}</span></span>
    </div>
  );
}

export function WarningBanner({ children }: { children: ReactNode }) {
  return (
    <div className="banner banner-warning" role="status">
      <span className="banner-body"><Icon name="info" /><span>{children}</span></span>
    </div>
  );
}

/**
 * A background refresh failed while the page already shows data. Unlike ErrorBanner it does not replace anything: the page, and whatever the user has typed
 * into it, stays where it is, and the warning says the data may be out of date.
 */
export function RefreshWarning({ message, onRetry }: { message: string; onRetry: () => void }) {
  return (
    <div className="banner banner-warning" role="status">
      <span className="banner-body">
        <Icon name="info" />
        <span><strong>Could not refresh.</strong> {message} What you see may be out of date; this page keeps trying.</span>
      </span>
      <button type="button" className="button button-small" onClick={onRetry}>Try again</button>
    </div>
  );
}

export function Empty({ title, children }: { title: string; children?: ReactNode }) {
  return (
    <div className="empty">
      <p className="empty-title">{title}</p>
      {children && <div className="muted">{children}</div>}
    </div>
  );
}

export function StatusBadge({ online }: { online: boolean }) {
  return (
    <span className={`badge ${online ? "badge-online" : "badge-offline"}`}>
      <span className="badge-dot" aria-hidden="true" /> {online ? "Online" : "Offline"}
    </span>
  );
}

/** The state of a deployment, as a labelled badge (the colour is never the only signal: the word is always there). */
export function DeploymentStatus({ status }: { status: string }) {
  const info = statusInfo(status);
  return (
    <span className={`badge badge-${info.tone}`}>
      <span className="badge-dot" aria-hidden="true" /> {info.label}
    </span>
  );
}

/**
 * A deployment's public address: the link and its copy button. On a narrow screen a long address wraps at its dots and hyphens (not in the middle of a word),
 * and the copy button stays beside the end of the address instead of dropping onto a line of its own.
 */
export function DeploymentAddress({ url }: { url: string }) {
  // Break opportunities after dots and hyphens, and after a slash unless another follows (so "https://" is never split).
  const parts = url.split(/(?<=[.-])|(?<=\/)(?!\/)/);
  return (
    <span className="address">
      <a href={url} target="_blank" rel="noopener noreferrer">
        {parts.map((part, i) => <span key={i}>{i > 0 && <wbr />}{part}</span>)}
      </a>
      <CopyButton value={url} label="Copy URL" className="button button-ghost button-small" iconOnly />
    </span>
  );
}

/**
 * A long machine value (a host, a user id, an image path) that wraps where a person would break it - after dots, hyphens and single slashes - instead of in the middle of a word.
 * The text is unchanged (copying, searching and screen readers see one string); only break opportunities are added, as in {@link DeploymentAddress}.
 */
export function Breakable({ text }: { text: string }) {
  const parts = text.split(/(?<=[.-])|(?<=\/)(?!\/)/);
  return <code className="breakable">{parts.map((part, i) => <span key={i}>{i > 0 && <wbr />}{part}</span>)}</code>;
}

/** Copies a value and announces the result; says so when the clipboard is unavailable. */
export function CopyButton({ value, label = "Copy", className = "button button-small", iconOnly = false }: { value: string; label?: string; className?: string; iconOnly?: boolean }) {
  const [state, setState] = useState<"idle" | "copied" | "failed">("idle");
  const timer = useRef<ReturnType<typeof setTimeout>>(undefined);
  useEffect(() => () => clearTimeout(timer.current), []);

  async function copy() {
    try {
      await navigator.clipboard.writeText(value);
      setState("copied");
    } catch {
      setState("failed");
    }
    clearTimeout(timer.current);
    timer.current = setTimeout(() => setState("idle"), 2000);
  }

  const text = state === "copied" ? "Copied" : state === "failed" ? "Copy failed" : label;
  return (
    <button type="button" className={iconOnly ? `${className} button-icon` : className} onClick={copy} aria-label={iconOnly ? `${label}: ${value}` : undefined} title={iconOnly ? label : undefined}>
      <Icon name={state === "copied" ? "check" : state === "failed" ? "alert" : "copy"} />
      {!iconOnly && <span>{text}</span>}
      <span className="visually-hidden" aria-live="polite">{state === "idle" ? "" : text}</span>
    </button>
  );
}

/** A shell command with a copy button. `prompt` is shown but never copied. */
export function CommandBlock({ command, prompt = ">", label = "Copy command" }: { command: string; prompt?: string; label?: string }) {
  return (
    <div className="command">
      <pre><code>{command.split("\n").map((line, i) => (
        <span key={i}>{i > 0 && "\n"}<span className="command-prompt" aria-hidden="true">{prompt} </span>{line}</span>
      ))}</code></pre>
      <CopyButton value={command} label={label} className="button button-ghost command-copy" iconOnly />
    </div>
  );
}

/**
 * A destructive action confirmed inline: the first press reveals what will happen and a confirm
 * button, focus moves to it, and Escape or Cancel backs out. No modal interrupts the page.
 */
export function ConfirmButton({ label, confirmLabel = label, message, onConfirm, small = true, danger = true }: {
  label: string; confirmLabel?: string; message: string; onConfirm: () => Promise<void> | void; small?: boolean;
  /** Red (the default, for deleting) or the ordinary look (for an action that is not destructive, such as a restart). */
  danger?: boolean;
}) {
  const [asking, setAsking] = useState(false);
  const [busy, setBusy] = useState(false);
  const confirmRef = useRef<HTMLButtonElement>(null);
  const triggerRef = useRef<HTMLButtonElement>(null);
  const size = small ? " button-small" : "";

  useEffect(() => {
    if (asking) confirmRef.current?.focus();
  }, [asking]);

  function cancel() {
    setAsking(false);
    requestAnimationFrame(() => triggerRef.current?.focus());
  }

  async function run() {
    setBusy(true);
    try {
      await onConfirm();
    } finally {
      setBusy(false);
      setAsking(false);
    }
  }

  if (!asking) {
    return <button ref={triggerRef} type="button" className={`button${danger ? " button-danger" : ""}${size}`} onClick={() => setAsking(true)}>{label}</button>;
  }
  return (
    <span className="confirm" role="group" aria-label={label} onKeyDown={(e) => { if (e.key === "Escape") cancel(); }}>
      <span className="confirm-text">{message}</span>
      <button ref={confirmRef} type="button" className={`button ${danger ? "button-danger-solid" : "button-primary"}${size}`} disabled={busy} onClick={run}>{busy ? "Working…" : confirmLabel}</button>
      <button type="button" className={`button${size}`} disabled={busy} onClick={cancel}>Cancel</button>
    </span>
  );
}

export function Field({ label, error, children, hint }: { label: string; error?: string; hint?: string; children: ReactNode }) {
  return (
    <label className="field">
      <span className="field-label">{label}</span>
      {children}
      {hint && !error && <span className="field-hint">{hint}</span>}
      {error && <span className="field-error" role="alert">{error}</span>}
    </label>
  );
}

const themeOptions: { value: ThemeChoice; label: string; icon: "system" | "sun" | "moon" }[] = [
  { value: "system", label: "Use system theme", icon: "system" },
  { value: "light", label: "Light theme", icon: "sun" },
  { value: "dark", label: "Dark theme", icon: "moon" },
];

export function ThemeToggle() {
  const [choice, setChoice] = useState<ThemeChoice>(readTheme);
  return (
    <div className="theme-toggle" role="group" aria-label="Theme">
      {themeOptions.map((o) => (
        <button
          key={o.value}
          type="button"
          aria-pressed={choice === o.value}
          title={o.label}
          onClick={() => { saveTheme(o.value); setChoice(o.value); }}
        >
          <Icon name={o.icon} label={o.label} />
        </button>
      ))}
    </div>
  );
}

/** The route a request takes: public URL, through AWID, to the machine running the CLI. */
export function RoutePath({ from, to = "your machine", online = true, decorative = false }: { from?: ReactNode; to?: ReactNode; online?: boolean; decorative?: boolean }) {
  return (
    <div className="route" aria-hidden={decorative || undefined}>
      <span className="route-stop"><span className="route-node route-node-filled" aria-hidden="true" />{from}</span>
      <span className={online ? "route-line" : "route-line route-line-idle"} aria-hidden="true" />
      <span className="route-stop"><span className="route-node" aria-hidden="true" /><span className="muted">{to}</span></span>
    </div>
  );
}

/**
 * Calls `refresh` every `intervalMs` while the tab is visible. Polling pauses while the tab is hidden
 * and refreshes once as soon as it is visible again.
 */
export function usePolling(refresh: () => unknown, intervalMs: number) {
  const latest = useRef(refresh);
  latest.current = refresh;

  useEffect(() => {
    let timer: ReturnType<typeof setInterval> | undefined;
    const start = () => {
      clearInterval(timer);
      timer = setInterval(() => void latest.current(), intervalMs);
    };
    const onVisibility = () => {
      if (document.visibilityState === "visible") {
        void latest.current();
        start();
      } else {
        clearInterval(timer);
        timer = undefined;
      }
    };
    if (document.visibilityState === "visible") start();
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
      clearInterval(timer);
      document.removeEventListener("visibilitychange", onVisibility);
    };
  }, [intervalMs]);
}

/** Status of an access token, from the fields the API returns. */
export function TokenStatus({ revoked, active }: { revoked: boolean; active: boolean }) {
  if (revoked) return <span className="badge badge-neutral"><span className="badge-dot" aria-hidden="true" />Revoked</span>;
  if (!active) return <span className="badge badge-warning"><span className="badge-dot" aria-hidden="true" />Expired</span>;
  return <span className="badge badge-online"><span className="badge-dot" aria-hidden="true" />Active</span>;
}
