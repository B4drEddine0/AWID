import type { ReactNode } from "react";
import { Icon } from "../components/Icon";
import { demoUrl } from "./deploy/deployScript";
import { exampleHost } from "./experience/script";

// The hero's card: Tunnel and Deploy side by side, as a spec sheet, so a visitor can tell which one they need before
// trying either. Deliberately still: the demo section below is where things move. Every fact here is stated elsewhere on
// the page (the five commands, the plans); keep them in step. Each column ends with a link to its demo tab.

type Product = { id: "tunnel" | "deploy"; name: string; icon: "tunnel" | "deploy"; command: string; cells: ReactNode[] };

const rows = ["Runs", "Address", "Machine off", "Account", "Price"];

const products: Product[] = [
  {
    id: "tunnel", name: "AWID Tunnel", icon: "tunnel", command: "awid http 3000",
    cells: [
      "On your machine",
      <><code>{exampleHost}</code>, for up to 2 hours; sign in for a name that stays yours</>,
      "The address stops answering",
      "Not needed to try it",
      "Free during the public preview",
    ],
  },
  {
    id: "deploy", name: "AWID Deploy", icon: "deploy", command: "awid deploy push",
    cells: [
      "On AWID, as a container",
      <><code>{demoUrl.replace("https://", "")}</code>; push again to update it in place</>,
      "It keeps running",
      "Needed, with a Starter, Pro or Business plan",
      <>From $5 a month, <a href="#pricing">see the plans</a></>,
    ],
  },
];

export function ProductCompare() {
  return (
    <div className="pc">
      <table className="pc-table">
        <caption className="visually-hidden">AWID Tunnel and AWID Deploy compared</caption>
        <thead>
          <tr>
            <td className="pc-corner" />
            {products.map((p) => (
              <th key={p.id} scope="col" className={`pc-head pc-${p.id}`}>
                <span className="pc-name"><Icon name={p.icon} />{p.name}</span>
                <code className="pc-command"><span aria-hidden="true">&gt; </span>{p.command}</code>
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {rows.map((label, i) => (
            <tr key={label} className={i === 2 ? "pc-key" : undefined}>
              <th scope="row" className="pc-label">{label}</th>
              {products.map((p) => <td key={p.id} className={`pc-cell pc-${p.id}`}>{p.cells[i]}</td>)}
            </tr>
          ))}
        </tbody>
        <tfoot>
          <tr>
            <td className="pc-corner" />
            {products.map((p) => (
              <td key={p.id} className={`pc-cell pc-${p.id}`}>
                <a className="pc-try" href={`#${p.id}`} aria-label={`Try ${p.name.replace("AWID ", "")} in the demo below`}>Try {p.name.replace("AWID ", "")}<Icon name="arrowRight" /></a>
              </td>
            ))}
          </tr>
        </tfoot>
      </table>
    </div>
  );
}
