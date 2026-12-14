import { useEffect, useState } from "react";
import { api, type RegistryActiveCredential, type RegistryStatus } from "./api";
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

let platformRegistry: Promise<string | null> | null = null;

/**
 * The platform registry's host, read once from the registry status. It is never displayed: the forms use it to complete an image entered as `<name>@sha256:…`. Null while
 * loading, or when the platform has no registry (the person then enters a full reference).
 */
export function usePlatformRegistry(): string | null {
  const [registry, setRegistry] = useState<string | null>(null);
  useEffect(() => {
    let live = true;
    // Only a known host is kept: a failure or a platform without a registry is asked again next time.
    platformRegistry ??= api.registry().then(
      (s) => { if (!s?.registry) platformRegistry = null; return s?.registry || null; },
      () => { platformRegistry = null; return null; },
    );
    void platformRegistry.then((r) => { if (live) setRegistry(r); });
    return () => { live = false; };
  }, []);
  return registry;
}

/** Tests only: forget the cached registry host. */
export function resetPlatformRegistryForTests() { platformRegistry = null; }

/** How often the page re-reads the status: only while a credential exists (it appears, expires or is revoked from outside this page). */
export const credentialPollMs = 30_000;
