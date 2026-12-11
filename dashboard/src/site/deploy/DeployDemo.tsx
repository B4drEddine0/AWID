import { useEffect, useRef, useState, type FormEvent, type KeyboardEvent } from "react";
import { Link } from "react-router-dom";
import { prefersReducedMotion } from "../motion";
import { clock, type Line } from "../experience/script";
import * as s from "./deployScript";
import type { DeployStage, DeployStatus, DomainState } from "./deployScript";

// AWID Deploy, simulated: a terminal in a project folder and the deployment's page in the dashboard, side by side,
// acting on the same (example) deployment. Nothing leaves the page: nothing is built, pushed or deployed, and AWID
// is never contacted. The commands and their output are the CLI's real ones (deployScript.ts); the dashboard panel
// mirrors what the real deployment page shows and offers (Restart, Stop, Start).

interface Variable { name: string; secret: boolean; value: string }
interface Event { at: string; text: string }

const sleep = (ms: number) => new Promise<void>((r) => window.setTimeout(r, ms));
const isDeployed = (stage: DeployStage): stage is DeployStatus => stage !== "empty" && stage !== "initialized";

/** What to try next, by state: the buttons under the prompt. */
function suggestions(stage: DeployStage, domain: DomainState | null = null, signedIn = true): string[] {
  if (!signedIn) return stage === "empty" ? ["awid login", "awid deploy init"] : ["awid login"];
  const domainNext = !domain ? `awid deploy domains add ${s.demoDomain}` : domain.status === "pending_verification" ? `awid deploy domains verify ${s.demoDomain}` : "awid deploy domains list";
  switch (stage) {
    case "empty": return ["awid deploy init"];
    case "initialized": return ["awid deploy push"];
    case "stopped": return ["awid deploy start", "awid deploy status"];
    case "running": return ["awid deploy status", `awid deploy logs ${s.demoId}`, "awid deploy env set LOG_LEVEL=debug --plain --yes", domainNext, "awid deploy restart", "awid deploy stop", "awid deploy push"];
    default: return ["awid deploy status"];
  }
}

/** Where 'awid deploy push' is: building and pushing the image, then asking AWID to deploy it. */
type PushPhase = "idle" | "building" | "pushing" | "deploying";

/** The commands of the guided walkthrough: sign in, describe the project, push (create), check, push again (update). */
const walkthrough = ["awid login", "awid deploy init", "awid deploy push", "awid deploy status", "awid deploy push"];

const statusWords: Record<DeployStage, string> = {
  empty: "not created", initialized: "not created", starting: "starting", running: "running", updating: "updating", stopping: "stopping", stopped: "stopped",
};

/**
 * `chip`: the "simulated" notice above the demo (the landing page's hero shows its own). `autoplay`: once true, and once the demo
 * is on screen, it runs the walkthrough by itself, one time, unless the visitor has already used it; typing or clicking takes over.
 */
export function DeployDemo({ chip = true, autoplay = false }: { chip?: boolean; autoplay?: boolean } = {}) {
  const [stage, setStage] = useState<DeployStage>("empty");
  const [signedIn, setSignedIn] = useState(false);
  const [phase, setPhase] = useState<PushPhase>("idle");
  const [pushes, setPushes] = useState(0);
  const [playing, setPlaying] = useState(false);
  const [lines, setLines] = useState<Line[]>(s.intro);
  const [input, setInput] = useState("");
  const [history, setHistory] = useState<string[]>([]);
  const [hIndex, setHIndex] = useState<number | null>(null);
  const [vars, setVars] = useState<Variable[]>([]);
  const [digest, setDigest] = useState<string | null>(null);
  const [createdAt, setCreatedAt] = useState<Date | null>(null);
  const [updatedAt, setUpdatedAt] = useState<Date | null>(null);
  const [stoppedSince, setStoppedSince] = useState<Date | null>(null);
  const [restarts, setRestarts] = useState(0);
  const [events, setEvents] = useState<Event[]>([]);
  const [domain, setDomain] = useState<DomainState | null>(null);
  const [announce, setAnnounce] = useState("");

  const stageRef = useRef<DeployStage>("empty");
  const signedInRef = useRef(false);
  const loggingIn = useRef(false);
  const pushCount = useRef(0);
  const touched = useRef(false);
  const played = useRef(false);
  const walk = useRef(0);
  const rootRef = useRef<HTMLDivElement>(null);
  const typeRef = useRef<(cmd: string) => Promise<void>>(async () => {});
  const gen = useRef(0);
  const outRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);

  const go = (next: DeployStage) => { stageRef.current = next; setStage(next); };
  const print = (more: Line[]) => setLines((l) => [...l, ...more].slice(-200));
  const log = (text: string) => setEvents((e) => [{ at: clock().slice(0, 5), text }, ...e].slice(0, 6));

  useEffect(() => { const o = outRef.current; if (o) o.scrollTop = o.scrollHeight; }, [lines]);

  /** The platform's health check, simulated: after a moment the new container answers and the deployment is running. */
  async function settle(what: string) {
    const g = ++gen.current;
    if (!prefersReducedMotion()) await sleep(2600);
    if (g !== gen.current) return;
    go("running");
    setPhase("idle");
    log(`Health check passed: ${what}`);
    setAnnounce(`The demo deployment is running at ${s.demoUrl}. This is a simulation; nothing was deployed.`);
  }

  async function push() {
    const stage0 = stageRef.current;
    if (stage0 === "empty") return print(s.noToml);
    if (!signedInRef.current) return print(s.notLoggedIn);
    if (stage0 === "updating" || stage0 === "starting") return print(s.updateInProgress);
    if (stage0 === "stopped" || stage0 === "stopping") {
      return print([{ text: "A stopped deployment cannot be updated: start it first with awid deploy start, then push.", tone: "demo" }]);
    }
    const update = stage0 === "running";
    const next = s.fakeDigest();
    const g = ++gen.current;
    const fast = prefersReducedMotion();
    setPhase("building");
    for (const line of s.build(next, update)) {
      if (!fast) await sleep(line.text.startsWith("…") ? 700 : 160);
      if (g !== gen.current) return;
      if (line.text.startsWith("Pushing ")) setPhase("pushing");
      print([line]);
    }
    setDigest(next);
    pushCount.current++;
    setPushes((n) => n + 1);
    setPhase("deploying");
    if (update) {
      print(s.updated);
      go("updating");
      setUpdatedAt(new Date());
      log(`Update to sha256:${next.slice(0, 12)} pushed`);
      setAnnounce("Demo update pushed: the same deployment, id and address, is updating.");
      void settle("the new version answers on /health");
    } else {
      print(s.created);
      go("starting");
      setCreatedAt(new Date());
      log(`Created from sha256:${next.slice(0, 12)}`);
      setAnnounce(`Demo deployment created at ${s.demoUrl}. It is starting.`);
      void settle("the container answers on /health");
    }
  }

  function restart(fromDashboard = false) {
    if (stageRef.current !== "running") return false;
    if (!fromDashboard) print(s.restarted);
    go("updating");
    setRestarts((n) => n + 1);
    log(fromDashboard ? "Restarted from the dashboard" : "Restarted (awid deploy restart)");
    void settle("the new container answers on /health");
    return true;
  }

  function stop(fromDashboard = false) {
    if (stageRef.current === "stopped") { if (!fromDashboard) print(s.alreadyStopped); return false; }
    if (stageRef.current !== "running") return false;
    gen.current++;
    if (!fromDashboard) print(s.stopped);
    go("stopped");
    setStoppedSince(new Date());
    log(fromDashboard ? "Stopped from the dashboard" : "Stopped (awid deploy stop)");
    setAnnounce("Demo deployment stopped. Nothing is deleted: its settings, variables and address are kept.");
    return true;
  }

  function start(fromDashboard = false) {
    if (stageRef.current !== "stopped") return false;
    if (!fromDashboard) print(s.started);
    go("starting");
    setStoppedSince(null);
    log(fromDashboard ? "Started from the dashboard" : "Started (awid deploy start)");
    void settle("the container answers on /health");
    return true;
  }

  function run(raw: string) {
    const cmd = raw.trim().replace(/\s+/g, " ");
    print([{ text: raw, tone: "cmd" }]);
    if (cmd) setHistory((h) => [...h, cmd]);
    setHIndex(null);
    if (!cmd) return;
    if (cmd === "help" || cmd === "awid deploy" || cmd === "awid deploy --help" || cmd === "awid --help") return print(s.help);
    if (cmd === "clear" || cmd === "cls") return setLines([]);
    if (cmd === "awid login") { void login(); return; }
    if (/^awid http\b/.test(cmd)) return print([{ text: "That is AWID Tunnel: try it in the demo at the top of this page.", tone: "demo" }]);

    const m = /^awid deploy ([a-z]+)(?: (.*))?$/.exec(cmd);
    if (!m) return print([{ text: `'${cmd}' is not part of this demo. Try: awid deploy init, or help.`, tone: "error" }]);
    const [, sub, rest = ""] = m;
    const args = rest ? rest.split(" ") : [];
    // Every command that talks to AWID needs a sign-in; init only writes files, and push checks for awid.toml first.
    if (!signedInRef.current && ["status", "list", "logs", "restart", "stop", "start", "env", "domains"].includes(sub)) return print(s.notLoggedIn);
    const deployed = isDeployed(stageRef.current);
    // The deployment id is the first positional argument; for 'env' and 'domains' it follows the action (list, set ...).
    const positionals = args.filter((a) => !a.startsWith("-"));
    const id = sub === "env" || sub === "domains" ? positionals[1] : positionals[0];
    const wrongId = (needsDeployment = true) => {
      if (id && id !== s.demoId) { print([{ text: `Error: Deployment '${id}' not found.`, tone: "error" }]); return true; }
      if (needsDeployment && !deployed) { print(stageRef.current === "empty" ? [{ text: "There is no deployment in this demo yet: run awid deploy init, then awid deploy push.", tone: "demo" }] : s.noDeployment); return true; }
      return false;
    };

    switch (sub) {
      case "init":
        if (stageRef.current !== "empty") return print([{ text: "awid.toml already exists in this folder and was left as it is.", tone: "error" }]);
        print(s.init);
        go("initialized");
        return setAnnounce("awid.toml, a Dockerfile and .dockerignore were written in the demo folder.");
      case "push":
        void push();
        return;
      case "status": {
        if (wrongId()) return;
        const st = stageRef.current as DeployStatus;
        return print(s.status(st, createdAt ?? new Date(), updatedAt, restarts, st === "stopped" ? stoppedSince : null));
      }
      case "list":
        return print(s.list(deployed ? (stageRef.current as DeployStatus) : null));
      case "logs":
        if (!id) return print([{ text: `awid deploy logs needs the deployment's id: awid deploy logs ${s.demoId}`, tone: "demo" }]);
        if (wrongId()) return;
        return print(s.logs(stageRef.current === "running", vars.find((v) => v.name === "LOG_LEVEL")?.value ?? null));
      case "restart":
        if (wrongId()) return;
        if (!restart()) print([{ text: `Wait until 'awid deploy status' no longer shows '${stageRef.current}'.`, tone: "demo" }]);
        return;
      case "stop":
        if (wrongId()) return;
        if (!stop() && stageRef.current !== "stopped") print([{ text: `Wait until 'awid deploy status' no longer shows '${stageRef.current}'.`, tone: "demo" }]);
        return;
      case "start":
        if (wrongId()) return;
        if (!start()) print([{ text: `Deployment '${s.demoName}' is not stopped: it is ${stageRef.current}.`, tone: "demo" }]);
        return;
      case "env":
        return env(args);
      case "domains":
        return domains(args);
      case "delete":
        return print([{ text: `Deleting is permanent, so this demo does not do it. In your terminal: awid deploy delete ${s.demoId}`, tone: "demo" }]);
      case "create":
        return print([{ text: "awid deploy create deploys an image you pushed yourself. In this demo, use awid deploy push.", tone: "demo" }]);
      default:
        return print([{ text: `'${cmd}' is not part of this demo. Try help.`, tone: "error" }]);
    }
  }

  /** Custom domains, SIMULATED as they work on the hosted platform (every answer says first that it is a simulation). */
  function domains(args: string[]) {
    const [action, ...rest] = args;
    if (!["list", "add", "verify", "remove"].includes(action ?? "")) return print([{ text: "This demo understands awid deploy domains list, add, verify and remove.", tone: "demo" }]);
    if (!isDeployed(stageRef.current)) return print(stageRef.current === "empty" ? [{ text: "There is no deployment in this demo yet: run awid deploy init, then awid deploy push.", tone: "demo" }] : s.noDeployment);
    print([s.domainsSimulated]);
    if (action === "list") return print(s.domainList(domain));
    const host = rest.find((a) => !a.startsWith("-"))?.toLowerCase();
    if (!host) return print([{ text: `Give the domain, for example: awid deploy domains ${action} ${s.demoDomain}`, tone: "demo" }]);
    if (action === "add") {
      if (!/^(?!-)[a-z0-9-]+(\.[a-z0-9-]+)+$/.test(host) || host.endsWith(".awid.tech") || host.endsWith(".awid.dev")) {
        return print([{ text: `'${host}' is not a domain you can add: a plain host name such as ${s.demoDomain}, not under awid.tech or awid.dev.`, tone: "error" }]);
      }
      if (domain) return print([{ text: `This demo keeps one custom domain: remove ${domain.host} first (awid deploy domains remove ${domain.host} --yes).`, tone: "demo" }]);
      const added: DomainState = { host, token: s.fakeToken(), status: "pending_verification", httpsReady: false };
      setDomain(added);
      log(`Custom domain ${host} added: waiting for its DNS records`);
      return print(s.domainAdded(host, added.token));
    }
    if (!domain || domain.host !== host) return print(s.domainMissing(host));
    if (action === "remove") {
      if (!rest.includes("--yes")) return print([{ text: `In your terminal the CLI asks: Remove ${host} from '${s.demoName}'? It stops being served now. [y/N]. Add --yes in this demo.`, tone: "demo" }]);
      setDomain(null);
      log(`Custom domain ${host} removed`);
      return print(s.domainRemoved(host));
    }
    // verify
    const connected: DomainState = { ...domain, status: "active", httpsReady: domain.status === "active" && domain.httpsReady };
    setDomain(connected);
    print(s.domainVerified(connected));
    if (domain.status !== "active") {
      log(`Custom domain ${host} connected: the certificate is being obtained`);
      const g = gen.current;
      void (async () => {
        if (!prefersReducedMotion()) await sleep(2600);
        if (g !== gen.current) return;
        setDomain((d) => (d && d.host === host ? { ...d, httpsReady: true } : d));
        log(`HTTPS ready for ${host}`);
        setAnnounce(`Simulated: https://${host} now serves the demo deployment.`);
      })();
    }
  }

  function env(args: string[]) {
    const [action, ...rest] = args;
    if (!isDeployed(stageRef.current)) return print(stageRef.current === "empty" ? [{ text: "There is no deployment in this demo yet: run awid deploy init, then awid deploy push.", tone: "demo" }] : s.noDeployment);
    if (action === "list") return print(s.envList(vars));
    if (action !== "set") return print([{ text: "This demo understands awid deploy env list and awid deploy env set NAME=VALUE --plain --yes.", tone: "demo" }]);
    const pair = rest.find((a) => !a.startsWith("-"));
    const match = pair ? /^([A-Za-z_][A-Za-z0-9_]*)=(.*)$/.exec(pair) : null;
    if (!match) return print([{ text: "In your terminal, awid deploy env set NAME asks for the value at a hidden prompt; this demo takes no secrets. Try: awid deploy env set LOG_LEVEL=debug --plain --yes", tone: "demo" }]);
    if (!rest.includes("--plain")) return print([{ text: "NAME=VALUE is accepted only for a plain variable: add --plain. Secret values are never typed on the command line.", tone: "demo" }]);
    if (stageRef.current !== "running") return print([{ text: `Wait until 'awid deploy status' no longer shows '${stageRef.current}'.`, tone: "demo" }]);
    const [, name, value] = match;
    const isNew = !vars.some((v) => v.name === name);
    const apply = rest.includes("--yes");
    print(s.envSet(name, isNew, apply));
    if (!apply) return;
    setVars((v) => [...v.filter((x) => x.name !== name), { name, secret: false, value }]);
    go("updating");
    log(`Environment changed (${name}): restarted once`);
    void settle("the new version answers on /health");
  }

  /** 'awid login', simulated: the code is shown, then approved a moment later (in the real CLI, by you, in your browser). */
  async function login() {
    if (signedInRef.current) return print(s.alreadySignedIn);
    if (loggingIn.current) return print([{ text: "A sign-in is already waiting for approval.", tone: "demo" }]);
    loggingIn.current = true;
    print(s.loginStart);
    if (!prefersReducedMotion()) await sleep(1600);
    loggingIn.current = false;
    signedInRef.current = true;
    setSignedIn(true);
    print(s.loginDone);
    setAnnounce("Signed in to the demo as you@example.com.");
  }

  function takeOver() { touched.current = true; walk.current++; setPlaying(false); }

  function onSubmit(e: FormEvent) {
    e.preventDefault();
    takeOver();
    run(input.trim() ? input : suggestions(stageRef.current, domain, signedInRef.current)[0]);
    setInput("");
  }

  function onKey(e: KeyboardEvent<HTMLInputElement>) {
    if (e.key.length === 1 || e.key === "Backspace") takeOver();
    if (e.ctrlKey && (e.key === "l" || e.key === "L")) { e.preventDefault(); setLines([]); }
    else if (e.key === "ArrowUp" && history.length) {
      e.preventDefault();
      const i = hIndex === null ? history.length - 1 : Math.max(0, hIndex - 1);
      setHIndex(i); setInput(history[i]);
    } else if (e.key === "ArrowDown" && hIndex !== null) {
      e.preventDefault();
      const i = hIndex + 1;
      if (i >= history.length) { setHIndex(null); setInput(""); } else { setHIndex(i); setInput(history[i]); }
    }
  }

  async function typeAndRun(cmd: string) {
    const fast = prefersReducedMotion();
    setInput("");
    for (let i = 1; i <= cmd.length && !fast; i++) {
      setInput(cmd.slice(0, i));
      await sleep(Math.max(8, 600 / cmd.length));
    }
    if (!fast) await sleep(200);
    setInput("");
    run(cmd);
  }
  typeRef.current = typeAndRun;

  /** Back to an empty folder, signed out: what the walkthrough starts from. */
  function reset() {
    gen.current++;
    signedInRef.current = false;
    loggingIn.current = false;
    pushCount.current = 0;
    go("empty");
    setSignedIn(false); setPhase("idle"); setPushes(0); setVars([]); setDigest(null); setCreatedAt(null); setUpdatedAt(null);
    setStoppedSince(null); setRestarts(0); setEvents([]); setDomain(null); setLines(s.intro); setInput(""); setHistory([]); setHIndex(null);
  }

  /** The guided walkthrough: each command typed and run in turn, waiting for the deployment to be running before going on. */
  async function play() {
    const w = ++walk.current;
    setPlaying(true);
    const fast = prefersReducedMotion();
    const pause = (ms: number) => (fast ? Promise.resolve() : sleep(ms));
    const live = () => w === walk.current;
    // A push is over once it has been counted and the deployment answers again (an update starts from 'running').
    const pushed = async (before: number) => { for (let i = 0; i < 80 && live() && !(pushCount.current > before && stageRef.current === "running"); i++) await sleep(fast ? 50 : 250); };
    for (const cmd of walkthrough) {
      if (!live()) return;
      const before = pushCount.current;
      await typeRef.current(cmd);
      if (!live()) return;
      if (cmd === "awid login") await sleep(fast ? 0 : 1900);
      if (cmd === "awid deploy push") await pushed(before);
      await pause(cmd === "awid deploy status" ? 1800 : 900);
    }
    if (live()) { setPlaying(false); setAnnounce("Walkthrough finished: the demo deployment was created, then updated in place by a second push."); }
  }

  function replay() { touched.current = true; walk.current++; reset(); void play(); }

  // Run the walkthrough once, when the page asks for it and the demo is on screen, unless the visitor got there first.
  useEffect(() => {
    if (!autoplay || played.current || touched.current || prefersReducedMotion()) return;
    const el = rootRef.current;
    const begin = () => { if (played.current || touched.current) return; played.current = true; window.setTimeout(() => { if (!touched.current) void play(); }, 500); };
    if (!el || typeof IntersectionObserver === "undefined") return begin();
    const io = new IntersectionObserver((entries) => { if (entries.some((e) => e.isIntersecting)) { io.disconnect(); begin(); } }, { threshold: 0.25 });
    io.observe(el);
    return () => io.disconnect();
  }, [autoplay]);

  const deployed = isDeployed(stage);
  const busy = stage === "starting" || stage === "updating" || stage === "stopping";
  const envText = vars.length === 0 ? "none" : vars.map((v) => `${v.name} (${v.secret ? "secret" : "plain"})`).join(", ");

  return (
    <div ref={rootRef} className={`dp is-${stage}`}>
      {chip && <p className="xp-chip dp-chip"><span className="xp-chip-dot" aria-hidden="true" />Live demo · simulated in your browser, nothing is built, pushed or deployed</p>}
      <Pipeline stage={stage} signedIn={signedIn} phase={phase} pushes={pushes} />
      <div className="dp-grid">
        <div className="xp-window dp-terminal">
          <div className="xp-chrome"><span className="xp-dots" aria-hidden="true"><i /><i /><i /></span><span>Windows PowerShell · ~/projects/{s.demoName}</span></div>
          <div ref={outRef} className="xp-out dp-out" role="log" aria-label="Deploy demo terminal output" aria-live="off">
            {lines.map((l, i) => (
              <div key={i} className={`xp-line xp-${l.tone}`}>{l.tone === "cmd" ? <><span className="xp-ps" aria-hidden="true">PS&gt; </span>{l.text}</> : l.text || " "}</div>
            ))}
          </div>
          <form className="xp-prompt dp-prompt" onSubmit={onSubmit}>
            <span className="xp-ps" aria-hidden="true">PS&gt;</span>
            <input ref={inputRef} className="xp-input" value={input} onChange={(e) => setInput(e.target.value)} onKeyDown={onKey}
              aria-label="Deploy demo terminal: type a command and press Enter" placeholder={suggestions(stage, domain, signedIn)[0]} autoComplete="off" autoCapitalize="off" spellCheck={false} enterKeyHint="go" />
            <button type="submit" className="xp-enter" aria-label="Run the command">⏎</button>
          </form>
          <div className="xp-suggest" aria-label="Suggested commands" role="group">
            {suggestions(stage, domain, signedIn).map((c) => <button key={c} type="button" onClick={() => { takeOver(); void typeAndRun(c); }}>{c.replace(s.demoId, "<id>")}</button>)}
            <button type="button" onClick={() => { takeOver(); void typeAndRun("help"); }}>help</button>
            <button type="button" className="dp-replay" onClick={replay} disabled={playing}>{playing ? "Playing the walkthrough…" : "Replay the walkthrough"}</button>
          </div>
        </div>

        <section className="xp-window dp-dash" aria-label={`Demo dashboard: the deployment ${s.demoName}`}>
          <div className="xp-chrome"><span className="xp-dots" aria-hidden="true"><i /><i /><i /></span><span>Dashboard · Deploy · {s.demoName}</span></div>
          <div className="dp-body">
            <div className="dp-title">
              <p className="dp-name">{s.demoName}</p>
              <span className={`dp-pill dp-pill-${stage}`} data-testid="deploy-demo-status">{statusWords[stage]}</span>
            </div>
            {deployed ? (
              <>
                <p className="dp-url"><span className="xp-mono">{stage === "stopped" ? `${s.demoUrl} (not answering)` : s.demoUrl}</span></p>
                <dl className="dp-facts">
                  <div><dt>Image</dt><dd className="xp-mono">{digest ? `sha256:${digest.slice(0, 12)}…` : "–"}</dd></div>
                  <div><dt>Resources</dt><dd>256 MB · 0.25 CPU · 512 MB disk</dd></div>
                  <div><dt>Health check</dt><dd className="xp-mono">GET /health</dd></div>
                  <div><dt>Environment</dt><dd>{envText}</dd></div>
                  <div><dt>Restarts</dt><dd>{restarts}</dd></div>
                  <div>
                    <dt>Custom domain <span className="dp-sim">simulated</span></dt>
                    <dd data-testid="deploy-demo-domain">
                      {!domain ? "none (1 of 3 on Pro)" : domain.status === "pending_verification" ? `${domain.host}: waiting for DNS` : domain.httpsReady ? `https://${domain.host}` : `${domain.host}: obtaining HTTPS`}
                    </dd>
                  </div>
                </dl>
                <div className="dp-actions" role="group" aria-label="Demo deployment actions">
                  <button type="button" className="nx-button nx-button-small nx-button-ghost" disabled={stage !== "running"} onClick={() => { takeOver(); restart(true); }}>Restart</button>
                  {stage === "stopped"
                    ? <button type="button" className="nx-button nx-button-small nx-button-primary" onClick={() => { takeOver(); start(true); }}>Start</button>
                    : <button type="button" className="nx-button nx-button-small nx-button-ghost" disabled={stage !== "running"} onClick={() => { takeOver(); stop(true); }}>Stop</button>}
                  {busy && <span className="dp-wait">Waiting for the health check…</span>}
                </div>
                <ol className="dp-events" aria-label="Recent events">
                  {events.map((e, i) => <li key={`${e.at}-${i}`}><span className="xp-mono">{e.at}</span>{e.text}</li>)}
                </ol>
              </>
            ) : (
              <div className="dp-empty">
                <p className="xp-blank-title">{stage === "empty" ? "No deployment yet" : "Ready to push"}</p>
                <p>{stage === "empty"
                  ? "Run awid deploy init in the terminal: AWID recognises the project and writes awid.toml and a Dockerfile."
                  : "awid.toml is written. awid deploy push builds the image, pushes it and creates the deployment, which then appears here."}</p>
                <p className="small">Prefer the browser? The real dashboard can also create a deployment from an image you pushed. <Link to="/docs/deploy-manage#dashboard">How</Link></p>
              </div>
            )}
          </div>
        </section>
      </div>
      <p className="visually-hidden" role="status">{announce}</p>
    </div>
  );
}

/**
 * What AWID is doing, step by step, for the demo deployment: drawn from the demo's own state, never from a timer of its own.
 * The second and later pushes go through the same steps again: an update of the same deployment, at the same address.
 */
function Pipeline({ stage, signedIn, phase, pushes }: { stage: DeployStage; signedIn: boolean; phase: PushPhase; pushes: number }) {
  const deployedOnce = pushes > 0;
  const busy = stage === "starting" || stage === "updating";
  const update = pushes > 1 || (phase !== "idle" && pushes > 0 && stage !== "starting");
  type State = "done" | "active" | "todo";
  const steps: { id: string; label: string; detail: string; state: State }[] = [
    { id: "login", label: "Signed in", detail: "awid login", state: signedIn ? "done" : "todo" },
    { id: "project", label: "Your project", detail: "Dockerfile and awid.toml", state: stage === "empty" ? "todo" : "done" },
    { id: "image", label: "Image pushed", detail: "your space in the AWID registry", state: phase === "building" || phase === "pushing" ? "active" : deployedOnce ? "done" : "todo" },
    { id: "deploy", label: "Deployed", detail: "one container, resources reserved", state: deployedOnce ? "done" : "todo" },
    { id: "health", label: "Health check", detail: "GET /health answers", state: busy ? "active" : deployedOnce ? "done" : "todo" },
    // During an update the current version keeps answering until the new one passes its health check.
    { id: "live", label: "Live on HTTPS", detail: s.demoUrl.replace("https://", ""), state: stage === "running" || (stage === "updating" && pushes > 0) ? "done" : "todo" },
  ];
  const caption = stage === "stopped" ? "Stopped: kept, with its address and settings, and using no resources."
    : phase !== "idle" || busy ? (update ? `Updating to version ${pushes || 2}: the same deployment, at the same address.` : "Creating the deployment from the pushed image.")
    : stage === "running" ? (pushes > 1 ? `Running version ${pushes}. Push again to update it in place.` : "Running. Push again after a change to update it in place.")
    : !signedIn ? "Start by signing in." : stage === "empty" ? "Describe the project with awid deploy init." : "Ready to push.";
  return (
    <div className="dp-flow" aria-label="What AWID is doing" role="group">
      <ol className="dp-steps">
        {steps.map((st) => (
          <li key={st.id} className={`dp-step is-${st.state}`}>
            <span className="dp-step-mark" aria-hidden="true" />
            <span className="dp-step-label">{st.label}<span className="visually-hidden">: {st.state === "done" ? "done" : st.state === "active" ? "in progress" : "not yet"}</span></span>
            <span className="dp-step-detail">{st.detail}</span>
          </li>
        ))}
      </ol>
      <p className="dp-flow-caption">{caption}</p>
    </div>
  );
}
