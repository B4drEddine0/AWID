import { useRef, useState, type ChangeEvent, type FormEvent } from "react";
import { api, type Deployment } from "../api";
import { describeDeployError, describeLoadError, formFromDeployment, expandImageRef, imageRefProblems, registryOf, validateUpdateForm, type DeploymentFormErrors, type DeploymentFormValues, type DeploymentLimits } from "../deploy";
import { usePlatformRegistry } from "../registry";
import { DeploymentFields } from "./DeploymentFields";
import { Card, CommandBlock, ErrorBanner, Loading, useAsync } from "./ui";

/**
 * Updates a deployment in place: the same id, name and address, a new image and configuration. The form starts from what the deployment runs now (the platform sends it
 * back, except the values of the environment variables, which are secrets). An update replaces the WHOLE configuration, so the form says what that means for the
 * environment variables instead of guessing. It does not run while another update, or a delete, is in progress.
 */
export function UpdateDeploymentForm({ deployment, userId, limits, emailVerified, blockedReason, onApplied, onUncertainOutcome, onCancel }: {
  deployment: Deployment;
  userId: string;
  limits: DeploymentLimits;
  emailVerified: boolean;
  /** Why an update cannot be started right now (another one is running, the deployment is being deleted); null when it can. */
  blockedReason: string | null;
  /** The platform said the update was applied. */
  onApplied: (updated: Deployment) => void;
  /** The request failed in a way that does not say whether the update took effect: the page checks the deployment itself and reports. */
  onUncertainOutcome: () => void;
  onCancel: () => void;
}) {
  const initial = formFromDeployment(deployment, userId);
  // The host this deployment already uses is the platform's: an update can complete "<name>@sha256:…" even before the registry status has loaded.
  const registry = usePlatformRegistry() ?? registryOf(deployment.imageRef);
  const envNames = deployment.envVarNames ?? [];
  const [values, setValues] = useState<DeploymentFormValues>(() => initial ?? { name: deployment.name, imageRef: "", port: "8080", memoryMb: "256", cpuCores: "0.25", diskMb: "512", healthCheckPath: "/health", env: "" });
  const [errors, setErrors] = useState<DeploymentFormErrors>({});
  const [removeEnv, setRemoveEnv] = useState(false);
  const [failure, setFailure] = useState<{ message: string; problems: string[] } | null>(null);
  const [busy, setBusy] = useState(false);
  const form = useRef<HTMLFormElement>(null);

  const set = (field: keyof DeploymentFormValues) => (event: ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => {
    setValues((current) => ({ ...current, [field]: event.target.value }));
    setErrors((current) => (current[field] ? { ...current, [field]: undefined } : current));
  };

  function checkImage() {
    const ref = expandImageRef(values.imageRef, registry, userId);
    if (ref.includes("@") && !ref.includes("/")) return;   // "<name>@sha256:…" while the registry is not known yet: checked again on submit
    if (ref) setErrors((current) => ({ ...current, imageRef: imageRefProblems(ref, userId).join(" ") || undefined }));
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (busy || blockedReason) return;
    setFailure(null);
    const { errors: found, body } = validateUpdateForm(values, userId, limits, { envNames, removeEnv }, registry);
    setErrors(found);
    if (!body) {
      requestAnimationFrame(() => form.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus());
      return;
    }

    setBusy(true);
    try {
      onApplied(await api.updateDeployment(deployment.deploymentId, body));
    } catch (e) {
      const info = describeDeployError(e, "update");
      setFailure(info);
      if (info.ambiguous) onUncertainOutcome();
    } finally {
      setBusy(false);
    }
  }

  const envHint = envNames.length > 0
    ? `Currently set: ${envNames.join(", ")}. Their values are never shown. Leave this empty to keep them as they are. Entering variables here replaces ALL of them (and makes them all secret), so enter every variable you want, as KEY=VALUE lines. To add, change or remove single variables, use "Environment variables" above instead.`
    : "Optional. One KEY=VALUE per line. Leave it empty to leave the environment as it is.";
  const cannot = !emailVerified ? "Verify your email address to update deployments." : blockedReason;

  return (
    <div className="stack">
      <p className="section-note">
        Replace the running container with a new image or settings. The address stays the same. Your app is briefly unavailable while the container is replaced, and if the new version
        cannot start or does not become healthy within 45 seconds, the previous one is restored. Push the new image first with the AWID CLI, then paste the reference it prints:
      </p>
      <CommandBlock command="awid deploy push" />
      <p className="section-note">
        Everything below replaces the current configuration, so check each value, except the environment variables, which stay as they are unless you enter new ones. <code>awid deploy push</code> does the same in one step from your <code>awid.toml</code>.
      </p>

      {failure && (
        <div className="stack">
          <ErrorBanner message={failure.message} />
          {failure.problems.length > 0 && <ul className="section-note">{failure.problems.map((p) => <li key={p}>{p}</li>)}</ul>}
        </div>
      )}

      <form ref={form} onSubmit={submit} noValidate className="stack">
        <DeploymentFields
          values={values} errors={errors} limits={limits} set={set} onImageBlur={checkImage}
          nameLocked envHint={envHint} envDisabled={removeEnv}
        />

        {envNames.length > 0 && (
          <label className="row small">
            <input type="checkbox" checked={removeEnv} onChange={(e) => { setRemoveEnv(e.target.checked); setErrors((c) => ({ ...c, env: undefined })); }} />
            <span>Remove all {envNames.length} environment variable{envNames.length === 1 ? "" : "s"} instead of keeping them</span>
          </label>
        )}

        <div className="row">
          <button className="button button-primary" disabled={busy || Boolean(cannot)}>{busy ? "Updating…" : "Update deployment"}</button>
          <button type="button" className="button" disabled={busy} onClick={onCancel}>Cancel</button>
          {cannot && <span className="small muted">{cannot}</span>}
        </div>
      </form>
    </div>
  );
}

/**
 * The "Update this deployment" card: closed until asked for, so the page is not a form first. Opening it loads the account's plan (the form checks against its limits).
 * Not offered when the platform did not send the deployment's configuration (an older server): an update would have to guess it.
 */
export function UpdateSection({ deployment, userId, emailVerified, blockedReason, onApplied, onUncertainOutcome }: {
  deployment: Deployment;
  userId: string;
  emailVerified: boolean;
  blockedReason: string | null;
  onApplied: (updated: Deployment) => void;
  onUncertainOutcome: () => void;
}) {
  const [open, setOpen] = useState(false);

  if (!formFromDeployment(deployment)) {
    return (
      <Card title="Update this deployment">
        <p className="section-note">This platform version cannot show the deployment's configuration here. Update it from your project folder with the AWID CLI:</p>
        <CommandBlock command="awid deploy push" />
      </Card>
    );
  }

  return (
    <Card title="Update this deployment">
      {open
        ? <UpdateWithPlan deployment={deployment} userId={userId} emailVerified={emailVerified} blockedReason={blockedReason} onApplied={(d) => { setOpen(false); onApplied(d); }} onUncertainOutcome={() => { setOpen(false); onUncertainOutcome(); }} onCancel={() => setOpen(false)} />
        : (
          <div className="stack">
            <p className="section-note">Deploy a new version of this app to the same address, or change its settings. This replaces the running container.</p>
            <div className="row"><button type="button" className="button button-primary button-small" onClick={() => setOpen(true)}>Update or redeploy…</button></div>
          </div>
        )}
    </Card>
  );
}

function UpdateWithPlan(props: { deployment: Deployment; userId: string; emailVerified: boolean; blockedReason: string | null; onApplied: (updated: Deployment) => void; onUncertainOutcome: () => void; onCancel: () => void }) {
  const plan = useAsync(async () => {
    try {
      return await api.deployStatus();
    } catch (e) {
      throw new Error(describeLoadError(e, "Could not load your plan."));
    }
  });

  if (plan.error && !plan.data) return <ErrorBanner message={plan.error} onRetry={plan.reload} />;
  if (!plan.data) return <Loading lines={3} label="Loading your plan…" />;
  if (plan.data.access === "payment_due") return <p className="section-note">The last payment for your plan did not go through, so this deployment cannot be updated until it is paid (update your payment method in Plans and billing). Running deployments are stopped after 72 hours, never deleted.</p>;
  if (plan.data.access === "none") return <p className="section-note">AWID Deploy needs an active Starter, Pro or Business plan, so its deployments cannot be updated. You can still delete this one.</p>;
  return <UpdateDeploymentForm {...props} limits={plan.data} />;
}
