import { useEffect, useState, type KeyboardEvent } from "react";
import { Link } from "react-router-dom";
import { Icon } from "../components/Icon";
import { DeployDemo } from "./deploy/DeployDemo";
import { Experience } from "./experience/Experience";

// The demo section: AWID Tunnel and AWID Deploy behind two tabs. Both demos stay mounted, so switching tabs keeps what the
// visitor did in each. The tab buttons carry the ids #tunnel and #deploy: those links scroll to the demo and open that tab.
// Both demos are simulations, and the bar above them says so.

type DemoId = "tunnel" | "deploy";

const demos: Record<DemoId, { label: string; hint: string; command: string; summary: string; notice: string; docs: { to: string; label: string } }> = {
  tunnel: {
    label: "AWID Tunnel",
    hint: "Share the app on your machine",
    command: "awid http 3000",
    summary: "The app on your machine, at a public HTTPS address. No ports opened.",
    notice: "Simulated in your browser: nothing is connected",
    docs: { to: "/docs/tunnels", label: "Tunnel docs" },
  },
  deploy: {
    label: "AWID Deploy",
    hint: "Run your app on AWID",
    command: "awid deploy push",
    summary: "Your app on AWID as a container, with its own HTTPS address. Push again to update it.",
    notice: "Simulated in your browser: nothing is built, pushed or deployed",
    docs: { to: "/docs/deploy", label: "Deploy docs" },
  },
};
const order: DemoId[] = ["tunnel", "deploy"];

const fromHash = (hash: string): DemoId | null => (hash === "#deploy" ? "deploy" : hash === "#tunnel" ? "tunnel" : null);

export function ProductDemos() {
  const [tab, setTab] = useState<DemoId>(() => (typeof window === "undefined" ? null : fromHash(window.location.hash)) ?? "tunnel");
  const [deploySeen, setDeploySeen] = useState(tab === "deploy");

  // #tunnel and #deploy (the footer's links, or a shared address) open their tab; the browser scrolls to the tab itself.
  useEffect(() => {
    const onHash = () => { const id = fromHash(window.location.hash); if (id) setTab(id); };
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, []);
  useEffect(() => { if (tab === "deploy") setDeploySeen(true); }, [tab]);

  function onKey(e: KeyboardEvent<HTMLButtonElement>) {
    const i = order.indexOf(tab);
    const next = e.key === "ArrowRight" ? order[(i + 1) % order.length] : e.key === "ArrowLeft" ? order[(i + order.length - 1) % order.length]
      : e.key === "Home" ? order[0] : e.key === "End" ? order[order.length - 1] : null;
    if (!next) return;
    e.preventDefault();
    setTab(next);
    document.getElementById(next)?.focus();
  }

  const active = demos[tab];
  return (
    <div className="hd" data-tab={tab}>
      <div className="hd-bar">
        <div className="hd-tabs" role="tablist" aria-label="Product demos">
          {order.map((id) => (
            <button key={id} id={id} type="button" role="tab" className="hd-tab" aria-selected={tab === id} aria-controls={`hd-panel-${id}`}
              tabIndex={tab === id ? 0 : -1} onClick={() => setTab(id)} onKeyDown={onKey}>
              <span className="hd-tab-icon" aria-hidden="true"><Icon name={id} /></span>
              <span className="hd-tab-text">
                <span className="hd-tab-label">{demos[id].label}</span>
                <span className="hd-tab-hint">{demos[id].hint}</span>
              </span>
              <code className="hd-tab-command">{demos[id].command}</code>
            </button>
          ))}
        </div>
        <div className="hd-meta" key={tab}>
          <p className="hd-summary">{active.summary} <Link to={active.docs.to}>{active.docs.label}</Link></p>
          <p className="hd-notice"><span className="hd-notice-dot" aria-hidden="true" />{active.notice}</p>
        </div>
      </div>
      <div id="hd-panel-tunnel" role="tabpanel" aria-labelledby="tunnel" className="hd-panel" hidden={tab !== "tunnel"}>
        <Experience variant="panel" />
      </div>
      <div id="hd-panel-deploy" role="tabpanel" aria-labelledby="deploy" className="hd-panel hd-panel-deploy" hidden={tab !== "deploy"}>
        <DeployDemo chip={false} autoplay={deploySeen} />
      </div>
    </div>
  );
}
