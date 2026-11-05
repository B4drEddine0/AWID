<#
.SYNOPSIS
    Installs the AWID CLI (awid.exe) for the current Windows user.

.DESCRIPTION
    Downloads an AWID CLI release from https://awid.dev/releases, checks it against the SHA-256 checksum
    published with that release, installs it as awid.exe in %LOCALAPPDATA%\AWID\bin and adds that folder
    to your user PATH. It never asks for administrator rights and only ever writes awid.exe into the
    install folder.

    Install or upgrade to the latest release:
        irm https://awid.dev/install.ps1 | iex

    With options (a specific version, or uninstall):
        & ([scriptblock]::Create((irm https://awid.dev/install.ps1))) -Version 0.1.0
        & ([scriptblock]::Create((irm https://awid.dev/install.ps1))) -Uninstall

.PARAMETER Version
    Install this release (for example 0.1.0) instead of the latest one.

.PARAMETER InstallDir
    Folder for awid.exe. Defaults to %LOCALAPPDATA%\AWID\bin.

.PARAMETER Uninstall
    Remove awid.exe and its PATH entry. Settings and the stored token in %APPDATA%\AWID are kept.
#>
param(
    [string] $Version,
    [string] $InstallDir,
    [switch] $Uninstall
)

# Everything runs in a child scope so that 'irm | iex' does not leave functions or preference changes behind
# in your session. The only lasting changes are awid.exe, the user PATH entry and $env:Path of this session.
& {
    param([string] $Version, [string] $InstallDir, [bool] $Uninstall)

    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'   # the progress bar makes Invoke-WebRequest very slow on Windows PowerShell

    # The only place this script downloads from: v/<version>/ holds each release, latest.json names the
    # newest stable one.
    $ReleasesBase = 'https://awid.dev/releases'
    $ExeName = 'awid.exe'
    $ProductName = 'AWID CLI'                # Product in the executable's version resource (Awid.Cli.csproj)
    $Headers = @{ 'User-Agent' = 'awid-installer'; 'Accept' = 'application/json' }

    function Write-Step([string] $Message) { Write-Host "==> $Message" -ForegroundColor Cyan }

    function Get-SupportedArchitecture {
        if ($env:OS -ne 'Windows_NT') {
            throw 'This installer is for Windows. On Linux or macOS, build the CLI from source (see the README).'
        }
        if ([Environment]::OSVersion.Version.Major -lt 10) {
            throw 'AWID needs Windows 10 or later.'
        }

        # A 32-bit PowerShell on 64-bit Windows reports x86 here and the real architecture in PROCESSOR_ARCHITEW6432.
        $arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
        switch ($arch) {
            'AMD64' { return 'x64' }
            'ARM64' {
                if ([Environment]::OSVersion.Version.Build -lt 22000) {
                    throw 'There is no ARM64 build yet, and Windows 10 on ARM cannot run the x64 build. Windows 11 is required.'
                }
                Write-Warning 'There is no ARM64 build yet; installing the x64 build, which Windows 11 runs under emulation.'
                return 'x64'
            }
            default { throw "Unsupported processor architecture '$arch'. AWID is built for 64-bit Windows (x64)." }
        }
    }

    function Test-Elevated {
        $principal = New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }

    function Get-HttpStatus($ErrorRecord) {
        $response = $ErrorRecord.Exception.PSObject.Properties['Response']
        if ($response -and $response.Value) { return [int]$response.Value.StatusCode }
        return 0
    }

    # Reads releases/latest.json, or releases/v/<version>/manifest.json for a specific version.
    function Get-Manifest([string] $RequestedVersion) {
        $uri = if ($RequestedVersion) { "$ReleasesBase/v/$RequestedVersion/manifest.json" } else { "$ReleasesBase/latest.json" }
        try {
            return Invoke-RestMethod -Uri $uri -Headers $Headers -UseBasicParsing
        }
        catch {
            $failure = $_
            $status = Get-HttpStatus $failure
            if ($status -eq 404) {
                if ($RequestedVersion) { throw "AWID $RequestedVersion was not found. See https://awid.dev/docs/installation for the versions you can install." }
                throw 'No AWID release is available yet. Try again later.'
            }
            if ($status -in 403, 429, 503) {
                throw 'awid.dev did not answer the release request. Try again in a few minutes.'
            }
            throw "Could not read release information from awid.dev ($uri): $($failure.Exception.Message)"
        }
    }

    # The manifest names files, never URLs. Anything unexpected stops the installation before a download.
    function Get-ManifestFile($Manifest, [string] $RequestedVersion, [string] $ArchiveName) {
        if ($Manifest.schema -ne 1) { throw 'awid.dev published release information this installer does not understand. Download the installer again.' }
        $declared = [string]$Manifest.version
        if ($declared -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "Unexpected release version '$declared'." }
        if ($RequestedVersion -and $declared -cne $RequestedVersion) { throw "Asked for $RequestedVersion but awid.dev described $declared. Nothing was installed." }
        $entries = @($Manifest.files | Where-Object { $_.name -ceq $ArchiveName })
        if ($entries.Count -ne 1) { throw "Release $declared has no $ArchiveName. If it was published moments ago, try again in a few minutes." }
        $entry = $entries[0]
        if ([string]$entry.sha256 -notmatch '^[0-9a-f]{64}$' -or [long]$entry.size -le 0) { throw "The release information for $ArchiveName is incomplete. Nothing was installed." }
        return $entry
    }

    function Save-File([string] $Uri, [string] $Path) {
        try {
            Invoke-WebRequest -Uri $Uri -OutFile $Path -Headers @{ 'User-Agent' = 'awid-installer' } -UseBasicParsing
        }
        catch {
            throw "Download failed ($Uri): $($_.Exception.Message)"
        }
    }

    function Assert-Checksum([string] $ArchivePath, [string] $ChecksumPath, [string] $ArchiveName, [long] $ExpectedSize, [string] $ManifestSha256) {
        $line = Get-Content -LiteralPath $ChecksumPath -TotalCount 1
        if ($line -notmatch '^([0-9a-fA-F]{64}) [ *]?(\S+)\s*$' -or $Matches[2] -cne $ArchiveName) {
            throw "The checksum file for $ArchiveName is not in the expected format."
        }
        $expected = $Matches[1]
        # The .sha256 file and the release manifest are published separately; they must agree.
        if ($expected -ne $ManifestSha256) {
            throw "The published checksums for $ArchiveName disagree. Nothing was installed."
        }
        $actualSize = (Get-Item -LiteralPath $ArchivePath).Length
        if ($ExpectedSize -gt 0 -and $actualSize -ne $ExpectedSize) {
            throw "The download of $ArchiveName is incomplete ($actualSize of $ExpectedSize bytes)."
        }
        $actual = (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash
        if ($actual -ne $expected) {
            throw "Checksum mismatch for $ArchiveName. The file was not installed."
        }
    }

    # Extracts awid.exe, refusing archives that contain anything else (no other files, no paths).
    function Expand-Executable([string] $ArchivePath, [string] $Destination) {
        Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
        try {
            $entries = @($archive.Entries)
            if ($entries.Count -ne 1 -or $entries[0].FullName -cne $ExeName) {
                throw "The release archive does not contain just $ExeName. The file was not installed."
            }
            $target = Join-Path $Destination $ExeName
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[0], $target, $false)
            return $target
        }
        finally {
            $archive.Dispose()
        }
    }

    function Get-ReportedVersion([string] $Path) {
        $output = (& $Path --version | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $output -notmatch '^awid (\S+)') {
            throw "'$Path --version' failed: $output"
        }
        return $Matches[1]
    }

    function Test-SamePath([string] $A, [string] $B) {
        $normalize = { param($p) [Environment]::ExpandEnvironmentVariables($p.Trim().Trim('"')).TrimEnd('\') }
        return [string]::Equals((& $normalize $A), (& $normalize $B), [StringComparison]::OrdinalIgnoreCase)
    }

    # The user PATH is read and written unexpanded so entries such as %USERPROFILE%\bin stay as they are.
    function Get-UserPathValue {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment')
        if ($null -eq $key) { return '' }
        try { return [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) }
        finally { $key.Dispose() }
    }

    function Set-UserPathValue([string] $Value) {
        $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
        try {
            $kind = [Microsoft.Win32.RegistryValueKind]::ExpandString
            if ($key.GetValueNames() -contains 'Path') { $kind = $key.GetValueKind('Path') }
            $key.SetValue('Path', $Value, $kind)
        }
        finally {
            $key.Dispose()
        }
        Send-EnvironmentChange
    }

    # Tells Explorer, and the terminals it starts afterwards, that the environment changed (as setx does).
    function Send-EnvironmentChange {
        try {
            if (-not ('AwidInstaller.NativeMethods' -as [type])) {
                Add-Type -Namespace AwidInstaller -Name NativeMethods -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);
'@
            }
            $result = [UIntPtr]::Zero
            # HWND_BROADCAST, WM_SETTINGCHANGE, SMTO_ABORTIFHUNG, 5 s
            [void][AwidInstaller.NativeMethods]::SendMessageTimeout([IntPtr]0xffff, 0x1A, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$result)
        }
        catch {
            Write-Warning 'Could not notify Windows that PATH changed. If a new terminal cannot find awid, sign out and back in.'
        }
    }

    function Add-ToUserPath([string] $Dir) {
        $current = Get-UserPathValue
        $present = @($current -split ';' | Where-Object { $_.Trim() -and (Test-SamePath $_ $Dir) }).Count -gt 0
        if ($present) {
            Write-Step "$Dir is already on your user PATH."
        }
        else {
            $updated = if ($current.Trim(';').Trim()) { $current.TrimEnd(';') + ';' + $Dir } else { $Dir }
            Set-UserPathValue $updated
            Write-Step "Added $Dir to your user PATH."
        }

        if (@($env:Path -split ';' | Where-Object { $_.Trim() -and (Test-SamePath $_ $Dir) }).Count -eq 0) {
            $env:Path = $env:Path.TrimEnd(';') + ';' + $Dir
        }
    }

    function Remove-FromUserPath([string] $Dir) {
        $current = Get-UserPathValue
        $kept = @($current -split ';' | Where-Object { -not ($_.Trim() -and (Test-SamePath $_ $Dir)) })
        $updated = $kept -join ';'
        if ($updated -cne $current) {
            Set-UserPathValue $updated
            Write-Step "Removed $Dir from your user PATH."
        }
        $env:Path = (@($env:Path -split ';' | Where-Object { -not ($_.Trim() -and (Test-SamePath $_ $Dir)) })) -join ';'
    }

    function Get-DefaultInstallDir {
        if (-not $env:LOCALAPPDATA) { return $null }
        return Join-Path $env:LOCALAPPDATA 'AWID\bin'
    }

    function Resolve-InstallDir([string] $Dir) {
        if (-not $Dir) {
            $default = Get-DefaultInstallDir
            if (-not $default) { throw 'LOCALAPPDATA is not set; pass -InstallDir.' }
            return $default
        }
        if (-not [IO.Path]::IsPathRooted($Dir)) { throw "-InstallDir must be an absolute path: $Dir" }
        return [IO.Path]::GetFullPath($Dir)
    }

    # Only ever replaces an awid.exe that is the AWID CLI; anything else with that name is left alone.
    function Assert-ReplaceableTarget([string] $Target) {
        if (Test-Path -LiteralPath $Target -PathType Container) { throw "$Target is a folder; nothing was installed." }
        if (Test-Path -LiteralPath $Target) {
            $existing = (Get-Item -LiteralPath $Target).VersionInfo.ProductName
            if ($existing -ne $ProductName) {
                throw "$Target exists but is not the AWID CLI (product '$existing'). It was left untouched; remove it or choose another -InstallDir."
            }
            return $true
        }
        return $false
    }

    # Before the rename to AWID the CLI was mytunnel.exe in %LOCALAPPDATA%\MyTunnel\bin. It is only reported, never
    # changed: awid copies its settings and sign-in from %APPDATA%\MyTunnel on first use.
    function Show-LegacyInstall {
        if (-not $env:LOCALAPPDATA) { return }
        $legacyDir = Join-Path $env:LOCALAPPDATA 'MyTunnel\bin'
        if (Test-Path -LiteralPath (Join-Path $legacyDir 'mytunnel.exe') -PathType Leaf) {
            Write-Host ''
            Write-Warning "The MyTunnel CLI (mytunnel.exe, the previous name of AWID) is still installed in $legacyDir."
            Write-Warning 'AWID replaces it. When you no longer need it, delete that folder and remove it from your user PATH.'
        }
    }

    function Install-Cli([string] $Version, [string] $Dir) {
        $arch = Get-SupportedArchitecture
        if (Test-Elevated) {
            Write-Warning 'You do not need to run this as administrator. AWID is installed for the account running this window only.'
        }

        if ($PSVersionTable.PSVersion.Major -lt 6) {
            # Windows PowerShell 5.1 may not offer TLS 1.2 by default; awid.dev requires it.
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        }

        $requested = $null
        if ($Version) {
            if ($Version -notmatch '^v?(\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?)$') { throw "Invalid version '$Version'. Use a form such as 0.1.0." }
            $requested = $Matches[1]
            Write-Step "Looking up AWID $requested..."
        }
        else {
            Write-Step 'Looking up the latest AWID release...'
        }

        $manifest = Get-Manifest $requested
        $releaseVersion = [string]$manifest.version
        if ($releaseVersion -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "Unexpected release version '$releaseVersion'." }

        $archiveName = "awid-$releaseVersion-win-$arch.zip"
        $checksumName = "$archiveName.sha256"
        $archiveEntry = Get-ManifestFile $manifest $requested $archiveName

        # Every download URL is built here from the fixed base and the version; nothing in the manifest can redirect it.
        $archiveUrl = "$ReleasesBase/v/$releaseVersion/$archiveName"
        $checksumUrl = "$ReleasesBase/v/$releaseVersion/$checksumName"

        $target = Join-Path $Dir $ExeName
        $replacing = Assert-ReplaceableTarget $target

        $work = Join-Path ([IO.Path]::GetTempPath()) ('awid-install-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $work | Out-Null
        try {
            Write-Step "Downloading $archiveName..."
            $archivePath = Join-Path $work $archiveName
            $checksumPath = Join-Path $work $checksumName
            Save-File $archiveUrl $archivePath
            Save-File $checksumUrl $checksumPath
            Assert-Checksum $archivePath $checksumPath $archiveName ([long]$archiveEntry.size) ([string]$archiveEntry.sha256)
            Write-Step 'Checksum verified (SHA-256).'

            $unpacked = New-Item -ItemType Directory -Path (Join-Path $work 'unpacked')
            $staged = Expand-Executable $archivePath $unpacked.FullName
            $stagedVersion = Get-ReportedVersion $staged
            if ($stagedVersion -ne $releaseVersion) {
                throw "The downloaded executable reports version $stagedVersion, expected $releaseVersion. Nothing was installed."
            }

            New-Item -ItemType Directory -Force -Path $Dir | Out-Null
            try {
                Copy-Item -LiteralPath $staged -Destination $target -Force
            }
            catch {
                throw "Could not write $target. If awid is running, stop it (Ctrl+C) and run the installer again. ($($_.Exception.Message))"
            }
            if ($replacing) { Write-Step "Replaced $target." } else { Write-Step "Installed $target." }
        }
        finally {
            Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
        }

        Add-ToUserPath $Dir

        $command = Get-Command awid -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $command) {
            throw "awid was installed to $target but cannot be found on PATH."
        }
        if (-not (Test-SamePath (Split-Path -Parent $command.Source) $Dir)) {
            Write-Warning "Another awid comes first on your PATH: $($command.Source)"
            Write-Warning 'If it is the .NET tool, remove it with: dotnet tool uninstall --global Awid.Cli'
        }
        $installedVersion = Get-ReportedVersion $command.Source
        Write-Host ''
        Write-Host "AWID CLI $installedVersion is installed. 'awid --version' works in this window and in new terminals." -ForegroundColor Green
        Show-LegacyInstall
        Write-Host ''
        Write-Host 'Next steps (the CLI uses the awid.dev gateway; for another one: awid config set gateway https://<your-gateway>):'
        Write-Host '  awid login'
        Write-Host '  awid http 5173'
    }

    function Uninstall-Cli([string] $Dir) {
        $target = Join-Path $Dir $ExeName
        if (Assert-ReplaceableTarget $target) {
            try {
                Remove-Item -LiteralPath $target -Force
            }
            catch {
                throw "Could not remove $target. If awid is running, stop it and try again. ($($_.Exception.Message))"
            }
            Write-Step "Removed $target."
        }
        else {
            Write-Step "$target is not installed."
        }

        Remove-FromUserPath $Dir

        # Remove %LOCALAPPDATA%\AWID\bin and %LOCALAPPDATA%\AWID only if they are now empty.
        # A custom -InstallDir is left in place.
        $default = Get-DefaultInstallDir
        if ($default -and (Test-SamePath $Dir $default)) {
            foreach ($folder in @($Dir, (Split-Path -Parent $Dir))) {
                if ((Test-Path -LiteralPath $folder) -and -not (Get-ChildItem -LiteralPath $folder -Force | Select-Object -First 1)) {
                    Remove-Item -LiteralPath $folder -Force
                }
            }
        }

        Write-Host ''
        Write-Host 'AWID CLI is uninstalled.' -ForegroundColor Green
        if ($env:APPDATA -and (Test-Path -LiteralPath (Join-Path $env:APPDATA 'AWID'))) {
            Write-Host "Your settings and stored access token were kept in $(Join-Path $env:APPDATA 'AWID')."
            Write-Host 'Delete that folder to remove them, and revoke the token in the dashboard if you no longer need it.'
        }
    }

    try {
        $dir = Resolve-InstallDir $InstallDir
        if ($Uninstall) { Uninstall-Cli $dir } else { Install-Cli $Version $dir }
    }
    catch {
        Write-Host ''
        Write-Host "AWID installer: $($_.Exception.Message)" -ForegroundColor Red
    }
} $Version $InstallDir $Uninstall.IsPresent
