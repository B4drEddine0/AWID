import { useCallback, useEffect, useId, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { Link } from "react-router-dom";
import { api, ApiError, type DeploymentEvent } from "../api";
import { eventText } from "../deploy";
import { formatRelative } from "../format";
import { Icon } from "./Icon";
import { usePolling } from "./ui";

const seenKey = "awid.notifications.seen";

function readSeen(): number {
  try {
    return Number(localStorage.getItem(seenKey) ?? "0") || 0;
  } catch {
    return 0;
  }
}

function writeSeen(id: number) {
  try {
    localStorage.setItem(seenKey, String(id));
  } catch {
    /* private window, blocked storage: the count simply starts over */
  }
}

const severityLabel: Record<string, string> = { error: "Problem", warning: "Warning", success: "Done", info: "Info" };

/**
 * In-dashboard notifications: the account's NOTABLE deployment events of the last 30 days (failures, successful updates, stops, starts, recoveries) - not every log line. Checked once
 * a minute; the count shows what arrived since the list was last opened. Hidden entirely when the platform has no Deploy.
 *
 * The button lives in the sidebar, but the panel does NOT: it is rendered into <body> as a popover beside the rail (a sheet under the top bar on phones). Inside the sidebar it was
 * clipped by the rail's scrolling and inherited the rail's light-on-dark colours.
 */
export function Notifications() {
  const [events, setEvents] = useState<DeploymentEvent[] | null>(null);
  const [open, setOpen] = useState(false);
  const [seen, setSeen] = useState(readSeen);
  const [newSince, setNewSince] = useState(0);
  const panel = useRef<HTMLDivElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  const titleId = useId();

  const available = useRef(true);
  const load = useCallback(async () => {
    if (!available.current) return;
    try {
      setEvents(await api.recentEvents());
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) available.current = false;   // this platform has no Deploy: stop asking
      setEvents((current) => current ?? []);   // not reachable now: nothing to show
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load]);
  usePolling(load, 60_000);

  const close = useCallback((returnFocus: boolean) => {
    setOpen(false);
    if (returnFocus) button.current?.focus();
  }, []);

  useEffect(() => {
    if (!open) return;
    panel.current?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") close(true);
    };
    const onClick = (e: MouseEvent) => {
      if (panel.current && !panel.current.contains(e.target as Node) && !button.current?.contains(e.target as Node)) close(false);
    };
    document.addEventListener("keydown", onKey);
    document.addEventListener("mousedown", onClick);
    return () => {
      document.removeEventListener("keydown", onKey);
      document.removeEventListener("mousedown", onClick);
    };
  }, [open, close]);

  const unread = (events ?? []).filter((e) => e.id > seen).length;

  function toggle() {
    if (open) return close(false);
    setNewSince(seen);   // what was new when the panel opened stays marked while it is open
    setOpen(true);
    if (events && events.length > 0) {
      writeSeen(events[0].id);
      setSeen(events[0].id);
    }
  }

  const list = (events ?? []).slice(0, 15);

  return (
    <div className="notifications">
      <button ref={button} type="button" className="button button-small notifications-button" aria-expanded={open} aria-haspopup="dialog" onClick={toggle}>
        <Icon name="bell" />
        <span>Notifications</span>
        {unread > 0 && <span className="notifications-count" aria-label={`${unread} new`}>{unread}</span>}
      </button>
      {open && createPortal(
        <div ref={panel} className="notifications-panel" role="dialog" aria-labelledby={titleId} tabIndex={-1}>
          <header className="notifications-head">
            <h2 id={titleId}>Notifications</h2>
            <button type="button" className="button button-ghost button-small notifications-close" onClick={() => close(true)} aria-label="Close notifications">
              <Icon name="close" />
            </button>
          </header>
          {list.length === 0 ? (
            <div className="notifications-empty">
              <Icon name="bell" />
              <p>You are all caught up.</p>
              <p className="small muted">Failures, updates, stops and starts of your deployments in the last 30 days appear here.</p>
            </div>
          ) : (
            <ul className="notifications-list">
              {list.map((e) => (
                <li key={e.id} className={`notification notification-${e.severity}${e.id > newSince ? " is-new" : ""}`}>
                  <Link to={`/dashboard/deploy/${encodeURIComponent(e.deploymentId)}`} onClick={() => close(false)}>
                    <span className="notification-dot" aria-hidden="true" />
                    <span className="notification-body">
                      <span className="notification-title">
                        <strong>{e.deploymentName}</strong>
                        <span className="visually-hidden"> ({severityLabel[e.severity] ?? e.severity}{e.id > newSince ? ", new" : ""})</span>
                      </span>
                      <span className="notification-text">{eventText(e)}</span>
                      {e.message && <span className="notification-message">{e.message}</span>}
                      <span className="notification-time">{formatRelative(e.createdAt)}</span>
                    </span>
                  </Link>
                </li>
              ))}
            </ul>
          )}
        </div>,
        document.body,
      )}
    </div>
  );
}
