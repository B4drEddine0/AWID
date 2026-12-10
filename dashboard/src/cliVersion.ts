/**
 * The CLI release the website shows in its examples: the pinned install command, the output of `awid --version`, the checksum file name.
 * It must equal <Version> in Awid.Cli/Awid.Cli.csproj (Awid.Tests/Cli/ReleaseAlignmentTests fails the build otherwise). The website
 * ships with the Gateway image, so deploy a Gateway that carries a new value only AFTER that CLI release is published on awid.dev:
 * a pinned example for a version that is not there yet would 404.
 */
export const CLI_VERSION = "0.2.1";
