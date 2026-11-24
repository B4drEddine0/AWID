import { Link } from "react-router-dom";
import { api } from "../api";
import { useAuth } from "../auth";
import { Card, CommandBlock, Empty, ErrorBanner, Loading, PageHeader, useAsync, usePolling } from "../components/ui";
import { RequestsChart } from "../components/RequestsChart";
import { DeploymentTable } from "./DeployPage";
import { TunnelTable } from "./TunnelsPage";
import { statusInfo } from "../deploy";
import { dailyTotals, formatNumber } from "../format";

function Stat({ label, value }: { label: string; value: string }) {
  return (
    <div className="stat">
      <span className="stat-label">{label}</span>
      <span className="stat-value">{value}</span>
    </div>
  );
}

/** How many deployments are shown on the overview; the Deploy page has the rest. */
const overviewDeployments = 5;

/**
 * The Deploy half of the product, next to the tunnels. It loads on its own and never affects the tunnel overview: while it loads or if it cannot be read, the rest of
 * the page is exactly what it was. Refreshes while something is changing (starting, updating, being deleted).
 */
function DeploySummary() {
  const { data, error, loading, reload } = useAsync(() => api.deployments());
  const changing = (data ?? []).some((d) => statusInfo(d.status).inProgress);
  usePolling(reload, changing ? 3000 : 30000);

  const deployments = data ?? [];
  const attention = deployments.filter((d) => ["failed", "crashlooping"].includes(d.status.toLowerCase())).length;
  const updating = deployments.filter((d) => d.status.toLowerCase() === "updating").length;
  const running = deployments.filter((d) => d.status.toLowerCase() === "running").length;

  return (
    <Card title="Deployments" actions={<Link to="/dashboard/deploy">Manage deployments</Link>}>
      {!data && loading ? <Loading lines={2} label="Loading deployments…" /> : !data && error ? (
        <p className="muted small">Your deployments cannot be shown right now. They are on the <Link to="/dashboard/deploy">Deploy page</Link>.</p>
      ) : deployments.length === 0 ? (
        <Empty title="No deployments yet">
          Run a container from your own image on its own public address. Push it with the AWID CLI, then create the deployment under <Link to="/dashboard/deploy">Deploy</Link>.
        </Empty>
      ) : (
        <>
          <div className="stats">
            <Stat label="Deployments" value={formatNumber(deployments.length)} />
            <Stat label="Running" value={formatNumber(running)} />
            <Stat label="Updating" value={formatNumber(updating)} />
            <Stat label="Need attention" value={formatNumber(attention)} />
          </div>
          {attention > 0 && <p className="section-note">{attention === 1 ? "A deployment has" : `${attention} deployments have`} failed or keep crashing. Open {attention === 1 ? "it" : "them"} to see the last error and the logs.</p>}
          <DeploymentTable deployments={deployments.slice(0, overviewDeployments)} />
          {deployments.length > overviewDeployments && <p className="small muted">Showing {overviewDeployments} of {deployments.length}. <Link to="/dashboard/deploy">See all deployments</Link></p>}
        </>
      )}
    </Card>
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
      <PageHeader title={`Welcome${user?.displayName ? `, ${user.displayName}` : ""}`} description="Your tunnels, deployments and traffic at a glance." />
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
          <DeploySummary />
          <Card title="Requests per day, last 14 days" actions={<Link to="/dashboard/usage">Usage details</Link>}>
            <RequestsChart points={dailyTotals(usage, 14)} title="Requests per day, last 14 days" hideTitle />
          </Card>
        </>
      )}
    </>
  );
}
