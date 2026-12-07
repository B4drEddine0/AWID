import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";

// Every `awid ...` command shown on the landing page, in its two demos and in the public documentation must be a real
// command of the CLI, with real options: they are checked here against the CLI's own source (its usage text and the
// options it parses). Reads files with Node, so this file is excluded from the application's type-check.

const root = (path: string) => resolve(process.cwd(), "..", path);
const read = (path: string) => readFileSync(root(path), "utf-8");

const cli = {
  top: read("Awid.Cli/CliApp.cs"),
  deploy: [read("Awid.Cli/Deploy/DeployCommand.cs"), read("Awid.Cli/Deploy/Init/DeployCommand.Init.cs")].join("\n"),
  env: read("Awid.Cli/Deploy/Env/DeployCommand.Env.cs"),
  domains: read("Awid.Cli/Deploy/DeployCommand.Domains.cs"),
  update: read("Awid.Cli/Update/UpdateCommand.cs"),
};

/** The commands the CLI's usage text lists: `awid <word>` at the top level, `awid deploy <word>` below it. */
const words = (text: string, prefix: string) => new Set([...text.matchAll(new RegExp(`${prefix} ([a-z][a-z-]*)`, "g"))].map((m) => m[1]));
const topCommands = words(cli.top, "awid");
// `awid help` is the same as `awid --help` (CliApp.cs: args[0] is "--help" or "-h" or "help").
if (/args\[0\] is "--help" or "-h" or "help"/.test(cli.top)) topCommands.add("help");
const deployCommands = words(cli.deploy, "awid deploy");
const subcommands: Record<string, Set<string>> = {
  env: new Set(["list", "set", "remove"].filter((w) => cli.env.includes(`"${w}"`))),
  domains: new Set(["list", "add", "verify", "remove", "suspend", "resume"].filter((w) => cli.domains.includes(`"${w}"`))),
  registry: new Set(["status", "revoke"].filter((w) => cli.deploy.includes(`awid deploy registry ${w}`))),
};

const sources = [
  "dashboard/src/site/LandingPage.tsx",
  "dashboard/src/site/Steps.tsx",
  "dashboard/src/site/experience/Experience.tsx",
  "dashboard/src/site/experience/script.ts",
  "dashboard/src/site/deploy/DeployDemo.tsx",
  "dashboard/src/site/deploy/deployScript.ts",
  "dashboard/src/docs/pages.tsx",
];

/** English words that follow "awid" in prose and are not commands. */
const prose = new Set(["on", "at", "is", "and", "never", "says", "uses", "checks"]);

interface Example { source: string; text: string; path: string[]; options: string[] }

function examples(): Example[] {
  const found: Example[] = [];
  for (const source of sources) {
    const text = read(source).replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/\n/g, "\n");
    for (const m of text.matchAll(/(?<![\w.-])awid ([a-z][^`"'\n{}]*)/g)) {
      const command = m[1].split(/<\/|\s#\s|\s\|\s|[.,:;)](?:\s|$)/)[0].trim();
      const tokens = command.split(/\s+/);
      const path: string[] = [];
      for (const token of tokens) {
        if (!/^[a-z][a-z-]*$/.test(token)) break;
        path.push(token);
        if (path.length === (path[0] === "deploy" ? (["env", "domains", "registry"].includes(path[1] ?? "") ? 3 : 2) : 1)) break;
      }
      found.push({ source, text: `awid ${command}`, path, options: tokens.filter((t) => /^--[a-z][a-z-]*$/.test(t)).map((t) => t.slice(2)) });
    }
  }
  return found;
}

const sourceFor = (path: string[]) => path[0] === "deploy" ? (path[1] === "env" ? cli.env : path[1] === "domains" ? cli.domains : cli.deploy) : path[0] === "update" ? cli.update + cli.top : cli.top;

describe("the CLI commands shown on the site", () => {
  const all = examples();

  it("are found in every page that shows commands", () => {
    for (const source of sources.filter((s) => !s.endsWith("script.ts") && !s.includes("Experience"))) expect(all.some((e) => e.source === source), source).toBe(true);
    expect(all.length).toBeGreaterThan(100);
    expect(topCommands).toContain("http");
    expect(deployCommands).toContain("push");
  });

  it("name only commands the CLI has", () => {
    for (const e of all) {
      const [first, second, third] = e.path;
      if (!first || prose.has(first)) continue;
      expect(topCommands, `${e.source}: ${e.text}`).toContain(first);
      if (first !== "deploy" || !second) continue;
      expect(deployCommands, `${e.source}: ${e.text}`).toContain(second);
      if (third && subcommands[second]) expect([...subcommands[second]], `${e.source}: ${e.text}`).toContain(third);
    }
  });

  it("use only options the CLI parses for that command", () => {
    for (const e of all.filter((x) => x.path[0] && !prose.has(x.path[0]))) {
      const source = sourceFor(e.path);
      for (const option of e.options) expect(source.includes(`--${option}`) || source.includes(`"${option}"`), `${e.source}: ${e.text} (--${option})`).toBe(true);
    }
  });

  it("show the Deploy workflow on the landing page with the commands the CLI documents", () => {
    const landing = ["dashboard/src/site/LandingPage.tsx", "dashboard/src/site/Steps.tsx", "dashboard/src/site/deploy/deployScript.ts", "dashboard/src/site/deploy/DeployDemo.tsx"].map(read).join("\n");
    for (const command of ["awid http 3000", "awid login", "awid deploy init", "awid deploy push", "awid deploy status", "awid deploy logs", "awid deploy restart", "awid deploy stop", "awid deploy start", "awid deploy env set"])
      expect(landing, command).toContain(command);
  });
});
