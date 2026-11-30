import { useCallback, useEffect, useRef, useState } from "react";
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

/**
 * In-dashboard notifications: the account's NOTABLE deployment events of the last 30 days (failures, successful updates, stops, starts, recoveries) - not every log line. Checked once
 * a minute; the count shows what arrived since the list was last opened. Hidden entirely when the platform has no Deploy.
 */
export function Notifications() {
  const [events, setEvents] = useState<DeploymentEvent[] | null>(null);
  const [open, setOpen] = useState(false);
  const [seen, setSeen] = useState(readSeen);
  const panel = useRef<HTMLDivElement>(null);
  const button = useRef<HTMLButtonElement>(null);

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

  useEffect(() => {
    if (!open) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        setOpen(false);
        button.current?.focus();
      }
    };
    const onClick = (e: MouseEvent) => {
      if (panel.current && !panel.current.contains(e.target as Node) && !button.current?.contains(e.target as Node)) setOpen(false);
    };
    document.addEventListener("keydown", onKey);
    document.addEventListener("mousedown", onClick);
    return () => {
      document.removeEventListener("keydown", onKey);
      document.removeEventListener("mousedown", onClick);
    };
  }, [open]);

  const unread = (events ?? []).filter((e) => e.id > seen).length;

  function toggle() {
    const next = !open;
    setOpen(next);
    if (next && events && events.length > 0) {
      writeSeen(events[0].id);
      setSeen(events[0].id);
    }
  }

  return (
    <div className="notifications">
      <button ref={button} type="button" className="button button-small notifications-button" aria-expanded={open} aria-controls="notifications-panel" onClick={toggle}>
        <Icon name="alert" />
        <span>Notifications</span>
        {unread > 0 && <span className="notifications-count" aria-label={`${unread} new`}>{unread}</span>}
      </button>
      {open && (
        <div id="notifications-panel" ref={panel} className="notifications-panel" role="region" aria-label="Notifications">
          {events === null || events.length === 0 ? (
            <p className="small muted">Nothing new. Failures, updates, stops and starts of your deployments appear here.</p>
          ) : (
            <ul>
              {events.slice(0, 15).map((e) => (
                <li key={e.id} className={`notification notification-${e.severity}`}>
                  <Link to={`/dashboard/deploy/${encodeURIComponent(e.deploymentId)}`} onClick={() => setOpen(false)}>
                    <strong>{e.deploymentName}</strong>: {eventText(e)}
                  </Link>
                  {e.message && <span className="small"> {e.message}</span>}
                  <span className="small muted"> · {formatRelative(e.createdAt)}</span>
                </li>
              ))}
            </ul>
          )}
        </div>
      )}
    </div>
  );
}
