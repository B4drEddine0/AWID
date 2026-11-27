import { useEffect, useRef, useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { CopyButton } from "../components/ui";
import { installCommand } from "../routes";
import { CLI_VERSION } from "../cliVersion";
import { prefersReducedMotion } from "./motion";

// From install to CI in five commands. On wide screens a terminal stays pinned beside the steps and
// types each one as it scrolls into view; on phones every step shows its own output. The output is
// the installer's and the CLI's real wording; addresses, the code and the e-mail are examples.

interface Step { n: string; title: string; body: ReactNode; cmd: string; out: string[]; note?: string }

const steps: Step[] = [
  {
    n: "01", title: "Install the CLI", cmd: installCommand,
    body: <>One line in PowerShell. It downloads the latest release, checks its SHA-256 and adds <code>awid</code> to your PATH, without administrator rights. macOS and Linux users: <Link to="/docs/installation#macos-linux">see the installation docs</Link>.</>,
    out: ["==> Looking up the latest AWID release...", `==> Downloading awid-${CLI_VERSION}-win-x64.zip...`, "==> Checksum verified (SHA-256).", "", `AWID CLI ${CLI_VERSION} is installed. 'awid --version' works in this window and in new terminals.`],
  },
  {
    n: "02", title: "Expose a port", cmd: "awid http 3000",
    body: <>No account needed. You get a random address on awid.dev for up to 2 hours; it stops when you press Ctrl+C.</>,
    out: ["Local application: http://localhost:3000", "Gateway:           https://awid.dev", "", "Tunnel status: online (temporary)", "", "Forwarding:", "https://random.awid.dev", "    -> http://localhost:3000"],
  },
  {
    n: "03", title: "Sign in once", cmd: "awid login",
    body: <>The CLI shows a code and opens your browser; you approve it in the dashboard. No password goes through the terminal.</>,
    out: ["To sign in, confirm this code in your browser:", "", "    QFXR-7KDM", "", "Waiting for approval (Ctrl+C to cancel)...", "Logged in as you@example.com."],
  },
  {
    n: "04", title: "Keep your name", cmd: "awid http 3000 --subdomain my-app",
    body: <>Signed in, you choose the subdomain. Reserve it in a project and it stays yours across reconnects and restarts.</>,
    out: ["Tunnel status: online", "", "Forwarding:", "https://my-app.awid.dev", "    -> http://localhost:3000", "", "HTTP requests", "-------------", "10:42:07  GET     /                 200      14ms"],
  },
  {
    n: "05", title: "Run it in CI", cmd: "awid http 3000 --subdomain my-app-preview",
    body: <>Create an access token in the dashboard and pass it as <code>AWID_TOKEN</code> from your CI secrets. Revoke it and its tunnels disconnect.</>,
    note: "# AWID_TOKEN comes from the CI secret store",
    out: ["Tunnel status: online", "", "Forwarding:", "https://my-app-preview.awid.dev", "    -> http://localhost:3000"],
  },
];

const tone = (line: string) => line.startsWith("https://") ? "st-url" : line.startsWith("Tunnel status") || line.startsWith("Logged in") || line.startsWith("AWID CLI") ? "st-ok" : line.startsWith("==>") ? "st-arrow" : undefined;

function Output({ step, typed, shown }: { step: Step; typed: number; shown: number }) {
  return (
    <pre className="st-term"><code>
      {step.note && <span className="st-note">{step.note}{"\n"}</span>}
      <span className="st-cmd"><span className="st-ps" aria-hidden="true">PS&gt; </span>{step.cmd.slice(0, typed)}{typed < step.cmd.length && <span className="st-caret" aria-hidden="true" />}</span>
      {step.out.slice(0, shown).map((l, i) => <span key={i} className={tone(l)}>{"\n"}{l}</span>)}
    </code></pre>
  );
}

export function Steps() {
  const [active, setActive] = useState(0);
  const [typed, setTyped] = useState(steps[0].cmd.length);
  const [shown, setShown] = useState(steps[0].out.length);
  const refs = useRef<(HTMLLIElement | null)[]>([]);

  // The step nearest the middle of the screen is the active one.
  useEffect(() => {
    if (typeof IntersectionObserver === "undefined") return;
    const io = new IntersectionObserver((entries) => {
      for (const e of entries) if (e.isIntersecting) setActive(Number((e.target as HTMLElement).dataset.index));
    }, { rootMargin: "-45% 0px -45% 0px" });
    refs.current.forEach((el) => el && io.observe(el));
    return () => io.disconnect();
  }, []);

  // Type the active command, then print its output line by line.
  useEffect(() => {
    const s = steps[active];
    if (prefersReducedMotion()) { setTyped(s.cmd.length); setShown(s.out.length); return; }
    setTyped(0); setShown(0);
    const timers: number[] = [];
    const per = Math.max(12, Math.min(40, 900 / s.cmd.length));
    for (let i = 1; i <= s.cmd.length; i++) timers.push(window.setTimeout(() => setTyped(i), i * per));
    const start = s.cmd.length * per + 280;
    s.out.forEach((_, i) => timers.push(window.setTimeout(() => setShown(i + 1), start + i * 110)));
    return () => timers.forEach((t) => window.clearTimeout(t));
  }, [active]);

  return (
    <section className="st" id="steps" aria-labelledby="steps-title">
      <div className="nx-wrap">
        <header className="st-head">
          <p className="nx-kicker">From zero to public</p>
          <h2 id="steps-title" className="st-title">Five commands, <span>start to CI.</span></h2>
        </header>
        <div className="st-grid">
          <ol className="st-list" style={{ ["--progress" as string]: `${(active / (steps.length - 1)) * 100}%` }}>
            {steps.map((s, i) => (
              <li key={s.n} ref={(el) => { refs.current[i] = el; }} data-index={i} className={`st-step${i === active ? " is-active" : ""}${i < active ? " is-done" : ""}`}>
                <span className="st-n" aria-hidden="true">{s.n}</span>
                <h3>{s.title}</h3>
                <p>{s.body}</p>
                <div className="nx-command st-command">
                  <pre><code><span className="nx-command-prompt" aria-hidden="true">&gt; </span>{s.cmd}</code></pre>
                  <CopyButton value={s.cmd} label="Copy command" className="nx-copy" iconOnly />
                </div>
                <div className="st-inline"><Output step={s} typed={s.cmd.length} shown={s.out.length} /></div>
              </li>
            ))}
          </ol>
          <div className="st-pin" aria-hidden="true">
            <div className="xp-window st-window">
              <div className="xp-chrome">
                <span className="xp-dots"><i /><i /><i /></span>
                <span>Step {steps[active].n} · {steps[active].title}</span>
              </div>
              <Output key={active} step={steps[active]} typed={typed} shown={shown} />
            </div>
          </div>
        </div>
      </div>
    </section>
  );
}
