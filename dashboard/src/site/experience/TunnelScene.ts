import * as THREE from "three";
import { EffectComposer } from "three/examples/jsm/postprocessing/EffectComposer.js";
import { OutputPass } from "three/examples/jsm/postprocessing/OutputPass.js";
import { RenderPass } from "three/examples/jsm/postprocessing/RenderPass.js";
import { UnrealBloomPass } from "three/examples/jsm/postprocessing/UnrealBloomPass.js";

// The 3D world of the landing page. The laptop's screen IS the demo terminal and the phone's screen
// IS the visitor's browser: both are drawn into canvas textures from the state the page hands over
// (setTerminal, setPhone). Between them: the AWID gateway, and the internet as a turning globe.
// The tunnel is drawn when the CLI dials out; requests fly from the phone through the gateway to the
// laptop, responses fly back, and the camera leans after them. Nothing is downloaded: every model
// and texture is generated here.

export type Stage = "idle" | "connecting" | "online";
export type Anchor = "local" | "gateway" | "visitor";
export interface TermLine { text: string; tone: string }
export interface PhoneView {
  stage: Stage;
  host: string;
  path: string;
  loading: boolean;
  page: { title: string; body: string; json?: string; ms: number; port: number } | null;
}

const C = {
  bg: new THREE.Color("#0c0911"),
  violet: new THREE.Color("#a98db8"),
  sand: new THREE.Color("#efe3d3"),
  apricot: new THREE.Color("#e07a4f"),
  amber: new THREE.Color("#f4b97f"),
  white: new THREE.Color("#ffffff"),
};
const INK = { bg: "#110c17", bar: "#1a1320", sand: "#efe3d3", sand2: "#b8a79a", faint: "#9c8a8f", violet: "#a98db8", amber: "#f4b97f", apricot: "#e07a4f", rose: "#e48a9f", line: "#2c2233" };
const MONO = "'IBM Plex Mono', Consolas, monospace";
const SANS = "'Space Grotesk', system-ui, sans-serif";

const L = new THREE.Vector3(-5.4, -0.9, 0.4);
const G = new THREE.Vector3(0, 0.4, 0);
const GLOBE = new THREE.Vector3(7.6, 0.4, -3.4);
const R = 3.3;
const V = new THREE.Vector3(4.6, 0.5, 1.6);
const LAPTOP_SCALE = 2.05;
const PHONE_SCALE = 2.9;

function rng(seed: number) {
  return () => {
    seed |= 0; seed = (seed + 0x6d2b79f5) | 0;
    let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function glowTexture() {
  const c = document.createElement("canvas");
  c.width = c.height = 128;
  const g = c.getContext("2d")!;
  const grd = g.createRadialGradient(64, 64, 0, 64, 64, 64);
  grd.addColorStop(0, "rgba(255,255,255,1)");
  grd.addColorStop(0.16, "rgba(255,255,255,0.8)");
  grd.addColorStop(0.42, "rgba(255,255,255,0.18)");
  grd.addColorStop(1, "rgba(255,255,255,0)");
  g.fillStyle = grd;
  g.fillRect(0, 0, 128, 128);
  const t = new THREE.CanvasTexture(c);
  t.colorSpace = THREE.SRGBColorSpace;
  return t;
}

function canvasTexture(w: number, h: number) {
  const c = document.createElement("canvas");
  c.width = w; c.height = h;
  const tex = new THREE.CanvasTexture(c);
  tex.colorSpace = THREE.SRGBColorSpace;
  tex.anisotropy = 4;
  return { ctx: c.getContext("2d")!, tex };
}

function roundRect(g: CanvasRenderingContext2D, x: number, y: number, w: number, h: number, r: number) {
  g.beginPath(); g.moveTo(x + r, y); g.arcTo(x + w, y, x + w, y + h, r); g.arcTo(x + w, y + h, x, y + h, r); g.arcTo(x, y + h, x, y, r); g.arcTo(x, y, x + w, y, r); g.closePath();
}

function wrap(g: CanvasRenderingContext2D, text: string, width: number): string[] {
  const out: string[] = [];
  let line = "";
  for (const word of text.split(" ")) {
    const next = line ? `${line} ${word}` : word;
    if (g.measureText(next).width > width && line) { out.push(line); line = word; } else line = next;
  }
  if (line) out.push(line);
  return out;
}

const toneStyle: Record<string, [string, string]> = {
  cmd: [INK.sand, "600"], cli: [INK.sand2, "400"], strong: [INK.sand, "600"], url: [INK.amber, "600"],
  ok: [INK.sand, "600"], log: [INK.sand, "400"], demo: [INK.violet, "400"], error: [INK.rose, "400"],
};

/** The laptop's screen: a PowerShell window showing the demo terminal, newest lines at the bottom. */
function drawTerminal(g: CanvasRenderingContext2D, lines: TermLine[], input: string, caret: boolean) {
  const w = g.canvas.width, h = g.canvas.height;
  g.fillStyle = INK.bg; g.fillRect(0, 0, w, h);
  g.fillStyle = INK.bar; g.fillRect(0, 0, w, 46);
  [INK.apricot, "#3a2b40", "#3a2b40"].forEach((c, i) => { g.fillStyle = c; g.beginPath(); g.arc(26 + i * 22, 23, 7, 0, Math.PI * 2); g.fill(); });
  g.font = `400 19px ${MONO}`; g.fillStyle = INK.faint; g.fillText("Windows PowerShell · my-app", 100, 30);

  const size = 27, lh = 37, left = 24, cols = Math.floor((w - left * 2) / (size * 0.6));
  const rows: { text: string; tone: string; prompt?: boolean }[] = [];
  for (const l of lines) {
    const prefix = l.tone === "cmd" ? "PS> " : l.tone === "ok" ? "● " : "";
    const full = prefix + l.text;
    if (!full) { rows.push({ text: "", tone: l.tone }); continue; }
    for (let i = 0; i < full.length; i += cols) rows.push({ text: full.slice(i, i + cols), tone: l.tone, prompt: i === 0 && l.tone === "cmd" });
  }
  const promptText = `PS> ${input}`;
  const fit = Math.floor((h - 70) / lh) - 1;
  const shown = rows.slice(-fit);
  let y = 46 + 34;
  for (const r of shown) {
    const [color, weight] = toneStyle[r.tone] ?? toneStyle.cli;
    g.font = `${weight} ${size}px ${MONO}`;
    if (r.prompt) { g.fillStyle = INK.violet; g.fillText("PS>", left, y); g.fillStyle = color; g.fillText(r.text.slice(3), left + size * 0.6 * 3, y); }
    else if (r.tone === "ok" && r.text.startsWith("● ")) { g.fillStyle = INK.amber; g.fillText("●", left, y); g.fillStyle = color; g.fillText(r.text.slice(1), left + size * 0.6, y); }
    else { g.fillStyle = color; g.fillText(r.text, left, y); }
    y += lh;
  }
  g.font = `600 ${size}px ${MONO}`;
  g.fillStyle = INK.violet; g.fillText("PS>", left, y);
  const typed = promptText.slice(4).slice(-(cols - 5));
  g.fillStyle = INK.sand; g.fillText(typed, left + size * 0.6 * 4, y);
  if (caret) { g.fillStyle = INK.amber; g.fillRect(left + size * 0.6 * (4 + typed.length) + 2, y - size + 3, size * 0.55, size + 2); }
}

/** The phone's screen: a mobile browser on the public address. */
function drawPhone(g: CanvasRenderingContext2D, v: PhoneView | null, loadT: number) {
  const w = g.canvas.width, h = g.canvas.height;
  g.fillStyle = INK.bg; g.fillRect(0, 0, w, h);
  g.font = `600 18px ${SANS}`; g.fillStyle = INK.sand2; g.fillText("9:41", 28, 34);
  roundRect(g, 18, 54, w - 36, 48, 24); g.fillStyle = INK.bar; g.fill();
  const online = v?.stage === "online";
  g.strokeStyle = online ? INK.amber : INK.faint; g.lineWidth = 2.5;
  roundRect(g, 38, 72, 14, 12, 2); g.stroke();
  g.beginPath(); g.arc(45, 72, 5, Math.PI, 0); g.stroke();
  g.font = `400 18px ${MONO}`; g.fillStyle = online ? INK.sand : INK.faint;
  const url = online ? `${v!.host}${v!.path && v!.path !== "/" ? v!.path : ""}` : "about:blank";
  g.fillText(url.length > 26 ? url.slice(0, 25) + "…" : url, 62, 85);
  if (v?.loading) { g.fillStyle = INK.line; g.fillRect(18, 110, w - 36, 4); g.fillStyle = INK.amber; g.fillRect(18, 110, (w - 36) * Math.min(0.95, 0.08 + loadT * 0.5), 4); }

  const x = 30, maxW = w - 60;
  if (!v || v.stage !== "online") {
    g.font = `600 36px ${SANS}`; g.fillStyle = INK.sand;
    wrap(g, v?.stage === "connecting" ? "Waiting for the tunnel…" : "No public address yet", maxW).forEach((l, i) => g.fillText(l, x, 300 + i * 38));
    g.font = `400 20px ${SANS}`; g.fillStyle = INK.sand2;
    wrap(g, v?.stage === "connecting" ? "The CLI is dialling out to awid.dev." : "Run awid http 3000 on the laptop to get one.", maxW).forEach((l, i) => g.fillText(l, x, 390 + i * 28));
    return;
  }
  if (!v.page) {
    g.font = `600 28px ${SANS}`; g.fillStyle = INK.sand; g.fillText(v.host, x, 300);
    g.font = `400 20px ${SANS}`; g.fillStyle = INK.sand2;
    wrap(g, v.loading ? "Requesting the page…" : "Anyone with this address can reach the app now.", maxW).forEach((l, i) => g.fillText(l, x, 345 + i * 28));
    return;
  }
  const p = v.page;
  g.globalAlpha = v.loading ? 0.5 : 1;
  roundRect(g, 18, 132, w - 36, h - 160, 18);
  const grd = g.createLinearGradient(0, 132, w, h);
  grd.addColorStop(0, "#33233a"); grd.addColorStop(0.7, "#1a1320");
  g.fillStyle = grd; g.fill();
  g.font = `700 22px ${SANS}`; g.fillStyle = INK.sand; g.fillText("my-app", x + 6, 178);
  g.fillStyle = INK.line; g.fillRect(x + 6, 196, maxW - 12, 2);
  let y = 250;
  if (p.title) {
    g.font = `600 34px ${SANS}`; g.fillStyle = INK.sand;
    for (const l of wrap(g, p.title, maxW - 12)) { g.fillText(l, x + 6, y); y += 40; }
    y += 6;
  }
  if (p.json) {
    roundRect(g, x + 6, y - 24, maxW - 12, 150, 12); g.fillStyle = INK.bg; g.fill();
    g.font = `400 20px ${MONO}`; g.fillStyle = INK.sand;
    p.json.split("\n").forEach((l, i) => g.fillText(l, x + 22, y + 10 + i * 30));
    y += 150;
  } else {
    g.font = `400 21px ${SANS}`; g.fillStyle = INK.sand2;
    for (const l of wrap(g, p.body, maxW - 12)) { g.fillText(l, x + 6, y); y += 30; }
  }
  const fy = h - 70;
  roundRect(g, x + 6, fy - 26, 96, 36, 6); g.fillStyle = "rgba(244,185,127,0.14)"; g.fill();
  g.strokeStyle = "rgba(244,185,127,0.6)"; g.lineWidth = 1.5; g.stroke();
  g.font = `600 18px ${MONO}`; g.fillStyle = INK.amber; g.fillText("200 OK", x + 20, fy - 2);
  g.font = `400 17px ${MONO}`; g.fillStyle = INK.faint; g.fillText(`${p.ms} ms · :${p.port}`, x + 116, fy - 2);
  g.globalAlpha = 1;
}

const easeInOut = (x: number) => (x < 0.5 ? 4 * x * x * x : 1 - Math.pow(-2 * x + 2, 3) / 2);
const approach = (from: number, to: number, rate: number, dt: number) => from + (to - from) * (1 - Math.exp(-rate * dt));

interface Flight { kind: "req" | "res"; s: number; duration: number; passedGateway: boolean; done: () => void; history: THREE.Vector3[] }
interface Wave { mesh: THREE.Mesh; t: number }
interface Pulse { a: number; b: number; t: number; speed: number; sprite: THREE.Sprite }

export class TunnelScene {
  private renderer: THREE.WebGLRenderer;
  private composer: EffectComposer;
  private bloom: UnrealBloomPass;
  private scene = new THREE.Scene();
  private camera = new THREE.PerspectiveCamera(40, 1, 0.1, 200);
  private glow = glowTexture();
  private still: boolean;
  private raf = 0;
  private visible = true;
  private last = 0;
  private time = 0;
  private stage: Stage = "idle";
  private pointer = new THREE.Vector2();
  private fit = 16;
  private focusY = 0.5;
  private band = 1;

  // The camera starts far out and flies in: the opening shot.
  private camPos = new THREE.Vector3(-16, 11, 48);
  private camLook = new THREE.Vector3(0, 0, 0);

  private tunnel = 0;
  private route = 0;
  private online = 0;
  private flash = 0;
  private machineFlash = 0;
  private visitorFlash = 0;

  private term = { lines: [] as TermLine[], input: "", caret: false, dirty: true };
  private phoneView: PhoneView | null = null;
  private phoneDirty = true;
  private loadStart = 0;

  private nodes: THREE.Vector3[] = [];
  private edges: [number, number][] = [];
  private globe!: THREE.Group;
  private globePoints!: THREE.Points;
  private globeEdges!: THREE.LineSegments;
  private atmosphere!: THREE.Sprite;
  private tunnelCurve!: THREE.CatmullRomCurve3;
  private publicCurve!: THREE.CatmullRomCurve3;
  private tunnelTube!: THREE.Mesh;
  private tunnelHalo!: THREE.Mesh;
  private ghost!: THREE.Line;
  private routeTube!: THREE.Mesh;
  private flow!: THREE.Points;
  private flowU: number[] = [];
  private rings: THREE.Mesh[] = [];
  private ticks!: THREE.Points;
  private crystal!: THREE.Group;
  private coreGlow!: THREE.Sprite;
  private pillar!: THREE.Sprite;
  private laptop!: THREE.Group;
  private termTex!: { ctx: CanvasRenderingContext2D; tex: THREE.CanvasTexture };
  private phoneTex!: { ctx: CanvasRenderingContext2D; tex: THREE.CanvasTexture };
  private laptopGlow!: THREE.Sprite;
  private phone!: THREE.Group;
  private phoneGlow!: THREE.Sprite;
  private pulses: Pulse[] = [];
  private flights: Flight[] = [];
  private packet!: THREE.Group;
  private packetHalo!: THREE.Sprite;
  private ghosts: THREE.Sprite[] = [];
  private trail!: THREE.Line;
  private waves: Wave[] = [];
  private labels = new Map<Anchor, HTMLElement>();

  private resizeObserver: ResizeObserver;
  private io: IntersectionObserver;
  private onPointer = (e: PointerEvent) => { this.pointer.set((e.clientX / window.innerWidth - 0.5) * 2, (e.clientY / window.innerHeight - 0.5) * 2); };
  private onVisibility = () => this.resume();

  constructor(private canvas: HTMLCanvasElement, { still }: { still: boolean }) {
    this.still = still;
    this.renderer = new THREE.WebGLRenderer({ canvas, antialias: true, powerPreference: "high-performance" });
    this.renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 1.75));
    this.renderer.setClearColor(C.bg, 1);
    this.scene.background = C.bg;
    this.scene.fog = new THREE.FogExp2(C.bg, 0.02);
    this.composer = new EffectComposer(this.renderer);
    this.composer.addPass(new RenderPass(this.scene, this.camera));
    // A restrained bloom: light sources glow, screens and text stay crisp.
    this.bloom = new UnrealBloomPass(new THREE.Vector2(256, 256), 0.42, 0.45, 0.32);
    this.composer.addPass(this.bloom);
    this.composer.addPass(new OutputPass());
    if (still) { this.camPos.set(1.8, 2.6, 18); this.camLook.set(1.4, 0.2, 0); }

    this.build();
    this.resize();
    document.fonts?.ready.then(() => { this.term.dirty = true; this.phoneDirty = true; this.invalidate(); });

    this.resizeObserver = new ResizeObserver(() => { this.resize(); this.invalidate(); });
    this.resizeObserver.observe(canvas);
    this.io = new IntersectionObserver(([e]) => { this.visible = e.isIntersecting; this.resume(); });
    this.io.observe(canvas);
    window.addEventListener("pointermove", this.onPointer, { passive: true });
    document.addEventListener("visibilitychange", this.onVisibility);
    this.invalidate();
  }

  // ---------- public API ----------

  setStage(stage: Stage) {
    this.stage = stage;
    if (this.still) {
      this.tunnel = stage === "idle" ? 0 : 1;
      this.route = stage === "online" ? 1 : 0;
      this.online = stage === "online" ? 1 : 0;
    }
    this.invalidate();
  }

  setTerminal(lines: TermLine[], input: string) {
    this.term.lines = lines;
    this.term.input = input;
    this.term.dirty = true;
    this.invalidate();
  }

  setPhone(view: PhoneView) {
    if (view.loading && !this.phoneView?.loading) this.loadStart = this.time;
    this.phoneView = view;
    this.phoneDirty = true;
    this.invalidate();
  }

  /** A request from the visitor through the gateway to localhost. Resolves when it arrives. */
  request() { return this.fly("req"); }
  /** The response from localhost back through the gateway to the visitor. */
  response() { return this.fly("res"); }

  /** Where the world sits in the canvas: the vertical centre and the height it should fill, as fractions. */
  setFocus(y: number, band: number) {
    if (Math.abs(y - this.focusY) < 0.002 && Math.abs(band - this.band) < 0.002) return;
    this.focusY = y; this.band = band;
    this.resize();
    this.invalidate();
  }

  bindLabel(anchor: Anchor, el: HTMLElement | null) {
    if (el) this.labels.set(anchor, el); else this.labels.delete(anchor);
    this.invalidate();
  }

  dispose() {
    cancelAnimationFrame(this.raf);
    this.raf = 0;
    this.resizeObserver.disconnect();
    this.io.disconnect();
    window.removeEventListener("pointermove", this.onPointer);
    document.removeEventListener("visibilitychange", this.onVisibility);
    for (const f of this.flights) f.done();
    this.flights = [];
    this.scene.traverse((o) => {
      const m = o as THREE.Mesh;
      m.geometry?.dispose();
      const mat = m.material as THREE.Material | THREE.Material[] | undefined;
      (Array.isArray(mat) ? mat : mat ? [mat] : []).forEach((x) => x.dispose());
    });
    this.glow.dispose();
    this.termTex.tex.dispose();
    this.phoneTex.tex.dispose();
    this.bloom.dispose();
    this.composer.dispose();
    this.renderer.dispose();
  }

  // ---------- world ----------

  private sprite(color: THREE.Color, scale: number, opacity = 1) {
    const s = new THREE.Sprite(new THREE.SpriteMaterial({ map: this.glow, color, transparent: true, opacity, blending: THREE.AdditiveBlending, depthWrite: false }));
    s.scale.setScalar(scale);
    return s;
  }

  private additive(color: THREE.Color, opacity: number) {
    return new THREE.MeshBasicMaterial({ color, transparent: true, opacity, blending: THREE.AdditiveBlending, depthWrite: false });
  }

  private build() {
    const rand = rng(11);
    const add = <T extends THREE.Object3D>(o: T) => { this.scene.add(o); return o; };
    const edgeLines = (geo: THREE.BufferGeometry, color: THREE.Color, opacity: number) => new THREE.LineSegments(new THREE.EdgesGeometry(geo), new THREE.LineBasicMaterial({ color, transparent: true, opacity }));

    // Distant dust for depth.
    {
      const n = 1000, pos = new Float32Array(n * 3);
      for (let i = 0; i < n; i++) pos.set([(rand() - 0.5) * 120, (rand() - 0.5) * 60, -20 - rand() * 60], i * 3);
      const g = new THREE.BufferGeometry();
      g.setAttribute("position", new THREE.BufferAttribute(pos, 3));
      add(new THREE.Points(g, new THREE.PointsMaterial({ color: C.violet, size: 0.16, map: this.glow, transparent: true, opacity: 0.35, depthWrite: false, blending: THREE.AdditiveBlending, fog: false })));
    }

    // A floor grid fading into the fog.
    {
      const grid = new THREE.GridHelper(80, 64, C.violet, C.violet);
      const m = grid.material as THREE.LineBasicMaterial;
      m.transparent = true; m.opacity = 0.06; m.depthWrite = false;
      grid.position.y = -3.2;
      add(grid);
    }

    // The internet: a globe of nodes linked to their neighbours, turning slowly.
    {
      this.globe = new THREE.Group();
      this.globe.position.copy(GLOBE);
      this.globe.rotation.z = 0.32;
      const n = 260;
      for (let i = 0; i < n; i++) {
        const y = 1 - (i / (n - 1)) * 2, r = Math.sqrt(1 - y * y), th = i * Math.PI * (3 - Math.sqrt(5));
        const jitter = 1 + (rand() - 0.5) * 0.06;
        this.nodes.push(new THREE.Vector3(Math.cos(th) * r * R * jitter, y * R * jitter, Math.sin(th) * r * R * jitter));
      }
      const pos = new Float32Array(n * 3), col = new Float32Array(n * 3);
      this.nodes.forEach((p, i) => {
        pos.set([p.x, p.y, p.z], i * 3);
        const c = rand() < 0.12 ? C.amber : rand() < 0.45 ? C.sand : C.violet;
        col.set([c.r, c.g, c.b], i * 3);
      });
      const g = new THREE.BufferGeometry();
      g.setAttribute("position", new THREE.BufferAttribute(pos, 3));
      g.setAttribute("color", new THREE.BufferAttribute(col, 3));
      this.globePoints = new THREE.Points(g, new THREE.PointsMaterial({ size: 0.22, map: this.glow, vertexColors: true, transparent: true, opacity: 0.85, depthWrite: false, blending: THREE.AdditiveBlending }));
      this.globe.add(this.globePoints);

      const seen = new Set<string>();
      this.nodes.forEach((p, i) => {
        const near = this.nodes.map((q, j) => [j, p.distanceTo(q)] as const).filter(([j]) => j !== i).sort((a, b) => a[1] - b[1]).slice(0, 3);
        for (const [j] of near) {
          const key = i < j ? `${i}-${j}` : `${j}-${i}`;
          if (!seen.has(key)) { seen.add(key); this.edges.push([i, j]); }
        }
      });
      const ep = new Float32Array(this.edges.length * 6);
      this.edges.forEach(([a, b], k) => { const A = this.nodes[a], B = this.nodes[b]; ep.set([A.x, A.y, A.z, B.x, B.y, B.z], k * 6); });
      const eg = new THREE.BufferGeometry();
      eg.setAttribute("position", new THREE.BufferAttribute(ep, 3));
      this.globeEdges = new THREE.LineSegments(eg, new THREE.LineBasicMaterial({ color: C.violet, transparent: true, opacity: 0.26, blending: THREE.AdditiveBlending, depthWrite: false }));
      this.globe.add(this.globeEdges);

      const lineMat = new THREE.LineBasicMaterial({ color: C.violet, transparent: true, opacity: 0.08, depthWrite: false });
      for (let k = 1; k < 6; k++) {
        const lat = -Math.PI / 2 + (k * Math.PI) / 6, r = Math.cos(lat) * R * 1.01, y = Math.sin(lat) * R * 1.01;
        const pts = Array.from({ length: 97 }, (_, i) => new THREE.Vector3(Math.cos((i / 96) * Math.PI * 2) * r, y, Math.sin((i / 96) * Math.PI * 2) * r));
        this.globe.add(new THREE.Line(new THREE.BufferGeometry().setFromPoints(pts), lineMat));
      }
      for (let k = 0; k < 6; k++) {
        const a = (k * Math.PI) / 6;
        const pts = Array.from({ length: 97 }, (_, i) => { const t = (i / 96) * Math.PI * 2; return new THREE.Vector3(Math.cos(t) * Math.cos(a) * R * 1.01, Math.sin(t) * R * 1.01, Math.cos(t) * Math.sin(a) * R * 1.01); });
        this.globe.add(new THREE.Line(new THREE.BufferGeometry().setFromPoints(pts), lineMat));
      }
      for (let k = 0; k < 10; k++) {
        const s = this.sprite(k % 3 ? C.sand : C.amber, 0.34, 0);
        this.globe.add(s);
        this.pulses.push({ a: 0, b: 0, t: 1, speed: 0, sprite: s });
      }
      add(this.globe);
      this.atmosphere = add(this.sprite(C.violet, R * 3.2, 0.07));
      this.atmosphere.position.copy(GLOBE);
    }

    // The laptop: its screen is the demo terminal.
    {
      const lap = new THREE.Group();
      lap.position.copy(L);
      lap.rotation.y = 0.3;
      lap.scale.setScalar(LAPTOP_SCALE);
      const baseGeo = new THREE.BoxGeometry(2.4, 0.08, 1.6);
      lap.add(new THREE.Mesh(baseGeo, new THREE.MeshBasicMaterial({ color: "#1d1524" })), edgeLines(baseGeo, C.sand, 0.5));
      const keys: number[] = [];
      for (let r = 0; r < 5; r++) for (let c = 0; c < 14; c++) keys.push(-1.04 + c * 0.16, 0.05, -0.5 + r * 0.14);
      const kg = new THREE.BufferGeometry();
      kg.setAttribute("position", new THREE.Float32BufferAttribute(keys, 3));
      lap.add(new THREE.Points(kg, new THREE.PointsMaterial({ color: C.violet, size: 0.05, transparent: true, opacity: 0.6 })));
      const pad = new THREE.Mesh(new THREE.PlaneGeometry(0.6, 0.32), new THREE.MeshBasicMaterial({ color: "#2a1f31" }));
      pad.rotation.x = -Math.PI / 2; pad.position.set(0, 0.045, 0.52);
      lap.add(pad);

      this.termTex = canvasTexture(1024, 628);
      const hinge = new THREE.Group();
      hinge.position.set(0, 0.04, -0.8);
      hinge.rotation.x = -0.12;
      const lidGeo = new THREE.BoxGeometry(2.4, 1.5, 0.05);
      const lid = new THREE.Mesh(lidGeo, new THREE.MeshBasicMaterial({ color: "#1d1524" }));
      lid.position.y = 0.75;
      const display = new THREE.Mesh(new THREE.PlaneGeometry(2.26, 1.386), new THREE.MeshBasicMaterial({ map: this.termTex.tex, toneMapped: false }));
      display.position.set(0, 0.75, 0.03);
      const frame = edgeLines(lidGeo, C.sand, 0.5);
      frame.position.y = 0.75;
      hinge.add(lid, display, frame);
      lap.add(hinge);
      this.laptopGlow = this.sprite(C.apricot, 3.2, 0.08);
      this.laptopGlow.position.set(0, 0.8, -1.0);
      lap.add(this.laptopGlow);
      this.laptop = lap;
      add(lap);
    }

    // The visitor's phone: its screen is the visitor's browser.
    {
      const ph = new THREE.Group();
      ph.position.copy(V);
      ph.rotation.set(0, -0.32, 0.03);
      ph.scale.setScalar(PHONE_SCALE);
      const bodyGeo = new THREE.BoxGeometry(0.62, 1.22, 0.05);
      ph.add(new THREE.Mesh(bodyGeo, new THREE.MeshBasicMaterial({ color: "#1d1524" })), edgeLines(bodyGeo, C.sand, 0.6));
      this.phoneTex = canvasTexture(400, 784);
      const screen = new THREE.Mesh(new THREE.PlaneGeometry(0.56, 1.1), new THREE.MeshBasicMaterial({ map: this.phoneTex.tex, toneMapped: false }));
      screen.position.z = 0.03;
      ph.add(screen);
      this.phoneGlow = this.sprite(C.amber, 1.6, 0);
      this.phoneGlow.position.z = -0.2;
      ph.add(this.phoneGlow);
      this.phone = ph;
      add(ph);
    }

    // The tunnel: from the back of the laptop to the gateway, drawn as the CLI dials out.
    const lapTop = L.clone().add(new THREE.Vector3(0.75 * LAPTOP_SCALE, 1.45 * LAPTOP_SCALE, -0.5 * LAPTOP_SCALE));
    this.tunnelCurve = new THREE.CatmullRomCurve3([lapTop, new THREE.Vector3(-2.6, 3.2, -0.4), new THREE.Vector3(-1.2, 1.8, 0.2), G.clone()]);
    this.tunnelTube = add(new THREE.Mesh(new THREE.TubeGeometry(this.tunnelCurve, 180, 0.04, 8), this.additive(C.apricot, 0.85)));
    this.tunnelHalo = add(new THREE.Mesh(new THREE.TubeGeometry(this.tunnelCurve, 180, 0.15, 10), this.additive(C.apricot, 0.06)));
    {
      const g = new THREE.BufferGeometry().setFromPoints(this.tunnelCurve.getPoints(120));
      this.ghost = add(new THREE.Line(g, new THREE.LineDashedMaterial({ color: C.violet, dashSize: 0.12, gapSize: 0.16, transparent: true, opacity: 0.6 })));
      this.ghost.computeLineDistances();
    }
    {
      const m = 46;
      this.flowU = Array.from({ length: m }, () => rand());
      const g = new THREE.BufferGeometry();
      g.setAttribute("position", new THREE.BufferAttribute(new Float32Array(m * 3), 3));
      this.flow = add(new THREE.Points(g, new THREE.PointsMaterial({ color: C.amber, size: 0.18, map: this.glow, transparent: true, opacity: 0, depthWrite: false, blending: THREE.AdditiveBlending })));
    }

    // The public route: gateway to the top of the phone.
    const phoneTop = V.clone().add(new THREE.Vector3(-0.1, 0.64 * PHONE_SCALE, 0));
    this.publicCurve = new THREE.CatmullRomCurve3([G.clone(), new THREE.Vector3(1.4, 2.6, 0.8), new THREE.Vector3(3.2, 3.2, 1.3), phoneTop]);
    this.routeTube = add(new THREE.Mesh(new THREE.TubeGeometry(this.publicCurve, 120, 0.035, 8), this.additive(C.amber, 0.8)));

    // The gateway: a crystal inside three instrument rings, with a pillar of light.
    {
      const gw = new THREE.Group();
      gw.position.copy(G);
      [1.7, 1.28, 0.9].forEach((r, i) => {
        const ring = new THREE.Mesh(new THREE.TorusGeometry(r, i === 0 ? 0.014 : 0.02, 8, 180), this.additive(C.violet, 0.75));
        ring.rotation.set(Math.PI / 2 + (i - 1) * 0.42, i * 0.7, 0);
        this.rings.push(ring);
        gw.add(ring);
      });
      const n = 120, pos = new Float32Array(n * 3);
      for (let i = 0; i < n; i++) { const a = (i / n) * Math.PI * 2; pos.set([Math.cos(a) * 2.25, 0, Math.sin(a) * 2.25], i * 3); }
      const tg = new THREE.BufferGeometry();
      tg.setAttribute("position", new THREE.BufferAttribute(pos, 3));
      this.ticks = new THREE.Points(tg, new THREE.PointsMaterial({ color: C.sand, size: 0.05, transparent: true, opacity: 0.5, depthWrite: false }));
      this.ticks.rotation.x = 0.26;
      gw.add(this.ticks);
      this.crystal = new THREE.Group();
      this.crystal.add(new THREE.Mesh(new THREE.OctahedronGeometry(0.5, 0), new THREE.MeshBasicMaterial({ color: C.sand, wireframe: true, transparent: true, opacity: 0.85 })));
      this.crystal.add(new THREE.Mesh(new THREE.OctahedronGeometry(0.24, 0), this.additive(C.amber, 0.5)));
      this.crystal.scale.y = 1.5;
      gw.add(this.crystal);
      this.coreGlow = this.sprite(C.violet, 2.4, 0.25);
      gw.add(this.coreGlow);
      this.pillar = this.sprite(C.amber, 1, 0);
      this.pillar.scale.set(0.22, 8, 1);
      gw.add(this.pillar);
      const base = new THREE.Mesh(new THREE.RingGeometry(2.5, 2.53, 96), new THREE.MeshBasicMaterial({ color: C.violet, transparent: true, opacity: 0.28, side: THREE.DoubleSide }));
      base.rotation.x = Math.PI / 2;
      base.position.y = -1.6;
      gw.add(base);
      add(gw);
    }

    // The packet: a hot core, a halo, ghost sprites and a fading line trail.
    {
      this.packet = new THREE.Group();
      this.packetHalo = this.sprite(C.sand, 1.1, 0.6);
      this.packet.add(this.packetHalo, this.sprite(C.white, 0.36, 0.95));
      this.packet.visible = false;
      add(this.packet);
      for (let i = 0; i < 10; i++) this.ghosts.push(add(this.sprite(C.sand, 0.55 - i * 0.04, 0)));
      const n = 32;
      const g = new THREE.BufferGeometry();
      g.setAttribute("position", new THREE.BufferAttribute(new Float32Array(n * 3), 3));
      g.setAttribute("color", new THREE.BufferAttribute(new Float32Array(n * 3), 3));
      this.trail = add(new THREE.Line(g, new THREE.LineBasicMaterial({ vertexColors: true, transparent: true, blending: THREE.AdditiveBlending, depthWrite: false })));
      this.trail.visible = false;
    }
  }

  // ---------- behaviour ----------

  private fly(kind: "req" | "res") {
    return new Promise<void>((resolve) => {
      if (this.still) {
        this.arrive(kind);
        this.flash = 1;
        this.invalidate();
        resolve();
        return;
      }
      this.flights.push({ kind, s: 0, duration: 1.8, passedGateway: false, done: resolve, history: [] });
      this.resume();
    });
  }

  private arrive(kind: "req" | "res") {
    this.wave(kind === "req" ? this.tunnelCurve.getPoint(0) : this.publicCurve.getPoint(1), kind);
    if (kind === "req") this.machineFlash = 1; else this.visitorFlash = 1;
  }

  private routePoint(kind: "req" | "res", s: number, out: THREE.Vector3) {
    const leg = s < 0.5 ? 0 : 1;
    const f = easeInOut(leg === 0 ? s * 2 : (s - 0.5) * 2);
    if (kind === "req") return leg === 0 ? this.publicCurve.getPoint(1 - f, out) : this.tunnelCurve.getPoint(1 - f, out);
    return leg === 0 ? this.tunnelCurve.getPoint(f, out) : this.publicCurve.getPoint(f, out);
  }

  private wave(at: THREE.Vector3, kind: "req" | "res") {
    const mesh = new THREE.Mesh(new THREE.RingGeometry(0.5, 0.54, 64), new THREE.MeshBasicMaterial({ color: kind === "req" ? C.sand : C.amber, transparent: true, opacity: 0.8, blending: THREE.AdditiveBlending, depthWrite: false, side: THREE.DoubleSide }));
    mesh.position.copy(at);
    this.scene.add(mesh);
    this.waves.push({ mesh, t: 0 });
  }

  private resize() {
    const w = this.canvas.clientWidth || 1, h = this.canvas.clientHeight || 1;
    this.renderer.setSize(w, h, false);
    this.composer.setPixelRatio(this.renderer.getPixelRatio());
    this.composer.setSize(w, h);
    this.camera.aspect = w / h;
    // Keep laptop, gateway and phone in frame at any aspect ratio.
    const half = Math.tan(THREE.MathUtils.degToRad(this.camera.fov / 2));
    this.fit = Math.max(8, (this.camera.aspect < 1.6 ? 12.8 : 9.2) / (half * this.camera.aspect), 2.9 / (half * this.band));
    this.camera.setViewOffset(w, h, 0, (0.5 - this.focusY) * h, w, h);
    this.camera.updateProjectionMatrix();
  }

  private invalidate() { if (!this.raf) this.raf = requestAnimationFrame((t) => this.frame(t)); }

  private resume() {
    if (!this.still && this.visible && !document.hidden) { this.last = 0; this.invalidate(); }
  }

  private frame(now: number) {
    this.raf = 0;
    const dt = this.still ? 0 : Math.min(0.1, this.last ? (now - this.last) / 1000 : 0.016);
    this.last = now;
    this.time += dt;
    const t = this.time;
    const st = this.stage;

    if (!this.still) {
      this.tunnel = st !== "idle" ? Math.min(1, this.tunnel + dt / 1.5) : Math.max(0, this.tunnel - dt / 0.5);
      this.route = st === "online" && this.tunnel >= 1 ? Math.min(1, this.route + dt / 0.9) : Math.max(0, this.route - dt / 0.4);
      this.online = approach(this.online, st === "online" ? 1 : 0, 2.2, dt);
    }

    // Screens: redraw only when something on them changed (or the caret blinks).
    const caret = this.still || Math.floor(t * 1.8) % 2 === 0;
    if (this.term.dirty || caret !== this.term.caret) {
      this.term.caret = caret; this.term.dirty = false;
      drawTerminal(this.termTex.ctx, this.term.lines, this.term.input, caret);
      this.termTex.tex.needsUpdate = true;
    }
    if (this.phoneDirty || this.phoneView?.loading) {
      this.phoneDirty = false;
      drawPhone(this.phoneTex.ctx, this.phoneView, t - this.loadStart);
      this.phoneTex.tex.needsUpdate = true;
    }

    const ease = easeInOut(this.tunnel);
    const tIdx = this.tunnelTube.geometry.index!.count;
    this.tunnelTube.geometry.setDrawRange(0, Math.floor((tIdx * ease) / 48) * 48);
    this.tunnelHalo.geometry.setDrawRange(0, Math.floor((this.tunnelHalo.geometry.index!.count * ease) / 60) * 60);
    (this.ghost.material as THREE.LineDashedMaterial).opacity = 0.6 * (1 - ease);
    const rIdx = this.routeTube.geometry.index!.count;
    this.routeTube.geometry.setDrawRange(0, Math.floor((rIdx * easeInOut(this.route)) / 48) * 48);

    const fp = this.flow.geometry.getAttribute("position") as THREE.BufferAttribute;
    const v = new THREE.Vector3();
    this.flowU.forEach((u, i) => {
      const nu = (u + dt * (i % 2 ? -0.16 : 0.22) + 1) % 1;
      this.flowU[i] = nu;
      this.tunnelCurve.getPoint(Math.min(nu, ease), v);
      fp.setXYZ(i, v.x, v.y, v.z);
    });
    fp.needsUpdate = true;
    (this.flow.material as THREE.PointsMaterial).opacity = (0.7 * Math.max(0, ease - 0.6)) / 0.4;

    // Gateway.
    this.flash = Math.max(0, this.flash - dt * 1.8);
    const gwColor = C.violet.clone().lerp(C.amber, Math.max(this.online, ease * 0.5));
    this.rings.forEach((r, i) => {
      (r.material as THREE.MeshBasicMaterial).color.copy(gwColor);
      r.rotation.z += dt * (0.12 + i * 0.09) * (i % 2 ? -1 : 1) * (1 + this.online * 1.2 + this.flash * 4);
    });
    this.ticks.rotation.y -= dt * 0.05;
    this.crystal.rotation.y += dt * (0.5 + this.flash * 4);
    this.crystal.position.y = this.still ? 0 : Math.sin(t * 1.3) * 0.08;
    (this.coreGlow.material as THREE.SpriteMaterial).color.copy(gwColor);
    (this.coreGlow.material as THREE.SpriteMaterial).opacity = 0.22 + this.online * 0.18 + this.flash * 0.45;
    this.coreGlow.scale.setScalar(2.4 + this.flash * 2.4 + this.online * 0.4);
    (this.pillar.material as THREE.SpriteMaterial).opacity = this.online * 0.22 + this.flash * 0.3;

    // Laptop and phone float a little.
    this.machineFlash = Math.max(0, this.machineFlash - dt * 1.6);
    this.laptop.rotation.y = this.still ? 0.3 : 0.3 + Math.sin(t * 0.3) * 0.05;
    this.laptop.position.y = L.y + (this.still ? 0 : Math.sin(t * 0.9) * 0.05);
    (this.laptopGlow.material as THREE.SpriteMaterial).opacity = 0.06 + ease * 0.08 + this.machineFlash * 0.35;
    this.visitorFlash = Math.max(0, this.visitorFlash - dt * 1.2);
    this.phone.position.y = V.y + (this.still ? 0 : Math.sin(t * 1.1 + 1) * 0.06);
    this.phone.rotation.y = this.still ? -0.32 : -0.32 + Math.sin(t * 0.4) * 0.05;
    (this.phoneGlow.material as THREE.SpriteMaterial).opacity = this.route * 0.12 + this.visitorFlash * 0.4;

    // Globe.
    this.globe.rotation.y += dt * 0.06;
    (this.globeEdges.material as THREE.LineBasicMaterial).color.copy(C.violet.clone().lerp(C.apricot, this.online * 0.5));
    (this.globePoints.material as THREE.PointsMaterial).color.copy(C.white.clone().lerp(C.amber, this.online * 0.3));
    for (const p of this.pulses) {
      if (p.t >= 1) {
        if (this.still || Math.random() > dt * (1.2 + this.online * 1.6)) { (p.sprite.material as THREE.SpriteMaterial).opacity = 0; continue; }
        const [a, b] = this.edges[Math.floor(Math.random() * this.edges.length)];
        Object.assign(p, Math.random() < 0.5 ? { a, b } : { a: b, b: a }, { t: 0, speed: 0.6 + Math.random() * 0.8 });
      }
      p.t = Math.min(1, p.t + dt * p.speed);
      p.sprite.position.lerpVectors(this.nodes[p.a], this.nodes[p.b], p.t);
      (p.sprite.material as THREE.SpriteMaterial).opacity = Math.sin(p.t * Math.PI) * 0.75;
    }

    // Packets.
    const flight = this.flights[0];
    this.packet.visible = this.trail.visible = !!flight;
    if (flight) {
      flight.s = Math.min(1, flight.s + dt / flight.duration);
      const pos = this.routePoint(flight.kind, flight.s, new THREE.Vector3());
      this.packet.position.copy(pos);
      const color = flight.kind === "req" ? C.sand : C.amber;
      (this.packetHalo.material as THREE.SpriteMaterial).color.copy(color);
      flight.history.unshift(pos.clone());
      if (flight.history.length > 32) flight.history.pop();
      const tp = this.trail.geometry.getAttribute("position") as THREE.BufferAttribute;
      const tc = this.trail.geometry.getAttribute("color") as THREE.BufferAttribute;
      for (let i = 0; i < 32; i++) {
        const h = flight.history[Math.min(i, flight.history.length - 1)];
        tp.setXYZ(i, h.x, h.y, h.z);
        const k = Math.pow(1 - i / 32, 1.6);
        tc.setXYZ(i, color.r * k, color.g * k, color.b * k);
      }
      tp.needsUpdate = tc.needsUpdate = true;
      this.ghosts.forEach((g, i) => {
        g.position.copy(flight.history[Math.min((i + 1) * 3, flight.history.length - 1)]);
        (g.material as THREE.SpriteMaterial).color.copy(color);
        (g.material as THREE.SpriteMaterial).opacity = 0.35 * (1 - i / this.ghosts.length);
      });
      if (!flight.passedGateway && flight.s >= 0.5) { flight.passedGateway = true; this.flash = 1; this.wave(G, flight.kind); }
      if (flight.s >= 1) {
        this.flights.shift();
        this.arrive(flight.kind);
        this.ghosts.forEach((g) => { (g.material as THREE.SpriteMaterial).opacity = 0; });
        flight.done();
      }
    }

    for (let i = this.waves.length - 1; i >= 0; i--) {
      const w = this.waves[i];
      w.t += dt / 0.9;
      w.mesh.lookAt(this.camera.position);
      w.mesh.scale.setScalar(0.3 + easeInOut(Math.min(1, w.t)) * 2.4);
      (w.mesh.material as THREE.MeshBasicMaterial).opacity = Math.max(0, 0.8 * (1 - w.t));
      if (w.t >= 1 || this.still) {
        this.scene.remove(w.mesh);
        w.mesh.geometry.dispose();
        (w.mesh.material as THREE.Material).dispose();
        this.waves.splice(i, 1);
      }
    }

    // Camera: each stage frames its part of the story; a packet in flight pulls the eye along.
    const d = this.fit;
    const target = st === "connecting"
      ? { pos: new THREE.Vector3(-2.8, 1.8, d * 0.78), look: new THREE.Vector3(-2.6, 0.6, 0) }
      : st === "online"
        ? { pos: new THREE.Vector3(1.6, 2.2, d), look: new THREE.Vector3(1.3, 0.4, 0) }
        : { pos: new THREE.Vector3(1.4, 2.8, d * 1.05), look: new THREE.Vector3(1, 0.3, 0) };
    if (flight) {
      const lean = (this.packet.position.x - target.look.x) * 0.16;
      target.look.x += lean; target.pos.x += lean; target.pos.z -= d * 0.04;
    }
    if (!this.still) {
      target.pos.x += this.pointer.x * 1.1 + Math.sin(t * 0.13) * 0.5;
      target.pos.y += -this.pointer.y * 0.7 + Math.sin(t * 0.17) * 0.25;
    }
    const rate = this.still ? 1000 : 1.2;
    const k = dt || 1;
    this.camPos.set(approach(this.camPos.x, target.pos.x, rate, k), approach(this.camPos.y, target.pos.y, rate, k), approach(this.camPos.z, target.pos.z, rate, k));
    this.camLook.set(approach(this.camLook.x, target.look.x, rate, k), approach(this.camLook.y, target.look.y, rate, k), approach(this.camLook.z, target.look.z, rate, k));
    this.camera.position.copy(this.camPos);
    this.camera.lookAt(this.camLook);

    this.composer.render(dt);
    this.placeLabels();

    if (!this.still && this.visible && !document.hidden) this.invalidate();
  }

  private placeLabels() {
    const w = this.canvas.clientWidth, h = this.canvas.clientHeight;
    const v = new THREE.Vector3();
    const at: Record<Anchor, THREE.Vector3> = {
      local: L.clone().add(new THREE.Vector3(0, -0.15, 0.85 * LAPTOP_SCALE)),
      gateway: G.clone().add(new THREE.Vector3(0, -1.7, 0)),
      visitor: V.clone().add(new THREE.Vector3(0, -0.66 * PHONE_SCALE, 0)),
    };
    for (const [anchor, el] of this.labels) {
      v.copy(at[anchor]).project(this.camera);
      const x = (v.x * 0.5 + 0.5) * w, y = (-v.y * 0.5 + 0.5) * h;
      el.style.transform = `translate3d(${x.toFixed(1)}px, ${y.toFixed(1)}px, 0)`;
      el.style.opacity = v.z > 1 ? "0" : "1";
    }
  }
}
