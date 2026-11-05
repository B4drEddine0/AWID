// What the demo prints. Lines marked "cli" are the CLI's real output (Awid.Cli/CliApp.cs,
// ConsoleTunnelEvents.cs) for a temporary tunnel; "demo" lines are this page talking, and say so.

export type Tone = "cmd" | "cli" | "strong" | "url" | "ok" | "log" | "demo" | "error";
export interface Line { text: string; tone: Tone }

export const exampleHost = "random.awid.dev";
export const exampleUrl = `https://${exampleHost}`;

const pad = (s: string, n: number) => (s.length >= n ? s : s + " ".repeat(n - s.length));
export const clock = (d = new Date()) => d.toTimeString().slice(0, 8);
const hhmm = (d: Date) => d.toTimeString().slice(0, 5);

export function startup(port: number): Line[] {
  return [
    { text: "AWID", tone: "strong" },
    { text: "", tone: "cli" },
    { text: `Local application: http://localhost:${port}`, tone: "cli" },
    { text: "Gateway:           https://awid.dev", tone: "cli" },
    { text: "Local application is reachable (HTTP 200).", tone: "cli" },
  ];
}

export function online(port: number, expires: Date): Line[] {
  return [
    { text: "", tone: "cli" },
    { text: "Tunnel status: online (temporary)", tone: "ok" },
    { text: "", tone: "cli" },
    { text: "Forwarding:", tone: "cli" },
    { text: exampleUrl, tone: "url" },
    { text: `    -> http://localhost:${port}`, tone: "cli" },
    { text: "", tone: "cli" },
    { text: `Anyone with this URL can reach your application. It stops working when you press Ctrl+C or at ${hhmm(expires)}.`, tone: "cli" },
    { text: "Run 'awid login' for a stable subdomain of your choice.", tone: "cli" },
    { text: "", tone: "cli" },
    { text: "Press Ctrl+C to stop.", tone: "cli" },
    { text: "", tone: "cli" },
    { text: "HTTP requests", tone: "strong" },
    { text: "-------------", tone: "cli" },
  ];
}

export const requestLine = (path: string, ms: number): Line => ({ text: `${clock()}  ${pad("GET", 7)} ${pad(path, 16)} 200  ${String(ms).padStart(6)}ms`, tone: "log" });

export const help: Line[] = [
  { text: "This is a simulated terminal. It understands:", tone: "demo" },
  { text: "  awid http <port>   start a temporary tunnel to localhost:<port>", tone: "demo" },
  { text: "  Ctrl+C             stop the tunnel", tone: "demo" },
  { text: "  awid version       show the CLI version", tone: "demo" },
  { text: "  clear              clear the screen", tone: "demo" },
  { text: "Then open the public URL from the visitor's phone.", tone: "demo" },
];
