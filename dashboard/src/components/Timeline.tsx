import { useCallback, useEffect, useState } from "react";
import { api, ApiError, type DeploymentEvent } from "../api";
import { eventText } from "../deploy";
import { formatDate, formatRelative } from "../format";
import { Card, Empty, Loading } from "./ui";

/** The chronological story of one deployment: created, updated, restarted, stopped, started, failures and recoveries, without reading raw logs. */
export function Timeline({ deploymentId, refreshKey }: { deploymentId: string; refreshKey: unknown }) {
  const [events, setEvents] = useState<DeploymentEvent[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [more, setMore] = useState(false);
  const [unavailable, setUnavailable] = useState(false);

  const load = useCallback(async () => {
    try {
      const list = await api.deploymentEvents(deploymentId);
      setEvents(list);
      setMore(list.length >= 50);
      setError(null);
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) setUnavailable(true);   // a platform version without the history
      else setError("The activity of this deployment could not be loaded.");
    }
  }, [deploymentId]);

  useEffect(() => {
    void load();
  }, [load, refreshKey]);

  async function older() {
    if (!events || events.length === 0) return;
    try {
      const list = await api.deploymentEvents(deploymentId, events[events.length - 1].id);
      setEvents([...events, ...list]);
      setMore(list.length >= 50);
    } catch {
      setError("Could not load older activity.");
    }
  }

  if (unavailable) return null;
  return (
    <Card title="Activity">
      {/* The history is secondary: a failure to read it never competes with the page's own messages. */}
      {error && <p className="small muted">{error} <button type="button" className="link-button" onClick={() => void load()}>Reload activity</button></p>}
      {events === null && !error ? <Loading lines={3} label="Loading activity…" /> : events && events.length === 0 ? (
        <Empty title="No activity recorded yet">Creations, updates, restarts, stops, starts and failures appear here as they happen.</Empty>
      ) : events && (
        <>
          <ol className="timeline" aria-label="Deployment activity">
            {events.map((e) => (
              <li key={e.id} className={`timeline-item timeline-${e.severity}`}>
                <span className="timeline-dot" aria-hidden="true" />
                <div className="timeline-body">
                  <span className="timeline-title">{eventText(e)}</span>
                  <time className="small muted" dateTime={e.createdAt} title={formatDate(e.createdAt)}> {formatRelative(e.createdAt)}</time>
                  {e.message && <p className="small">{e.message}</p>}
                </div>
              </li>
            ))}
          </ol>
          {more && <button type="button" className="button button-small" onClick={() => void older()}>Show older activity</button>}
        </>
      )}
    </Card>
  );
}
