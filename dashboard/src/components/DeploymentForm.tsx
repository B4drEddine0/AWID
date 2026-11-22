import { useRef, useState, type ChangeEvent, type FormEvent } from "react";
import { api, type Deployment } from "../api";
import { defaultFormValues, describeDeployError, imageReferenceFormat, imageRefProblems, validateDeploymentForm, type DeploymentFormErrors, type DeploymentFormValues, type DeploymentLimits } from "../deploy";
import { CommandBlock, CopyButton, ErrorBanner, Field } from "./ui";

/**
 * Creates a deployment from an image that is already in the registry. The image is pushed with the AWID CLI, not from this page: the form says so first,
 * and checks the image reference against the platform's image policy (the registry's digest and namespace rules) before anything is sent.
 */
export function DeploymentForm({ userId, limits, emailVerified, atLimit, onCreated, onUncertainOutcome }: {
  userId: string;
  limits: DeploymentLimits;
  emailVerified: boolean;
  /** The account already has as many deployments as its plan allows. */
  atLimit: boolean;
  onCreated: (deployment: Deployment) => void;
  /** The request failed in a way that does not say whether the deployment was created: the caller refreshes its list. */
  onUncertainOutcome?: () => void;
}) {
  const [values, setValues] = useState<DeploymentFormValues>(() => defaultFormValues(limits));
  const [errors, setErrors] = useState<DeploymentFormErrors>({});
  const [failure, setFailure] = useState<{ message: string; problems: string[] } | null>(null);
  const [busy, setBusy] = useState(false);
  const form = useRef<HTMLFormElement>(null);

  const set = (field: keyof DeploymentFormValues) => (event: ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => {
    setValues((current) => ({ ...current, [field]: event.target.value }));
    setErrors((current) => (current[field] ? { ...current, [field]: undefined } : current));
  };

  function checkImage() {
    const ref = values.imageRef.trim();
    if (ref) setErrors((current) => ({ ...current, imageRef: imageRefProblems(ref, userId).join(" ") || undefined }));
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    setFailure(null);
    const { errors: found, body } = validateDeploymentForm(values, userId, limits);
    setErrors(found);
    if (!body) {
      requestAnimationFrame(() => form.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus());
      return;
    }

    setBusy(true);
    try {
      onCreated(await api.createDeployment(body));
    } catch (e) {
      const info = describeDeployError(e, "create");
      setFailure(info);
      if (info.ambiguous) onUncertainOutcome?.();
    } finally {
      setBusy(false);
    }
  }

  const invalid = (field: keyof DeploymentFormValues) => (errors[field] ? true : undefined);

  return (
    <div className="stack">
      <div className="stack">
        <p className="section-note">
          <strong>Push your image first.</strong> A deployment runs an image that is already in the AWID registry. Push yours with the AWID CLI, from your project folder:
        </p>
        <CommandBlock command="awid deploy push" />
        <p className="section-note">
          It builds your project, pushes the image and prints its reference, which ends in <code>@sha256:…</code>. Paste that reference below.
          <code> awid deploy push</code> also creates the deployment named in your <code>awid.toml</code>; use this form to create another deployment from an image you have already pushed.
        </p>
      </div>

      {failure && (
        <div className="stack">
          <ErrorBanner message={failure.message} />
          {failure.problems.length > 0 && <ul className="section-note">{failure.problems.map((p) => <li key={p}>{p}</li>)}</ul>}
        </div>
      )}

      <form ref={form} onSubmit={submit} noValidate className="stack">
        <Field label="Name" error={errors.name} hint="Becomes the public address of the deployment (https://<name>…). Lower-case letters, digits and hyphens.">
          <input required maxLength={63} autoComplete="off" autoCapitalize="none" spellCheck={false} value={values.name} aria-invalid={invalid("name")} onChange={set("name")} />
        </Field>

        <Field label="Image reference" error={errors.imageRef} hint={`The reference 'awid deploy push' printed: ${imageReferenceFormat}`}>
          <input
            required className="mono" autoComplete="off" autoCapitalize="none" spellCheck={false}
            placeholder="registry.example.com/…/my-app@sha256:…"
            value={values.imageRef} aria-invalid={invalid("imageRef")} onChange={set("imageRef")} onBlur={checkImage}
          />
        </Field>
        <p className="row small muted">
          Your namespace in the registry: <code>{userId}</code>
          <CopyButton value={userId} label="Copy namespace" className="button button-ghost button-small" iconOnly />
        </p>

        <div className="inline-form">
          <Field label="Port" error={errors.port} hint="The port your app listens on.">
            <input inputMode="numeric" value={values.port} aria-invalid={invalid("port")} onChange={set("port")} />
          </Field>
          <Field label="Memory (MB)" error={errors.memoryMb} hint={`Up to ${limits.maxMemoryMb} MB.`}>
            <input inputMode="numeric" value={values.memoryMb} aria-invalid={invalid("memoryMb")} onChange={set("memoryMb")} />
          </Field>
          <Field label="CPU (cores)" error={errors.cpuCores} hint={`Up to ${limits.maxCpuCores}.`}>
            <input inputMode="decimal" value={values.cpuCores} aria-invalid={invalid("cpuCores")} onChange={set("cpuCores")} />
          </Field>
          <Field label="Disk (MB)" error={errors.diskMb} hint={`Up to ${limits.maxDiskMb} MB.`}>
            <input inputMode="numeric" value={values.diskMb} aria-invalid={invalid("diskMb")} onChange={set("diskMb")} />
          </Field>
        </div>

        <Field label="Health check path" error={errors.healthCheckPath} hint="Requested by the platform to see whether your app is up.">
          <input className="mono" autoComplete="off" spellCheck={false} value={values.healthCheckPath} aria-invalid={invalid("healthCheckPath")} onChange={set("healthCheckPath")} />
        </Field>

        <Field label="Environment variables" error={errors.env} hint="Optional. One KEY=VALUE per line. Values are not shown again after you create the deployment.">
          <textarea rows={4} className="mono" autoComplete="off" autoCapitalize="none" spellCheck={false} value={values.env} aria-invalid={invalid("env")} onChange={set("env")} />
        </Field>

        <div className="row">
          <button className="button button-primary" disabled={busy || !emailVerified || atLimit}>{busy ? "Creating…" : "Create deployment"}</button>
          {!emailVerified && <span className="small muted">Verify your email address to create deployments.</span>}
          {emailVerified && atLimit && <span className="small muted">Your plan's deployments are all in use. Delete one to create another.</span>}
        </div>
      </form>
    </div>
  );
}
