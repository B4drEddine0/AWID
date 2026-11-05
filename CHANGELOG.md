# Changelog

Releases of the AWID CLI. Each version is published from a `v<version>` tag as `awid-<version>-win-x64.zip`
with its `.sha256` checksum (see "Releasing a new CLI version" in `README.md`).

## Unreleased

### Website and dashboard

These ship with the gateway, not with the CLI; the CLI is unchanged.

* A public landing page at `/` and user documentation at `/docs`: installation, login, tunnels, temporary
  tunnels, subdomains and projects, access tokens and CI, configuration, troubleshooting, security, and limits.
* The dashboard moved to `/dashboard`. Old addresses such as `/tokens` redirect there; `/activate` (browser
  login for `awid login`), `/login` and `/register` keep their paths.
* A redesigned dashboard: responsive navigation with a phone menu, inline confirmations instead of browser
  dialogs, the access token behind each tunnel, light, dark and system themes, and self-hosted fonts.
* The Tunnels page stops refreshing while the browser tab is hidden.
* The landing page is an interactive 3D demo (three.js, loaded after the page): type `awid http 3000` on a
  simulated laptop and open the address from a visitor's phone. It is a simulation; nothing connects to the
  visitor's machine. A scroll-through of five commands (install to CI) follows.
* One theme for the whole site: plum and apricot, Space Grotesk and IBM Plex Mono (both OFL, self-hosted),
  dark and warm-light variants.
* The sign-in page has a "Forgot password?" note: password reset is not available yet, and the note says so.
* Favicons for all platforms, a social preview image, a description, `robots.txt` and `sitemap.xml`.

## 0.1.1

### Changed

* **The CLI now uses the AWID gateway at `https://awid.dev` by default.** Before, it fell back to a local
  development gateway at `http://localhost:5018`. New users can run `awid login` or `awid http 3000` without
  configuring a gateway first. Without logging in, `awid http` gets a temporary tunnel with a random name;
  run `awid login` first for a subdomain of your choice.

The gateway is chosen in this order, the same way for `awid login`, `awid status` and `awid http`:

1. `--gateway <url>`
2. `AWID_GATEWAY` (the older `MYTUNNEL_GATEWAY` still works; `AWID_GATEWAY` wins when both are set)
3. The gateway saved with `awid config set gateway <url>`
4. `https://awid.dev`

`awid config` shows which gateway is in use and where it comes from.

### Upgrading

* **A gateway saved with `awid config set gateway`, or set through `AWID_GATEWAY`, keeps working unchanged.**
* **Local development:** if you ran a local gateway and relied on the old default, point the CLI at it explicitly:

  ```powershell
  $env:AWID_GATEWAY = 'http://localhost:5018'          # this terminal only
  awid config set gateway http://localhost:5018        # saved
  awid http 5019 --gateway http://localhost:5018       # one command
  ```

  Plain `http://` is still accepted only for localhost and other loopback addresses.

No gateway, protocol or tunnel behaviour changed in this release.

## 0.1.0

First release of the Windows x64 CLI (`awid.exe`) and its installer, `install.ps1`.
