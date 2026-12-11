import { useCallback, useEffect, useRef, useState, type FormEvent, type KeyboardEvent, type ReactNode } from "react";
import { CLI_VERSION } from "../../cliVersion";
import { prefersReducedMotion } from "../motion";
import { clock, exampleHost, exampleUrl, help, online, requestLine, startup, type Line } from "./script";
import type { Stage, TunnelScene } from "./TunnelScene";

// The landing page's one big moment: a simulated terminal you can type in, a browser you can click,
// and a 3D view of the connection between them. Nothing leaves the page: no tunnel is opened and
// nothing on the visitor's machine is touched. The 3D scene is loaded on demand; without WebGL the
// terminal and browser still work on their own.

const pages: Record<string, { title: string; body: string; json?: string; ms: [number, number] }> = {
  "/": { title: "Hello from localhost", body: "This page is being served by the dev server on your machine, through an AWID tunnel.", ms: [9, 24] },
  "/about": { title: "Built on a laptop", body: "Same code, same hot changes, reachable from any network over HTTPS.", ms: [8, 19] },
  "/api/health": { title: "", body: "", json: '{\n  "status": "ok",\n  "uptime": 4213\n}', ms: [3, 9] },
};

const sleep = (ms: number) => new Promise<void>((r) => window.setTimeout(r, ms));

/**
 * The Tunnel demo. As a hero (the default) it carries its own headline; as a `panel` (the landing page's hero tabs) it is the demo
 * alone: the page supplies the headline and the "simulated" notice, and the same terminal, browser, 3D scene and timing run inside.
 */
export function Experience({ actions, kicker, title, lede, variant = "hero" }: { actions?: ReactNode; kicker?: ReactNode; title?: ReactNode; lede?: ReactNode; variant?: "hero" | "panel" }) {
  const panel = variant === "panel";
  const [stage, setStage] = useState<Stage>("idle");
  const [port, setPort] = useState(3000);
  const [lines, setLines] = useState<Line[]>([{ text: "Type a command and press Enter. An empty prompt runs awid http 3000; try help for more.", tone: "demo" }]);
  const [input, setInput] = useState("");
  const [history, setHistory] = useState<string[]>([]);
  const [hIndex, setHIndex] = useState<number | null>(null);
  const [page, setPage] = useState<{ path: string; ms: number } | null>(null);
  const [loading, setLoading] = useState<string | null>(null);
  const [requests, setRequests] = useState(0);
  const [lastMs, setLastMs] = useState<number | null>(null);
  const [expires, setExpires] = useState<Date | null>(null);
  const [now, setNow] = useState(() => Date.now());
  const [announce, setAnnounce] = useState("");
  const [has3d, setHas3d] = useState(false);

  const canvasRef = useRef<HTMLCanvasElement>(null);
  const sceneRef = useRef<TunnelScene | null>(null);
  const labelRefs = useRef<Record<string, HTMLElement | null>>({});
  const outRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);
  const rootRef = useRef<HTMLElement>(null);
  const gen = useRef(0);
  const stageRef = useRef<Stage>("idle");
  const touched = useRef(false);
  const spaceRef = useRef<HTMLDivElement>(null);
  const fired = useRef(false);
  const typeRef = useRef<(cmd: string) => Promise<void>>(async () => {});

  const print = (more: Line[]) => setLines((l) => [...l, ...more].slice(-200));
  const go = (s: Stage) => { stageRef.current = s; setStage(s); sceneRef.current?.setStage(s); };

  // Load the 3D scene after first paint, only where WebGL works.
  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas || typeof IntersectionObserver === "undefined" || typeof ResizeObserver === "undefined") return;
    const probe = document.createElement("canvas");
    if (!(probe.getContext("webgl2") ?? probe.getContext("webgl"))) return;
    let cancelled = false;
    import("./TunnelScene").then(({ TunnelScene }) => {
      if (cancelled) return;
      try {
        const scene = new TunnelScene(canvas, { still: prefersReducedMotion() });
        sceneRef.current = scene;
        scene.setStage(stageRef.current);
        for (const k of ["local", "gateway", "visitor"] as const) scene.bindLabel(k, labelRefs.current[k] ?? null);
        frameWorld();
        setHas3d(true);
      } catch { /* No 3D: the terminal and browser still tell the story. */ }
    });
    return () => { cancelled = true; sceneRef.current?.dispose(); sceneRef.current = null; };
  }, []);

  // Frame the 3D world inside the empty band between the headline and the dock (desktop), or the
  // whole sky (phones, where the sky is its own block).
  function frameWorld() {
    const scene = sceneRef.current, root = rootRef.current, space = spaceRef.current;
    if (!scene || !root || !space) return;
    const sky = root.querySelector(".xp-sky")!.getBoundingClientRect();
    const band = space.getBoundingClientRect();
    if (!space.offsetParent || band.height < 40) return scene.setFocus(0.5, 0.86);
    // The labels hang below the models (landing.css): on a short band, keep room for them above the
    // control strip. Tall bands (from 400px) have that room already and keep their framing.
    const room = Math.min(40, Math.max(0, 400 - band.height));
    const height = Math.max(band.height - room, band.height * 0.6);
    scene.setFocus((band.top + height / 2 - sky.top) / sky.height, height / sky.height);
  }
  useEffect(() => {
    const root = rootRef.current;
    if (!root || typeof ResizeObserver === "undefined") return;
    const ro = new ResizeObserver(() => frameWorld());
    ro.observe(root);
    return () => ro.disconnect();
  }, []);

  useEffect(() => { const o = outRef.current; if (o) o.scrollTop = o.scrollHeight; }, [lines]);

  // The temporary tunnel's countdown.
  useEffect(() => {
    if (stage !== "online") return;
    const id = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(id);
  }, [stage]);

  const start = useCallback(async (p: number) => {
    const g = ++gen.current;
    const fast = prefersReducedMotion();
    setPort(p);
    setPage(null);
    go("connecting");
    setAnnounce(`Starting a demo tunnel to localhost:${p}. The CLI opens an outbound connection to the gateway.`);
    for (const line of startup(p)) {
      if (!fast) await sleep(150);
      if (g !== gen.current) return;
      print([line]);
    }
    if (!fast) await sleep(900);
    if (g !== gen.current) return;
    const exp = new Date(Date.now() + 2 * 60 * 60 * 1000);
    setExpires(exp);
    setNow(Date.now());
    print(online(p, exp));
    go("online");
    setAnnounce(`Demo tunnel online. ${exampleUrl} forwards to localhost:${p}. This is a simulation; nothing on your computer is connected.`);
  }, []);

  const stop = useCallback((echo = true) => {
    gen.current++;
    if (echo) print([{ text: "^C", tone: "cmd" }]);
    go("idle");
    setLoading(null);
    setExpires(null);
    setAnnounce("Demo tunnel stopped. The public address no longer reaches your app.");
  }, []);

  const visit = useCallback(async (path: string) => {
    if (stageRef.current !== "online" || loading) return;
    const g = gen.current;
    const spec = pages[path] ?? pages["/"];
    const ms = spec.ms[0] + Math.floor(Math.random() * (spec.ms[1] - spec.ms[0]));
    setLoading(path);
    setAnnounce(`A visitor requests ${exampleHost}${path}.`);
    const fly = async (kind: "request" | "response") => { const s = sceneRef.current; if (s) await s[kind](); else if (!prefersReducedMotion()) await sleep(900); };
    await fly("request");
    if (g !== gen.current) return;
    print([requestLine(path, ms)]);
    setRequests((n) => n + 1);
    setLastMs(ms);
    if (!prefersReducedMotion()) await sleep(220);
    await fly("response");
    if (g !== gen.current) return;
    setLoading(null);
    setPage({ path, ms });
    setAnnounce(`GET ${path} returned 200 OK in ${ms} milliseconds, served by localhost:${port}.`);
  }, [loading, port]);

  function run(raw: string) {
    const cmd = raw.trim().replace(/\s+/g, " ");
    print([{ text: raw, tone: "cmd" }]);
    if (cmd) setHistory((h) => [...h, cmd]);
    setHIndex(null);
    if (!cmd) return;
    const http = /^awid http (\d{1,5})(?: (.*))?$/.exec(cmd);
    if (http) {
      const p = Number(http[1]);
      if (p < 1 || p > 65535) return print([{ text: "Port must be between 1 and 65535.", tone: "error" }]);
      if (http[2]?.includes("--subdomain")) return print([{ text: "A custom subdomain needs 'awid login' first. This demo only opens temporary tunnels; try it after installing.", tone: "demo" }]);
      if (stageRef.current !== "idle") return print([{ text: "A tunnel is already running in this demo. Press Ctrl+C to stop it first.", tone: "demo" }]);
      void start(p);
      return;
    }
    if (cmd === "help" || cmd === "awid" || cmd === "awid help" || cmd === "awid --help") return print(help);
    if (cmd === "clear" || cmd === "cls") return setLines([]);
    if (cmd === "awid version" || cmd === "awid --version") return print([{ text: `awid ${CLI_VERSION} (protocol 1)`, tone: "cli" }]);
    if (cmd === "awid login") return print([{ text: "awid login shows a code and opens your browser to approve it. That needs a real account, so it is not part of this demo.", tone: "demo" }]);
    if (cmd === "awid status") return print([{ text: `Demo tunnel: ${stageRef.current === "online" ? `online, ${exampleUrl} -> localhost:${port}` : stageRef.current}`, tone: "demo" }]);
    if (cmd.startsWith("curl")) return print([{ text: "Use the visitor's phone to open the public URL as someone else would.", tone: "demo" }]);
    print([{ text: `'${cmd}' is not part of this demo. Try: awid http 3000, or help.`, tone: "error" }]);
  }

  function onSubmit(e: FormEvent) {
    e.preventDefault();
    touched.current = true;
    run(input.trim() || stageRef.current !== "idle" ? input : "awid http 3000");
    setInput("");
  }

  function onKey(e: KeyboardEvent<HTMLInputElement>) {
    touched.current = true;
    if (e.ctrlKey && (e.key === "c" || e.key === "C") && !window.getSelection()?.toString()) {
      e.preventDefault();
      if (stageRef.current !== "idle") stop(); else { print([{ text: `${input}^C`, tone: "cmd" }]); setInput(""); }
    } else if (e.ctrlKey && (e.key === "l" || e.key === "L")) {
      e.preventDefault();
      setLines([]);
    } else if (e.key === "ArrowUp" && history.length) {
      e.preventDefault();
      const i = hIndex === null ? history.length - 1 : Math.max(0, hIndex - 1);
      setHIndex(i); setInput(history[i]);
    } else if (e.key === "ArrowDown" && hIndex !== null) {
      e.preventDefault();
      const i = hIndex + 1;
      if (i >= history.length) { setHIndex(null); setInput(""); } else { setHIndex(i); setInput(history[i]); }
    }
  }

  // Types a command into the prompt like a person would, then runs it.
  const typeAndRun = useCallback(async (cmd: string) => {
    const fast = prefersReducedMotion();
    setInput("");
    for (let i = 1; i <= cmd.length; i++) {
      setInput(cmd.slice(0, i));
      if (!fast) await sleep(38 + Math.random() * 50);
    }
    if (!fast) await sleep(260);
    setInput("");
    run(cmd);
  }, [port, history]);
  typeRef.current = typeAndRun;

  // Hybrid motion: once on screen, the demo performs itself one time unless the visitor takes over.
  useEffect(() => {
    const el = rootRef.current;
    if (!el || prefersReducedMotion() || typeof IntersectionObserver === "undefined") return;
    const io = new IntersectionObserver(async (entries) => {
      if (fired.current || !entries.some((e) => e.isIntersecting)) return;
      fired.current = true;
      io.disconnect();
      await sleep(1400);
      if (touched.current) return;
      await typeRef.current("awid http 3000");
      await sleep(3200);
      if (!touched.current && stageRef.current === "online") document.dispatchEvent(new CustomEvent("xp-visit"));
    }, { threshold: 0.3 });
    io.observe(el);
    return () => io.disconnect();
  }, []);

  // The autoplay's first visit goes through the same path as a click.
  useEffect(() => {
    const h = () => void visit("/");
    document.addEventListener("xp-visit", h);
    return () => document.removeEventListener("xp-visit", h);
  }, [visit]);

  const left = expires ? Math.max(0, expires.getTime() - now) : 0;
  const countdown = `${Math.floor(left / 3600000)}:${String(Math.floor((left % 3600000) / 60000)).padStart(2, "0")}:${String(Math.floor((left % 60000) / 1000)).padStart(2, "0")}`;
  const takeOver = () => { touched.current = true; };

  // Hand the terminal and the visitor's page to the 3D screens.
  useEffect(() => { sceneRef.current?.setTerminal(lines, input); }, [lines, input, has3d]);
  useEffect(() => {
    const s = page ? pages[page.path] : null;
    sceneRef.current?.setPhone({ stage, host: exampleHost, path: loading ?? page?.path ?? "/", loading: !!loading, page: page && s ? { title: s.title, body: s.body, json: s.json, ms: page.ms, port } : null });
  }, [stage, page, loading, port, has3d]);

  const spec = page ? pages[page.path] : null;
  const shownPath = loading ?? page?.path ?? "/";
  return (
    <section ref={rootRef} className={`xp${panel ? " xp-panel" : ""} is-${stage}${has3d ? " has-3d" : ""}`} {...(panel ? { "aria-label": "AWID Tunnel demo" } : { "aria-labelledby": "hero-title" })} onPointerDown={takeOver}>
      <div className="xp-sky" onClick={() => inputRef.current?.focus({ preventScroll: true })}>
        <canvas ref={canvasRef} className="xp-canvas" aria-hidden="true" />
        <div className="xp-labels" aria-hidden="true">
          <span ref={(el) => { labelRefs.current.local = el; }} className="xp-label xp-label-local"><b>localhost:{port}</b>your machine</span>
          <span ref={(el) => { labelRefs.current.gateway = el; }} className="xp-label xp-label-gateway"><b>awid.dev</b>gateway</span>
          <span ref={(el) => { labelRefs.current.visitor = el; }} className="xp-label xp-label-visitor"><b>a visitor</b>anywhere</span>
        </div>
      </div>

      <div ref={spaceRef} className="xp-space" aria-hidden="true" />
      {!panel && <div className="xp-head">
        {kicker && <p className="xp-kicker">{kicker}</p>}
        <h1 id="hero-title" className="xp-title">
          {title ?? <><span>Your localhost,</span>{" "}<span className="xp-title-accent">on a public HTTPS address.</span></>}
        </h1>
        <p className="xp-lede">{lede ?? <>One command opens an outbound tunnel from your machine to awid.dev. Type it on the laptop below, then open the address from the visitor&apos;s phone.</>}</p>
        {actions && <div className="xp-actions">{actions}</div>}
      </div>}

      {!panel && <p className="xp-chip"><span className="xp-chip-dot" aria-hidden="true" />Live demo · simulated in your browser, nothing is connected</p>}

      {/* The terminal and the visitor's page as text: what screen readers follow, and what everyone
          sees when there is no 3D. With 3D, the laptop and phone screens show the same thing. */}
      <div className="xp-mirror">
        <div className="xp-window xp-terminal">
          <div className="xp-chrome"><span className="xp-dots" aria-hidden="true"><i /><i /><i /></span><span>Windows PowerShell · my-app</span></div>
          <div ref={outRef} className="xp-out" role="log" aria-label="Demo terminal output" aria-live="off">
            {lines.map((l, i) => (
              <div key={i} className={`xp-line xp-${l.tone}`}>{l.tone === "cmd" ? <><span className="xp-ps" aria-hidden="true">PS&gt; </span>{l.text}</> : l.text || " "}</div>
            ))}
          </div>
        </div>
        <div className={`xp-window xp-browser${loading ? " is-loading" : ""}`} role="region" aria-label="The visitor's browser">
          <p className="xp-bar"><span className="xp-url-text">{stage === "online" ? `${exampleHost}${shownPath !== "/" ? shownPath : ""}` : "about:blank"}</span></p>
          <div className="xp-view">
            {stage !== "online" && <><p className="xp-blank-title">{stage === "idle" ? "No public address yet" : "Waiting for the tunnel…"}</p><p>{stage === "idle" ? "Run awid http 3000 in the terminal to get one." : "The CLI is dialling out to awid.dev."}</p></>}
            {stage === "online" && !page && <><p className="xp-blank-title">{exampleHost}</p><p>Anyone with this address can reach your app now.</p></>}
            {stage === "online" && page && spec && (
              <div className={`xp-site${loading ? " is-dim" : ""}`}>
                {spec.title && <p className="xp-site-title">{spec.title}</p>}
                {spec.json ? <pre className="xp-json"><code>{spec.json}</code></pre> : <p className="xp-site-body">{spec.body}</p>}
                <p className="xp-status"><span className="xp-status-code">200 OK</span><span>{page.ms} ms · served by localhost:{port} at {clock().slice(0, 5)}</span></p>
              </div>
            )}
          </div>
        </div>
      </div>

      {/* One control bar: the laptop's prompt, the tunnel's status, and the visitor's phone. */}
      <div className="xp-strip">
        <div className="xp-ctl">
          <p className="xp-ctl-label">On your laptop</p>
          <form className="xp-prompt" onSubmit={onSubmit}>
            <span className="xp-ps" aria-hidden="true">PS&gt;</span>
            <input ref={inputRef} className="xp-input" value={input} onChange={(e) => { touched.current = true; setInput(e.target.value); }} onKeyDown={onKey}
              aria-label="Demo terminal: type a command and press Enter" placeholder={stage === "idle" ? "awid http 3000" : "a command, or Ctrl+C to stop"} autoComplete="off" autoCapitalize="off" spellCheck={false} enterKeyHint="go" />
            <button type="submit" className="xp-enter" aria-label="Run the command">⏎</button>
          </form>
          <div className="xp-suggest">
            {stage === "idle" && <button type="button" onClick={() => { takeOver(); void typeAndRun("awid http 3000"); }}>awid http 3000</button>}
            {stage === "idle" && <button type="button" onClick={() => { takeOver(); void typeAndRun("awid http 8080"); }}>awid http 8080</button>}
            <button type="button" onClick={() => { takeOver(); void typeAndRun("help"); }}>help</button>
            {stage !== "idle" && <button type="button" onClick={() => { takeOver(); stop(); }}>Ctrl+C · stop</button>}
          </div>
        </div>

        <dl className="xp-hud" aria-label="Demo tunnel status">
          <div><dt>Tunnel</dt><dd className="xp-hud-state">{stage === "online" ? "online · temporary" : stage === "connecting" ? "connecting" : "offline"}</dd></div>
          <div><dt>Requests</dt><dd>{requests}</dd></div>
          <div><dt>Last</dt><dd>{lastMs === null ? "–" : `${lastMs} ms`}</dd></div>
          <div><dt>Expires in</dt><dd>{stage === "online" ? countdown : "–"}</dd></div>
        </dl>

        <div className="xp-ctl xp-ctl-visitor">
          <p className="xp-ctl-label">On the visitor&apos;s phone · <span className="xp-mono">{stage === "online" ? exampleHost : "no address yet"}</span></p>
          <div className="xp-visit">
            {stage !== "online" && <p className="xp-wait">{stage === "idle" ? "Start the tunnel first." : "Waiting for the tunnel…"}</p>}
            {stage === "online" && !page && <button type="button" className="nx-button nx-button-primary nx-button-small" disabled={!!loading} onClick={() => { takeOver(); void visit("/"); }}>{loading ? "Opening…" : "Open the page"}</button>}
            {stage === "online" && page && Object.keys(pages).map((p) => (
              <button key={p} type="button" className="xp-path" aria-current={page.path === p ? "page" : undefined} disabled={!!loading} onClick={() => { takeOver(); void visit(p); }}>{p === "/" ? "Home" : p}</button>
            ))}
            {stage === "online" && page && <button type="button" className="xp-path" aria-label="Reload the page" disabled={!!loading} onClick={() => { takeOver(); void visit(page.path); }}>↻</button>}
          </div>
        </div>
      </div>
      <p className="visually-hidden" role="status">{announce}</p>
    </section>
  );
}
