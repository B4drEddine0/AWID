import { Link } from "react-router-dom";
import type { Deployment, DeployStatus } from "../api";
import { cpuCoresText, isStopped, quota } from "../deploy";
import { Card } from "./ui";

/**
 * The account's plan and how much of it is used: deployments (running and stopped both count, a stopped one keeps its slot), the per-deployment limits, and what happens at the
 * limit. Every number here is enforced by the platform.
 */
export function PlanUsage({ status, deployments }: { status: DeployStatus; deployments: Deployment[] }) {
  const used = deployments.length;
  const { remaining, atLimit, percent } = quota(used, status.maxDeployments);
  const running = deployments.filter((d) => !isStopped(d)).length;
  const planName = status.planName ?? (status.access === "beta" ? "Beta" : status.access === "preview" ? "Free" : "No plan");

  return (
    <Card title="Your plan" actions={<Link className="button button-small" to="/dashboard/billing">Plans and billing</Link>}>
      <dl className="details">
        <dt>Plan</dt>
        <dd><strong>{planName}</strong></dd>
        <dt>Deployments</dt>
        <dd>
          <div className="meter" role="meter" aria-valuemin={0} aria-valuemax={status.maxDeployments} aria-valuenow={used} aria-label="Deployments used">
            <span className={atLimit ? "meter-fill meter-full" : "meter-fill"} style={{ width: `${percent}%` }} />
          </div>
          <span>{used} of {status.maxDeployments} used ({running} running, {used - running} stopped) · {remaining} left</span>
        </dd>
        <dt>Each deployment</dt>
        <dd>up to {status.maxMemoryMb} MB memory, {cpuCoresText(status.maxCpuCores)} and {status.maxDiskMb} MB disk</dd>
      </dl>
      {atLimit && (
        <p className="small">
          <strong>You have reached your plan's limit.</strong> A new deployment is refused until you delete one (stopping does not free a slot) or move to a larger plan. Your existing
          deployments keep running and can still be updated, stopped and started.
        </p>
      )}
    </Card>
  );
}
