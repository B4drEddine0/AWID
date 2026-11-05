import { useMemo } from "react";
import { prefersReducedMotion } from "./motion";

// The closing scene: the hero's globe seen up close as a horizon, with the tunnel's route arcing
// over it from your machine to a visitor, and a packet riding the arc. Inline SVG, generated here.

const W = 1600, H = 720, CX = 800, CY = 1740, R = 1180;
const ROUTE = "M 250 690 C 520 330, 1080 330, 1350 690";

function rng(seed: number) {
  return () => { seed = (seed * 16807) % 2147483647; return (seed - 1) / 2147483646; };
}

export function Horizon() {
  const still = prefersReducedMotion();
  const { nodes, links, stars } = useMemo(() => {
    const rand = rng(42);
    const top = (x: number) => CY - Math.sqrt(Math.max(0, R * R - (x - CX) ** 2));
    const nodes: { x: number; y: number; r: number; c: string; d: number }[] = [];
    while (nodes.length < 90) {
      const x = rand() * W, y = top(x) + 8 + Math.pow(rand(), 1.6) * (H - top(x));
      if (y < H) nodes.push({ x, y, r: rand() < 0.15 ? 2.6 : 1.4 + rand(), c: rand() < 0.18 ? "#f4b97f" : rand() < 0.5 ? "#efe3d3" : "#a98db8", d: rand() * 6 });
    }
    const links: [number, number, number, number][] = [];
    nodes.forEach((a, i) => {
      const near = nodes.map((b, j) => [j, Math.hypot(a.x - b.x, a.y - b.y)] as const).filter(([j]) => j > i).sort((p, q) => p[1] - q[1]).slice(0, 2);
      for (const [j, dist] of near) if (dist < 190) links.push([a.x, a.y, nodes[j].x, nodes[j].y]);
    });
    const stars = Array.from({ length: 70 }, () => ({ x: rand() * W, y: rand() * 520, r: rand() < 0.1 ? 1.4 : 0.8, d: rand() * 5 }));
    return { nodes, links, stars };
  }, []);

  return (
    <svg className="hz" viewBox={`0 0 ${W} ${H}`} preserveAspectRatio="xMidYMax slice" aria-hidden="true">
      <defs>
        <radialGradient id="hz-fill" cx="50%" cy="0%" r="70%">
          <stop offset="0%" stopColor="#2a1a26" />
          <stop offset="60%" stopColor="#140e19" />
          <stop offset="100%" stopColor="#0c0911" />
        </radialGradient>
        <linearGradient id="hz-rim" x1="0" x2="1">
          <stop offset="0%" stopColor="#a98db8" stopOpacity="0" />
          <stop offset="25%" stopColor="#a98db8" />
          <stop offset="50%" stopColor="#f4b97f" />
          <stop offset="75%" stopColor="#e07a4f" />
          <stop offset="100%" stopColor="#e07a4f" stopOpacity="0" />
        </linearGradient>
        <radialGradient id="hz-dawn" cx="50%" cy="100%" r="60%">
          <stop offset="0%" stopColor="#e07a4f" stopOpacity="0.32" />
          <stop offset="100%" stopColor="#e07a4f" stopOpacity="0" />
        </radialGradient>
        <clipPath id="hz-clip"><circle cx={CX} cy={CY} r={R} /></clipPath>
      </defs>

      {stars.map((s, i) => <circle key={`s${i}`} cx={s.x} cy={s.y} r={s.r} className="hz-star" style={{ animationDelay: `${s.d}s` }} />)}
      <ellipse cx={CX} cy={CY - R + 30} rx={R * 0.9} ry={260} fill="url(#hz-dawn)" />

      <circle cx={CX} cy={CY} r={R + 14} fill="none" stroke="#e07a4f" strokeOpacity="0.12" strokeWidth="26" />
      <circle cx={CX} cy={CY} r={R} fill="url(#hz-fill)" />
      <g clipPath="url(#hz-clip)" className="hz-grid">
        {[0.18, 0.42, 0.64, 0.84].map((k) => <ellipse key={k} cx={CX} cy={CY} rx={R * k} ry={R} />)}
        {[0.95, 0.88, 0.79].map((k) => <ellipse key={k} cx={CX} cy={CY - R * k} rx={R * Math.sqrt(1 - k * k)} ry={R * Math.sqrt(1 - k * k) * 0.12} />)}
        {links.map(([x1, y1, x2, y2], i) => <line key={`l${i}`} x1={x1} y1={y1} x2={x2} y2={y2} className="hz-link" />)}
        {nodes.map((n, i) => <circle key={`n${i}`} cx={n.x} cy={n.y} r={n.r} fill={n.c} className="hz-node" style={{ animationDelay: `${n.d}s` }} />)}
      </g>
      <circle cx={CX} cy={CY} r={R} fill="none" stroke="url(#hz-rim)" strokeWidth="1.6" />

      <path d={ROUTE} className="hz-route-glow" />
      <path d={ROUTE} className="hz-route" />
      <g className="hz-end"><circle cx="250" cy="690" r="5" /><circle cx="250" cy="690" r="12" className="hz-ring" /></g>
      <g className="hz-end"><circle cx="1350" cy="690" r="5" /><circle cx="1350" cy="690" r="12" className="hz-ring" /></g>
      <g className="hz-gate"><circle cx="800" cy="420" r="7" /><circle cx="800" cy="420" r="20" className="hz-ring" /></g>
      {!still && (
        <g className="hz-packet">
          <circle r="11" className="hz-packet-halo" />
          <circle r="4.5" />
          <animateMotion dur="5.5s" repeatCount="indefinite" path={ROUTE} keyPoints="0;1;0" keyTimes="0;0.5;1" calcMode="spline" keySplines="0.6 0 0.4 1;0.6 0 0.4 1" />
        </g>
      )}
    </svg>
  );
}
