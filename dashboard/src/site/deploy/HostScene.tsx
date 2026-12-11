import type { ReactNode } from "react";
import * as s from "./deployScript";
import type { DeployStage } from "./deployScript";

// What AWID is doing, drawn: your machine -> your space in the AWID registry -> your container -> its HTTPS address.
// Driven entirely by the demo's state, so it shows what the terminal just did: the image built and travelling, the
// container starting, passing its health check and running, visitors' requests reaching it, and your machine free to
// be switched off once the app runs on AWID. Each station names the command that drives it. A simulation: nothing moves
// anywhere but on this page.

export type PushPhase = "idle" | "building" | "pushing" | "deploying";
type Props = { stage: DeployStage; signedIn: boolean; phase: PushPhase; pushes: number; digest: string | null };

const host = s.demoUrl.replace("https://", "");

export function HostScene({ stage, signedIn, phase, pushes, digest }: Props) {
  const deployed = stage !== "empty" && stage !== "initialized";
  const busy = stage === "starting" || stage === "updating";
  const pushing = phase !== "idle";
  // During an update the current version keeps answering until the new one passes its health check.
  const live = stage === "running" || (stage === "updating" && pushes > 1);
  const update = pushes > 1 || (pushing && pushes > 0 && stage !== "starting");
  const machineFree = deployed && !pushing;

  const project = stage === "empty" ? "a Node.js app, no awid.toml yet" : machineFree ? "can be off now: the app runs on AWID" : "Dockerfile and awid.toml";
  const registry = !signedIn ? "sign in first: awid login"
    : phase === "building" ? "building the image…"
    : phase === "pushing" ? "receiving the image…"
    : digest ? `image sha256:${digest.slice(0, 8)}…` : "your space, empty";
  const container = !deployed ? (phase === "deploying" ? "being created…" : "not created yet")
    : stage === "starting" ? "starting: waiting for GET /health"
    : stage === "updating" ? (pushes > 1 ? `version ${pushes} starting; version ${pushes - 1} still answering` : "restarting: waiting for GET /health")
    : stage === "running" ? `version ${pushes} · running · 256 MB, 0.25 CPU`
    : stage === "stopping" ? "stopping…" : "stopped: kept, using no resources";
  const endpoint = live ? "answering visitors" : stage === "stopped" || stage === "stopping" ? "not answering while stopped" : deployed ? "answers once healthy" : "no address yet";

  const caption = stage === "stopped" ? "Stopped: kept, with its address and settings, and using no resources."
    : phase === "building" ? "Building the image on your machine."
    : phase === "pushing" ? "Pushing the image to your space in the AWID registry."
    : pushing || busy ? (update ? `Updating to version ${pushes || 2}: the same deployment, at the same address.` : "Creating the deployment from the pushed image.")
    : stage === "running" ? (pushes > 1 ? `Running version ${pushes}. Push again to update it in place.` : "Running. Push again after a change to update it in place.")
    : !signedIn ? "Start by signing in." : stage === "empty" ? "Describe the project with awid deploy init." : "Ready to push.";

  const station = (id: string, state: string, name: string, detail: string, command: string, art: ReactNode, words: string) => (
    <li className={`hs-node hs-${id} is-${state}`}>
      <span className="hs-art" aria-hidden="true">{art}</span>
      <span className="hs-name">{name}<span className="visually-hidden">: {words}</span></span>
      <span className="hs-detail">{detail}</span>
      <code className="hs-cmd">{command}</code>
    </li>
  );

  return (
    <div className={`hs is-${stage} phase-${phase}${live ? " is-live" : ""}${deployed ? " is-deployed" : ""}${machineFree ? " is-free" : ""}`}
      role="group" aria-label="What AWID is doing">
      <div className="hs-track" aria-hidden="true">
        <span className={`hs-line hs-line-1${pushes > 0 || phase === "pushing" ? " is-lit" : ""}`} />
        <span className={`hs-line hs-line-2${deployed || phase === "deploying" ? " is-lit" : ""}`} />
        <span className={`hs-line hs-line-3${live ? " is-lit" : ""}`} />
        {pushing && <span key={phase} className={`hs-image is-${phase}`} />}
        {live && !pushing && <><span className="hs-req" /><span className="hs-req hs-req-2" /><span className="hs-req hs-req-3" /></>}
      </div>
      <ol className="hs-nodes">
        {station("project", stage === "empty" ? "todo" : machineFree ? "rest" : "done", "Your machine", project, "awid deploy init", <Laptop />,
          stage === "empty" ? "no project description yet" : machineFree ? "the app no longer needs it" : "project described")}
        {station("registry", !signedIn ? "locked" : pushing && phase !== "deploying" ? "active" : digest ? "done" : "todo", "AWID registry", registry, "awid deploy push", <Layers />,
          !signedIn ? "locked until you sign in" : digest ? "holds your image" : pushing ? "in progress" : "empty")}
        {station("container", !deployed ? (phase === "deploying" ? "active" : "todo") : stage === "running" ? "done" : busy || stage === "stopping" ? "active" : "rest", "Your container", container, "awid deploy status", <Cube />,
          stage === "running" ? "running" : stage === "stopped" ? "stopped" : deployed ? "starting" : "not created")}
        {station("endpoint", live ? "done" : deployed ? "rest" : "todo", "Live on HTTPS", endpoint, host, <Globe />,
          live ? "answering" : "not answering")}
      </ol>
      <p className="hs-caption">{caption}</p>
    </div>
  );
}

function Laptop() {
  return (
    <svg viewBox="0 0 96 72">
      <rect x="18" y="10" width="60" height="40" rx="4" className="hs-stroke hs-fill" />
      <path d="M26 20 H50 M26 27 H62 M26 34 H44" className="hs-code" />
      <path d="M10 54 H86 L80 62 H16 Z" className="hs-stroke hs-fill" />
      <g className="hs-files">
        <rect x="56" y="16" width="16" height="20" rx="2" className="hs-file" />
        <path d="M59 22 H69 M59 26 H69 M59 30 H65" className="hs-file-lines" />
      </g>
    </svg>
  );
}

function Layers() {
  return (
    <svg viewBox="0 0 96 72">
      <path d="M48 42 L80 52 L48 62 L16 52 Z" className="hs-stroke hs-fill hs-layer" />
      <path d="M48 30 L80 40 L48 50 L16 40 Z" className="hs-stroke hs-fill hs-layer" />
      <path d="M48 18 L80 28 L48 38 L16 28 Z" className="hs-stroke hs-fill hs-layer hs-layer-top" />
      <rect x="40" y="2" width="16" height="12" rx="2" className="hs-lock" />
    </svg>
  );
}

function Cube() {
  return (
    <svg viewBox="0 0 96 72">
      <ellipse cx="48" cy="62" rx="34" ry="7" className="hs-pad" />
      <circle cx="48" cy="34" r="30" className="hs-pulse" />
      <path d="M48 8 L72 20 L72 46 L48 58 L24 46 L24 20 Z" className="hs-stroke hs-fill hs-cube" />
      <path d="M24 20 L48 32 L72 20 M48 32 V58" className="hs-stroke hs-cube-lines" />
    </svg>
  );
}

function Globe() {
  return (
    <svg viewBox="0 0 96 72">
      <circle cx="48" cy="34" r="26" className="hs-stroke hs-globe" />
      <ellipse cx="48" cy="34" rx="11" ry="26" className="hs-stroke hs-globe" />
      <path d="M22 34 H74 M26 21 H70 M26 47 H70" className="hs-stroke hs-globe" />
      <rect x="30" y="54" width="36" height="14" rx="7" className="hs-badge" />
      <path d="M44 61 h8 M45 61 v-2.5 a3 3 0 0 1 6 0 V61" className="hs-badge-lock" />
    </svg>
  );
}
