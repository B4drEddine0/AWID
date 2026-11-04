import { Link } from "react-router-dom";
import { useAuth } from "../auth";
import { Icon, type IconName } from "../components/Icon";
import { CommandBlock } from "../components/ui";
import { dashboardPath, docsUrl, installCommand } from "../routes";
import { PublicLayout } from "./PublicLayout";

// Every statement on this page describes current CLI and gateway behaviour (README.md,
// docs/architecture.md, Awid.Cli). Update it together with the product, never ahead of it.

const exampleUrl = "https://k3x9q2m7ab1c.awid.dev";

function RouteSign() {
  return (
    <figure className="route-sign" aria-labelledby="route-sign-caption">
      <div className="route-sign-panel">
        <div className="route-sign-row">
          <span className="route-sign-label">Public URL</span>
          <code className="route-sign-value">{exampleUrl}</code>
        </div>
        <div className="route-sign-track" aria-hidden="true">
          <span className="route-sign-node" />
          <span className="route-sign-line" />
          <span className="route-sign-gate">AWID</span>
          <span className="route-sign-line" />
          <span className="route-sign-arrow"><Icon name="arrowRight" /></span>
        </div>
        <div className="route-sign-row route-sign-exit">
          <span className="route-sign-label">Your machine</span>
          <code className="route-sign-value">localhost:3000</code>
        </div>
      </div>
      <figcaption id="route-sign-caption" className="route-sign-caption">
        A request to the public URL travels through the AWID gateway and the connection your CLI opened, to the app on your machine. The address shown is an example.
      </figcaption>
    </figure>
  );
}

function Transcript() {
  return (
    <figure className="transcript">
      <figcaption className="transcript-title">Terminal</figcaption>
      <pre><code>
        <span className="transcript-cmd">{"> awid http 3000"}</span>{"\n"}
        {"Local application: http://localhost:3000\n"}
        {"Gateway:           https://awid.dev\n\n"}
        {"Tunnel status: online (temporary)\n\n"}
        {"Forwarding:\n"}
        <span className="transcript-url">{exampleUrl}</span>{"\n"}
        {"    -> http://localhost:3000"}
      </code></pre>
    </figure>
  );
}

const steps: { title: string; body: string }[] = [
  { title: "Your CLI dials out", body: "awid opens an outbound WebSocket to the gateway. Nothing listens on your machine, so there are no ports to open and no router to configure." },
  { title: "Visitors use a public address", body: "Requests for https://<name>.awid.dev arrive at the gateway, which knows which connection serves that name." },
  { title: "Requests come home", body: "The gateway sends each request through your connection to localhost and streams the response back to the visitor." },
];

const features: { icon: IconName; title: string; body: string }[] = [
  { icon: "globe", title: "Subdomains you keep", body: "Reserve a name in a project and nobody else can use it, even while you are offline. It survives reconnects and gateway restarts." },
  { icon: "laptop", title: "Sign in from the browser", body: "awid login shows a code; you approve it in the dashboard. No password ever goes through the terminal." },
  { icon: "key", title: "Tokens for scripts and CI", body: "Create access tokens with an expiry and pass them as AWID_TOKEN. Revoking one disconnects the tunnels using it." },
  { icon: "overview", title: "See what is online", body: "The dashboard lists your connected tunnels with their request counts, and can stop any of them." },
  { icon: "usage", title: "Usage per day", body: "Requests, server errors and bytes in each direction, per subdomain, over the last 7, 30 or 90 days." },
  { icon: "tunnel", title: "Reconnects on its own", body: "If the connection drops, a signed-in CLI reconnects and keeps its address." },
];

const uses: { title: string; body: string }[] = [
  { title: "Receive webhooks", body: "Point a payment provider or Git host at your public URL and debug the handler on your machine." },
  { title: "Share work in progress", body: "Send a teammate or client a link to the app you are running, without deploying it." },
  { title: "Test on a real phone", body: "Open your local site on a phone over HTTPS, from any network." },
  { title: "Demo from your laptop", body: "Show a working build in a call or a meeting straight from your development server." },
];

const limits: [string, string][] = [
  ["Protocol", "HTTP and HTTPS requests. WebSocket upgrades through a tunnel (such as hot reload) are not supported yet and return 501."],
  ["Request size", "Up to 10 MiB per request body and 100 MiB per response body."],
  ["Response time", "Your app has 30 seconds to start responding."],
  ["Tunnels", "Up to 5 at once per account."],
  ["Temporary tunnels", "Without signing in you get a random address for up to 2 hours. It stops when you press Ctrl+C."],
  ["Platforms", "A Windows x64 installer. On Linux and macOS, run the CLI from source with the .NET 10 SDK."],
];

export function LandingPage() {
  const { user } = useAuth();

  return (
    <PublicLayout>
      <section className="hero" aria-labelledby="hero-title">
        <div className="hero-inner">
          <div className="hero-copy">
            <h1 id="hero-title">Your localhost, on a public HTTPS address.</h1>
            <p className="hero-lede">
              AWID forwards requests from an address on awid.dev to the app running on your machine. Start a tunnel with one command; sign in when you want a name that stays yours.
            </p>
            <div className="hero-install">
              <p className="hero-install-label" id="install-label">Install on Windows (PowerShell)</p>
              <CommandBlock command={installCommand} label="Copy install command" />
              <p className="hero-install-label">Then expose a local port. Linux or macOS? <Link to="/docs/installation#other-platforms" className="hero-link">Run it from source</Link>.</p>
              <CommandBlock command="awid http 3000" />
            </div>
            <div className="hero-actions">
              {user ? (
                <Link to={dashboardPath} className="button button-on-sign">Open your dashboard<Icon name="arrowRight" /></Link>
              ) : (
                <Link to="/register" className="button button-on-sign">Create a free account<Icon name="arrowRight" /></Link>
              )}
              <Link to={docsUrl} className="button button-ghost-on-sign"><Icon name="book" />Read the docs</Link>
            </div>
          </div>
          <RouteSign />
        </div>
      </section>

      <section className="site-section" aria-labelledby="how-title">
        <div className="site-inner">
          <div className="section-head">
            <h2 id="how-title">How a request reaches your machine</h2>
          </div>
          <ol className="journey">
            {steps.map((s) => (
              <li key={s.title} className="journey-stop">
                <span className="journey-node" aria-hidden="true" />
                <h3>{s.title}</h3>
                <p>{s.body}</p>
              </li>
            ))}
          </ol>
          <Transcript />
        </div>
      </section>

      <section className="site-section site-section-alt" aria-labelledby="start-title">
        <div className="site-inner">
          <div className="section-head">
            <h2 id="start-title">Two ways to start</h2>
            <p className="muted">Both use the same CLI and the same command.</p>
          </div>
          <div className="paths">
            <div className="path">
              <h3>Right away, no account</h3>
              <CommandBlock command="awid http 3000" />
              <ul className="ticks">
                <li>A random address such as <code>k3x9q2m7ab1c.awid.dev</code></li>
                <li>Lasts until you press Ctrl+C, or 2 hours at most</li>
                <li>Not listed in any dashboard and records no usage</li>
              </ul>
            </div>
            <div className="path">
              <h3>Signed in, with a name of your choice</h3>
              <CommandBlock command={"awid login\nawid http 3000 --subdomain my-app"} />
              <ul className="ticks">
                <li>A stable address: <code>my-app.awid.dev</code></li>
                <li>Reserve it so only you can use it</li>
                <li>Shown in your dashboard with its usage</li>
              </ul>
            </div>
          </div>
        </div>
      </section>

      <section className="site-section" aria-labelledby="features-title">
        <div className="site-inner">
          <div className="section-head">
            <h2 id="features-title">What you get</h2>
          </div>
          <dl className="features">
            {features.map((f) => (
              <div key={f.title} className="feature">
                <dt><Icon name={f.icon} />{f.title}</dt>
                <dd>{f.body}</dd>
              </div>
            ))}
          </dl>
        </div>
      </section>

      <section className="site-section site-section-alt" aria-labelledby="uses-title">
        <div className="site-inner site-split">
          <div className="section-head">
            <h2 id="uses-title">What people use it for</h2>
          </div>
          <ul className="uses">
            {uses.map((u) => (
              <li key={u.title}><strong>{u.title}.</strong> {u.body}</li>
            ))}
          </ul>
        </div>
      </section>

      <section className="site-section" aria-labelledby="security-title">
        <div className="site-inner site-split">
          <div className="section-head">
            <h2 id="security-title">Security</h2>
            <p className="muted">A public URL means anyone who has it can reach your app while the tunnel runs. AWID protects your account and credentials; what your app exposes is up to you. <Link to="/docs/security">Security in the docs</Link></p>
          </div>
          <ul className="ticks ticks-loose">
            <li>Access tokens are stored on the server only as SHA-256 hashes, and on Windows the CLI keeps yours encrypted with DPAPI.</li>
            <li>The CLI checks the gateway's TLS certificate and refuses plain <code>http://</code> for any gateway that is not on your own machine.</li>
            <li>Dashboard sessions use an HttpOnly, SameSite=Strict, host-only cookie, so pages served from tunnel addresses cannot read it.</li>
            <li>Sessions are checked on every request: signing out or changing your password takes effect immediately.</li>
            <li>Revoking a token in the dashboard disconnects the tunnels that use it.</li>
          </ul>
        </div>
      </section>

      <section className="site-section site-section-alt" aria-labelledby="limits-title">
        <div className="site-inner site-split">
          <div className="section-head">
            <h2 id="limits-title">Limits</h2>
            <p className="muted">The current limits on awid.dev. <Link to="/docs/limits">All limits and platforms</Link></p>
          </div>
          <dl className="spec">
            {limits.map(([term, value]) => (
              <div key={term} className="spec-row"><dt>{term}</dt><dd>{value}</dd></div>
            ))}
          </dl>
        </div>
      </section>

      <section className="site-section" aria-labelledby="price-title">
        <div className="site-inner site-split">
          <div className="section-head">
            <h2 id="price-title">Free during the public preview</h2>
          </div>
          <div className="price">
            <p>AWID is currently available at no charge. Usage limits and availability may change as the service evolves.</p>
            <div className="row">
              {user ? (
                <Link to={dashboardPath} className="button button-primary">Open your dashboard</Link>
              ) : (
                <Link to="/register" className="button button-primary">Create a free account</Link>
              )}
              <Link to={docsUrl} className="button">Read the docs</Link>
            </div>
          </div>
        </div>
      </section>
    </PublicLayout>
  );
}
