using System.Runtime.InteropServices;

namespace Awid.Cli.Update;

/// <summary>The release build for this machine: the manifest's <c>os</c> and <c>arch</c>, and the archive's name.</summary>
public sealed record UpdatePlatform(string Os, string Arch, string Rid, string ArchiveExtension, string ExecutableName, string? Note = null)
{
    public string ArchiveName(string version) => $"awid-{version}-{Rid}{ArchiveExtension}";

    /// <summary>
    /// The build that runs here, or null with the reason. The releases are win-x64, linux-x64, linux-arm64, osx-x64 and osx-arm64 (the same as install.ps1 and install.sh).
    /// Windows on ARM64 runs the x64 build through emulation (Windows 11), as the installer does.
    /// </summary>
    public static (UpdatePlatform? Platform, string? Problem) Detect(OSPlatform? os = null, Architecture? arch = null)
    {
        var architecture = arch ?? RuntimeInformation.OSArchitecture;
        var platform = os ?? (OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsLinux() ? OSPlatform.Linux : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.FreeBSD);

        if (platform == OSPlatform.Windows)
        {
            return architecture switch
            {
                Architecture.X64 => (new UpdatePlatform("windows", "x64", "win-x64", ".zip", "awid.exe"), null),
                Architecture.Arm64 => (new UpdatePlatform("windows", "x64", "win-x64", ".zip", "awid.exe", "There is no Windows ARM64 build; the x64 build runs through Windows 11's emulation."), null),
                _ => (null, $"There is no AWID build for Windows on {architecture}."),
            };
        }

        var osName = platform == OSPlatform.Linux ? "linux" : platform == OSPlatform.OSX ? "osx" : null;
        if (osName is null) return (null, "There is no AWID build for this operating system (AWID is built for Windows, Linux and macOS).");
        var archName = architecture switch { Architecture.X64 => "x64", Architecture.Arm64 => "arm64", _ => null };
        if (archName is null) return (null, $"There is no AWID build for {osName} on {architecture} (AWID is built for x64 and ARM64).");
        return (new UpdatePlatform(osName == "osx" ? "darwin" : "linux", archName, $"{osName}-{archName}", ".tar.gz", "awid"), null);
    }
}

public enum InstallKind
{
    /// <summary>The single-file executable the AWID installers (install.ps1, install.sh) put in place: it can update itself.</summary>
    Standalone,
    /// <summary>Installed with <c>dotnet tool install -g AWID</c>: the .NET SDK manages it.</summary>
    DotnetTool,
    /// <summary>Under a package manager's directory (Homebrew, WinGet, Scoop, a system package): that manager manages it.</summary>
    PackageManager,
    /// <summary>A development build (<c>dotnet run</c>, a build output folder): not an installation.</summary>
    Development,
}

/// <summary>How this CLI was installed, and the executable an update replaces.</summary>
/// <param name="UpdateCommand">For a package manager AWID is published to: the command that updates it there.</param>
public sealed record Installation(InstallKind Kind, string? ExecutablePath, string Description, string? UpdateCommand = null)
{
    public bool CanSelfUpdate => Kind == InstallKind.Standalone && ExecutablePath is not null;

    /// <summary>What to tell the user when it cannot update itself.</summary>
    public string HowToUpdate => Kind switch
    {
        InstallKind.DotnetTool => "This CLI was installed as a .NET tool; update it with: dotnet tool update --global AWID",
        InstallKind.PackageManager when UpdateCommand is not null => $"This CLI is managed by a package manager; update it with: {UpdateCommand}",
        InstallKind.PackageManager => "This CLI is managed by a package manager; update it with that package manager.",
        InstallKind.Development => "This is a development build, not an installation; build it again from the source, or install the released CLI (see https://awid.dev/docs/installation).",
        _ => "Run the installer again: see https://awid.dev/docs/installation",
    };

    /// <param name="processPath">The running executable (<see cref="Environment.ProcessPath"/>).</param>
    /// <param name="assemblyLocation">This assembly's file (<see cref="System.Reflection.Assembly.Location"/>): EMPTY for a single-file executable, which is how the releases are built.</param>
    public static Installation Detect(string? processPath, string assemblyLocation, string executableName)
    {
        static string Norm(string p) => p.Replace('\\', '/');

        if (!string.IsNullOrEmpty(assemblyLocation))
        {
            var location = Norm(assemblyLocation);
            if (location.Contains("/.store/", StringComparison.OrdinalIgnoreCase) || location.Contains("/.dotnet/tools/", StringComparison.OrdinalIgnoreCase))
                return new Installation(InstallKind.DotnetTool, processPath, "a .NET global tool");
            return new Installation(InstallKind.Development, processPath, $"a development build ({assemblyLocation})");
        }

        if (string.IsNullOrEmpty(processPath)) return new Installation(InstallKind.Development, null, "an executable whose location is unknown");

        // A single-file executable: the installers' kind - unless its name is not the CLI's, or a package manager owns its folder.
        var path = Norm(processPath);
        // WinGet's portable packages (%LOCALAPPDATA%\Microsoft\WinGet\Packages, its Links folder, or the machine-wide equivalents) and Scoop's apps folder.
        if (path.Contains("/Microsoft/WinGet/", StringComparison.OrdinalIgnoreCase) || path.Contains("/WinGet/Packages/", StringComparison.OrdinalIgnoreCase))
            return new Installation(InstallKind.PackageManager, processPath, $"WinGet's copy ({processPath})", "winget upgrade B4drEddine0.AWID");
        if (path.Contains("/scoop/apps/", StringComparison.OrdinalIgnoreCase) || path.Contains("/scoop/shims/", StringComparison.OrdinalIgnoreCase))
            return new Installation(InstallKind.PackageManager, processPath, $"Scoop's copy ({processPath})", "scoop update awid");
        if (path.Contains("/Cellar/awid/", StringComparison.Ordinal))
            return new Installation(InstallKind.PackageManager, processPath, $"Homebrew's copy ({processPath})", "brew upgrade awid");
        if (path.Contains("/Cellar/", StringComparison.Ordinal) || path.Contains("/homebrew/", StringComparison.OrdinalIgnoreCase) || path.Contains("/linuxbrew/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/usr/bin/", StringComparison.Ordinal) || path.StartsWith("/nix/store/", StringComparison.Ordinal) || path.StartsWith("/snap/", StringComparison.Ordinal))
            return new Installation(InstallKind.PackageManager, processPath, $"a package manager's copy ({processPath})");
        var fileName = path[(path.LastIndexOf('/') + 1)..];   // both separators, whatever the OS running this
        if (!string.Equals(fileName, executableName, executableName.EndsWith(".exe", StringComparison.Ordinal) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return new Installation(InstallKind.Development, processPath, $"an executable named {fileName} (not {executableName})");
        return new Installation(InstallKind.Standalone, processPath, $"installed by the AWID installer at {processPath}");
    }

    // Assembly.Location is EMPTY in a single-file executable: that is exactly how the installers' executable is recognised (IL3000 says so; it is the point here).
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty location identifies the single-file executable the installers ship.")]
    public static Installation Current(string executableName) =>
        Detect(Environment.ProcessPath, typeof(Installation).Assembly.Location, executableName);
}
