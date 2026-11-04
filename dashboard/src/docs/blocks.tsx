import { Children, isValidElement, type ReactNode } from "react";
import { CommandBlock } from "../components/ui";
import { Icon } from "../components/Icon";

/** A copyable command. */
export function Cmd({ children }: { children: string }) {
  return <CommandBlock command={children} />;
}

/** Terminal output, shown as it appears (not copyable as a command). */
export function Output({ children, label = "Output" }: { children: string; label?: string }) {
  return (
    <figure className="doc-output">
      <figcaption>{label}</figcaption>
      <pre><code>{children}</code></pre>
    </figure>
  );
}

export function Note({ children, tone = "info" }: { children: ReactNode; tone?: "info" | "warning" }) {
  return (
    <div className={`doc-note doc-note-${tone}`}>
      <Icon name={tone === "warning" ? "alert" : "info"} />
      <div>{children}</div>
    </div>
  );
}

/** A two-column reference table. */
export function Ref({ head, rows }: { head: [string, string]; rows: [ReactNode, ReactNode][] }) {
  return (
    <div className="table-wrap doc-table">
      <table className="table-stack">
        <thead><tr><th scope="col">{head[0]}</th><th scope="col">{head[1]}</th></tr></thead>
        <tbody>
          {rows.map(([a, b], i) => (
            <tr key={i}><td className="cell-primary">{a}</td><td data-label={head[1]}>{b}</td></tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/** Plain text of a content tree, for search. Reads strings and the text props of the blocks above. */
export function textOf(node: ReactNode): string {
  if (node === null || node === undefined || typeof node === "boolean") return "";
  if (typeof node === "string" || typeof node === "number") return String(node);
  if (Array.isArray(node)) return node.map(textOf).join(" ");
  if (isValidElement<{ children?: ReactNode; rows?: [ReactNode, ReactNode][]; head?: string[] }>(node)) {
    const { children, rows, head } = node.props;
    const parts = [textOf(Children.toArray(children))];
    if (head) parts.push(head.join(" "));
    if (rows) parts.push(rows.map(([a, b]) => `${textOf(a)} ${textOf(b)}`).join(" "));
    return parts.join(" ");
  }
  return "";
}
