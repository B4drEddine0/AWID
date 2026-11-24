import type { ChangeEvent } from "react";
import { imageReferenceFormat, type DeploymentFormErrors, type DeploymentFormValues, type DeploymentLimits } from "../deploy";
import { CopyButton, Field } from "./ui";

export type FieldChange = (field: keyof DeploymentFormValues) => (event: ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => void;

/**
 * The fields of a deployment's configuration, shared by the create form and the update form so that both look, validate and read the same: name, image reference,
 * port, memory, CPU, disk, health check path and environment variables. The surrounding form owns the values, the errors and the buttons.
 */
export function DeploymentFields({ values, errors, limits, userId, set, onImageBlur, nameLocked = false, envHint, envDisabled = false }: {
  values: DeploymentFormValues;
  errors: DeploymentFormErrors;
  limits: DeploymentLimits;
  userId: string;
  set: FieldChange;
  onImageBlur?: () => void;
  /** The name is fixed (an update): shown, not editable. */
  nameLocked?: boolean;
  envHint?: string;
  envDisabled?: boolean;
}) {
  const invalid = (field: keyof DeploymentFormValues) => (errors[field] ? true : undefined);

  return (
    <>
      <Field
        label="Name" error={errors.name}
        hint={nameLocked
          ? "The name, and so the address, cannot be changed. To use another name, create a new deployment."
          : "Becomes the public address of the deployment (https://<name>…). Lower-case letters, digits and hyphens."}
      >
        <input required maxLength={63} autoComplete="off" autoCapitalize="none" spellCheck={false} readOnly={nameLocked} value={values.name} aria-invalid={invalid("name")} onChange={set("name")} />
      </Field>

      <Field label="Image reference" error={errors.imageRef} hint={`The reference 'awid deploy push' printed: ${imageReferenceFormat}`}>
        <input
          required className="mono" autoComplete="off" autoCapitalize="none" spellCheck={false}
          placeholder="registry.example.com/…/my-app@sha256:…"
          value={values.imageRef} aria-invalid={invalid("imageRef")} onChange={set("imageRef")} onBlur={onImageBlur}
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

      <Field label="Environment variables" error={errors.env} hint={envHint ?? "Optional. One KEY=VALUE per line. Values are not shown again after you create the deployment."}>
        <textarea rows={4} className="mono" autoComplete="off" autoCapitalize="none" spellCheck={false} disabled={envDisabled} value={values.env} aria-invalid={invalid("env")} onChange={set("env")} />
      </Field>
    </>
  );
}
