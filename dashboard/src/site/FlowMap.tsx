import { useEffect, useRef, useState } from "react";
import { Icon } from "../components/Icon";
import { demoUrl } from "./deploy/deployScript";
import { exampleHost } from "./experience/script";
import { prefersReducedMotion } from "./motion";

// The hero's diagram: where a visitor's request goes with each product. Tunnel: the app stays on your machine and the CLI
// keeps an outbound connection to AWID, so requests travel visitor -> AWID -> your machine (it must stay on). Deploy: the app
// is pushed once and runs on AWID, so requests stop at AWID and your machine can be off. It alternates on its own while
// visible (not with reduced motion), and stops alternating for good once the visitor picks one. Drawn in SVG; no images.

export type Mode = "tunnel" | "deploy";

const copy: Record<Mode, { label: string; command: string; host: string; link: string; caption: string }> = {
  tunnel: {
    label: "Tunnel",
    command: "awid http 3000",
    host: exampleHost,
    link: "#tunnel",
    caption: "The app stays on your machine. The CLI dials out to AWID, so nothing on your machine listens for incoming connections. The address stops working when you press Ctrl+C.",
  },
  deploy: {
    label: "Deploy",
    command: "awid deploy push",
    host: demoUrl.replace("https://", ""),
    link: "#deploy",
    caption: "The app runs on AWID as a container, with its own HTTPS address. Push again to update it in place; your machine can be off.",
  },
};

// Geometry (drawn on 640 x 400, cropped to the drawing). The laptop sits left, AWID in the middle, the visitor right.
const laptopToEdge = "M118 246 Q 205 120 320 168";
const edgeToVisitor = "M320 168 Q 430 120 522 236";
const roundTrip: Record<Mode, string> = {
  // visitor -> AWID -> laptop, and back
  tunnel: "M522 236 Q 430 120 320 168 Q 205 120 118 246 Q 205 120 320 168 Q 430 120 522 236",
  // visitor -> AWID, and back
  deploy: "M522 236 Q 430 120 320 168 Q 430 120 522 236",
};

export function FlowMap() {
  const [mode, setMode] = useState<Mode>("tunnel");
  const [chosen, setChosen] = useState(false);
  const [held, setHeld] = useState(false);
  const [visible, setVisible] = useState(true);
  const [still] = useState(prefersReducedMotion);
  const rootRef = useRef<HTMLDivElement>(null);
  const svgRef = useRef<SVGSVGElement>(null);

  useEffect(() => {
    const el = rootRef.current;
    if (!el || typeof IntersectionObserver === "undefined") return;
    const io = new IntersectionObserver(([e]) => setVisible(e.isIntersecting), { threshold: 0.2 });
    io.observe(el);
    return () => io.disconnect();
  }, []);

  // The packets are SVG animations: stop them off screen.
  useEffect(() => {
    const svg = svgRef.current;
    if (!svg || typeof svg.pauseAnimations !== "function") return;
    if (visible) svg.unpauseAnimations(); else svg.pauseAnimations();
  }, [visible]);

  useEffect(() => {
    if (still || chosen || held || !visible) return;
    const t = window.setTimeout(() => setMode((m) => (m === "tunnel" ? "deploy" : "tunnel")), 7000);
    return () => window.clearTimeout(t);
  }, [mode, still, chosen, held, visible]);

  const pick = (m: Mode) => { setChosen(true); setMode(m); };
  const c = copy[mode];
  const on = mode === "tunnel";

  return (
    <div ref={rootRef} className={`fm is-${mode}`} onPointerEnter={() => setHeld(true)} onPointerLeave={() => setHeld(false)}
      onFocus={() => setHeld(true)} onBlur={() => setHeld(false)}>
      <div className="fm-switch" role="group" aria-label="Where your app runs">
        {(["tunnel", "deploy"] as Mode[]).map((m) => (
          <button key={m} type="button" className="fm-option" aria-pressed={mode === m} onClick={() => pick(m)}>
            <span className="fm-option-mark" aria-hidden="true" />{copy[m].label}
          </button>
        ))}
      </div>

      <svg ref={svgRef} className="fm-art" viewBox="34 58 576 282" role="img"
        aria-label={on
          ? `Tunnel: a visitor's request goes to AWID, then through the CLI's connection to localhost:3000 on your machine, at https://${c.host}.`
          : `Deploy: a visitor's request goes to your app running on AWID, at https://${c.host}. Your machine can be off.`}>
        <defs>
          <radialGradient id="fm-core" cx="50%" cy="50%" r="50%">
            <stop offset="0" stopColor="#f4b97f" stopOpacity="0.55" />
            <stop offset="1" stopColor="#f4b97f" stopOpacity="0" />
          </radialGradient>
        </defs>

        {/* routes */}
        <path className="fm-route fm-route-local" d={laptopToEdge} />
        <path className="fm-route fm-route-public" d={edgeToVisitor} />
        <text className="fm-route-label fm-route-label-local" x="238" y="124">{on ? "outbound connection" : "pushed once"}</text>
        <text className="fm-route-label" x="430" y="112">HTTPS</text>

        {/* your machine */}
        <g className="fm-laptop">
          <rect x="66" y="196" width="104" height="66" rx="5" className="fm-body" />
          <rect x="74" y="204" width="88" height="50" rx="2" className="fm-screen" />
          <text x="118" y="234" className="fm-screen-text">{on ? "localhost:3000" : "off"}</text>
          <path d="M54 266 H182 L192 278 H44 Z" className="fm-body" />
          <text x="118" y="306" className="fm-name">your machine</text>
          <text x="118" y="324" className="fm-sub">{on ? "must stay on" : "can be off"}</text>
        </g>

        {/* AWID */}
        <g className="fm-edge">
          <circle cx="320" cy="168" r="70" fill="url(#fm-core)" className="fm-glow" />
          <ellipse cx="320" cy="214" rx="74" ry="14" className="fm-ring" />
          <path d="M320 130 L346 168 L320 206 L294 168 Z" className="fm-crystal" />
          <path d="M294 168 H346 M320 130 V206" className="fm-crystal-lines" />
          <text x="320" y="246" className="fm-name">AWID</text>
          <text x="320" y="264" className="fm-sub fm-host">{c.host}</text>
        </g>

        {/* the app: on your machine with Tunnel, on AWID with Deploy */}
        <g className="fm-app" aria-hidden="true">
          <rect x="-26" y="-17" width="52" height="34" rx="6" className="fm-app-box" />
          <path d="M-12 -5 L0 -11 L12 -5 L0 1 Z M-12 -5 V7 L0 13 V1 M12 -5 V7 L0 13" className="fm-app-cube" />
          <text x="0" y="33" className="fm-app-name">my app</text>
        </g>

        {/* the visitor */}
        <g className="fm-visitor">
          <circle cx="540" cy="212" r="62" className="fm-globe" />
          <ellipse cx="540" cy="212" rx="62" ry="22" className="fm-globe" />
          <ellipse cx="540" cy="212" rx="24" ry="62" className="fm-globe" />
          <rect x="516" y="176" width="48" height="84" rx="8" className="fm-phone" />
          <rect x="522" y="188" width="36" height="54" rx="2" className="fm-phone-screen" />
          <text x="540" y="306" className="fm-name">a visitor</text>
          <text x="540" y="324" className="fm-sub">anywhere</text>
        </g>

        {/* requests and responses */}
        {!still && (
          <g key={mode} className="fm-packets">
            <circle r="4.5" className="fm-packet">
              <animateMotion dur={on ? "3.6s" : "2.2s"} repeatCount="indefinite" path={roundTrip[mode]} calcMode="linear" />
            </circle>
            <circle r="3" className="fm-packet fm-packet-2">
              <animateMotion dur={on ? "3.6s" : "2.2s"} begin={on ? "1.8s" : "1.1s"} repeatCount="indefinite" path={roundTrip[mode]} calcMode="linear" />
            </circle>
          </g>
        )}
      </svg>

      <div className="fm-foot">
        <p className="fm-command"><span aria-hidden="true">&gt; </span><code>{c.command}</code></p>
        <p className="fm-caption" aria-live={chosen ? "polite" : "off"}>{c.caption}</p>
        <a className="fm-try" href={c.link}>Try {c.label} in the demo<Icon name="arrowRight" /></a>
      </div>
    </div>
  );
}
