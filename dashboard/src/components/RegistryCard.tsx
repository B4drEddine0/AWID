import { activeCredentialOf, credentialSummary, imageExample, imagePath } from "../registry";
import type { RegistryStatus } from "../api";
import { Breakable, Card, CommandBlock, CopyButton, WarningBanner } from "./ui";

/**
 * Where this account's images go and what state its push credential is in. READ-ONLY, by design: it never requests a credential, never shows one, and has no control to revoke
 * one. Pushing, issuing and revoking are done with the AWID CLI, where the credential lives for the length of one push and is then destroyed; a dashboard that could display
 * or hand out a registry password would defeat that. What it offers is the facts a person needs (host, namespace, the shape of an image reference) and the two commands.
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
        Deployments run images from the AWID registry. Push yours to your own namespace with the AWID CLI. For each push the platform issues a short-lived credential
        (about {status.credentialLifetimeMinutes} minutes) and revokes it when the push is done. This page only shows where your images go; it never issues, shows or revokes a credential.
      </p>

      <CommandBlock command="awid deploy push" />

      <dl className="details">
        <dt>Registry</dt>
        <dd><Breakable text={status.registry} /> <CopyButton value={status.registry} label="Copy registry host" className="button button-ghost button-small" iconOnly /></dd>
        <dt>Your namespace</dt>
        <dd><Breakable text={status.namespace} /> <CopyButton value={status.namespace} label="Copy namespace" className="button button-ghost button-small" iconOnly /></dd>
        <dt>Image path</dt>
        <dd><Breakable text={imagePath(status)} /></dd>
        <dt>Pinned reference</dt>
        <dd><Breakable text={imageExample(status)} /> <span className="small muted">— what <code>awid deploy push</code> prints</span></dd>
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
