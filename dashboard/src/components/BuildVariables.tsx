import type { BuildVariables } from "../api";
import { isPublicBuildName } from "../envNames";
import { Card, CommandBlock } from "./ui";

/**
 * The BUILD-TIME variables of a deployment: the names the CLI reported with the push that built this image. They are not runtime environment variables: they exist only while the image is
 * built (build arguments are compiled into it; build secrets are mounted during the build and never enter it), so changing one needs a new push, not a restart. Only names are shown:
 * the platform never receives a build-time value.
 */
export function BuildVariablesSection({ buildVariables }: { buildVariables: BuildVariables | null | undefined }) {
  const args = buildVariables?.args ?? [];
  const secrets = buildVariables?.secrets ?? [];
  const reported = Boolean(buildVariables);
  const frontend = args.filter(isPublicBuildName);

  return (
    <Card title="Build-time variables">
      <div className="stack">
        <p className="section-note">
          These were used when the image was <strong>built</strong>, not when it runs, and they are managed on your machine, in <code>awid.toml</code>. They are separate from the environment variables above:
          changing one needs a new <code>awid deploy push</code> (a rebuild), not a restart. Only their names are shown here; their values never leave your machine.
        </p>

        {!reported && <p className="small muted">The CLI that deployed this version did not report its build-time variables (an older CLI, or the deployment was created without a push). Run <code>awid deploy push</code> to record them.</p>}
        {reported && args.length === 0 && secrets.length === 0 && <p className="small muted">The last push used no build-time variables.</p>}

        {args.length > 0 && (
          <div className="stack">
            <p><strong>Build arguments</strong> <span className="small muted">(<code>[build.args]</code>: not secrets)</span></p>
            <ul aria-label="Build arguments">{args.map((n) => <li key={n}><code>{n}</code>{isPublicBuildName(n) && <span className="small muted"> — public: compiled into the frontend</span>}</li>)}</ul>
          </div>
        )}

        {secrets.length > 0 && (
          <div className="stack">
            <p><strong>Build secrets</strong> <span className="small muted">(<code>build_secrets</code>: used only during the build, never stored in the image)</span></p>
            <ul aria-label="Build secrets">{secrets.map((n) => <li key={n}><code>{n}</code></li>)}</ul>
          </div>
        )}

        {frontend.length > 0 && (
          <p className="section-note">
            <strong>{frontend.join(", ")}</strong> {frontend.length === 1 ? "is" : "are"} embedded in the frontend assets (JavaScript your visitors download), so {frontend.length === 1 ? "its" : "their"} value is public and a change
            only takes effect after a rebuild. Never put a secret in a <code>NEXT_PUBLIC_*</code> or <code>VITE_*</code> variable.
          </p>
        )}

        <CommandBlock command="awid deploy push" label="Copy the push command" />
      </div>
    </Card>
  );
}
