import { useEffect, useState } from "react";
import { Link, useLocation, useNavigate } from "react-router-dom";
import { api, type Deployment } from "../api";
import { useAuth } from "../auth";
import { DeploymentForm } from "../components/DeploymentForm";
import { Onboarding } from "../components/Onboarding";
import { PlanUsage } from "../components/PlanUsage";
import { RegistryCard } from "../components/RegistryCard";
import { Card, DeploymentAddress, DeploymentStatus, Empty, ErrorBanner, Loading, PageHeader, RefreshWarning, SuccessBanner, useAsync, usePolling, WarningBanner } from "../components/ui";
import { cpuCoresText, createBlockedText, describeLoadError, displayStatus, planCounts, pollInterval, resourcesText, statusInfo } from "../deploy";
import { formatDate } from "../format";
import { activeCredentialOf, credentialPollMs } from "../registry";

/**
 * The account's Deploy access and its deployments. Both are always loaded: the Deploy API lists, shows and deletes an account's deployments whatever its
 * access, so an account that has lost access (or never had it) still sees, and can delete, what it has. Access only decides whether it may create more.
 */
async function loadOverview() {
  try {
    const [status, deployments] = await Promise.all([api.deployStatus(), api.deployments()]);
    return { status, deployments };
  } catch (e) {
    throw new Error(describeLoadError(e, "Could not load your deployments."));
  }
}

/**
 * The account's registry status for the card. It loads on its own so that a registry that is slow, failing or switched off never affects the deployments below it: a 404
 * means the platform has no registry credential service, and the card is then simply absent.
 */
async function loadRegistry() {
  try {
    return { status: await api.registry() };
  } catch (e) {
    throw new Error(describeLoadError(e, "Could not load your registry details."));
  }
}

/** Re-reads the registry status while a push credential exists. Rendered only then, so nothing polls when there is nothing to watch. */
function RegistryPoller({ reload }: { reload: () => unknown }) {
  usePolling(reload, credentialPollMs);
  return null;
}

export function DeploymentTable({ deployments }: { deployments: Deployment[] }) {
  return (
    <div className="table-wrap">
      <table className="table-stack">
        <thead>
          <tr>
            <th scope="col">Name</th>
            <th scope="col">Status</th>
            <th scope="col">Address</th>
            <th scope="col">Resources</th>
            <th scope="col">Last updated</th>
            <th scope="col">Created</th>
          </tr>
        </thead>
        <tbody>
          {deployments.map((d) => (
            <tr key={d.deploymentId}>
              <td className="cell-primary"><Link to={`/dashboard/deploy/${encodeURIComponent(d.deploymentId)}`}>{d.name}</Link></td>
              <td data-label="Status"><DeploymentStatus status={displayStatus(d)} /></td>
              <td data-label="Address">
                <DeploymentAddress url={d.publicUrl} />
              </td>
              <td data-label="Resources">{resourcesText(d) ?? <span className="muted">—</span>}</td>
              <td data-label="Last updated">{d.updatedAt ? <time dateTime={d.updatedAt} title={formatDate(d.updatedAt)}>{formatDate(d.updatedAt)}</time> : <span className="muted">Never</span>}</td>
              <td data-label="Created">{formatDate(d.createdAt)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

export function DeployPage() {
  const { user } = useAuth();
  const navigate = useNavigate();
  const location = useLocation();
  const { data, error, loading, reload } = useAsync(loadOverview);
  const registry = useAsync(loadRegistry);

  // A message handed over by the page that sent the user here (for example "deleted"); shown once, not again after a refresh.
  const [notice] = useState(() => (location.state as { notice?: string } | null)?.notice ?? null);
  useEffect(() => {
    if (notice) navigate(location.pathname, { replace: true, state: null });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const deployments = data?.deployments ?? [];
  const changing = deployments.some((d) => statusInfo(d.status).inProgress);
  usePolling(reload, pollInterval(changing ? "starting" : undefined));

  const limits = data?.status;
  const suspended = limits?.access === "suspended";
  const noAccess = limits?.access === "none" || limits?.access === "payment_due" || suspended;   // only an active paid plan ("subscription") grants Deploy

  return (
    <>
      <PageHeader title="Deploy" description="Run containers from your own images on AWID, each on its own public HTTPS address." />
      {notice && <SuccessBanner>{notice}</SuccessBanner>}

      {error && !data ? (
        <Card><ErrorBanner message={error} onRetry={reload} /></Card>
      ) : !data && loading ? (
        <Card><Loading lines={4} /></Card>
      ) : data && limits ? (
        <>
          {/* A refresh that fails once the page has loaded must not replace it: what the user typed into the form below would be lost. */}
          {error && <RefreshWarning message={error} onRetry={reload} />}

          {suspended && (
            <WarningBanner>
              <strong>Your account is suspended.</strong> {limits.suspensionReason ?? ""} New deployments, updates, restarts and starts are refused; your deployments and their data are
              kept. Contact support to resolve it.
            </WarningBanner>
          )}

          {noAccess && !suspended && limits?.access === "payment_due" && (
            <WarningBanner>
              <strong>The last payment for your plan did not go through.</strong> AWID Deploy is paused for your account: nothing can be created, started, restarted or changed until
              it is paid. Running deployments are stopped after 72 hours, never deleted. <Link to="/dashboard/billing">Update your payment method in Plans and billing</Link>; access comes back
              by itself once the payment is confirmed.
            </WarningBanner>
          )}

          {noAccess && !suspended && limits?.access !== "payment_due" && (deployments.length === 0 ? (
            <Card>
              <Empty title="AWID Deploy needs a paid plan">
                Running apps on AWID is part of the Starter, Pro and Business plans; the Free plan covers tunnels and the dashboard. <Link to="/dashboard/billing">Choose a plan</Link>.
              </Empty>
            </Card>
          ) : (
            <WarningBanner>
              Your account has no active Starter, Pro or Business plan, so deployments cannot be created, started, restarted or changed. Running deployments are stopped 72 hours after
              the plan ended, never deleted; you can still open, review, stop and delete them. <Link to="/dashboard/billing">Choose a plan</Link> to run them again.
            </WarningBanner>
          ))}

          {!noAccess && <PlanUsage status={limits} deployments={deployments} />}

          {!noAccess && deployments.length === 0 && <Onboarding />}

          {(!noAccess || deployments.length > 0) && (
            <Card title={noAccess ? `Your deployments (${deployments.length})` : `Your deployments (${deployments.length} of ${limits.maxSavedProjects} kept)`}>
              {!noAccess && (
                <p className="section-note">
                  Each deployment may use up to {limits.maxMemoryMb} MB of memory, {cpuCoresText(limits.maxCpuCores)} and {limits.maxDiskMb} MB of disk; the table shows what each one is set to use. This list refreshes while the page is open.
                </p>
              )}
              {deployments.length === 0
                ? <Empty title="No deployments yet">Follow the steps above, or create one below from an image you have pushed with the AWID CLI.</Empty>
                : <DeploymentTable deployments={deployments} />}
            </Card>
          )}

          {!noAccess && registry.data?.status && (
            <>
              {registry.error && <RefreshWarning message={registry.error} onRetry={registry.reload} />}
              <RegistryCard status={registry.data.status} />
              {activeCredentialOf(registry.data.status) && <RegistryPoller reload={registry.reload} />}
            </>
          )}
          {!noAccess && !registry.data && registry.error && (
            <Card title="Push your image"><ErrorBanner message={registry.error} onRetry={registry.reload} /></Card>
          )}

          {!noAccess && (
            <Card title="Create a deployment">
              <DeploymentForm
                userId={user?.id ?? ""}
                limits={limits}
                emailVerified={Boolean(user?.emailVerifiedAt)}
                atLimit={planCounts(deployments, limits).createBlockedBy !== null}
                limitMessage={createBlockedText(planCounts(deployments, limits).createBlockedBy, planCounts(deployments, limits)) ?? undefined}
                onCreated={(d) => navigate(`/dashboard/deploy/${encodeURIComponent(d.deploymentId)}`, { state: { notice: `Deployment "${d.name}" was created and is starting.` } })}
                onUncertainOutcome={() => void reload()}
              />
            </Card>
          )}
        </>
      ) : null}
    </>
  );
}
