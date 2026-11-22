import type { RegistryActiveCredential, RegistryStatus } from "./api";
import { formatRemaining } from "./format";

/** How the registry card describes the account's push credential. The colour is never the only signal: `label` always says it. */
export interface CredentialSummary { tone: "neutral" | "online" | "warning"; label: string; detail: string }

/**
 * A push credential that is past its expiry no longer works, whatever the janitor has or has not cleaned up yet: it is described as no credential at all, which is what the
 * server's own status does too.
 */
export function activeCredentialOf(status: RegistryStatus, now: Date = new Date()): RegistryActiveCredential | null {
  const credential = status.activeCredential;
  if (!credential) return null;
  if (credential.expiresAt && new Date(credential.expiresAt).getTime() <= now.getTime()) return null;
  return credential;
}

export function credentialSummary(status: RegistryStatus, now: Date = new Date()): CredentialSummary {
  const credential = activeCredentialOf(status, now);
  if (!credential) return { tone: "neutral", label: "None active", detail: "A push credential is requested when you run the push, and revoked when it is done." };
  if (credential.state === "pending" || !credential.expiresAt)
    return { tone: "warning", label: "Being created", detail: "A push is requesting its credential right now." };
  return { tone: "online", label: "Active", detail: `Expires in ${formatRemaining(credential.expiresAt, now)}.` };
}

/** The image path a push goes to: `<registry>/<namespace>/<name>`. Every image reference starts with the first two parts. */
export function imagePath(status: RegistryStatus): string {
  return `${status.registry}/${status.namespace}/<name>`;
}

export function imageExample(status: RegistryStatus): string {
  return `${status.registry}/${status.namespace}/my-app@sha256:…`;
}

/** How often the page re-reads the status: only while a credential exists (it appears, expires or is revoked from outside this page). */
export const credentialPollMs = 30_000;
