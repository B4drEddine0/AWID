import type { Line } from "../experience/script";

// What the Deploy demo prints. Lines marked "cli" reproduce the CLI's real output (Awid.Cli/Deploy/DeployCommand.cs,
// DeployCommand.Init.cs, DeployCommand.Env.cs, RegistryPusher.cs) for an example project; "demo" lines are this page
// talking, and say so. The registry and the user id are placeholders, exactly as in the documentation: the demo never
// shows a real registry, never builds, pushes or deploys anything, and never contacts AWID.

export const demoName = "my-app";
export const demoId = "8c1f0e52-3b7a-4d19-9e6f-2a4b5c6d7e8f";
export const demoUrl = `https://${demoName}.awid.tech`;
export const demoImage = `<registry>.azurecr.io/<your-user-id>/${demoName}`;

/** A deployment's status, as the platform reports it (the CLI's 'awid deploy status' words). */
export type DeployStatus = "starting" | "running" | "updating" | "stopping" | "stopped";

/** The state of the demo folder and its deployment. */
export type DeployStage = "empty" | "initialized" | DeployStatus;

const cli = (text: string): Line => ({ text, tone: "cli" });
const blank: Line = { text: "", tone: "cli" };

/** `{CreatedAt:u}` in .NET: "2026-12-05 10:42:07Z". */
export const universal = (d: Date) => `${d.toISOString().slice(0, 19).replace("T", " ")}Z`;

/** A digest for the demo's pushed image: random, never a real image. */
export function fakeDigest(): string {
  let hex = "";
  for (let i = 0; i < 64; i++) hex += Math.floor(Math.random() * 16).toString(16);
  return hex;
}

export const describeStatus: Record<DeployStatus, string> = {
  starting: "The container is starting and has not passed its health check yet.",
  running: "Running normally.",
  updating: "An update is in progress. Do not push again until this is no longer 'updating'.",
  stopping: "Being stopped (not deleted); this finishes by itself.",
  stopped: "Stopped: it still exists and uses no resources. 'awid deploy start' runs it again.",
};

export const intro: Line[] = [
  { text: "A simulated terminal in a Node.js project folder. Nothing is built, pushed or deployed.", tone: "demo" },
  { text: "Sign in with awid login, then run awid deploy init and awid deploy push. Type help for everything it understands.", tone: "demo" },
];

/** 'awid login' (Awid.Cli/Configuration/DeviceLogin.cs): the code and the e-mail are examples. In the real CLI you approve the code in your browser. */
export const loginStart: Line[] = [
  cli("To sign in, confirm this code in your browser:"),
  blank,
  cli("    QFXR-7KDM"),
  blank,
  cli("Waiting for approval (Ctrl+C to cancel)..."),
];
export const loginDone: Line[] = [{ text: "Logged in as you@example.com.", tone: "ok" }];
export const alreadySignedIn: Line[] = [{ text: "This demo is already signed in as you@example.com.", tone: "demo" }];

/** What every command that talks to AWID prints before 'awid login' (Awid.Cli/Deploy/DeployCommand.cs). */
export const notLoggedIn: Line[] = [{ text: "Not logged in. Run 'awid login' first, or use --token <token>.", tone: "error" }];

export const init: Line[] = [
  cli("Created Dockerfile, .dockerignore, awid.toml"),
  blank,
  cli(`  name  = "${demoName}"`),
  cli(`  image = "${demoImage}"`),
  cli("  port  = 8080"),
  blank,
  cli("The files are yours: review and edit them. AWID never overwrites them."),
  blank,
  cli("Next:"),
  cli("  awid deploy push    # build, push, and deploy (the first push creates it; later pushes update it in place)"),
  cli("  awid deploy env set NAME    # runtime variables and secrets, after the first push (or in the dashboard)"),
];

export const noToml: Line[] = [
  { text: "No awid.toml found in the current directory.", tone: "error" },
  { text: "Run 'awid deploy init' to create one, or run from the project root.", tone: "error" },
];

/** The build and push part of 'awid deploy push', the same for a first push and an update. */
export function build(digest: string, update: boolean): Line[] {
  return [
    cli(update
      ? `Deployment '${demoName}' exists (${demoId}): this push updates it in place (same id and URL).`
      : `No deployment named '${demoName}' yet: this push creates it.`),
    cli(`Building ${demoImage}:latest for linux/amd64...`),
    { text: "… docker build output …", tone: "demo" },
    cli(`Pushing ${demoImage}:latest...`),
    cli("Resolving image digest..."),
    cli(`  → ${demoImage}@sha256:${digest}`),
    blank,
  ];
}

export const created: Line[] = [
  cli(`Deploying '${demoName}'...`),
  { text: "Deployment created!", tone: "ok" },
  cli(`  ID:     ${demoId}`),
  { text: `  URL:    ${demoUrl}`, tone: "url" },
  cli("  Status: starting"),
  blank,
  cli(`The container is starting. Run 'awid deploy logs ${demoId}' to tail the logs.`),
  cli("Push again after a change: it updates this same deployment (same id and URL)."),
];

function changed(title: string, status: DeployStatus, next: string): Line[] {
  return [
    blank,
    { text: title, tone: "ok" },
    cli(`  ID:     ${demoId}`),
    { text: `  URL:    ${demoUrl}`, tone: "url" },
    cli(`  Status: ${status}`),
    blank,
    cli(next),
  ];
}

export const updated: Line[] = [
  cli(`Updating '${demoName}' (${demoId})...`),
  ...changed("Deployment updated!", "updating", `The new version is starting. Run 'awid deploy logs ${demoId}' to tail the logs.`),
];

export const updateInProgress: Line[] = [
  { text: `An update of '${demoName}' is already in progress. Nothing was built or pushed.`, tone: "error" },
  { text: "Wait until 'awid deploy status' no longer shows 'updating', then push again.", tone: "error" },
];

export const restarted: Line[] = [
  cli(`Restarting deployment '${demoId}'...`),
  ...changed("Deployment restarted!", "updating", `The new container is starting. Run 'awid deploy logs ${demoId}' to tail the logs.`),
];

export const stopped: Line[] = [
  cli(`Stopping deployment '${demoName}' (${demoId}). Nothing is deleted...`),
  { text: `Deployment '${demoName}' stopped.`, tone: "ok" },
  cli(`${demoUrl} no longer answers, and the deployment uses no resources. Its configuration, environment variables and address are kept.`),
  cli(`Run 'awid deploy start ${demoId}' to start it again, or 'awid deploy delete ${demoId}' to remove it for good.`),
];

export const alreadyStopped: Line[] = [cli(`Deployment '${demoName}' is already stopped. Run 'awid deploy start ${demoId}' to start it.`)];

export const started: Line[] = [
  cli(`Starting deployment '${demoName}' (${demoId}) from its saved configuration...`),
  { text: `Deployment '${demoName}' started.`, tone: "ok" },
  { text: `URL: ${demoUrl}`, tone: "url" },
  cli(`The container is starting. Run 'awid deploy status ${demoId}' or 'awid deploy logs ${demoId}' to follow it.`),
];

export function status(s: DeployStatus, createdAt: Date, updatedAt: Date | null, restarts: number, stoppedSince: Date | null): Line[] {
  return [
    cli(`ID:            ${demoId}`),
    cli(`Name:          ${demoName}`),
    { text: `URL:           ${demoUrl}`, tone: "url" },
    { text: `Status:        ${s}`, tone: s === "running" ? "ok" : "strong" },
    cli(`               ${describeStatus[s]}`),
    cli(`Created:       ${universal(createdAt)}`),
    ...(updatedAt ? [cli(`Updated:       ${universal(updatedAt)}   (last successful update)`)] : []),
    ...(restarts > 0 ? [cli(`Restarts:      ${restarts}`)] : []),
    ...(stoppedSince ? [cli(`Stopped since: ${universal(stoppedSince)}`)] : []),
  ];
}

export const noDeployment: Line[] = [
  { text: `No deployment named '${demoName}' (the name in awid.toml). Run 'awid deploy push' to create it, or 'awid deploy list' to see yours.`, tone: "error" },
];

export function list(s: DeployStatus | null): Line[] {
  if (!s) return [cli("No deployments found. Run 'awid deploy create' to deploy your first app.")];
  return [
    cli(`${"ID".padEnd(36)}  ${"NAME".padEnd(20)}  ${"STATUS".padEnd(12)}  URL`),
    cli("-".repeat(100)),
    cli(`${demoId.padEnd(36)}  ${demoName.padEnd(20)}  ${s.padEnd(12)}  ${demoUrl}`),
  ];
}

/** The container's own output, which 'awid deploy logs' prints as it is. These lines are an example app's. */
export function logs(running: boolean, logLevel: string | null): Line[] {
  if (!running) return [{ text: "(no output: the container is not running)", tone: "demo" }];
  return [
    { text: "(the container's own output; in this demo, an example Node.js app's)", tone: "demo" },
    { text: "> my-app@1.0.0 start", tone: "log" },
    { text: "> node server.js", tone: "log" },
    { text: `Listening on port 8080${logLevel ? ` (log level: ${logLevel})` : ""}`, tone: "log" },
    { text: "GET /health 200 2ms", tone: "log" },
    { text: "GET / 200 11ms", tone: "log" },
  ];
}

export function envList(vars: { name: string; secret: boolean; value: string }[]): Line[] {
  const head = cli(`Environment of '${demoName}' (${vars.length} of at most 128 variables). Secret values are never shown.`);
  if (vars.length === 0) return [head, cli("  (none) Set one with: awid deploy env set NAME")];
  const width = Math.max(4, ...vars.map((v) => v.name.length));
  return [
    head,
    cli(`  ${"NAME".padEnd(width)}  KIND    VALUE`),
    ...vars.map((v) => cli(`  ${v.name.padEnd(width)}  ${v.secret ? "secret " : "plain  "}  ${v.secret ? "(hidden)" : v.value}`)),
  ];
}

/** 'awid deploy env set NAME=VALUE --plain': the summary, then (with --yes) the apply. */
export function envSet(name: string, isNew: boolean, apply: boolean): Line[] {
  const summary: Line[] = [
    cli(`Changes to '${demoName}':`),
    cli(`  ${isNew ? "add   " : "update"}  ${name}   (plain: you said --plain)`),
    blank,
    cli(`Saving applies this now and restarts '${demoName}' ONCE, however many variables change. There is a brief interruption while the new container starts.`),
    cli("The new version has 45 seconds to pass its health check; if it does not, the previous version and its previous variables are restored automatically."),
  ];
  if (!apply) return [...summary, { text: "In your terminal the CLI now asks: Apply and restart now? [y/N]. This demo cannot answer it: add --yes to apply.", tone: "demo" }];
  return [
    ...summary,
    cli("Applying..."),
    blank,
    { text: "Environment saved. The deployment was restarted once with the new variables.", tone: "ok" },
    cli(`  ${isNew ? "added" : "updated"}: ${name}`),
    cli(`Run 'awid deploy status' to see it start, or 'awid deploy logs ${demoId}' for its output.`),
  ];
}

// ---- Custom domains (SIMULATED in the browser: nothing is sent; the real CLI does the same against your own DNS) -----------------------

export const demoDomain = "app.example.com";
/** The demo account's plan: Pro, which includes 3 custom domains. */
export const demoDomainAllowance = 3;

/** Said before every domain command: this is a simulation, and what the real command needs. */
export const domainsSimulated: Line = {
  text: `Simulation: nothing is sent and no DNS is checked. The real command works the same with a domain you own, once you create the DNS records it shows.`,
  tone: "demo",
};

/** A verification value of the real form (52 characters of a-z and 2-7), random: this demo's, never a real claim's. */
export function fakeToken(): string {
  const alphabet = "abcdefghijklmnopqrstuvwxyz234567";
  let token = "";
  for (let i = 0; i < 52; i++) token += alphabet[Math.floor(Math.random() * alphabet.length)];
  return token;
}

function records(host: string, token: string): Line[] {
  return [
    cli(`    TXT   _awid-challenge.${host}  ->  awid-domain-verification=${token}`),
    cli("          Proves the domain is yours. Keep it: ownership is checked again regularly."),
    cli(`    CNAME ${host}  ->  ${demoName}.awid.tech`),
  ];
}

export const domainAdded = (host: string, token: string): Line[] => [
  cli(`Added ${host} to '${demoName}'. Create these DNS records at your DNS provider:`),
  ...records(host, token),
  cli(`Then run 'awid deploy domains verify ${host}' (or wait: the platform checks every few minutes).`),
];

export type DomainState = { host: string; token: string; status: "pending_verification" | "active"; httpsReady: boolean };

function domainLines(d: DomainState): Line[] {
  if (d.status === "pending_verification") return [cli(`  ${d.host}: waiting for the TXT record`), cli("    HTTPS: not yet"), ...records(d.host, d.token)];
  return [
    { text: `  ${d.host}: connected`, tone: "ok" },
    d.httpsReady ? { text: `    HTTPS: ready (https://${d.host})`, tone: "url" } : cli("    HTTPS: the certificate is being obtained"),
  ];
}

export const domainVerified = (d: DomainState): Line[] => [
  { text: "(The demo pretends both DNS records now exist at your DNS provider: the platform checks them itself, never trusting the browser or the CLI.)", tone: "demo" },
  ...domainLines(d),
];

export function domainList(d: DomainState | null): Line[] {
  return [
    cli(`Custom domains of '${demoName}' (${d ? 1 : 0} of ${demoDomainAllowance} used on your plan):`),
    ...(d ? domainLines(d) : [cli("  none. Add one with 'awid deploy domains add <domain>'.")]),
  ];
}

export const domainMissing = (host: string): Line[] => [
  { text: `'${demoName}' has no custom domain ${host}. Run 'awid deploy domains list' to see its domains.`, tone: "error" },
];

export const domainRemoved = (host: string): Line[] => [cli(`Removed ${host} from '${demoName}'. You can now delete its DNS records.`)];

export const help: Line[] = [
  { text: "This is a simulated terminal for AWID Deploy. It understands:", tone: "demo" },
  { text: "  awid deploy init                       write awid.toml, a Dockerfile and .dockerignore", tone: "demo" },
  { text: "  awid deploy push                       build, push and deploy (again: update in place)", tone: "demo" },
  { text: "  awid deploy status | list              see the deployment", tone: "demo" },
  { text: "  awid deploy logs <id>                  the container's recent output", tone: "demo" },
  { text: "  awid deploy restart | stop | start     manage it (also in the dashboard on the right)", tone: "demo" },
  { text: "  awid deploy env list                   its environment variables", tone: "demo" },
  { text: "  awid deploy env set NAME=VALUE --plain --yes", tone: "demo" },
  { text: "  awid deploy domains add app.example.com, verify, list, remove --yes", tone: "demo" },
  { text: "                                         custom domains (simulated)", tone: "demo" },
  { text: "  clear                                  clear the screen", tone: "demo" },
];
