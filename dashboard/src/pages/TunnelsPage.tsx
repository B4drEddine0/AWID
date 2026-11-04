import { useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { api, type Token, type Tunnel } from "../api";
import { Card, CommandBlock, ConfirmButton, CopyButton, Empty, ErrorBanner, Loading, PageHeader, RoutePath, SuccessBanner, useAsync, usePolling } from "../components/ui";
import { formatNumber, formatRelative } from "../format";

/** What stopping a tunnel does, in the words shown before the user confirms. */
export function stopMessage(tunnel: Tunnel, token: Token | undefined): string {
  const credential = token ? `the access token "${token.name}"` : "its access token";
  return `Visitors to ${tunnel.publicUrl} are disconnected now. If the CLI is still running it reconnects within seconds, because ${credential} is still valid. To keep it offline, stop the CLI or revoke the token.`;
}

export function TunnelTable({ tunnels, tokens, onStop, empty }: {
  tunnels: Tunnel[];
  tokens?: Map<string, Token>;
  onStop?: (t: Tunnel) => Promise<void>;
  empty?: ReactNode;
}) {
  if (tunnels.length === 0) {
    return (
      <Empty title="No tunnels are online">
        {empty ?? <>Start one with <code>awid http 3000</code>. It appears here as soon as it connects.</>}
      </Empty>
    );
  }

  return (
    <ul className="tunnel-list">
      {tunnels.map((t) => {
        const token = t.tokenId ? tokens?.get(t.tokenId) : undefined;
        return (
          <li key={t.tunnelId} className="tunnel-row">
            <div className="tunnel-main">
              <span className="link-row">
                <a href={t.publicUrl} target="_blank" rel="noopener noreferrer">{t.publicUrl}</a>
                <CopyButton value={t.publicUrl} label="Copy URL" className="button button-ghost button-small" iconOnly />
              </span>
              <RoutePath to="your machine" decorative />
            </div>
            <dl className="tunnel-meta">
              <div><dt>Connected</dt><dd>{formatRelative(t.connectedAt)}</dd></div>
              <div><dt>Requests</dt><dd>{formatNumber(t.requests)}</dd></div>
              <div><dt>In flight</dt><dd>{t.inFlight}</dd></div>
              {tokens && <div><dt>Access token</dt><dd>{token?.name ?? "—"}</dd></div>}
            </dl>
            {onStop && (
              <div className="tunnel-actions">
                <ConfirmButton label="Stop" confirmLabel="Stop tunnel" message={stopMessage(t, token)} onConfirm={() => onStop(t)} />
              </div>
            )}
          </li>
        );
      })}
    </ul>
  );
}

export function TunnelsPage() {
  const { data, error, loading, reload } = useAsync(() => Promise.all([api.tunnels(), api.tokens().catch(() => [] as Token[])]));
  const [actionError, setActionError] = useState<string | null>(null);
  const [stopped, setStopped] = useState<string | null>(null);

  // Live view: refresh every 5 seconds while the tab is visible.
  usePolling(reload, 5000);

  const [tunnels, tokenList] = data ?? [[], []];
  const tokens = new Map(tokenList.map((t) => [t.id, t]));

  async function stop(tunnel: Tunnel) {
    setActionError(null);
    setStopped(null);
    try {
      await api.stopTunnel(tunnel.tunnelId);
      setStopped(tunnel.publicUrl);
      await reload();
    } catch (e) {
      setActionError(e instanceof Error ? e.message : "Could not stop the tunnel.");
    }
  }

  return (
    <>
      <PageHeader title="Tunnels" description="Tunnels connected to the gateway right now. This list refreshes every 5 seconds while the page is open." />
      {actionError && <ErrorBanner message={actionError} />}
      {stopped && (
        <SuccessBanner>
          Disconnected {stopped}. If its CLI is still running it will reconnect; revoke its token under <Link to="/dashboard/tokens">Access tokens</Link> to keep it offline.
        </SuccessBanner>
      )}
      <Card>
        {error ? <ErrorBanner message={error} onRetry={reload} /> : !data && loading ? <Loading lines={4} /> : (
          <TunnelTable
            tunnels={tunnels}
            tokens={tokens}
            onStop={stop}
            empty={<div className="stack"><span>Start one from your terminal. It appears here as soon as it connects.</span><CommandBlock command="awid http 3000" /></div>}
          />
        )}
      </Card>
    </>
  );
}
