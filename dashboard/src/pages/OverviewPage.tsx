import { Link } from "react-router-dom";
import { api } from "../api";
import { useAuth } from "../auth";
import { Card, CommandBlock, ErrorBanner, Loading, PageHeader, useAsync } from "../components/ui";
import { RequestsChart } from "../components/RequestsChart";
import { TunnelTable } from "./TunnelsPage";
import { dailyTotals, formatNumber } from "../format";

function Stat({ label, value }: { label: string; value: string }) {
  return (
    <div className="stat">
      <span className="stat-label">{label}</span>
      <span className="stat-value">{value}</span>
    </div>
  );
}

export function OverviewPage() {
  const { user } = useAuth();
  const { data, error, loading, reload } = useAsync(() => Promise.all([api.tunnels(), api.usage(14)]));

  const [tunnels, usage] = data ?? [[], []];
  const total = usage.reduce((sum, u) => sum + u.requests, 0);
  const errors = usage.reduce((sum, u) => sum + u.errors, 0);
  const today = new Date().toISOString().slice(0, 10);
  const todayRequests = usage.filter((u) => u.day === today).reduce((sum, u) => sum + u.requests, 0);
  const isNew = tunnels.length === 0 && total === 0;

  return (
    <>
      <PageHeader title={`Welcome${user?.displayName ? `, ${user.displayName}` : ""}`} description="Your tunnels and traffic at a glance." />
      {error ? <ErrorBanner message={error} onRetry={reload} /> : !data && loading ? (
        <>
          <div className="stats" aria-hidden="true">{[0, 1, 2, 3].map((i) => <div key={i} className="stat"><Loading lines={2} label="" /></div>)}</div>
          <Card><Loading lines={4} /></Card>
        </>
      ) : (
        <>
          {isNew && (
            <Card title="Start your first tunnel">
              <ol className="steps steps-commands">
                <li>
                  <span>Sign the CLI in to this account. It opens this dashboard to approve the login.</span>
                  <CommandBlock command="awid login" />
                </li>
                <li>
                  <span>Start your app, then expose its port.</span>
                  <CommandBlock command="awid http 3000" />
                </li>
                <li>
                  <span>For an address that stays the same, reserve a subdomain under <Link to="/dashboard/projects">Projects</Link> and start with it.</span>
                  <CommandBlock command="awid http 3000 --subdomain my-app" />
                </li>
              </ol>
            </Card>
          )}
          <div className="stats">
            <Stat label="Tunnels online" value={formatNumber(tunnels.length)} />
            <Stat label="Requests today (UTC)" value={formatNumber(todayRequests)} />
            <Stat label="Requests, 14 days" value={formatNumber(total)} />
            <Stat label="Server errors, 14 days" value={formatNumber(errors)} />
          </div>
          <Card title="Online tunnels" actions={<Link to="/dashboard/tunnels">Manage tunnels</Link>}>
            <TunnelTable tunnels={tunnels} />
          </Card>
          <Card title="Requests per day, last 14 days" actions={<Link to="/dashboard/usage">Usage details</Link>}>
            <RequestsChart points={dailyTotals(usage, 14)} title="Requests per day, last 14 days" hideTitle />
          </Card>
        </>
      )}
    </>
  );
}
