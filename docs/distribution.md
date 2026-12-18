# CLI distribution

Users install and update the CLI from `awid.dev`, or through a package manager that installs the same release files ("Package managers" below):

```powershell
# Windows (PowerShell)
irm https://awid.dev/install.ps1 | iex
```

```sh
# Linux / macOS
curl -sSfL https://awid.dev/install.sh | sh
```

A tag `vX.Y.Z` builds the release on GitHub (`.github/workflows/release.yml`), which creates a GitHub Release with the
archives and their checksums. The copy users install from lives in Azure Blob Storage (a public-read `releases` container,
anonymous reads of single files only, no listing, shared keys disabled) and is served under `https://awid.dev`.

## How a release reaches users

1. Pushing a tag `vX.Y.Z` runs `.github/workflows/release.yml`: tests, builds for all five target platforms
   (`win-x64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`), and a private GitHub Release with ten
   files — the archive and its `.sha256` for each platform.
2. When that run succeeds, `.github/workflows/publish-release.yml` starts (`workflow_run`). GitHub runs it as it is
   on `main`, in the context of `main`, never the tagged commit's copy. It:
   1. Re-checks the upstream run through GitHub's API: `release.yml` of this repository (workflow id and path), a
      `push` that concluded `success`, for this tag's commit; the tag is on `main`; the GitHub Release is published
      (not a draft), has the right prerelease flag, and holds exactly the ten expected files, all uploaded by GitHub
      Actions during that upstream run and unchanged since.
   2. Downloads the ten files from that release by tag (never from a URL given as input), checks the checksums and
      the digests GitHub recorded for each asset, then checks its own OIDC token (subject, `ref`, `event_name`, and
      `workflow_ref` = this file on `main`) before signing in to Azure.
   Then it runs `Awid.Release` (`awid-release publish`):
   1. Checks the downloaded files again.
   2. Checks everything before uploading: version and tag agree, each `.sha256` line names the archive and matches
      it, the zip holds exactly `awid.exe`, each tar.gz holds exactly `awid` (with the execute bit set),
      `install.ps1` and `install.sh` are ASCII. A broken release uploads nothing.
   3. Uploads `v/X.Y.Z/` (archives, checksums, the installers, then `manifest.json` last). Each file is created only
      if it does not exist; an existing file must be byte-for-byte identical or the publish stops. Published files
      are never replaced.
   4. Reads every file back anonymously (and through `awid.dev`, once `RELEASES_PUBLIC_URL` is set) and compares it.
   5. Only for a stable release newer than the one in `latest.json` (Semantic Versioning precedence, so `0.1.10` is
      newer than `0.1.9` and `1.0.0` newer than `1.0.0-rc.2`): replaces `install.ps1` and `install.sh`, then
      `latest.json`, each with an ETag condition so a concurrent change is never overwritten. Older releases and
      prereleases never touch them. Any failure leaves `latest.json` on the previous release.
3. Caddy serves `https://awid.dev/install.ps1`, `https://awid.dev/install.sh`, and `https://awid.dev/releases/*`
   from the container (exact `awid.dev` host only; on tunnel subdomains these paths belong to the developer's app).
   The gateway answers 404 for them, so a misrouted request never returns the dashboard's HTML to `irm | iex` or
   `curl | sh`.

To publish an existing release again (backfill, or a retry after a failure): Actions → **Publish release to
awid.dev** → Run workflow, branch `main` → the tag. The same checks apply (a successful `release.yml` run must exist
for the tag's commit). It is safe to repeat. It publishes the installers from `main`. Started from any other branch
it does nothing: the job is skipped, and its token's subject would not be trusted by Azure anyway.

### Publishing without the workflow

`publish-release.yml` runs only when the repository's Actions variables `RELEASES_STORAGE_ACCOUNT`, `AZURE_CLIENT_ID` and
`AZURE_TENANT_ID` are set (OIDC to an identity whose role covers the releases container only). Until they are, publish by hand
with the same tool and the same checks, from the files of the GitHub Release (never from a local build of a different commit):

```bash
# a machine with the .NET 10 SDK and the Azure CLI, signed in with an account that has Storage Blob Data Contributor on the
# storage account (nothing else); the repository checked out at the release tag
gh release download vX.Y.Z -R <owner>/<repo> -D dist      # or download the ten files from the release page
(cd dist && sha256sum --check --strict *.sha256)
export AWID_STORAGE_TOKEN=$(az account get-access-token --resource https://storage.azure.com --query accessToken -o tsv)
dotnet run --project Awid.Release -c Release -- publish --tag vX.Y.Z --dist dist \
  --installer install.ps1 --installer-sh install.sh \
  --container-url https://<storage-account>.blob.core.windows.net/releases --public-url https://awid.dev/releases
unset AWID_STORAGE_TOKEN
```

The token is never printed. `Awid.Release` performs every check listed above (versions, checksums, archive contents, ASCII
installers, create-only uploads, read-back, `latest.json` last).

## Layout of the `releases` container

| Blob | Cache-Control | Written |
|---|---|---|
| `install.ps1` | `no-cache` | when a release becomes latest |
| `install.sh` | `no-cache` | when a release becomes latest |
| `latest.json` | `no-cache` | last, when a release becomes latest |
| `v/X.Y.Z/awid-X.Y.Z-win-x64.zip` | `public, max-age=31536000, immutable` | once |
| `v/X.Y.Z/awid-X.Y.Z-win-x64.zip.sha256` | same | once |
| `v/X.Y.Z/awid-X.Y.Z-linux-x64.tar.gz` | same | once |
| `v/X.Y.Z/awid-X.Y.Z-linux-x64.tar.gz.sha256` | same | once |
| `v/X.Y.Z/awid-X.Y.Z-linux-arm64.tar.gz` | same | once |
| `v/X.Y.Z/awid-X.Y.Z-linux-arm64.tar.gz.sha256` | same | once |
| `v/X.Y.Z/awid-X.Y.Z-osx-x64.tar.gz` | same | once |
| `v/X.Y.Z/awid-X.Y.Z-osx-x64.tar.gz.sha256` | same | once |
| `v/X.Y.Z/awid-X.Y.Z-osx-arm64.tar.gz` | same | once |
| `v/X.Y.Z/awid-X.Y.Z-osx-arm64.tar.gz.sha256` | same | once |
| `v/X.Y.Z/install.ps1` | same | once (the installer published with that release) |
| `v/X.Y.Z/install.sh` | same | once (the installer published with that release) |
| `v/X.Y.Z/manifest.json` | same | once, after the other files of the version |

`manifest.json` and `latest.json`:

```json
{
  "schema": 1,
  "version": "0.1.1",
  "tag": "v0.1.1",
  "prerelease": false,
  "files": [
    { "name": "awid-0.1.1-linux-arm64.tar.gz", "os": "linux",   "arch": "arm64", "size": 27262976, "sha256": "<64 hex>" },
    { "name": "awid-0.1.1-linux-x64.tar.gz",   "os": "linux",   "arch": "x64",   "size": 28311552, "sha256": "<64 hex>" },
    { "name": "awid-0.1.1-osx-arm64.tar.gz",   "os": "darwin",  "arch": "arm64", "size": 30408704, "sha256": "<64 hex>" },
    { "name": "awid-0.1.1-osx-x64.tar.gz",     "os": "darwin",  "arch": "x64",   "size": 29360128, "sha256": "<64 hex>" },
    { "name": "awid-0.1.1-win-x64.zip",         "os": "windows", "arch": "x64",   "size": 31457280, "sha256": "<64 hex>" }
  ]
}
```

The files array is sorted alphabetically by name. The manifest names files, never URLs: both installers build every
URL from `https://awid.dev/releases`, the version and the file name, and require the manifest's checksum and size to
agree with the `.sha256` file and the download.

## Package managers

Every channel installs the files of the GitHub Release that `release.yml` built (the same bytes `publish-release.yml` copies to `awid.dev`); nothing is built twice.

| Channel | Users run | File in this repository | Published by |
|---|---|---|---|
| Scoop | `scoop bucket add awid https://github.com/B4drEddine0/AWID`, `scoop install awid` | `bucket/awid.json` | the commit on `main` |
| Homebrew | `brew tap B4drEddine0/awid https://github.com/B4drEddine0/AWID`, `brew install B4drEddine0/awid/awid` | `Formula/awid.rb` | the commit on `main` |
| WinGet | `winget install B4drEddine0.AWID` | `packaging/winget/*.yaml` | a pull request to [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs), merged by Microsoft |
| NuGet (.NET tool) | `dotnet tool install --global AWID` | `Awid.Cli/Awid.Cli.csproj` (`PackAsTool`, `PackageId` AWID) | `dotnet nuget push` with NuGet trusted publishing |

`packaging/update-manifests.sh <version> [--verify-downloads]` writes the Scoop, Homebrew and WinGet files from the release's published `.sha256` files; with
`--verify-downloads` it also downloads every archive from GitHub and from `awid.dev` and checks both against them. Stable releases only.

`.github/workflows/package-managers.yml` runs after "Publish release to awid.dev" succeeds (or by hand for a tag, from `main`):

1. generates the files for the release in `latest.json`, verifying every download;
2. installs, runs (`awid --version` must report the release) and uninstalls with Scoop (Windows), Homebrew (macOS ARM64 and Intel, Linux x64 and ARM64) and the
   .NET tool (Linux, Windows, macOS; packed from the release's own tag), and checks the WinGet archive layout and checksum;
3. only if all of that passes: commits the files to `main`, pushes the NuGet package when the `NUGET_USER` variable is set (trusted publishing: a short-lived key
   from GitHub's OIDC token, no stored key), and submits the WinGet update with `wingetcreate` when the `WINGET_TOKEN` secret exists.

When a release is published to `awid.dev` by hand ("Publishing without the workflow"), the publish workflow is skipped and so is this trigger: start
`package-managers.yml` by hand afterwards (`gh workflow run package-managers.yml -f tag=v<version>`).

A pull request that touches these files runs steps 1 and 2 and also fails if the committed files differ from what the script generates.

One-time setup, by the repository owner:

- **NuGet:** on nuget.org, add a trusted publishing policy (Account → Trusted Publishing) for owner `B4drEddine0`, repository `AWID`, workflow file
  `package-managers.yml`; then set the repository variable `NUGET_USER` to the nuget.org user name. Releases up to 0.2.5 pack as `Awid.Cli` and are not
  published; the first NuGet version is the first release after the rename.
- **WinGet:** the first version is submitted by hand (`packaging/winget`); after Microsoft merges it, `wingetcreate update` can submit later versions. It needs a
  classic personal access token with the `public_repo` scope as the `WINGET_TOKEN` repository secret (wingetcreate opens the pull request from a fork of
  winget-pkgs in that account).
- **Homebrew one-command install:** `brew install B4drEddine0/awid/awid` without the `brew tap` line needs a repository named exactly `homebrew-awid`
  (Homebrew maps `user/name` to `github.com/user/homebrew-name`). Without it, the two-line form above works from this repository.

## Updating the CLI (`awid update`, from CLI 0.2.0)

```
awid update                      # install the newest stable release (latest.json)
awid update --check              # only report the installed and the latest version
awid update --version 0.2.0      # install that release (also an older one, or a prerelease asked for by name)
```

It reads the same public files as the installers (`https://awid.dev/releases`); no account, token, gateway or Deploy API is involved. `Awid.Cli/Update/`:

1. **Installation method.** Only the self-contained single-file executable the installers put in place updates itself. A .NET tool install (`dotnet tool install -g AWID`) is
   told to run `dotnet tool update --global AWID`; a WinGet, Scoop or Homebrew copy is told that manager's update command, and a copy under another package manager's folder (`/usr/bin`, Nix, Snap) to use that manager; a development build to
   rebuild. `--check` works for all of them. An executable reached through a symbolic link is replaced at its real location (the link stays).
2. **Platform.** `win-x64` (also on Windows 11 on ARM, through emulation), `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`; anything else is refused with the reason.
3. **Release.** `latest.json` (a release marked prerelease is never installed from it) or `v/<version>/manifest.json`: schema 1, the version asked for, exactly one file
   `awid-<version>-<rid>.<zip|tar.gz>` for this machine with a 64-hex SHA-256 and a plausible size. Every URL is built from the fixed base, the version and the file name.
4. **Permissions first.** The executable's folder must be writable by this account; otherwise nothing is downloaded and the user is told to use the account that installed it.
   An exclusive lock file in that folder (`.awid-update.lock`, removed afterwards) keeps two updates of one installation from interleaving. The manifest and checksum
   requests time out after 30 seconds; the archive download after 10 minutes.
5. **Download and verify** into a new temporary folder (removed whatever happens): the `.sha256` file must name the archive and agree with the manifest; the download may not
   exceed the published size and must reach it exactly (an interrupted download is detected); its SHA-256 must match. Only then is the archive opened: it must hold exactly
   one regular file, `awid.exe` or `awid`, at its root (no paths, links or other files).
6. **First run, after verification only:** the extracted executable must report the expected version with `--version`. Nothing downloaded is executed before step 5 succeeds.
7. **Replace.** The new executable is copied next to the current one (same folder, the current file's permissions, its hash checked again); the current one is renamed to
   `awid.old` / `awid.exe.old` (a running executable can be renamed, also on Windows); the new one takes its name and must report the expected version in place. Any failure
   from the rename on puts the previous executable back (and says so); if even that is impossible, the message names the backup to restore by hand. The previous version stays as
   the `.old` file until the next update.

**Signatures:** the releases carry no signatures yet (see "Integrity, and its limit"); the updater relies on the same checks as the installers. Signing (Authenticode, Apple
notarization, or a detached signature over `manifest.json`) would be verified at step 5 once the release workflow produces it.

Exit codes: `0` success (also "already up to date" and every `--check`), `1` error (nothing changed unless the message says otherwise), `2` usage.

## macOS Gatekeeper

The macOS builds are unsigned. Gatekeeper will block the binary on first run with a message that awid cannot be
opened because it is from an unidentified developer. The installer prints a note:

```sh
xattr -d com.apple.quarantine ~/.local/bin/awid
```

Or allow it in **System Settings → Privacy & Security**. Authenticode signing for Windows and Apple code signing
with notarization for macOS are the natural next step once the product is public.

## Access

* **Anonymous reads:** the `releases` container only (access level *Blob*: files can be read by name, the container
  cannot be listed). It is the only container in a storage account used for nothing else.
* **Writes:** one Microsoft Entra application, signed in from GitHub Actions with OIDC. Its single (standard, not
  flexible) federated credential trusts issuer `https://token.actions.githubusercontent.com`, audience
  `api://AzureADTokenExchange` and subject `repo:B4drEddine0@125462180/AWID@<repository-id>:ref:refs/heads/main`:
  jobs running in the context of `main` only. This is GitHub's immutable subject format (owner and repository names
  with their numeric ids), which GitHub uses for repositories created or renamed after 2026-07-15; this repository
  is both. `125462180` is the owner's id; run **OIDC preflight** (`.github/workflows/oidc-preflight.yml`, from
  `main`) to read the exact subject, repository id included, before creating the credential. Tag runs
  (`ref:refs/tags/...`), other branches and pull requests get other subjects and are refused.
  Only the publish job of `publish-release.yml` may request a token Azure accepts (`id-token: write`; a test
  enforces this across all workflows). The preflight also requests one, but for the audience `awid-oidc-preflight`,
  which Azure does not accept, and it shows only `iss`, `sub`, `aud`, `ref`, `event_name` and `workflow_ref`. The
  identity's only role is *Storage Blob Data Contributor* on the `releases` container. There is no client
  secret, account key or SAS token anywhere; shared key access is disabled on the account.
* **Trust boundary:** Azure trusts any job on `main`, and GitHub Free has no branch protection for private
  repositories, so anyone who can push to `main` can publish. Keep write access to the repository limited to
  people trusted with releases. The publish job's `workflow_ref` check limits sign-in to its own file in normal
  operation; it is not an Azure-side control.
* **GitHub configuration** (repository variables, not secrets; no deployment environment): `AZURE_CLIENT_ID`,
  `AZURE_TENANT_ID`, `RELEASES_STORAGE_ACCOUNT`, and `RELEASES_PUBLIC_URL` (`https://awid.dev/releases`) once Caddy
  serves it.
* **Server:** `RELEASES_ORIGIN=<account>.blob.core.windows.net` in `deploy/.env` (not a secret). Unset, the two
  distribution paths answer 502 and nothing else is affected.

## Integrity, and its limit

Each archive is checked against its `.sha256`, against the manifest, and by size; the zip must hold only `awid.exe`
and each tar.gz must hold only `awid` (with the execute bit set), whose reported version must match. This catches
corrupted, truncated and mismatched downloads. All of these come from the same storage account, so they do not
protect against someone who can write to it: that is what the narrow role and OIDC-only access are for. Signing
`awid.exe` (Authenticode) and notarizing the macOS binaries would be the next step.
