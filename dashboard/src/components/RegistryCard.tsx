import { activeCredentialOf, credentialSummary } from "../registry";
import type { RegistryStatus } from "../api";
import { Card, CommandBlock, WarningBanner } from "./ui";

/**
 * Where this account's images go and what state its push credential is in. READ-ONLY, by design: it never requests a credential, never shows one, and has no control to revoke
 * one. Pushing, issuing and revoking are done with the AWID CLI, where the credential lives for the length of one push and is then destroyed; a dashboard that could display
 * or hand out a registry password would defeat that. Nor does it show the registry's host or the account's namespace: they are platform details that 'awid deploy push' fills in
 * by itself, so there is nothing here to copy or configure.
 */
export function RegistryCard({ status, now = new Date() }: { status: RegistryStatus; now?: Date }) {
  const summary = credentialSummary(status, now);
  const credential = activeCredentialOf(status, now);

  return (
    <Card title="Push your image">
      {status.paused && (
        <WarningBanner>
          <strong>Pushing is paused.</strong> The platform operator has temporarily stopped new pushes, so <code>awid deploy push</code> will be refused for now. Your running
          deployments are not affected, and pushing works again as soon as the pause is lifted.
        </WarningBanner>
      )}
      <p className="section-note">
        From your project folder, one command builds your image, uploads it to your space in the AWID registry and deploys it. There is nothing to configure: the registry and
        your namespace are chosen for you. Each push gets a short-lived credential (about {status.credentialLifetimeMinutes} minutes) that is revoked when the push is done;
        this page never issues, shows or revokes one.
      </p>

      <CommandBlock command="awid deploy push" />

      <dl className="details">
        <dt>Push credential</dt>
        <dd>
          <span className={`badge badge-${summary.tone}`}><span className="badge-dot" aria-hidden="true" /> {summary.label}</span>
          <span className="small muted"> {summary.detail}</span>
        </dd>
        <dt>Requests</dt>
        <dd>{status.issuance.usedLastHour} of {status.issuance.limitPerHour} credential requests used in the last hour</dd>
      </dl>

      {credential && credential.state !== "pending" && (
        <>
          <p className="section-note">
            Only one push credential can exist at a time, so a push is refused while this one does. If an earlier push was interrupted, remove its credential from your terminal:
          </p>
          <CommandBlock command="awid deploy registry revoke" />
        </>
      )}
    </Card>
  );
}
