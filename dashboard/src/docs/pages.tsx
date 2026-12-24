import type { ReactNode } from "react";
import { Link } from "react-router-dom";
import { installCommand, installCommandUnix } from "../routes";
import { CLI_VERSION } from "../cliVersion";
import { bundledPlans as deployPlans } from "../site/Pricing";
import { Cmd, Note, Output, Ref } from "./blocks";

// Every command, option, message and default here comes from the CLI (Awid.Cli/CliApp.cs, Awid.Cli/Deploy), the
// gateway (Awid.Gateway), AWID Deploy (Awid.Deploy), the plan catalog (plans.json) and README.md. A test checks every
// command and option of the CLI shown here against the CLI's own usage text. Change this text together with the product, never ahead of it.

export interface DocSection { id: string; title: string; body: ReactNode }
/** The documentation's parts, in the order the navigation shows them. */
export const docGroups = ["Get started", "AWID Tunnel", "AWID Deploy", "Reference"] as const;
export type DocGroup = (typeof docGroups)[number];
export interface DocPage { slug: string; group: DocGroup; title: string; summary: string; sections: DocSection[] }

const installVersion = `& ([scriptblock]::Create((irm https://awid.dev/install.ps1))) -Version ${CLI_VERSION}`;
const uninstall = "& ([scriptblock]::Create((irm https://awid.dev/install.ps1))) -Uninstall";
const installVersionUnix = `curl -sSfL https://awid.dev/install.sh | sh -s -- -v ${CLI_VERSION}`;

export const docPages: DocPage[] = [
  {
    slug: "",
    group: "Get started",
    title: "Introduction",
    summary: "What AWID is and how a request reaches the app on your machine.",
    sections: [
      {
        id: "what-is-awid",
        title: "What AWID is",
        body: (
          <>
            <p>AWID is one platform with two capabilities, used through the same <code>awid</code> command-line tool, account and dashboard:</p>
            <Ref head={["", "AWID Tunnel", "AWID Deploy"]} rows={[
              ["What it does", "Gives an app running on your machine a public HTTPS address.", "Runs your app on AWID as a container with its own HTTPS address."],
              ["Where the app runs", "On your machine, only while the tunnel is open.", "On AWID, also when your machine is off."],
              ["Its address", <><code>https://&lt;name&gt;.awid.dev</code></>, <><code>https://&lt;name&gt;.awid.tech</code>, plus <Link to="/docs/custom-domains">custom domains</Link> on paid plans</>],
              ["Start with", <code>awid http 3000</code>, <code>awid deploy init</code>],
              ["Account", "Optional: without one you get a temporary address for up to 2 hours.", "Required, with an active Starter, Pro or Business plan (the Free plan has no Deploy)."],
              ["Read", <Link to="/docs/tunnels">Starting and stopping tunnels</Link>, <Link to="/docs/deploy">AWID Deploy overview</Link>],
            ]} />
            <p>The dashboard on this site manages your account, tunnels, reserved subdomains, deployments, access tokens and plan.</p>
          </>
        ),
      },
      {
        id: "how-it-works",
        title: "How a tunnel reaches your machine",
        body: (
          <>
            <ol className="doc-steps">
              <li><strong>The CLI dials out.</strong> <code>awid http</code> opens an outbound WebSocket connection to the gateway and registers a subdomain. Nothing on your machine listens for incoming connections.</li>
              <li><strong>A visitor requests the public address.</strong> A request for <code>https://&lt;name&gt;.awid.dev</code> arrives at the gateway, which looks up the connection that registered that name.</li>
              <li><strong>The request travels back through your connection.</strong> The gateway sends the request through the WebSocket; the CLI replays it against <code>http://localhost:&lt;port&gt;</code> and streams your app's response back the same way.</li>
            </ol>
            <p>The CLI only ever talks to <code>localhost</code> on the port you name. It rebuilds every request against that origin and does not follow redirects, so a tunnel cannot be used to reach other machines on your network.</p>
          </>
        ),
      },
      {
        id: "two-ways",
        title: "Tunnels with or without an account",
        body: (
          <>
            <p><strong>Without an account</strong>, <code>awid http 3000</code> opens a <Link to="/docs/temporary-tunnels">temporary tunnel</Link> with a random name that lasts up to 2 hours.</p>
            <p><strong>With an account</strong>, run <code>awid login</code> once. Your tunnels then have no time limit, can use a <Link to="/docs/subdomains">subdomain you choose and reserve</Link>, and appear in your dashboard with their usage.</p>
          </>
        ),
      },
      {
        id: "next",
        title: "Get started",
        body: (
          <>
            <p>Everyone starts with <Link to="/docs/installation">Installation</Link>. Then:</p>
            <ul className="doc-list">
              <li><strong>To expose a local app:</strong> <Link to="/docs/tunnels">Starting and stopping tunnels</Link>, then <Link to="/docs/subdomains">Custom subdomains</Link> and <Link to="/docs/access-tokens">Access tokens and CI</Link>.</li>
              <li><strong>To run an app on AWID:</strong> <Link to="/docs/login">Login</Link>, then the <Link to="/docs/deploy">AWID Deploy overview</Link> and <Link to="/docs/deploy-manage">Managing deployments</Link>.</li>
            </ul>
            <p><code>awid http</code> starts tunnels; every Deploy command starts with <code>awid deploy</code>. <code>awid login</code>, <code>awid status</code>, <code>awid config</code> and <code>awid update</code> serve both.</p>
          </>
        ),
      },
    ],
  },
  {
    slug: "installation",
    group: "Get started",
    title: "Installation",
    summary: "Install the CLI on Windows, macOS or Linux, check it, upgrade, pin a version or uninstall.",
    sections: [
      {
        id: "windows",
        title: "Install on Windows",
        body: (
          <>
            <p>Run this in PowerShell. Administrator rights are not needed.</p>
            <Cmd>{installCommand}</Cmd>
            <p>The installer:</p>
            <ol className="doc-steps">
              <li>Downloads the latest AWID release from <code>awid.dev</code> over HTTPS.</li>
              <li>Checks the download against the SHA-256 checksum published with that release.</li>
              <li>Installs <code>awid.exe</code> into <code>%LOCALAPPDATA%\AWID\bin</code> and adds that folder to your user <code>PATH</code> if it is not there yet.</li>
              <li>Runs <code>awid --version</code> to confirm it works.</li>
            </ol>
            <p>The command works at once in that window and in new terminals. Terminals that were already open need restarting.</p>
            <Ref head={["Requirement", "Details"]} rows={[
              ["Windows", "Windows 10 or 11, 64-bit (x64). Windows 11 on ARM runs the x64 build under emulation. 32-bit Windows is not supported."],
              ["PowerShell", "Windows PowerShell 5.1 (included in Windows) or PowerShell 7."],
              [".NET", "Not needed: the executable is self-contained."],
            ]} />
          </>
        ),
      },
      {
        id: "macos-linux",
        title: "Install on macOS and Linux",
        body: (
          <>
            <p>Run this in a terminal. No administrator rights are needed.</p>
            <Cmd>{installCommandUnix}</Cmd>
            <p>The installer:</p>
            <ol className="doc-steps">
              <li>Downloads the latest AWID release from <code>awid.dev</code> over HTTPS.</li>
              <li>Checks the download against the SHA-256 checksum published with that release.</li>
              <li>Installs <code>awid</code> into <code>~/.local/bin</code> and adds that folder to your shell's startup file if it is not already on your <code>PATH</code>.</li>
              <li>Runs <code>awid --version</code> to confirm it works.</li>
            </ol>
            <p>Open a new terminal for the <code>PATH</code> change to take effect, or run the <code>source</code> command the installer prints.</p>
            <Ref head={["Requirement", "Details"]} rows={[
              ["macOS", "macOS 10.15 (Catalina) or later. Native builds for Intel (x64) and Apple Silicon (ARM64)."],
              ["Linux", "x64 or ARM64, with glibc 2.17 or later (compatible with Amazon Linux 2, Ubuntu 18.04, Debian 10, and later)."],
              [".NET", "Not needed: the executable is self-contained."],
            ]} />
            <Note>On macOS, Gatekeeper may block the binary the first time you run it because AWID does not currently have an Apple Developer signature. If macOS shows a warning that the binary cannot be opened or the developer cannot be verified, run <code>xattr -d com.apple.quarantine ~/.local/bin/awid</code> in the terminal, then run <code>awid --version</code> again.</Note>
          </>
        ),
      },
      {
        id: "package-managers",
        title: "Install with a package manager",
        body: (
          <>
            <p>The package managers install the same release files as the installers above, checked against the same SHA-256 checksums. Each one updates and removes AWID itself, so use its own commands instead of <code>awid update</code>.</p>
            <p><strong>Scoop</strong> (Windows):</p>
            <Cmd>{"scoop bucket add awid https://github.com/B4drEddine0/AWID\nscoop install awid"}</Cmd>
            <p>Update with <code>scoop update awid</code>, uninstall with <code>scoop uninstall awid</code>.</p>
            <p><strong>Homebrew</strong> (macOS on Apple Silicon or Intel, Linux on x64 or ARM64):</p>
            <Cmd>{"brew tap B4drEddine0/awid https://github.com/B4drEddine0/AWID\nbrew install B4drEddine0/awid/awid"}</Cmd>
            <p>Update with <code>brew update && brew upgrade awid</code>, uninstall with <code>brew uninstall awid</code>. Homebrew does not mark the binary for Gatekeeper, so no <code>xattr</code> step is needed.</p>
            <p><strong>.NET tool</strong> (Windows, macOS, Linux; needs the .NET 10 runtime or later):</p>
            <Cmd>{"dotnet tool install --global AWID"}</Cmd>
            <p>Update with <code>dotnet tool update --global AWID</code>, uninstall with <code>dotnet tool uninstall --global AWID</code>.</p>
            <Ref head={["Package manager", "Platforms", "Needs"]} rows={[
              ["Scoop", "Windows 10 or 11, x64 (ARM64 through emulation)", "Scoop"],
              ["Homebrew", "macOS (Intel, Apple Silicon), Linux (x64, ARM64)", "Homebrew and git"],
              [".NET tool", "Windows, macOS, Linux", "the .NET 10 runtime or later"],
            ]} />
          </>
        ),
      },
      {
        id: "verify",
        title: "Check the installation",
        body: (
          <>
            <Cmd>awid --version</Cmd>
            <Output>{`awid ${CLI_VERSION} (protocol 1)`}</Output>
            <p><code>awid status</code> also checks that the gateway is reachable and whether you are signed in:</p>
            <Cmd>awid status</Cmd>
          </>
        ),
      },
      {
        id: "manual",
        title: "Install by hand",
        body: (
          <>
            <p>Each release is at <code>https://awid.dev/releases/v/&lt;version&gt;/</code>. Available archives: <code>awid-&lt;version&gt;-win-x64.zip</code>, <code>awid-&lt;version&gt;-osx-x64.tar.gz</code>, <code>awid-&lt;version&gt;-osx-arm64.tar.gz</code>, <code>awid-&lt;version&gt;-linux-x64.tar.gz</code> and <code>awid-&lt;version&gt;-linux-arm64.tar.gz</code>. A <code>.sha256</code> file is published next to each archive. Compare the checksum before you extract anything.</p>
            <p>On Windows:</p>
            <Cmd>{`Get-FileHash .\\awid-${CLI_VERSION}-win-x64.zip -Algorithm SHA256`}</Cmd>
            <p>On Linux and macOS, use <code>sha256sum</code> or <code>shasum -a 256</code>. If the checksum matches, extract the binary to any folder on your <code>PATH</code>. On macOS, also run <code>xattr -d com.apple.quarantine</code> on the extracted binary before running it.</p>
          </>
        ),
      },
      {
        id: "upgrade",
        title: "Upgrade, pin a version or uninstall",
        body: (
          <>
            <p>The CLI updates itself:</p>
            <Cmd>{"awid update"}</Cmd>
            <p><code>awid update --check</code> only says whether a newer release is available; <code>{`awid update --version ${CLI_VERSION}`}</code> installs that release, also an older one. No account is needed. The release is downloaded from <code>awid.dev</code>, checked against its published SHA-256 checksum and size, and only then installed; the previous version is kept next to it as <code>awid.old</code> (<code>awid.exe.old</code> on Windows) and is put back automatically if the new one does not start. If the CLI was installed with Scoop, Homebrew or as a .NET tool, update it with that package manager instead.</p>
            <p>Running the install command again also upgrades to the latest release (and is the way to update a CLI too old to have <code>awid update</code>). Stop any running <code>awid</code> first (Ctrl+C): the installer cannot replace a running executable on Windows.</p>
            <p>To install a specific version (Windows):</p>
            <Cmd>{installVersion}</Cmd>
            <p>To install a specific version (macOS and Linux):</p>
            <Cmd>{installVersionUnix}</Cmd>
            <p>To uninstall on Windows, which removes <code>awid.exe</code> and its <code>PATH</code> entry:</p>
            <Cmd>{`awid logout\n${uninstall}`}</Cmd>
            <p>To uninstall on macOS and Linux, sign out first, then delete the binary and remove the PATH export line the installer added to your shell startup file (<code>~/.zshrc</code>, <code>~/.bash_profile</code>, or similar):</p>
            <Cmd>awid logout</Cmd>
            <p>Then delete <code>~/.local/bin/awid</code> and open the startup file shown at install time to remove the AWID PATH line. Alternatively, re-run the installer and pass its uninstall flag.</p>
            <p>Uninstalling keeps your settings in <code>%APPDATA%\AWID</code> (Windows) or <code>~/.config/awid</code> (macOS and Linux). Delete that folder to remove them, and revoke the token under <Link to="/dashboard/tokens">Access tokens</Link>.</p>
          </>
        ),
      },
    ],
  },
  {
    slug: "login",
    group: "Get started",
    title: "Login and authentication",
    summary: "Sign the CLI in with your browser or a token, check the sign-in, and sign out.",
    sections: [
      {
        id: "browser-login",
        title: "Sign in with your browser",
        body: (
          <>
            <p>Create an account on this site, then run:</p>
            <Cmd>awid login</Cmd>
            <Output>{"To sign in, confirm this code in your browser:\n\n    ABCD-EFGH\n\nWaiting for approval (Ctrl+C to cancel)..."}</Output>
            <p>The CLI opens the <Link to="/activate">Authorize the CLI</Link> page. Sign in if asked, check that the page shows the same code as your terminal, and choose <strong>Approve</strong>. The CLI then stores an access token and prints <code>Access token saved to …</code>. Approve only a code you just requested yourself.</p>
            <p>The request expires after a few minutes. If it does, or if you choose <strong>Deny</strong>, run <code>awid login</code> again.</p>
          </>
        ),
      },
      {
        id: "no-browser",
        title: "On a machine without a browser",
        body: (
          <>
            <Cmd>awid login --no-browser</Cmd>
            <p>The CLI prints the page to open instead of opening it (<code>Open https://awid.dev/activate?code=…</code>). Open it on any device where you are signed in.</p>
          </>
        ),
      },
      {
        id: "token-login",
        title: "Sign in with an access token",
        body: (
          <>
            <p>Store a token you created under <Link to="/dashboard/tokens">Access tokens</Link>. <code>--paste</code> asks for it without showing it on screen, so it does not end up in your shell history:</p>
            <Cmd>awid login --paste</Cmd>
            <Cmd>{"awid login --token <token>"}</Cmd>
          </>
        ),
      },
      {
        id: "storage",
        title: "Where the token is stored",
        body: (
          <>
            <p>On Windows the token is stored in <code>%APPDATA%\AWID\credentials.bin</code>, encrypted with DPAPI for your Windows user. Elsewhere it is stored in a <code>credentials</code> file that only your user can read. <code>AWID_CONFIG_DIR</code> moves the folder; see <Link to="/docs/configuration">Configuration</Link>.</p>
            <p>Each browser login creates a token named after your machine, such as <code>CLI login (LAPTOP-1)</code>, which you can see and revoke under <Link to="/dashboard/tokens">Access tokens</Link>.</p>
          </>
        ),
      },
      {
        id: "status",
        title: "Check your sign-in",
        body: (
          <>
            <Cmd>awid status</Cmd>
            <p>It shows the gateway in use and where that setting comes from, whether a credential is present, whether the gateway is reachable, and whether the gateway still accepts your token. A revoked or expired token is reported as <code>the stored token was rejected (revoked or expired)</code>.</p>
          </>
        ),
      },
      {
        id: "logout",
        title: "Sign out",
        body: (
          <>
            <Cmd>awid logout</Cmd>
            <p>This deletes the stored token from your machine. The token itself stays valid until you revoke it in the dashboard, which the CLI reminds you of.</p>
          </>
        ),
      },
    ],
  },
  {
    slug: "tunnels",
    group: "AWID Tunnel",
    title: "Starting and stopping tunnels",
    summary: "Expose a local port, read the output, use local HTTPS, and stop a tunnel.",
    sections: [
      {
        id: "start",
        title: "Start a tunnel",
        body: (
          <>
            <p>Start your app, then expose its port:</p>
            <Cmd>awid http 3000</Cmd>
            <Output>{"Local application: http://localhost:3000\nGateway:           https://awid.dev\nLocal application is reachable (HTTP 200).\n\nTunnel status: online\n\nForwarding:\nhttps://k3x9q2m7ab1c.awid.dev\n    -> http://localhost:3000\n\nPress Ctrl+C to stop."}</Output>
            <p>Signed in, you get a random subdomain unless you ask for one with <code>--subdomain</code> (see <Link to="/docs/subdomains">Custom subdomains</Link>). Not signed in, you get a <Link to="/docs/temporary-tunnels">temporary tunnel</Link>. Each request is listed in the terminal as it is served.</p>
            <p>If nothing is listening on the port yet, the CLI warns <code>the local application is not reachable yet</code> and starts anyway; visitors get HTTP 502 until your app starts.</p>
          </>
        ),
      },
      {
        id: "options",
        title: "Options",
        body: (
          <Ref head={["Option", "What it does"]} rows={[
            [<code>--subdomain &lt;name&gt;</code>, "Use this subdomain: 3-63 lowercase letters, digits or hyphens. Needs a login."],
            [<code>--https</code>, <>Your app serves HTTPS: forward to <code>https://localhost:&lt;port&gt;</code>. Its certificate must be trusted by your machine (for ASP.NET Core, <code>dotnet dev-certs https --trust</code>).</>],
            [<code>--timeout &lt;seconds&gt;</code>, "How long the CLI waits for your app to respond, 1-3600 seconds. Default 60."],
            [<code>--anonymous</code>, "Open a temporary tunnel even when you are signed in. Cannot be combined with --token or --subdomain."],
            [<code>--token &lt;token&gt;</code>, <>Use this access token for this command. Prefer <code>awid login</code> or <code>AWID_TOKEN</code>.</>],
            [<code>--gateway &lt;url&gt;</code>, <>Use another gateway for this command (see <Link to="/docs/configuration">Configuration</Link>).</>],
          ]} />
        ),
      },
      {
        id: "stop",
        title: "Stop a tunnel",
        body: (
          <>
            <p>Press <kbd>Ctrl+C</kbd> in the terminal. The public address stops working at once.</p>
            <p>You can also choose <strong>Stop</strong> next to a tunnel under <Link to="/dashboard/tunnels">Tunnels</Link>. That disconnects visitors, but a CLI that is still running reconnects within seconds, because its access token is still valid. To keep it offline, stop the CLI or revoke the token it uses; the Tunnels page shows which one.</p>
          </>
        ),
      },
      {
        id: "reconnect",
        title: "Reconnecting",
        body: (
          <p>If the connection to the gateway drops, a signed-in CLI reconnects on its own and keeps its subdomain. A temporary tunnel never gets its address back: after a reconnect it has a new random name.</p>
        ),
      },
      {
        id: "exit-codes",
        title: "Exit codes",
        body: (
          <Ref head={["Code", "Meaning"]} rows={[
            ["0", "Stopped with Ctrl+C."],
            ["1", "An error, such as an unreachable gateway."],
            ["2", "Invalid command or options."],
            ["3", "The gateway rejected or ended the tunnel, for example a temporary tunnel that expired."],
          ]} />
        ),
      },
    ],
  },
  {
    slug: "temporary-tunnels",
    group: "AWID Tunnel",
    title: "Temporary tunnels",
    summary: "Tunnels without an account: how long they last, their limits and their names.",
    sections: [
      {
        id: "start",
        title: "Start one without an account",
        body: (
          <>
            <p>awid.dev accepts temporary tunnels from anyone. Without signing in, run:</p>
            <Cmd>awid http 3000</Cmd>
            <Output>{"Requesting temporary tunnel...\n\nTunnel status: online (temporary)\n\nForwarding:\nhttps://k3x9q2m7ab1c.awid.dev\n    -> http://localhost:3000\n\nAnyone with this URL can reach your application. It stops working when you press Ctrl+C or at 15:58.\nRun 'awid login' for a stable subdomain of your choice."}</Output>
            <p>When you are signed in, add <code>--anonymous</code> to get a temporary tunnel that does not use your account.</p>
          </>
        ),
      },
      {
        id: "lifetime",
        title: "How long it lasts",
        body: (
          <>
            <p>A temporary tunnel ends when you press Ctrl+C, when its connection drops, or after 2 hours. The CLI then stops and says why. Running the command again gives a new random address.</p>
            <p>The name is a random 12-character subdomain. Temporary tunnels cannot choose a name, so they never take a subdomain that someone reserved.</p>
          </>
        ),
      },
      {
        id: "limits",
        title: "Limits",
        body: (
          <Ref head={["Limit", "Value"]} rows={[
            ["Temporary tunnels open at once, per network", "3 (one IPv4 address or IPv6 /64)"],
            ["Temporary tunnels started per network per hour", "30"],
            ["Lifetime of one temporary tunnel", "2 hours"],
            ["Requests per minute, per tunnel", "300 (signed in: 1,200)"],
            ["Requests in flight, per tunnel", "16 (signed in: 64)"],
          ]} />
        ),
      },
      {
        id: "visibility",
        title: "What a temporary tunnel is not",
        body: (
          <p>It is not linked to any account: it does not appear in a dashboard, records no usage, and cannot be listed or stopped from the account pages. Anyone with its address can reach your app while it runs.</p>
        ),
      },
      {
        id: "stale-login",
        title: "If your stored login stopped working",
        body: (
          <p>If the token stored by <code>awid login</code> was revoked or has expired, <code>awid http</code> says <code>Your stored access token was not accepted (revoked or expired)</code> and opens a temporary tunnel instead. With <code>--token</code>, <code>AWID_TOKEN</code> or <code>--subdomain</code> it never falls back; it stops with an error.</p>
        ),
      },
    ],
  },
  {
    slug: "subdomains",
    group: "AWID Tunnel",
    title: "Custom subdomains and projects",
    summary: "Choose a subdomain, reserve it in a project so it stays yours, and release it.",
    sections: [
      {
        id: "choose",
        title: "Choose a subdomain",
        body: (
          <>
            <p>Signed in, ask for a subdomain when you start the tunnel:</p>
            <Cmd>awid http 3000 --subdomain my-app</Cmd>
            <p>This serves <code>https://my-app.awid.dev</code> if the name is free or reserved by you. The address survives reconnects and gateway restarts.</p>
            <p>Names are 3-63 lowercase letters, digits or hyphens, and cannot start or end with a hyphen. Some names, such as <code>www</code>, <code>api</code>, <code>app</code> and <code>admin</code>, are reserved and never available.</p>
          </>
        ),
      },
      {
        id: "reserve",
        title: "Reserve it in a project",
        body: (
          <>
            <p>A free name can be used by whoever starts a tunnel with it first. To keep a name, reserve it: under <Link to="/dashboard/projects">Projects</Link>, create a project, then enter the subdomain under <strong>Reserve a subdomain</strong>. A reserved subdomain can only be used by your account, even while you are offline.</p>
            <p>Each reserved subdomain is listed with its address, whether a tunnel is online on it, and the command to start one.</p>
          </>
        ),
      },
      {
        id: "release",
        title: "Release a subdomain or delete a project",
        body: (
          <p>Choose <strong>Release</strong> next to a subdomain, or <strong>Delete project</strong> to release all of its subdomains. Anyone can then claim the name. Releasing does not disconnect a tunnel that is using the name right now.</p>
        ),
      },
      {
        id: "errors",
        title: "When a name is not available",
        body: (
          <Ref head={["Message", "What to do"]} rows={[
            [<code>The subdomain 'my-app' is in use.</code>, "Another tunnel is online with that name. Choose another, or stop the other tunnel."],
            [<code>The subdomain 'my-app' is reserved by another account.</code>, "Choose another name."],
            [<code>The subdomain 'my-app' was used by a temporary tunnel recently.</code>, "Names used by temporary tunnels are held back for a while. Choose another one."],
            [<code>Choosing a subdomain requires an account.</code>, <>Run <code>awid login</code> first, or leave out <code>--subdomain</code>.</>],
            [<code>Your account already has 5 active tunnels.</code>, "Stop one of your tunnels first."],
          ]} />
        ),
      },
    ],
  },
  {
    slug: "access-tokens",
    group: "AWID Tunnel",
    title: "Access tokens and CI",
    summary: "Create tokens for scripts and CI, use them, and revoke them.",
    sections: [
      {
        id: "create",
        title: "Create a token",
        body: (
          <>
            <p>Under <Link to="/dashboard/tokens">Access tokens</Link>, enter a name that says where the token is used, choose when it expires (30 days, 90 days, 1 year or never), and choose <strong>Create token</strong>.</p>
            <p>The token is shown once. Copy it into your password manager or CI secret store straight away; AWID keeps only a hash of it and cannot show it again. An account can have up to 50 active tokens.</p>
          </>
        ),
      },
      {
        id: "use",
        title: "Use a token",
        body: (
          <>
            <p>The CLI picks the token in this order:</p>
            <ol className="doc-steps">
              <li><code>--token &lt;token&gt;</code> on the command.</li>
              <li>The <code>AWID_TOKEN</code> environment variable.</li>
              <li>The token stored by <code>awid login</code>.</li>
            </ol>
            <p>With none of them, <code>awid http</code> asks for a temporary tunnel.</p>
          </>
        ),
      },
      {
        id: "ci",
        title: "In CI",
        body: (
          <>
            <p>Store the token as a secret in your CI system and expose it as <code>AWID_TOKEN</code> to the step that runs the tunnel. On a Windows runner with PowerShell:</p>
            <Cmd>{`${installCommand}\nawid http 3000 --subdomain my-app-preview`}</Cmd>
            <p>On a Linux or macOS runner:</p>
            <Cmd>{`${installCommandUnix}\nawid http 3000 --subdomain my-app-preview`}</Cmd>
            <p>With a token from <code>AWID_TOKEN</code> the CLI never falls back to a temporary tunnel: a revoked or expired token stops it with an error.</p>
          </>
        ),
      },
      {
        id: "revoke",
        title: "Revoke a token",
        body: (
          <p>Choose <strong>Revoke</strong> next to the token. It stops working at once, and tunnels that use it are disconnected. Revoked and expired tokens stay listed as a record.</p>
        ),
      },
    ],
  },
  {
    slug: "deploy",
    group: "AWID Deploy",
    title: "AWID Deploy overview",
    summary: "Run your app on AWID as a container with its own HTTPS address: how it works, what you need, and your first deployment.",
    sections: [
      {
        id: "overview",
        title: "What it does",
        body: (
          <>
            <p>A deployment is one container, started from an image you built, with its own HTTPS address: <code>https://&lt;name&gt;.awid.tech</code>. AWID checks the container's health path, restarts it when it stops answering, and keeps its environment variables encrypted. You manage deployments with <code>awid deploy</code> after <Link to="/docs/login">signing in</Link>, or in the dashboard.</p>
            <p>Tunnels (<code>awid http</code>) expose an app that runs on your machine. Deployments run the app on AWID, so it keeps running when your machine is off. Both use the same CLI, account and dashboard.</p>
          </>
        ),
      },
      {
        id: "how-it-works",
        title: "How a deployment runs",
        body: (
          <ol className="doc-steps">
            <li><strong>You describe the project.</strong> <code>awid deploy init</code> recognises it and writes <code>awid.toml</code> (name, port, resources, health path) and, for supported projects, a Dockerfile. See <Link to="/docs/deploy-projects">Projects and awid.toml</Link>.</li>
            <li><strong>Your machine builds the image.</strong> <code>awid deploy push</code> runs Docker on your machine for linux/amd64, then pushes the image to your own namespace in the platform's container registry with a short-lived credential issued for that push.</li>
            <li><strong>The platform runs it.</strong> The deployment references the image by its digest, never by a tag. AWID starts the container with the memory, CPU and disk you asked for, within your plan's limits.</li>
            <li><strong>Its health decides.</strong> The container must answer its health path (default <code>/health</code>) with a success status. A new version that does not within 45 seconds is rolled back to the previous one.</li>
            <li><strong>Visitors reach it at its address.</strong> <code>https://&lt;name&gt;.awid.tech</code> routes to the running container, with HTTPS. Custom domains add more names for the same deployment (see <Link to="/docs/custom-domains">Custom domains</Link>).</li>
          </ol>
        ),
      },
      {
        id: "lifecycle",
        title: "Its lifecycle",
        body: (
          <>
            <p>A first push creates the deployment (<code>starting</code>, then <code>running</code>). Each later push, restart or environment change replaces the container (<code>updating</code>, then <code>running</code> again, or the previous version is restored). <strong>Stop</strong> keeps everything and frees resources; <strong>Start</strong> runs it again; only <strong>Delete</strong> removes it. Every status is explained in <Link to="/docs/deploy-manage#status">Managing deployments</Link>.</p>
            <Output label="Lifecycle">{`push ─> starting ─> running ─┬─ push / restart / env set ─> updating ─> running
                             ├─ stop ─> stopped ─ start ─> starting
                             └─ delete ─> deleting ─> (gone)`}</Output>
          </>
        ),
      },
      {
        id: "requirements",
        title: "What you need",
        body: (
          <>
            <ol className="doc-steps">
              <li>An account you are signed in to with <code>awid login</code>. Every <code>awid deploy</code> command talks to the hosted AWID service and needs it; nothing here works without signing in.</li>
              <li>An active <strong>Starter, Pro or Business</strong> plan on the account (paid, or given by the AWID team). The Free plan does not include Deploy: without a paid plan, creating, starting, restarting or changing a deployment is refused with "Paid plan required", and a plan whose renewal payment failed is refused with "Payment required" until it is paid. See <Link to="/docs/deploy-plans">Plans and capacity</Link>.</li>
              <li>A container image that listens on one port and answers an HTTP health path with a success status. The defaults are port 8080 and <code>/health</code>.</li>
              <li>Docker on your machine, to build and push an image with <code>awid deploy push</code>.</li>
            </ol>
            <p>Images are kept in your own space of the <strong>AWID managed registry</strong>, where the push puts them: there is nothing to configure. A deployment always uses one exact image, named by its digest. The server rejects tags, other registries and other users' images:</p>
            <Output label="Image">{`my-app@sha256:<64 hex digits>`}</Output>
          </>
        ),
      },
      {
        id: "push",
        title: "Your first deployment",
        body: (
          <>
            <Note>You need no registry account and no <code>docker login</code>: for each push, the platform issues a credential that can push only to your own namespace, lasts about 30 minutes, and is revoked when the push ends, also when you press <kbd>Ctrl+C</kbd> (then nothing is deployed). One credential can be active at a time, and up to 6 are issued per hour; <code>awid deploy registry status</code> shows your namespace and how many you have used.</Note>
            <p>In your project folder, let AWID recognise the project and write what a first push needs, then push:</p>
            <Cmd>{`awid login\nawid deploy init\nawid deploy push`}</Cmd>
            <p><code>awid deploy init</code> reads your project files (it runs nothing from the project), says what it found, and creates <code>awid.toml</code>, a <code>Dockerfile</code> and a <code>.dockerignore</code>. It only ever creates files: nothing that exists is overwritten, and a Dockerfile you already have is used as it is.</p>
            <p><code>awid deploy push</code> builds the image for linux/amd64 from the Dockerfile in the folder, pushes it, and deploys it. The first push creates the deployment and prints its id and address:</p>
            <Output label="awid deploy push">{`No deployment named 'my-app' yet: this push creates it.
Building 'my-app' for linux/amd64...
Pushing to the AWID managed registry...
Resolving image digest...
  → my-app@sha256:<digest>

Deploying 'my-app'...
Deployment created!
  ID:     <id>
  URL:    https://my-app.awid.tech
  Status: starting`}</Output>
            <p>Follow it with <code>awid deploy status</code> until it shows <code>running</code>. Every later push updates the same deployment (see <Link to="/docs/deploy-manage#updates">Updates</Link>).</p>
            <p>The push uses a short-lived registry credential that the platform issues for it, kept in a temporary Docker configuration so your own Docker login is never touched. On a self-hosted AWID platform without this credential service (<code>awid deploy registry status</code> says so), <code>awid deploy push</code> uses your own <code>docker login</code> for the registry instead, and you need access to it.</p>
          </>
        ),
      },
      {
        id: "next",
        title: "Next",
        body: (
          <ul className="doc-list">
            <li><Link to="/docs/deploy-projects">Projects and awid.toml</Link>: supported projects, the file's keys, build arguments and build secrets.</li>
            <li><Link to="/docs/deploy-manage">Managing deployments</Link>: status, logs, updates, restart, stop, start and delete, from the CLI or the dashboard.</li>
            <li><Link to="/docs/deploy-environment">Runtime and build variables</Link>: what your app and your build read, and moving a .env file.</li>
            <li><Link to="/docs/deploy-plans">Plans and capacity</Link>: what each plan allows.</li>
          </ul>
        ),
      },
    ],
  },
  {
    slug: "deploy-projects",
    group: "AWID Deploy",
    title: "Projects and awid.toml",
    summary: "Which projects awid deploy init recognises, what it generates, and every key of awid.toml.",
    sections: [
      {
        id: "detection",
        title: "Project detection",
        body: (
          <>
            <p>These projects get a generated Dockerfile that runs as a non-root user and listens on the port written in <code>awid.toml</code>:</p>
            <Ref head={["Project", "What is generated"]} rows={[
              ["Next.js", "Standalone output when the project has it, otherwise next start. NEXT_PUBLIC_* names become build arguments."],
              ["Node.js servers (Express, Fastify, Koa, NestJS ...)", "A build stage, production dependencies only, run with node. npm, pnpm and yarn."],
              ["Vite, Create React App, Vue CLI, Angular, static sites", "Built, then served by non-root nginx on port 8080, with single-page-app routing."],
              ["ASP.NET Core, Blazor (server and WebAssembly)", "dotnet publish, run on the matching ASP.NET image as the image's non-root user. Blazor WebAssembly is served by nginx."],
              ["FastAPI, Flask, Django", "Dependencies from requirements.txt (or a pyproject.toml with a [project] section) in a virtual environment; run with uvicorn (FastAPI) or gunicorn (Flask, Django) as a non-root user."],
              ["Go", "A static binary (CGO disabled) in a Go image, run from distroless as the nonroot user."],
              ["Spring Boot, Quarkus (Maven or Gradle)", "Built with a JDK (your wrapper when you have one), run on a JRE as a non-root user. Java declares 512 MB and 0.25 CPU, which every paid plan allows."],
              ["Laravel, Symfony", "composer install in a build stage; Apache (php:apache) as www-data on port 8080 with the document root at public/. Needs APP_KEY or APP_SECRET at run time."],
              ["Ruby on Rails", "Gems in deployment mode, assets precompiled when the app has them, the Rails server as a non-root user. Needs SECRET_KEY_BASE at run time; migrations are not run for you."],
            ]} />
            <p>Nuxt, SvelteKit, Astro, Remix, Angular server rendering and projects of other kinds (plain Java, PHP, Python or Ruby without one of the frameworks above) are recognised and explained, but have no generator: bring your own Dockerfile and AWID uses it. When AWID cannot tell two technologies apart, or the folder is a monorepo or holds projects only in sub-folders, it says so and creates nothing.</p>
            <p>The health path must answer with a success status or an update is rolled back. For an API without a home page, add a route such as <code>/health</code>: AWID never edits your code.</p>
            <Ref head={["Option of awid deploy init", "What it does"]} rows={[
              [<code>--print</code>, "Shows what would be written, and writes nothing."],
              [<code>--tech &lt;name&gt;</code>, "Chooses a technology when AWID cannot decide."],
              [<code>--regenerate</code>, "Refreshes the generated Dockerfile and .dockerignore when you have not edited them."],
              [<code>--toml-only</code>, "Writes only awid.toml."],
              [<code>--name &lt;name&gt;</code>, "The deployment's name (default: the folder's)."],
            ]} />
          </>
        ),
      },
      {
        id: "awid-toml",
        title: "The awid.toml file",
        body: (
          <>
            <p><code>awid deploy init</code> writes a commented <code>awid.toml</code>. It has no <code>[env]</code> section: runtime variables are managed with <code>awid deploy env</code> and in the dashboard (see <Link to="/docs/deploy-environment">Runtime and build variables</Link>). Its keys:</p>
            <Output label="awid.toml">{`name = "my-app"\nport = 8080\nmemory = 256\ncpu = 0.25\ndisk = 512\nhealth_check_path = "/health"`}</Output>
            <Ref head={["Key", "Meaning"]} rows={[
              [<code>name</code>, "The deployment's name, 3 to 63 lowercase letters, digits and hyphens. A push finds the deployment by it, so keep it. It is the first address (https://<name>.awid.tech), which you can change on the deployment's page."],
              [<code>image</code>, "Optional, and only for a self-hosted platform without its own registry. Leave it out: the push uses the AWID managed registry. A file from an earlier version that names the registry still works."],
              [<code>port</code>, "The port the container listens on. Default 8080."],
              [<code>memory</code>, "Memory limit in MB. Default 256."],
              [<code>cpu</code>, "CPU limit in cores. Default 0.25."],
              [<code>disk</code>, "Disk limit in MB. Default 512."],
              [<code>health_check_path</code>, "The path AWID requests to decide whether the container is healthy. Default /health."],
              [<code>dockerfile</code>, "Optional. The Dockerfile to build when it is not ./Dockerfile. It must be inside the project folder."],
              [<code>[build.args]</code>, "Optional build-time values (not secrets), passed to docker build as --build-arg, for example NEXT_PUBLIC_* and VITE_*. A build variable of the same name in the dashboard replaces it, and the push says so. See Runtime and build variables."],
              [<code>build_secrets</code>, "Optional list of names. Each is read from your shell's environment and given to the build as a BuildKit secret that your Dockerfile mounts with the same id: it never enters the image or its history."],
              [<code>save_source</code>, "Optional. true: every push also saves your source (encrypted), as with --save-source, so that a change of a build variable in the dashboard builds and deploys by itself."],
              [<code>[env]</code>, "Optional and still supported: the deployment's COMPLETE set of runtime variables. A push with one asks before it removes variables it does not list (see Updates)."],
            ]} />
            <p>Resource values must fit your plan (see <Link to="/docs/deploy-plans">Plans and capacity</Link>); a value above it is refused, and nothing is created or changed.</p>
          </>
        ),
      },
      {
        id: "push-options",
        title: "Options of awid deploy push",
        body: (
          <Ref head={["Option", "What it does"]} rows={[
            [<code>--tag &lt;tag&gt;</code>, "The image tag to push (default latest). The deployment always uses the pushed digest."],
            [<code>--build-arg K=V</code>, "A Docker build argument (repeatable), passed with those from [build.args]. It wins over every other source of the same name."],
            [<code>--build-secret NAME</code>, "A BuildKit secret read from your environment (repeatable)."],
            [<code>--save-source</code>, "Also saves your source on AWID (encrypted, at most 50 MB, without what .dockerignore excludes), so that a change of a build variable in the dashboard builds and deploys a new image by itself."],
            [<code>--no-cache</code>, "Builds without Docker's cache."],
            [<code>--allow-env-removal</code>, "Lets an [env] section remove variables it does not list, without asking (for scripts)."],
          ]} />
        ),
      },
      {
        id: "create",
        title: "Deploy an image you already pushed",
        body: (
          <>
            <p>If you build and push images yourself (for example in CI), create a deployment from one that is already in your registry namespace:</p>
            <Cmd>{`awid deploy create --name my-app --image my-app@sha256:<digest>`}</Cmd>
            <p>Optional: <code>--port</code>, <code>--memory</code>, <code>--cpu</code> and <code>--health-path</code>, with the same defaults as awid.toml. The dashboard's <strong>Deploy</strong> page can create one from such an image too. Set its variables afterwards with <code>awid deploy env set</code>.</p>
          </>
        ),
      },
    ],
  },
  {
    slug: "deploy-manage",
    group: "AWID Deploy",
    title: "Managing deployments",
    summary: "Status, logs, updates, restart, stop, start and delete: from the CLI or the dashboard.",
    sections: [
      {
        id: "commands",
        title: "Commands",
        body: (
          <>
            <p>Commands that take <code>[&lt;id&gt;]</code> use the deployment named in <code>awid.toml</code> when you run them in its folder without an id. <code>awid deploy list</code> and <code>awid deploy status</code> print the ids.</p>
            <Ref head={["Command", "What it does"]} rows={[
              [<code>awid deploy list</code>, "Lists your active deployments with their id, name, status and address."],
              [<code>awid deploy status [&lt;id&gt;]</code>, "Shows a deployment's status, what it means, when it was created and last updated, restarts and the last error."],
              [<code>awid deploy logs &lt;id&gt; [--tail &lt;n&gt;]</code>, "Prints the last log lines (100 by default, at most 5000)."],
              [<code>awid deploy push</code>, "Builds, pushes and updates the deployment named in awid.toml (or creates it). See Updates."],
              [<code>awid deploy restart [&lt;id&gt;]</code>, "Replaces the container with a new one from the same image and settings. Environment variables are kept. Also for one that stopped or keeps crashing."],
              [<code>awid deploy stop [&lt;id&gt;]</code>, "Stops the deployment without deleting it: it stops answering and uses no resources; its configuration, environment variables and address are kept."],
              [<code>awid deploy start [&lt;id&gt;]</code>, "Starts a stopped deployment again from its saved configuration. If the start fails it stays stopped, and the error says why."],
              [<code>awid deploy delete &lt;id&gt;</code>, "Stops and removes the deployment for good. It prints Deployment deleted. only when the platform has confirmed it."],
              [<code>awid deploy env list|set|remove</code>, <>Manages the runtime environment variables. Saving restarts the deployment once. See <Link to="/docs/deploy-environment">Runtime and build variables</Link>.</>],
              [<code>awid deploy domains list|add|verify|remove|suspend|resume</code>, <>Custom domains. See <Link to="/docs/custom-domains">Custom domains</Link>.</>],
              [<code>awid deploy registry status</code>, "Shows your registry namespace and any active push credential."],
              [<code>awid deploy registry revoke</code>, "Revokes your active push credential now."],
            ]} />
          </>
        ),
      },
      {
        id: "dashboard",
        title: "In the dashboard",
        body: (
          <>
            <p>Signed in, open <strong>Deploy</strong> in the dashboard. It lists your deployments with their status and address, shows your plan's usage, and can create a deployment from an image you pushed. Each deployment's page shows:</p>
            <ul className="doc-list">
              <li>its status and what to do about it, its address, image, resources and restarts;</li>
              <li><strong>Restart</strong>, <strong>Stop</strong> and <strong>Start</strong>, and <strong>Delete deployment</strong> (after a confirmation);</li>
              <li>an update to another image you pushed, with the same health check and rollback as a push;</li>
              <li>its runtime variables and its build variables (secret values are never shown), its custom domains, its recent logs and a timeline of what happened.</li>
            </ul>
            <p><strong>Change subdomain</strong> moves the app to another free name under <code>awid.tech</code>. Only the address changes: nothing is rebuilt or restarted, HTTPS works at once, and the previous address keeps working for 24 hours. Custom domains are not affected; a CNAME record that points to the old address should be changed to the new one. The name in <code>awid.toml</code> stays the same, so the next push finds the deployment as before.</p>
            <p>The CLI and the dashboard act on the same deployment: a change made in one appears in the other.</p>
          </>
        ),
      },
      {
        id: "updates",
        title: "Updates",
        body: (
          <>
            <p>Pushing again updates the same deployment: its id, name and address stay the same. The container is replaced, so the app is briefly unavailable. If the new version cannot start, or does not answer its health path with a success status within 45 seconds, AWID restores the previous version and the command says so. While the new version is being checked it can already receive requests, so a version that fails its health check may answer some of them before the previous one returns.</p>
            <p>An update can take a minute or more. If the answer is lost, <code>awid deploy push</code> checks the deployment's status instead of sending the update again; do not push again while the status is <code>updating</code>.</p>
            <Note>An awid.toml without an <code>[env]</code> section leaves the deployment's variables as they are. One WITH an <code>[env]</code> section states the complete set: before the build, the push names exactly the variables it would remove and goes on only after you type yes, or with <code>--allow-env-removal</code> in a script. Nothing is removed silently. Variables set this way are all secret.</Note>
          </>
        ),
      },
      {
        id: "status",
        title: "Statuses",
        body: (
          <Ref head={["Status", "Meaning"]} rows={[
            [<code>starting</code>, "The container is starting and has not passed its health check yet."],
            [<code>running</code>, "Running normally."],
            [<code>updating</code>, "An update is in progress. Do not push again until it ends."],
            [<code>failed</code>, "Not working. See the last error and the logs. If an update failed, the previous version is restored or being restored."],
            [<code>crashlooping</code>, "It keeps stopping and is no longer restarted automatically. Read the logs, then push a fixed version."],
            [<code>stopping</code>, "Being stopped (not deleted); this finishes by itself."],
            [<code>stopped</code>, "Stopped by you (or by an administrator). It still exists and uses no resources; Start runs it again."],
            [<code>deleting</code>, "Being deleted; this finishes by itself."],
          ]} />
        ),
      },
      {
        id: "stop-start",
        title: "Stopping and starting",
        body: (
          <>
            <p>With <code>awid deploy stop</code> / <code>awid deploy start</code>, or on a deployment's page in the dashboard, <strong>Stop</strong> stops the app without deleting it: its address stops answering and it uses no resources, but its configuration, environment variables, address and history are kept. <strong>Start</strong> runs it again from that saved configuration. A stopped deployment no longer counts as running, so it frees a running slot for another one, but it keeps its place among your plan's saved projects; delete it to free that place.</p>
            <p>While a deployment is stopped it cannot be updated, restarted or given new environment variables: start it first. If a start fails, the deployment stays stopped and its page says why and what to do. Delete is separate and is the only way to remove a deployment for good.</p>
          </>
        ),
      },
    ],
  },
  {
    slug: "deploy-environment",
    group: "AWID Deploy",
    title: "Runtime and build variables",
    summary: "Variables your app reads when it starts, variables your build needs, moving a .env file, precedence, and what each technology does with them.",
    sections: [
      {
        id: "which",
        title: "Runtime or build?",
        body: (
          <>
            <ul className="doc-list">
              <li><strong>Runtime variables:</strong> Used when your application starts. Changes restart the running container and do not require rebuilding the image.</li>
              <li><strong>Build variables:</strong> Used when your application is built. Changes require a new image build and deployment.</li>
            </ul>
            <p>Most variables are runtime variables: database addresses, API keys, feature switches, anything server code reads. Build variables are for what a build needs: values compiled into browser code (<code>NEXT_PUBLIC_*</code>, <code>VITE_*</code>, <code>REACT_APP_*</code>) and tokens for private packages. The two are kept apart: a build variable is not given to the running app, and a runtime variable is not given to the build. If both need a value, add it to both.</p>
          </>
        ),
      },
      {
        id: "environment",
        title: "Runtime variables",
        body: (
          <>
            <p>On the deployment's page in the dashboard under <strong>Runtime variables</strong>, or with the CLI in the folder with <code>awid.toml</code> (or give the deployment's id first, <code>awid deploy env list &lt;id&gt;</code>):</p>
            <Cmd>{`awid deploy env list\nawid deploy env set DATABASE_URL\nawid deploy env set LOG_LEVEL=debug --plain\nawid deploy env remove OLD_KEY`}</Cmd>
            <p>They are set on the container itself, so every process in it sees them: the app, an entrypoint script, a shell, a JVM. No SDK and no change to your code is needed. <strong>Saving restarts the deployment once</strong>, however many variables change. AWID checks that the new container really has the new values, and it has 45 seconds to pass its health check; if it does not, the previous version and its previous variables are restored. The CLI asks before it applies (<code>--yes</code> to skip). A deployment can have at most 128.</p>
            <p>Values never travel on the command line: <code>env set NAME</code> asks at a hidden prompt, or use <code>--stdin</code> (keys and certificates over several lines), <code>--from-env</code> or <code>--from-file</code>. <code>NAME=VALUE</code> is accepted only for a plain variable. Names have letters, digits and underscores. A value is passed exactly as it is, also when it is empty or has quotes, spaces, <code>$</code> or line breaks.</p>
          </>
        ),
      },
      {
        id: "kinds",
        title: "Secret or plain",
        body: (
          <p>Each variable is <strong>secret</strong> or <strong>plain</strong>. Secret values are never shown, by the CLI or the dashboard: they can only be replaced or removed. Names that look like credentials, and any name AWID is unsure about, default to secret; override with <code>--secret</code> or <code>--plain</code>. A secret becomes plain only when you enter its value again. All values are stored encrypted.</p>
        ),
      },
      {
        id: "dotenv",
        title: "Move a .env file to AWID",
        body: (
          <>
            <p>A <code>.env</code> file stays on your machine: no push reads it, and the generated <code>.dockerignore</code> keeps it out of the image. To give its variables to your deployment, import it once: <strong>Import from .env…</strong> under Runtime variables (paste it or choose the file), or:</p>
            <Cmd>awid deploy env set --from-file .env</Cmd>
            <p>It is read as on your machine: quotes around a value are not part of it, <code>export</code> and comments are skipped, quoted values may span lines, and <code>NAME=</code> is an empty value. Two things to check:</p>
            <ul className="doc-list">
              <li>A value that uses another variable (<code>{"${HOST}/db"}</code>) is <strong>not</strong> expanded. AWID names such variables: write the full value.</li>
              <li><code>localhost</code> in a value means the container itself once deployed, not your machine. A database needs an address that AWID can reach.</li>
            </ul>
            <p><code>NEXT_PUBLIC_*</code>, <code>VITE_*</code> and similar names belong under <strong>Build variables</strong>, where the same import works.</p>
          </>
        ),
      },
      {
        id: "build",
        title: "Build variables",
        body: (
          <>
            <p>Manage them on the deployment's page under <strong>Build variables</strong>. Your Dockerfile must ask for each one, in the stage that uses it:</p>
            <Output label="Dockerfile">{`# a plain build variable: recorded in the image, so never a password
ARG VITE_API_URL
RUN npm run build

# a secret one: available to this step only, stored nowhere
RUN --mount=type=secret,id=NPM_TOKEN \\
    NPM_TOKEN="$(cat /run/secrets/NPM_TOKEN)" npm ci`}</Output>
            <p>A <strong>plain</strong> variable is a Docker build argument; a <strong>secret</strong> one is a Docker build secret, which is not stored in the image, its layers or its history, and is hidden in the build log. A name that looks like a credential must be secret, and a public one (<code>VITE_*</code>) cannot be. A command in your Dockerfile that writes a secret into a file puts it in the image: AWID cannot prevent that.</p>
            <p><strong>Saving a change builds a new image and deploys it</strong>, if AWID has your source. Save it with a push:</p>
            <Cmd>awid deploy push --save-source</Cmd>
            <p>(or <code>save_source = true</code> in awid.toml). The source is stored encrypted, without what <code>.dockerignore</code> excludes; files that look like credentials are refused. You can delete it on the same page. Without it, the variables are kept and your next <code>awid deploy push</code> uses them. While AWID builds, your app keeps serving the current version; if the build or the health check fails, nothing changes and the page shows the log.</p>
            <p>A build by AWID has 2 GB of memory, 1 CPU and 20 minutes, and runs without a Docker daemon. A Dockerfile that needs more, or that builds for another platform, is built with <code>awid deploy push</code> on your machine.</p>
          </>
        ),
      },
      {
        id: "precedence",
        title: "Which value wins",
        body: (
          <>
            <p>Runtime: the running app gets the deployment's <strong>runtime variables</strong>. They replace a value of the same name that the image sets with <code>ENV</code>. A push without an <code>[env]</code> section in awid.toml leaves them as they are; one with <code>[env]</code> states the complete set and asks before it removes anything.</p>
            <p>Build: the first of these that sets a name wins.</p>
            <ol className="doc-steps">
              <li><code>--build-arg</code> on the command line, for that push only.</li>
              <li>The deployment's <strong>build variables</strong> in the dashboard.</li>
              <li><code>[build.args]</code> in <code>awid.toml</code>.</li>
              <li>The default in the Dockerfile (<code>ARG NAME=value</code>).</li>
            </ol>
            <p>Nothing is replaced silently: a push prints which source replaced which name, and the dashboard marks such a variable. <code>.env</code> is in neither list. A push reads secret build variables from your shell (<code>build_secrets</code> or <code>--build-secret</code>), because AWID never sends a secret back; a build by AWID uses the ones you saved in the dashboard.</p>
          </>
        ),
      },
      {
        id: "technologies",
        title: "By technology",
        body: (
          <>
            <p>The variables reach every technology the same way, as environment variables of the process. What the framework then does with them differs:</p>
            <Ref head={["Technology", "What to know"]} rows={[
              ["ASP.NET Core", <>Environment variables replace <code>appsettings.json</code>. Write a nested key with two underscores: <code>ConnectionStrings__Default</code> for <code>ConnectionStrings:Default</code>.</>],
              ["Spring Boot", <>Environment variables replace <code>application.properties</code>. Write the property in capitals with underscores, without dashes: <code>SPRING_DATASOURCE_URL</code> for <code>spring.datasource.url</code>, <code>APP_MAXITEMS</code> for <code>app.max-items</code>. JVM options go in <code>JAVA_TOOL_OPTIONS</code>. Spring itself replaces <code>{"${NAME}"}</code> inside a value, and fails when there is no such property; <code>System.getenv</code> returns the value unchanged.</>],
              ["Node.js, Express", <><code>process.env.NAME</code>. A <code>.env</code> file loaded with <code>dotenv</code> does not replace a variable that is already set.</>],
              ["Next.js", <>Server code reads them at run time. A page rendered at build time keeps the value it had then, and <code>NEXT_PUBLIC_*</code> is compiled in: use a build variable.</>],
              ["Vite, React, Vue, Angular and other static sites", <>There is no server code, so runtime variables have no effect. Everything is decided at build time: use build variables.</>],
              ["Django, Flask, FastAPI", <><code>os.environ["NAME"]</code>, always text: <code>"False"</code> is not false. <code>load_dotenv()</code> does not replace a variable that is already set, unless you pass <code>override=True</code>.</>],
              ["Laravel, Symfony", <>If <code>php artisan config:cache</code> runs while the image is built, Laravel keeps the values of the build: run it when the container starts. PHP-FPM hides variables unless <code>clear_env = no</code> is set (the official image sets it).</>],
              ["Go, Ruby on Rails", <><code>os.Getenv("NAME")</code>, <code>ENV["NAME"]</code>. Nothing else to know.</>],
              ["Any image", <>A start script must keep the environment: <code>env -i</code>, <code>su -</code> and <code>cron</code> start a process without it. If you set <code>PORT</code>, it must be the deployment's port.</>],
            ]} />
          </>
        ),
      },
    ],
  },
  {
    slug: "custom-domains",
    group: "AWID Deploy",
    title: "Custom domains",
    summary: "Serve a deployment at a domain you own, with automatic HTTPS: the DNS records, verification, HTTPS, plans and troubleshooting.",
    sections: [
      {
        id: "availability",
        title: "Availability",
        body: (
          <Note>Custom domains are <strong>available on the hosted platform</strong> (since 2026-12-11) for deployments on a paid plan, within the plan's allowance below. A self-hosted platform switches them on separately; where they are off, the dashboard and <code>awid deploy domains list</code> say "Custom domains are not available on this platform yet." and every deployment is served at its own awid.tech address.</Note>
        ),
      },
      {
        id: "address",
        title: "Every deployment's own address",
        body: (
          <p>Every deployment is served at <code>https://&lt;name&gt;.awid.tech</code>, where the name is the one in <code>awid.toml</code> (or <code>--name</code>) until you choose another one on the deployment's page (<strong>Change subdomain</strong>). The address comes with HTTPS, stays the same across updates, restarts, stops and starts, and is released when the deployment is deleted. A custom domain is an <strong>extra</strong> name for the same deployment: the awid.tech address keeps working and stays the default.</p>
        ),
      },
      {
        id: "plans",
        title: "Which plans include them",
        body: (
          <Ref head={["Plan", "Custom domains"]} rows={deployPlans.map((p) => [p.name, p.paid ? String(p.limits.maxCustomDomains) : "None (no AWID Deploy)"])} />
        ),
      },
      {
        id: "connect",
        title: "Connect a domain to a deployment",
        body: (
          <>
            <p>A subdomain (<code>app.example.com</code>, <code>www.example.com</code>) or an apex domain (<code>example.com</code>) that you can add DNS records for. In the dashboard: open the deployment, <strong>Domains</strong>, type the name, <strong>Add domain</strong>. With the CLI, in the folder with <code>awid.toml</code> (or give the deployment's id first):</p>
            <Cmd>{`awid deploy domains add app.example.com\nawid deploy domains list\nawid deploy domains verify app.example.com`}</Cmd>
            <ol className="doc-steps">
              <li><strong>Add the domain.</strong> AWID answers with the DNS records to create (below), including a verification value made for this claim only.</li>
              <li><strong>Create the records</strong> at your DNS provider, exactly as shown.</li>
              <li><strong>Check them.</strong> <code>awid deploy domains verify</code> (or <strong>Check DNS now</strong>) checks at once; the platform also checks by itself every 10 minutes.</li>
              <li><strong>Wait for HTTPS.</strong> Once both records are found, the domain is connected and a certificate is obtained, usually within a minute.</li>
            </ol>
            <p>The count covers the domains you added across all your deployments, pending or connected. A removed domain, or one that belonged to a deleted deployment, frees its place at once.</p>
          </>
        ),
      },
      {
        id: "records",
        title: "The DNS records",
        body: (
          <>
            <p><strong>1. Ownership</strong>: a TXT record, the same for subdomains and apex domains. The value is shown when you add the domain; it is random and belongs to this claim only, so an old record never proves a new claim. Keep it: ownership is checked again regularly.</p>
            <Ref head={["Type", "Name", "Value"]} rows={[["TXT", <code>_awid-challenge.app.example.com</code>, <code>awid-domain-verification=&lt;the value shown for your domain&gt;</code>]]} />
            <p>Some DNS providers add the zone themselves: in a zone <code>example.com</code>, enter only <code>_awid-challenge.app</code>.</p>
            <p><strong>2. Routing</strong>: where the name points. For a subdomain, a CNAME to the deployment's own address:</p>
            <Ref head={["Type", "Name", "Value"]} rows={[["CNAME", <code>app.example.com</code>, <code>&lt;name&gt;.awid.tech</code>]]} />
            <p>An apex domain (<code>example.com</code>) cannot have a CNAME record: use the A record(s) the dashboard shows for it, and remove every other A record and all AAAA records for that name. A provider's "CNAME flattening" or ALIAS/ANAME record pointing to <code>&lt;name&gt;.awid.tech</code> works too, as long as the published addresses end up being AWID's.</p>
            <p>Every address the name resolves to must be AWID's. Refused, with the reason: an A record to another address, an AAAA (IPv6) record (AWID Deploy is reachable over IPv4 only for now), a proxy in front of the name (it shows the proxy's addresses: set the record to "DNS only"), and a CAA record that does not allow <code>letsencrypt.org</code>.</p>
          </>
        ),
      },
      {
        id: "verification",
        title: "Verification and statuses",
        body: (
          <>
            <p>Both records are checked by the platform itself, over public DNS; nothing the browser or the CLI says is trusted. A name is verified by one claim at a time: the first to prove ownership with its own value wins, and others are told the name is in use. A name reaches a deployment only after both checks pass.</p>
            <Ref head={["Status", "Meaning"]} rows={[
              ["Waiting for the TXT record", "The claim exists; nothing is served. Checked every 10 minutes, or at once on request. Removed after 7 days without the TXT record."],
              ["Ownership verified", "The TXT record proved ownership and the name is reserved for you; waiting for the routing record."],
              ["Connected", "Both checks passed: the name is on the deployment's route and its certificate is obtained."],
              ["Suspended", "Verified but not served (your plan's allowance, a plan that ended, you suspended it, or its TXT record missing for a day). Everything about it is kept."],
            ]} />
            <p>While a domain is connected its TXT record is checked every hour. If it disappears, the domain is still served for 24 hours (so a mistake can be fixed), then taken off the route; three days after it was first found missing the claim is released so the name's new owner can claim it.</p>
          </>
        ),
      },
      {
        id: "https",
        title: "HTTPS",
        body: (
          <ul className="doc-list">
            <li>Each connected domain gets its own certificate from Let's Encrypt, obtained and renewed automatically by the platform's web server.</li>
            <li>HTTPS is shown as <strong>ready</strong> only when a browser-trusted certificate is actually served for the name; until then the dashboard shows no link and the CLI says the certificate is being obtained.</li>
            <li>A certificate is requested only for names that are verified and point to AWID: a name that merely points at AWID gets nothing (there is no on-demand certificate issuance).</li>
            <li>Let's Encrypt's rate limits apply (for example 50 certificates per registered domain per week); the platform backs off and retries.</li>
          </ul>
        ),
      },
      {
        id: "manage",
        title: "Plans, suspending and removing",
        body: (
          <>
            <Cmd>{`awid deploy domains suspend app.example.com\nawid deploy domains resume app.example.com\nawid deploy domains remove app.example.com --yes`}</Cmd>
            <ul className="doc-list">
              <li><strong>Moving to a smaller plan</strong> keeps the domains within the new allowance served (connected ones first, then the oldest) and suspends the others. Suspend one and resume another to choose.</li>
              <li><strong>Without an active paid plan</strong> (it ended, or its renewal payment failed) every custom domain is suspended; the awid.tech address is not affected. Renewing serves them again automatically.</li>
              <li><strong>Removing</strong> takes the name off the deployment at once; you can then delete its DNS records. Deleting a deployment releases its domains. To move a domain to another deployment, remove it and add it there.</li>
            </ul>
          </>
        ),
      },
      {
        id: "troubleshooting",
        title: "Troubleshooting",
        body: (
          <Ref head={["Message", "What to do"]} rows={[
            ["No TXT record _awid-challenge.… was found yet", "Create it exactly as shown (see the note about providers that add the zone). DNS changes can take minutes to hours."],
            ["The TXT record holds a different verification value", "It is from an earlier claim. Replace the value with the one shown now."],
            ["… does not resolve to an address yet", "Create the CNAME (subdomain) or the A record (apex)."],
            ["… resolves to …, which is not AWID", "Remove the other A records, or turn off the proxy (\"DNS only\")."],
            ["… has an IPv6 (AAAA) address", "Remove the AAAA records for the name."],
            ["A CAA record … does not allow Let's Encrypt", <>Add <code>CAA 0 issue "letsencrypt.org"</code> on the name shown.</>],
            ["DNS could not be checked right now", "Nothing changed; the platform retries."],
            ["Domain already in use", "Another deployment has proven ownership of it. Remove it there first, or contact support."],
            ["Connected, HTTPS failing", "The reason is shown (usually a CAA record or a rate limit); the platform retries automatically."],
            ["Suspended: beyond your plan's allowance", "Suspend another domain and resume this one, or move to a larger plan."],
            ["Suspended: your plan has lapsed", "Renew the plan; the domains are served again automatically."],
            ["Custom domains are not available on this platform yet.", "They are not switched on for this (self-hosted) platform; see Availability above."],
          ]} />
        ),
      },
      {
        id: "limits",
        title: "Limits",
        body: (
          <ul className="doc-list">
            <li>IPv4 only: the name must have no AAAA record.</li>
            <li>No wildcard domains (<code>*.example.com</code>).</li>
            <li>The name must point directly at AWID, so that the certificate can be obtained.</li>
            <li>Up to 25 names per deployment, whatever the plan.</li>
          </ul>
        ),
      },
    ],
  },
  {
    slug: "deploy-plans",
    group: "AWID Deploy",
    title: "Plans and capacity",
    summary: "What each AWID Deploy plan allows, how limits are enforced, and how paid plans open.",
    sections: [
      {
        id: "plans",
        title: "Plans",
        body: (
          <>
            <p><strong>AWID Deploy is part of the paid plans: Starter, Pro and Business.</strong> The Free plan covers tunnels and the dashboard, not Deploy. Prices are monthly, in US dollars. Applicable taxes may be calculated at checkout, based on your location.</p>
            <Ref head={["Plan", "Price", "Running / saved", "Per deployment", "Custom domains"]} rows={deployPlans.map((p) => p.paid ? [
              p.name,
              `$${p.prices.USD / 100} / month`,
              `${p.limits.maxActiveDeployments} / ${p.limits.maxSavedProjects}`,
              `${p.limits.maxMemoryMb} MB, ${p.limits.maxCpuCores} CPU, ${p.limits.maxDiskMb} MB disk`,
              String(p.limits.maxCustomDomains),
            ] : [p.name, "Free", "No AWID Deploy", "-", "-"])} />
            <p>The same table, with what each plan is for, is on the <a href="/#pricing">pricing page</a>.</p>
          </>
        ),
      },
      {
        id: "enforced",
        title: "How limits work",
        body: (
          <ul className="doc-list">
            <li><strong>Running</strong> counts deployments that run now; <strong>saved</strong> counts every deployment you keep, running or stopped. Stopping one frees a running slot; deleting it frees its saved place.</li>
            <li>A deployment's memory, CPU and disk are reserved for it and must fit the plan. A request beyond a limit is refused and nothing is created or changed: nothing is ever stopped or deleted because you reached a limit, and there are no usage bills.</li>
            <li>Images are built on your machine, or by AWID after a change of a build variable when you saved your source. Up to 5 creations and 5 updates, restarts or starts per minute.</li>
            <li>Logs: the running version's live output, up to the last 5,000 lines; older output is not kept.</li>
          </ul>
        ),
      },
      {
        id: "capacity",
        title: "Access, payment and capacity",
        body: (
          <>
            <p>Paid plans open as capacity is added: the pricing page and the dashboard's <strong>Plans and billing</strong> page say which can be chosen now. A plan can also be given by the AWID team. Your current plan, its limits and your usage are shown in the dashboard.</p>
            <p>Only an <strong>active</strong> paid plan grants Deploy. Without one (the Free plan, a plan that ended or was canceled, a checkout that was never paid, or a renewal whose payment failed):</p>
            <ul className="doc-list">
              <li>nothing can be created, started, restarted, updated or reconfigured, and no image can be pushed;</li>
              <li>running deployments keep running for <strong>72 hours</strong>, with a notice on their timeline giving the time; then they are <strong>stopped, never deleted</strong>: their settings, environment variables, address and history are kept;</li>
              <li>stop and delete always stay available, and custom domains are suspended;</li>
              <li>once a paid plan is active again (for a failed renewal: once the payment is confirmed), access comes back by itself, and you start the stopped deployments again.</li>
            </ul>
          </>
        ),
      },
    ],
  },
  {
    slug: "configuration",
    group: "Reference",
    title: "Configuration",
    summary: "Choose the gateway, see the effective settings, and the environment variables.",
    sections: [
      {
        id: "gateway",
        title: "Which gateway the CLI uses",
        body: (
          <>
            <p>The CLI uses <code>https://awid.dev</code> unless you choose another gateway. It decides in this order, the same way for <code>awid login</code>, <code>awid status</code> and <code>awid http</code>:</p>
            <ol className="doc-steps">
              <li><code>--gateway &lt;url&gt;</code> on the command.</li>
              <li>The <code>AWID_GATEWAY</code> environment variable.</li>
              <li>The gateway saved with <code>awid config set gateway &lt;url&gt;</code>.</li>
              <li><code>https://awid.dev</code>.</li>
            </ol>
            <Cmd>{"awid config set gateway https://<your-gateway>"}</Cmd>
            <p>Plain <code>http://</code> is accepted only for a gateway on your own machine, such as <code>http://localhost:5018</code>.</p>
          </>
        ),
      },
      {
        id: "show",
        title: "See the effective settings",
        body: (
          <>
            <Cmd>awid config</Cmd>
            <p>It shows the configuration folder, the gateway in use with where that setting comes from, and whether a credential is present.</p>
          </>
        ),
      },
      {
        id: "environment",
        title: "Environment variables",
        body: (
          <Ref head={["Variable", "Meaning"]} rows={[
            [<code>AWID_GATEWAY</code>, "Gateway URL for this terminal or process. Overrides the saved gateway."],
            [<code>AWID_TOKEN</code>, "Access token to use, for scripts and CI. Overrides the stored login."],
            [<code>AWID_CONFIG_DIR</code>, "Folder for config.json and the stored credential."],
          ]} />
        ),
      },
      {
        id: "files",
        title: "Files",
        body: (
          <>
            <p>Settings live in <code>config.json</code> in the configuration folder: <code>%APPDATA%\AWID</code> on Windows, <code>~/.config/awid</code> on macOS and Linux, or <code>AWID_CONFIG_DIR</code> when set. The stored token is next to it (see <Link to="/docs/login#storage">Where the token is stored</Link>).</p>
            <Note>AWID used to be called MyTunnel. Settings from <code>%APPDATA%\MyTunnel</code> are copied over once, and the older <code>MYTUNNEL_*</code> variables still work; when both are set, the <code>AWID_*</code> name wins.</Note>
          </>
        ),
      },
    ],
  },
  {
    slug: "troubleshooting",
    group: "Reference",
    title: "Troubleshooting",
    summary: "What the CLI's messages for tunnels and deployments, and the gateway's error pages, mean, and what to do.",
    sections: [
      {
        id: "cli",
        title: "Messages from the CLI",
        body: (
          <Ref head={["Message", "What to do"]} rows={[
            [<code>Could not reach the gateway at …</code>, <>Check your internet connection and the gateway URL (<code>awid config</code>).</>],
            [<code>Authentication failed. Run 'awid login' or check your access token.</code>, <>The token given with <code>--token</code> or <code>AWID_TOKEN</code> is wrong, revoked or expired.</>],
            [<code>Your stored access token was not accepted (revoked or expired).</code>, <>Run <code>awid login</code> again. Until then you get a temporary tunnel.</>],
            [<code>This temporary tunnel reached its maximum duration of 2 hours.</code>, <>Run <code>awid http</code> again for a new address, or sign in for tunnels without this limit.</>],
            [<code>Your network already has 3 temporary tunnels open.</code>, <>Stop one, or run <code>awid login</code>.</>],
            [<code>Too many temporary tunnels were started from your network in the last hour.</code>, <>Wait, or run <code>awid login</code>.</>],
            [<code>This gateway is serving the maximum number of temporary tunnels.</code>, <>Try again later, or run <code>awid login</code>.</>],
            [<code>This gateway supports protocol versions …; update the CLI.</code>, <>Run the install command again to upgrade.</>],
            [<code>The subdomain '…' is in use.</code>, <>See <Link to="/docs/subdomains#errors">Custom subdomains</Link>.</>],
          ]} />
        ),
      },
      {
        id: "visitors",
        title: "Errors your visitors may see",
        body: (
          <Ref head={["Status", "Meaning"]} rows={[
            ["404 tunnel_not_found", <>No tunnel is online with that name. Start it with <code>awid http &lt;port&gt;</code>.</>],
            ["502 tunnel_request_failed", <>The CLI could not reach your app: it is not running, or listens on another port. The CLI prints <code>Could not reach the local application at …</code>.</>],
            ["502 tunnel_disconnected", "The tunnel disconnected before the response was complete."],
            ["504 tunnel_timeout", <>Your app did not start responding within 30 seconds, or within the CLI's <code>--timeout</code>.</>],
            ["413 request_too_large", "The request body is over 10 MiB."],
            ["429 tunnel_rate_limited", "The tunnel received more requests per minute than its limit."],
            ["429 too_many_concurrent_requests", "The tunnel has too many requests in flight at once."],
            ["501 websocket_not_supported", "The page tried to open a WebSocket through the tunnel (for example hot reload). This is not supported yet."],
          ]} />
        ),
      },
      {
        id: "deploy",
        title: "Messages from awid deploy",
        body: (
          <Ref head={["Message", "What to do"]} rows={[
            [<code>Paid plan required</code>, <>AWID Deploy needs an active Starter, Pro or Business plan, and the account has none (the Free plan, or a plan that ended). Choose one in the dashboard's <strong>Plans and billing</strong>.</>],
            [<code>Payment required</code>, <>The plan's renewal payment failed. Update the payment method in <strong>Plans and billing</strong>; access comes back by itself once the payment is confirmed.</>],
            [<code>AWID Deploy needs an active Starter, Pro or Business subscription.</code>, <>The same, when <code>awid deploy push</code> asks for a push credential.</>],
            [<code>No awid.toml found in the current directory.</code>, <>Run <code>awid deploy init</code>, or run the command from the project root.</>],
            [<code>No deployment named '…' (the name in awid.toml).</code>, <>Run <code>awid deploy push</code> to create it, or <code>awid deploy list</code> to see yours, then pass the id.</>],
            [<code>An update of '…' is already in progress. Nothing was built or pushed.</code>, <>Wait until <code>awid deploy status</code> no longer shows <code>updating</code>, then push again.</>],
            [<code>'docker build' failed (exit …).</code>, "The build failed on your machine: read Docker's output above it. Check that Docker is running."],
            [<code>… deployments are named '…'</code>, <>Nothing was done. Use the id (<code>awid deploy status &lt;id&gt;</code>) and delete the ones you do not need.</>],
            [<code>This push would REMOVE … environment variable(s)</code>, <>awid.toml has an <code>[env]</code> section that does not list them. Add them, remove the section, or confirm.</>],
            [<code>Custom domains are not available on this platform yet.</code>, <>Custom domains are not switched on for this platform; the deployment keeps its awid.tech address. See <Link to="/docs/custom-domains">Custom domains</Link>.</>],
          ]} />
        ),
      },
      {
        id: "deploy-status",
        title: "A deployment that does not stay running",
        body: (
          <ul className="doc-list">
            <li><strong>An update was rolled back.</strong> The new version did not answer its health path with a success status within 45 seconds. Check that it listens on the <code>port</code> in awid.toml and that <code>health_check_path</code> answers, then push again.</li>
            <li><strong><code>failed</code> or <code>crashlooping</code>.</strong> Read <code>awid deploy logs &lt;id&gt;</code> and the last error in <code>awid deploy status</code>. A missing runtime variable (for example <code>SECRET_KEY_BASE</code> or <code>APP_KEY</code>) is a common cause: set it with <code>awid deploy env set</code>.</li>
            <li><strong>A value above your plan is refused.</strong> Lower <code>memory</code>, <code>cpu</code> or <code>disk</code> in awid.toml, or see <Link to="/docs/deploy-plans">Plans and capacity</Link>.</li>
            <li><strong>Values for the browser are missing.</strong> <code>NEXT_PUBLIC_*</code> and <code>VITE_*</code> are build-time values: put them under <code>[build.args]</code> and push again.</li>
          </ul>
        ),
      },
      {
        id: "login",
        title: "Login problems",
        body: (
          <ul className="doc-list">
            <li><strong>The browser did not open.</strong> Use the <code>Open …</code> line the CLI prints, or run <code>awid login --no-browser</code>.</li>
            <li><strong>"That code is unknown, expired or already used."</strong> The request expired or was answered. Run <code>awid login</code> again.</li>
            <li><strong>"The login request was denied."</strong> Someone chose Deny on the approval page. Run <code>awid login</code> again and approve it.</li>
          </ul>
        ),
      },
      {
        id: "dev-servers",
        title: "Development servers",
        body: (
          <ul className="doc-list">
            <li><strong>Hot reload does not connect.</strong> WebSocket upgrades through a tunnel return 501. The page still loads; reload it by hand after changes.</li>
            <li><strong>The dev server rejects the host name.</strong> Some servers only answer requests for <code>localhost</code>. Allow the tunnel's host name in its settings (for example Vite's <code>server.allowedHosts</code>).</li>
            <li><strong>Your app uses HTTPS locally.</strong> Add <code>--https</code>, and make sure your machine trusts its certificate.</li>
          </ul>
        ),
      },
      {
        id: "macos-linux",
        title: "macOS and Linux",
        body: (
          <ul className="doc-list">
            <li><strong>awid: command not found after install.</strong> The installer updated your shell startup file but the current terminal has not reloaded it. Open a new terminal, or run the <code>source</code> command the installer printed (for example <code>source ~/.zshrc</code>).</li>
            <li><strong>macOS: Gatekeeper warning about an unverified developer.</strong> Gatekeeper blocked the binary because it does not carry an Apple Developer signature. Run <code>xattr -d com.apple.quarantine ~/.local/bin/awid</code> once to remove the quarantine flag, then run <code>awid --version</code> again.</li>
            <li><strong>Unsupported operating system or architecture.</strong> AWID supports Linux and macOS on x64 and ARM64. Run <code>uname -s</code> and <code>uname -m</code> to check your system.</li>
          </ul>
        ),
      },
    ],
  },
  {
    slug: "security",
    group: "Reference",
    title: "Security",
    summary: "What AWID protects, and what remains up to you.",
    sections: [
      {
        id: "public",
        title: "A tunnel is public",
        body: (
          <Note tone="warning">Anyone who has a tunnel's address can reach your app while the tunnel runs. Do not expose admin panels, debug endpoints or data you would not publish. Stop the tunnel when you are done.</Note>
        ),
      },
      {
        id: "credentials",
        title: "Credentials",
        body: (
          <ul className="doc-list">
            <li>Access tokens are stored on the server only as SHA-256 hashes, and are shown to you once. Passwords are stored as salted PBKDF2 hashes.</li>
            <li>On Windows the CLI keeps its token encrypted with DPAPI for your user; elsewhere in a file only your user can read.</li>
            <li>Browser login never sends your password through the terminal: you approve the CLI in a signed-in browser.</li>
            <li>Revoking a token in the dashboard disconnects the tunnels that use it.</li>
          </ul>
        ),
      },
      {
        id: "transport",
        title: "Connections",
        body: (
          <ul className="doc-list">
            <li>The CLI verifies the gateway's TLS certificate, and refuses plain <code>http://</code> for any gateway that is not on your own machine.</li>
            <li>The CLI forwards only to <code>localhost</code> on the port you give it, rebuilding every request against that origin, so a tunnel cannot reach other machines.</li>
            <li>Tunnel addresses only ever reach the CLI: they never fall through to the AWID dashboard or API.</li>
          </ul>
        ),
      },
      {
        id: "deployments",
        title: "Deployments",
        body: (
          <ul className="doc-list">
            <li>A deployment runs only an image from your own namespace in the platform's registry, pinned by digest: never a tag, another registry or another user's image.</li>
            <li><code>awid deploy push</code> uses a short-lived registry credential issued for that push only, kept in a temporary Docker configuration and revoked when the push ends. <code>awid deploy registry revoke</code> revokes it at once.</li>
            <li>Environment variables are stored encrypted. Secret values are never shown again, by the CLI or the dashboard, and never travel on the command line.</li>
            <li>Generated Dockerfiles run your app as a non-root user. Build secrets are given to the build as BuildKit secrets and never enter the image.</li>
            <li>A deployment's address is public: anyone can reach it, as with a tunnel. Protect what needs protecting inside your app.</li>
          </ul>
        ),
      },
      {
        id: "dashboard",
        title: "Your account",
        body: (
          <ul className="doc-list">
            <li>Dashboard sessions use an HttpOnly, SameSite=Strict, host-only cookie, so pages served from tunnel addresses cannot read it.</li>
            <li>Sessions are checked on every request: signing out, or changing your password, which signs out your other browser sessions, takes effect at once.</li>
            <li>Sign-ins, CLI logins and token changes are listed under <Link to="/dashboard/account">Account</Link>. If you see something you did not do, change your password and revoke your tokens.</li>
          </ul>
        ),
      },
    ],
  },
  {
    slug: "limits",
    group: "Reference",
    title: "Limits and platforms",
    summary: "What AWID Tunnel and AWID Deploy support today, and their current limits.",
    sections: [
      {
        id: "limits",
        title: "Limits",
        body: (
          <Ref head={["Limit", "Value"]} rows={[
            ["Protocol", "HTTP and HTTPS requests. WebSocket upgrades through a tunnel return 501. HTTP trailers are not forwarded."],
            ["Request body", "10 MiB"],
            ["Response body", "100 MiB"],
            ["Time to start responding", "30 seconds at the gateway; the CLI waits 60 seconds by default (--timeout)."],
            ["Tunnels per account", "5 at once"],
            ["Requests per tunnel", "1,200 per minute and 64 in flight (temporary tunnels: 300 and 16)"],
            ["Active access tokens", "50 per account"],
            ["Temporary tunnels", <>2 hours; see <Link to="/docs/temporary-tunnels#limits">Temporary tunnels</Link></>],
          ]} />
        ),
      },
      {
        id: "deploy-limits",
        title: "AWID Deploy limits",
        body: (
          <Ref head={["Limit", "Value"]} rows={[
            ["Deployments, memory, CPU, disk, custom domains", <>By plan; see <Link to="/docs/deploy-plans">Plans and capacity</Link></>],
            ["Image", "linux/amd64, pinned by digest, from your namespace in the platform's registry"],
            ["Health check", "A new version has 45 seconds to answer its health path, or it is rolled back"],
            ["Environment variables", "128 per deployment"],
            ["Logs", "The running version's last 5,000 lines (awid deploy logs --tail, 100 by default)"],
            ["Changes", "Up to 5 creations and 5 updates, restarts or starts per minute"],
          ]} />
        ),
      },
      {
        id: "platforms",
        title: "Supported platforms",
        body: (
          <Ref head={["Platform", "Support"]} rows={[
            ["Windows 10 and 11, x64", "Installer and release builds."],
            ["Windows 11 on ARM", "The x64 build, under emulation."],
            ["macOS 10.15 or later, Intel (x64)", "Installer and release builds."],
            ["macOS 10.15 or later, Apple Silicon (ARM64)", "Installer and release builds."],
            ["Linux x64", "Installer and release builds. glibc 2.17 or later required."],
            ["Linux ARM64", "Installer and release builds. glibc 2.17 or later required."],
          ]} />
        ),
      },
      {
        id: "not-yet",
        title: "Not available yet",
        body: (
          <ul className="doc-list">
            <li>Raw TCP tunnels: AWID forwards HTTP only.</li>
            <li>WebSocket upgrades through a tunnel.</li>
                        <li>Email verification and password reset exist, but work only where email delivery is switched on for the service.</li>
          </ul>
        ),
      },
      {
        id: "availability",
        title: "Availability",
        body: <p>Free during the public preview: AWID Tunnel is currently available at no charge, and AWID Deploy runs on the paid plans. Usage limits and availability may change as the service evolves. See <Link to="/docs/deploy-plans">Plans and capacity</Link>.</p>,
      },
    ],
  },
];

export function findDoc(slug: string): DocPage | undefined {
  return docPages.find((p) => p.slug === slug);
}

export const docPath = (page: DocPage, section?: string) => `/docs${page.slug ? `/${page.slug}` : ""}${section ? `#${section}` : ""}`;
