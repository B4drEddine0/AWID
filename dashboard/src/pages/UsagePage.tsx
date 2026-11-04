import { useState } from "react";
import { api, type Usage } from "../api";
import { RequestsChart } from "../components/RequestsChart";
import { Card, Empty, ErrorBanner, Loading, PageHeader, useAsync } from "../components/ui";
import { dailyTotals, formatBytes, formatNumber } from "../format";

export function summarize(rows: Usage[]) {
  const bySubdomain = new Map<string, { requests: number; errors: number; bytesIn: number; bytesOut: number }>();
  for (const r of rows) {
    const s = bySubdomain.get(r.subdomain) ?? { requests: 0, errors: 0, bytesIn: 0, bytesOut: 0 };
    s.requests += r.requests;
    s.errors += r.errors;
    s.bytesIn += r.bytesIn;
    s.bytesOut += r.bytesOut;
    bySubdomain.set(r.subdomain, s);
  }
  return [...bySubdomain.entries()].map(([subdomain, s]) => ({ subdomain, ...s })).sort((a, b) => b.requests - a.requests);
}

const ranges = [7, 30, 90] as const;

function RangePicker({ value, onChange }: { value: number; onChange: (days: number) => void }) {
  return (
    <fieldset className="segmented">
      <legend className="visually-hidden">Period</legend>
      {ranges.map((days) => (
        <label key={days} className={value === days ? "is-selected" : undefined}>
          <input type="radio" name="usage-range" value={days} checked={value === days} onChange={() => onChange(days)} />
          {days} days
        </label>
      ))}
    </fieldset>
  );
}

export function UsagePage() {
  const [days, setDays] = useState(30);
  const { data, error, loading, reload } = useAsync(() => api.usage(days), [days]);
  const rows = summarize(data ?? []);
  const totals = rows.reduce((t, r) => ({ requests: t.requests + r.requests, errors: t.errors + r.errors, bytesIn: t.bytesIn + r.bytesIn, bytesOut: t.bytesOut + r.bytesOut }), { requests: 0, errors: 0, bytesIn: 0, bytesOut: 0 });

  return (
    <>
      <PageHeader
        title="Usage"
        description="Requests served through your tunnels, per day (UTC). Server errors are responses with status 500 or higher. Temporary tunnels started without signing in are not counted."
        actions={<RangePicker value={days} onChange={setDays} />}
      />
      {error ? <ErrorBanner message={error} onRetry={reload} /> : !data && loading ? <Card><Loading lines={5} /></Card> : (
        <div className="stack" aria-busy={loading}>
          <div className="stats">
            <div className="stat"><span className="stat-label">Requests</span><span className="stat-value">{formatNumber(totals.requests)}</span></div>
            <div className="stat"><span className="stat-label">Server errors</span><span className="stat-value">{formatNumber(totals.errors)}</span></div>
            <div className="stat"><span className="stat-label">Received</span><span className="stat-value">{formatBytes(totals.bytesIn)}</span></div>
            <div className="stat"><span className="stat-label">Sent</span><span className="stat-value">{formatBytes(totals.bytesOut)}</span></div>
          </div>
          <Card>
            <RequestsChart points={dailyTotals(data ?? [], days)} title={`Requests per day, last ${days} days`} />
          </Card>
          <Card title="By subdomain">
            {rows.length === 0 ? (
              <Empty title="No traffic in this period">Requests through your signed-in tunnels appear here as they are served.</Empty>
            ) : (
              <div className="table-wrap">
                <table className="table-stack">
                  <caption className="visually-hidden">Usage by subdomain, last {days} days</caption>
                  <thead>
                    <tr>
                      <th scope="col">Subdomain</th>
                      <th scope="col" className="num">Requests</th>
                      <th scope="col" className="num">Server errors</th>
                      <th scope="col" className="num">Received</th>
                      <th scope="col" className="num">Sent</th>
                    </tr>
                  </thead>
                  <tbody>
                    {rows.map((r) => (
                      <tr key={r.subdomain}>
                        <th scope="row" className="cell-primary">{r.subdomain}</th>
                        <td data-label="Requests" className="num">{formatNumber(r.requests)}</td>
                        <td data-label="Server errors" className="num">{formatNumber(r.errors)}</td>
                        <td data-label="Received" className="num">{formatBytes(r.bytesIn)}</td>
                        <td data-label="Sent" className="num">{formatBytes(r.bytesOut)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </Card>
        </div>
      )}
    </>
  );
}
