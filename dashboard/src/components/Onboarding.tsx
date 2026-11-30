import { Link } from "react-router-dom";
import { Card, CommandBlock } from "./ui";

/**
 * The first deployment, step by step: what to install, how the project is prepared, how environment variables are set, and where to look when something fails. Shown while the
 * account has no deployment yet.
 */
export function Onboarding() {
  return (
    <Card title="Your first deployment">
      <ol className="onboarding">
        <li>
          <strong>Install the AWID CLI and sign in.</strong> <Link to="/docs/installation">Installation guide</Link>
          <CommandBlock command="awid login" />
        </li>
        <li>
          <strong>Prepare your project.</strong> In your project folder, this detects the framework and writes a Dockerfile and an <code>awid.toml</code> that fit the platform
          (it never overwrites your files):
          <CommandBlock command="awid deploy init" />
        </li>
        <li>
          <strong>Build and deploy.</strong> The image is built on your machine, then deployed; the same command updates it later:
          <CommandBlock command="awid deploy push" />
        </li>
        <li>
          <strong>Set its environment variables.</strong> Each value is asked for at a hidden prompt; sensitive values are encrypted and never shown again. You can also manage them on
          the deployment's page. Saving restarts the deployment once with the new values:
          <CommandBlock command="awid deploy env set DATABASE_URL" />
        </li>
        <li>
          <strong>Open it.</strong> Every deployment gets its own HTTPS address, <code>https://&lt;name&gt;.awid.tech</code>. If it does not start, its page shows the reason, the
          activity and the logs. The usual causes: the app listens on <code>localhost</code> instead of <code>0.0.0.0</code>, or its health check path does not answer with a 2xx status.
        </li>
      </ol>
      <p className="small muted">Prefer the browser? Push an image with the CLI, then create the deployment with the form below. <Link to="/docs/deploy">Read the Deploy guide</Link>.</p>
    </Card>
  );
}
