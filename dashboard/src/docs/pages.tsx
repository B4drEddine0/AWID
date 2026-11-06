import type { ReactNode } from "react";
import { Link } from "react-router-dom";
import { installCommand, installCommandUnix } from "../routes";
import { Cmd, Note, Output, Ref } from "./blocks";

// Every command, option, message and default here comes from the CLI (Awid.Cli/CliApp.cs), the gateway
// (Awid.Gateway) and README.md. Change this text together with the product, never ahead of it.

export interface DocSection { id: string; title: string; body: ReactNode }
export interface DocPage { slug: string; title: string; summary: string; sections: DocSection[] }

const installVersion = "& ([scriptblock]::Create((irm https://awid.dev/install.ps1))) -Version 0.1.4";
const uninstall = "& ([scriptblock]::Create((irm https://awid.dev/install.ps1))) -Uninstall";
const installVersionUnix = "curl -sSfL https://awid.dev/install.sh | sh -s -- -v 0.1.4";

export const docPages: DocPage[] = [
  {
    slug: "",
    title: "Introduction",
    summary: "What AWID is and how a request reaches the app on your machine.",
    sections: [
      {
        id: "what-is-awid",
        title: "What AWID is",
        body: (
          <>
            <p>AWID gives an app running on your machine a public HTTPS address. You run <code>awid http 3000</code>, and anyone with the printed URL reaches your app on port 3000, without you opening ports, changing your router or deploying anything.</p>
            <p>It is made of two parts: the <code>awid</code> command-line tool on your machine, and the AWID gateway at <code>awid.dev</code>, which receives the public traffic. The dashboard on this site manages your account, tunnels, reserved subdomains and access tokens.</p>
          </>
        ),
      },
      {
        id: "how-it-works",
        title: "How a request reaches your machine",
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
        title: "Two ways to use it",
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
          <p>Continue with <Link to="/docs/installation">Installation</Link>, then <Link to="/docs/tunnels">Starting and stopping tunnels</Link>.</p>
        ),
      },
    ],
  },
  {
    slug: "installation",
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
        id: "verify",
        title: "Check the installation",
        body: (
          <>
            <Cmd>awid --version</Cmd>
            <Output>{"awid 0.1.4 (protocol 1)"}</Output>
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
            <Cmd>{"Get-FileHash .\\awid-0.1.4-win-x64.zip -Algorithm SHA256"}</Cmd>
            <p>On Linux and macOS, use <code>sha256sum</code> or <code>shasum -a 256</code>. If the checksum matches, extract the binary to any folder on your <code>PATH</code>. On macOS, also run <code>xattr -d com.apple.quarantine</code> on the extracted binary before running it.</p>
          </>
        ),
      },
      {
        id: "upgrade",
        title: "Upgrade, pin a version or uninstall",
        body: (
          <>
            <p>Running the install command again upgrades to the latest release. Stop any running <code>awid</code> first (Ctrl+C): Windows does not allow replacing a running executable.</p>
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
    slug: "configuration",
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
    title: "Troubleshooting",
    summary: "What the CLI and the gateway's error pages mean, and what to do.",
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
    title: "Limits and platforms",
    summary: "What AWID supports today, and its current limits.",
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
            <li>Email verification and password reset for accounts.</li>
          </ul>
        ),
      },
      {
        id: "availability",
        title: "Availability",
        body: <p>Free during the public preview. AWID is currently available at no charge. Usage limits and availability may change as the service evolves.</p>,
      },
    ],
  },
];

export function findDoc(slug: string): DocPage | undefined {
  return docPages.find((p) => p.slug === slug);
}

export const docPath = (page: DocPage, section?: string) => `/docs${page.slug ? `/${page.slug}` : ""}${section ? `#${section}` : ""}`;
