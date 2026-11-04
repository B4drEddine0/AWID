<#
.SYNOPSIS
    Installs the AWID CLI (awid.exe) for the current Windows user.

.DESCRIPTION
    Downloads an AWID CLI release from https://github.com/B4drEddine0/AWID/releases, checks it against
    the SHA-256 checksum published with that release, installs it as awid.exe in
    %LOCALAPPDATA%\AWID\bin and adds that folder to your user PATH. It never asks for administrator rights
    and only ever writes awid.exe into the install folder.

    Install or upgrade to the latest release:
        irm https://raw.githubusercontent.com/B4drEddine0/AWID/main/install.ps1 | iex

    With options (a specific version, or uninstall):
        & ([scriptblock]::Create((irm https://raw.githubusercontent.com/B4drEddine0/AWID/main/install.ps1))) -Version 0.1.0
        & ([scriptblock]::Create((irm https://raw.githubusercontent.com/B4drEddine0/AWID/main/install.ps1))) -Uninstall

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

    $Repository = 'B4drEddine0/AWID'   # the official repository; update together with any rename of it on GitHub
    $ApiBase = "https://api.github.com/repos/$Repository/releases"
    $DownloadBase = "https://github.com/$Repository/releases/download"
    $ExeName = 'awid.exe'
    $ProductName = 'AWID CLI'                # Product in the executable's version resource (Awid.Cli.csproj)
    $Headers = @{ 'User-Agent' = 'awid-installer'; 'Accept' = 'application/vnd.github+json' }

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

    function Get-Release([string] $Tag) {
        $uri = if ($Tag) { "$ApiBase/tags/$Tag" } else { "$ApiBase/latest" }
        try {
            return Invoke-RestMethod -Uri $uri -Headers $Headers -UseBasicParsing
        }
        catch {
            $failure = $_
            $status = Get-HttpStatus $failure
            if ($status -eq 404) {
                if ($Tag) { throw "Release $Tag was not found. See https://github.com/$Repository/releases for available versions." }
                throw "No AWID release has been published yet. See https://github.com/$Repository/releases."
            }
            if ($status -in 403, 429) {
                throw 'GitHub refused the request, probably because of its rate limit for anonymous requests. Try again in a few minutes.'
            }
            throw "Could not read release information from GitHub ($uri): $($failure.Exception.Message)"
        }
    }

    function Save-File([string] $Uri, [string] $Path) {
        try {
            Invoke-WebRequest -Uri $Uri -OutFile $Path -Headers @{ 'User-Agent' = 'awid-installer' } -UseBasicParsing
        }
        catch {
            throw "Download failed ($Uri): $($_.Exception.Message)"
        }
    }

    function Assert-Checksum([string] $ArchivePath, [string] $ChecksumPath, [string] $ArchiveName, [long] $ExpectedSize) {
        $line = Get-Content -LiteralPath $ChecksumPath -TotalCount 1
        if ($line -notmatch '^([0-9a-fA-F]{64}) [ *]?(\S+)\s*$' -or $Matches[2] -cne $ArchiveName) {
            throw "The checksum file for $ArchiveName is not in the expected format."
        }
        $expected = $Matches[1]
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
            # Windows PowerShell 5.1 may not offer TLS 1.2 by default; GitHub requires it.
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        }

        $tag = $null
        if ($Version) {
            if ($Version -notmatch '^v?(\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?)$') { throw "Invalid version '$Version'. Use a form such as 0.1.0." }
            $tag = "v$($Matches[1])"
            Write-Step "Looking up AWID $tag..."
        }
        else {
            Write-Step 'Looking up the latest AWID release...'
        }

        $release = Get-Release $tag
        $tagName = [string]$release.tag_name
        if ($tagName -notmatch '^v(\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?)$') { throw "Unexpected release tag '$tagName'." }
        $releaseVersion = $Matches[1]

        $archiveName = "awid-$releaseVersion-win-$arch.zip"
        $checksumName = "$archiveName.sha256"
        $archiveAsset = @($release.assets | Where-Object { $_.name -ceq $archiveName })
        $checksumAsset = @($release.assets | Where-Object { $_.name -ceq $checksumName })
        if ($archiveAsset.Count -ne 1 -or $checksumAsset.Count -ne 1) {
            throw "Release $tagName has no $archiveName with a checksum. If it was published moments ago, try again in a few minutes."
        }

        # Download only from this repository's release download URLs, never from a location the API response names.
        $archiveUrl = "$DownloadBase/$tagName/$archiveName"
        $checksumUrl = "$DownloadBase/$tagName/$checksumName"
        if ($archiveAsset[0].browser_download_url -cne $archiveUrl -or $checksumAsset[0].browser_download_url -cne $checksumUrl) {
            throw "Release $tagName lists unexpected download locations. Nothing was installed."
        }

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
            Assert-Checksum $archivePath $checksumPath $archiveName ([long]$archiveAsset[0].size)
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
