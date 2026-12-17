import { useEffect, useState, type FormEvent } from "react";
import { api, ApiError, type DeploymentAddressInfo, type SubdomainAvailability } from "../api";
import { describeLoadError } from "../deploy";
import { formatDate } from "../format";
import { Card, DeploymentAddress, ErrorBanner, Field, Loading, useAsync } from "./ui";

/** The syntax of a subdomain; null when it may be asked for. Reserved and taken names are the server's to refuse. */
export function subdomainProblem(name: string): string | null {
  if (!/^[a-z0-9]([a-z0-9-]{1,61}[a-z0-9])$/.test(name)) return "Use 3-63 characters of a-z, 0-9 and '-', starting and ending with a letter or digit.";
  if (name[2] === "-" && name[3] === "-") return "A subdomain must not have '--' in the third and fourth position (reserved for internationalised names).";
  return null;
}

const checkAfterMs = 400;

/** null: this platform version cannot change addresses. */
async function loadAddress(id: string): Promise<{ address: DeploymentAddressInfo | null }> {
  try {
    return { address: await api.deploymentAddress(id) };
  } catch (e) {
    if (e instanceof ApiError && e.status === 404) return { address: null };
    throw new Error(describeLoadError(e, "Could not load the address."));
  }
}

/**
 * The public address of a deployment, and the way to change its subdomain. Only the routing changes: nothing is rebuilt or restarted, and the previous address keeps serving the app for a
 * while. A change can be confirmed only after the platform said that the name is free; the platform decides again when it is sent.
 */
export function AddressSection({ deploymentId, emailVerified, blockedReason, onChanged }: {
  deploymentId: string; emailVerified: boolean;
  /** Why it cannot be changed right now; null when it can. */
  blockedReason: string | null;
  onChanged: (summary: string) => void;
}) {
  const loaded = useAsync(() => loadAddress(deploymentId), [deploymentId]);
  const [open, setOpen] = useState(false);
  const title = "Public address";

  if (loaded.error && !loaded.data) return <Card title={title}><ErrorBanner message={loaded.error} onRetry={loaded.reload} /></Card>;
  if (!loaded.data) return <Card title={title}><Loading lines={2} label="Loading the address…" /></Card>;
  const address = loaded.data.address;
  if (!address) return null;
  const cannot = !emailVerified ? "Verify your email address to change the subdomain." : blockedReason;

  return (
    <Card title={title}>
      <div className="stack">
        <dl className="details">
          <dt>Subdomain</dt><dd><code>{address.subdomain}</code></dd>
          <dt>Public URL</dt><dd><DeploymentAddress url={address.publicUrl} /></dd>
          {address.previousUrl && address.previousUntil && (
            <><dt>Previous URL</dt><dd>{address.previousUrl.replace("https://", "")} <span className="small muted">keeps working until {formatDate(address.previousUntil)}</span></dd></>
          )}
        </dl>
        {open
          ? (
            <ChangeSubdomain deploymentId={deploymentId} address={address} cannot={cannot} onCancel={() => setOpen(false)}
              onStale={() => void loaded.reload()}
              onDone={async (now) => {
                setOpen(false);
                await loaded.reload();
                onChanged(`Your app is now at ${now.publicUrl}.${now.previousUrl ? " The previous address keeps working for a while, so nobody is cut off." : ""}`);
              }} />
          )
          : (
            <div className="row">
              <button type="button" className="button button-small" disabled={Boolean(cannot)} onClick={() => setOpen(true)}>Change subdomain…</button>
              {cannot && <span className="small muted">{cannot}</span>}
            </div>
          )}
      </div>
    </Card>
  );
}

type Check = { kind: "idle" } | { kind: "checking" } | { kind: "answer"; answer: SubdomainAvailability } | { kind: "failed"; message: string };

function ChangeSubdomain({ deploymentId, address, cannot, onCancel, onDone, onStale }: {
  deploymentId: string; address: DeploymentAddressInfo; cannot: string | null; onCancel: () => void; onDone: (now: DeploymentAddressInfo) => Promise<void>; onStale: () => void;
}) {
  const [text, setText] = useState("");
  const [check, setCheck] = useState<Check>({ kind: "idle" });
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);

  // Pasting the whole address is fine.
  const name = text.trim().toLowerCase().replace(/^https?:\/\//, "").replace(/\/.*$/, "");
  const wanted = name.endsWith(`.${address.domain}`) ? name.slice(0, -address.domain.length - 1) : name;
  const same = wanted === address.subdomain;
  const problem = wanted === "" || same ? null : subdomainProblem(wanted);

  useEffect(() => {
    if (wanted === "" || same || problem) { setCheck({ kind: "idle" }); return; }
    let current = true;
    setCheck({ kind: "checking" });
    const timer = setTimeout(() => {
      api.subdomainAvailability(wanted, deploymentId).then(
        (answer) => { if (current) setCheck({ kind: "answer", answer }); },
        (e: unknown) => { if (current) setCheck({ kind: "failed", message: describeLoadError(e, "The address could not be checked.") }); });
    }, checkAfterMs);
    return () => { current = false; clearTimeout(timer); };
  }, [wanted, same, problem, deploymentId]);

  const free = check.kind === "answer" && check.answer.subdomain === wanted && check.answer.available;
  const said = same ? "This is the current subdomain."
    : problem ? undefined
    : check.kind === "checking" ? "Checking…"
    : check.kind === "failed" ? check.message
    : check.kind === "answer" ? (check.answer.available ? `${wanted}.${address.domain} is available.` : undefined)
    : `The address becomes https://<subdomain>.${address.domain}.`;
  const refused = problem ?? (check.kind === "answer" && !check.answer.available ? check.answer.reason ?? "It is not available." : undefined);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!free || busy || cannot) return;
    setBusy(true);
    setFailure(null);
    try {
      await onDone(await api.changeDeploymentAddress(deploymentId, wanted));
    } catch (e) {
      if (e instanceof ApiError && e.status === 429) setFailure("Too many changes in a short time. The address was not changed; try again in a minute.");
      else if (e instanceof ApiError && e.detail) setFailure(e.detail);
      else {
        setFailure("The platform did not confirm the change, so the address may or may not have changed. The address shown above is the current one.");
        onStale();
      }
      setCheck({ kind: "idle" });
    } finally {
      setBusy(false);
    }
  }

  return (
    <form onSubmit={submit} noValidate className="stack" aria-label="Change subdomain">
      <p className="section-note">
        Only the address changes: your app is not rebuilt or restarted, and its data, variables and custom domains stay as they are. HTTPS works on the new address at once, and the previous address keeps
        working for 24 hours. Update links, webhooks and sign-in callbacks that use the old one.
      </p>
      {failure && <ErrorBanner message={failure} />}
      <Field label="New subdomain" hint={said} error={refused}>
        <input value={text} onChange={(e) => { setText(e.target.value); setFailure(null); }} placeholder={address.subdomain} autoComplete="off" autoCapitalize="none" spellCheck={false} disabled={busy} autoFocus />
      </Field>
      <div className="row">
        <button className="button button-primary button-small" disabled={!free || busy || Boolean(cannot)}>{busy ? "Changing…" : free ? `Move to ${wanted}.${address.domain}` : "Change subdomain"}</button>
        <button type="button" className="button button-small" disabled={busy} onClick={onCancel}>Cancel</button>
        {cannot && <span className="small muted">{cannot}</span>}
      </div>
    </form>
  );
}
