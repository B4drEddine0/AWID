# AWID CLI

AWID gives the app on your machine a public HTTPS address with one command, and runs your app on AWID as a container with its own HTTPS address.

```
dotnet tool install --global AWID
awid http 3000
```

This package is the same CLI as the standalone builds, packaged as a .NET global tool. It needs the .NET 10 runtime or later.

- Update: `dotnet tool update --global AWID`
- Uninstall: `dotnet tool uninstall --global AWID`

Other ways to install (no .NET needed), documentation and pricing: https://awid.dev/docs/installation

Source: https://github.com/B4drEddine0/AWID (Apache-2.0)
