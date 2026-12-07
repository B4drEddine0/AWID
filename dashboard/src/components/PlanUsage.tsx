import { Link } from "react-router-dom";
import type { Deployment, DeployStatus } from "../api";
import { cpuCoresText, createBlockedText, planCounts } from "../deploy";
import { Card } from "./ui";

function Meter({ label, used, max, percent, full }: { label: string; used: number; max: number; percent: number; full: boolean }) {
  return (
    <div className="meter" role="meter" aria-valuemin={0} aria-valuemax={max} aria-valuenow={used} aria-label={label}>
      <span className={full ? "meter-fill meter-full" : "meter-fill"} style={{ width: `${percent}%` }} />
    </div>
  );
}

/**
 * The account's plan and how much of it is used. Two counts: RUNNING deployments (a stopped one does not count) and KEPT deployments (running and stopped both count: a stopped
 * deployment keeps its slot until it is deleted). Then the per-deployment limits, and what happens at a limit. Every number here is enforced by the platform.
 */
export function PlanUsage({ status, deployments }: { status: DeployStatus; deployments: Deployment[] }) {
  const counts = planCounts(deployments, status);
  const { saved, savedMax, running, runningMax, savedQuota, runningQuota } = counts;
  const blocked = createBlockedText(counts.createBlockedBy, counts);
  const planName = status.planName ?? (status.access === "payment_due" ? "Payment due" : status.access === "suspended" ? "Suspended" : "No paid plan");

  return (
    <Card title="Your plan" actions={<Link className="button button-small" to="/dashboard/billing">Plans and billing</Link>}>
      <dl className="details">
        <dt>Plan</dt>
        <dd><strong>{planName}</strong></dd>
        <dt>Running deployments</dt>
        <dd>
          <Meter label="Running deployments" used={running} max={runningMax} percent={runningQuota.percent} full={runningQuota.atLimit} />
          <span>{running} of {runningMax} running · {runningQuota.remaining} left</span>
        </dd>
        <dt>Saved projects</dt>
        <dd>
          <Meter label="Saved deployments" used={saved} max={savedMax} percent={savedQuota.percent} full={savedQuota.atLimit} />
          <span>{saved} of {savedMax} saved ({running} running, {saved - running} stopped) · {savedQuota.remaining} left</span>
        </dd>
        <dt>Each deployment</dt>
        <dd>up to {status.maxMemoryMb} MB memory, {cpuCoresText(status.maxCpuCores)} and {status.maxDiskMb} MB disk</dd>
      </dl>
      {blocked && (
        <p className="small">
          <strong>{blocked}</strong> Nothing is stopped or deleted for you: your existing deployments keep running and can still be updated, stopped and started (a start needs
          a free running slot).
        </p>
      )}
    </Card>
  );
}
