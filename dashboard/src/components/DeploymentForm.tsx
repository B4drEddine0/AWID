import { useRef, useState, type ChangeEvent, type FormEvent } from "react";
import { api, type Deployment } from "../api";
import { defaultFormValues, describeDeployError, expandImageRef, imageRefProblems, validateDeploymentForm, type DeploymentFormErrors, type DeploymentFormValues, type DeploymentLimits } from "../deploy";
import { usePlatformRegistry } from "../registry";
import { DeploymentFields } from "./DeploymentFields";
import { CommandBlock, ErrorBanner } from "./ui";

/**
 * Creates a deployment from an image that is already in the registry. The image is pushed with the AWID CLI, not from this page: the form says so first,
 * and checks the image reference against the platform's image policy (the registry's digest and namespace rules) before anything is sent.
 */
export function DeploymentForm({ userId, limits, emailVerified, atLimit, limitMessage, onCreated, onUncertainOutcome }: {
  userId: string;
  limits: DeploymentLimits;
  emailVerified: boolean;
  /** The account already has as many deployments as its plan allows. */
  atLimit: boolean;
  /** Why a creation is not possible now (the plan's running or saved limit), shown next to the disabled button. */
  limitMessage?: string;
  onCreated: (deployment: Deployment) => void;
  /** The request failed in a way that does not say whether the deployment was created: the caller refreshes its list. */
  onUncertainOutcome?: () => void;
}) {
  const [values, setValues] = useState<DeploymentFormValues>(() => defaultFormValues(limits));
  const registry = usePlatformRegistry();
  const [errors, setErrors] = useState<DeploymentFormErrors>({});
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
    setFailure(null);
    const { errors: found, body } = validateDeploymentForm(values, userId, limits, registry);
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

  return (
    <div className="stack">
      <div className="stack">
        <p className="section-note">
          <strong>Push your image first.</strong> A deployment runs an image that is already in the AWID registry. Push yours with the AWID CLI, from your project folder:
        </p>
        <CommandBlock command="awid deploy push" />
        <p className="section-note">
          It builds your project, pushes the image and prints its reference, which ends in <code>@sha256:…</code>. Paste that reference below.
          <code> awid deploy push</code> also creates the deployment named in your <code>awid.toml</code> the first time, and updates that same deployment on later pushes; use this form to create another deployment from an image you have already pushed.
        </p>
      </div>

      {failure && (
        <div className="stack">
          <ErrorBanner message={failure.message} />
          {failure.problems.length > 0 && <ul className="section-note">{failure.problems.map((p) => <li key={p}>{p}</li>)}</ul>}
        </div>
      )}

      <form ref={form} onSubmit={submit} noValidate className="stack">
        <DeploymentFields values={values} errors={errors} limits={limits} set={set} onImageBlur={checkImage} />

        <div className="row">
          <button className="button button-primary" disabled={busy || !emailVerified || atLimit}>{busy ? "Creating…" : "Create deployment"}</button>
          {!emailVerified && <span className="small muted">Verify your email address to create deployments.</span>}
          {emailVerified && atLimit && <span className="small muted">{limitMessage ?? "Your plan's deployments are all in use. Delete one to create another."}</span>}
        </div>
      </form>
    </div>
  );
}
