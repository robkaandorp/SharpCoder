---
name: upgrade-nuget-packages
description: How to upgrade all NuGet dependencies to their latest stable versions with the .NET 11 `dotnet package` command. Use this when package versions are stale or a dependency refresh is requested.
---

# Upgrade NuGet Packages Skill

This repository uses **central package management**. `Directory.Packages.props` is the source
of truth for versions; individual projects contain only `PackageReference` items without versions.
Use the .NET 11 built-in `dotnet package` commands instead of editing versions by hand.

## Prerequisites

- .NET 11 SDK. `global.json` pins `11.0.100` and rolls forward within the 11.0 feature band.
- A clean working tree, so a package-only diff is easy to review.
- Network access to the configured NuGet sources.

## Check what is outdated

Run from the repository root against the solution, which now includes every project:

```bash
dotnet package list --project SharpCoder.slnx --outdated
```

Use `--include-transitive` to inspect transitive dependencies too. Do **not** pass
`--include-prerelease` for a normal stable refresh.

## Upgrade to latest stable

`dotnet package update` updates every outdated direct reference in the solution and rewrites
`Directory.Packages.props` accordingly:

```bash
dotnet package update --project SharpCoder.slnx --verbosity normal
```

To pin or deliberately move one package, use the `PackageId@Version` form:

```bash
dotnet package update OllamaSharp@5.5.2 --project SharpCoder.slnx
```

For a security-only refresh instead of a full upgrade:

```bash
dotnet package update --project SharpCoder.slnx --vulnerable
```

## Validate

```bash
dotnet restore SharpCoder.slnx
dotnet build SharpCoder.slnx --configuration Release --no-restore
dotnet test SharpCoder.slnx --configuration Release --no-build
```

`TreatWarningsAsErrors` is enabled, so package-induced warnings fail the build. .NET 11 may report
`NU1510` for a `PackageReference` that the shared framework already supplies; remove that redundant
project reference and its `PackageVersion`, rather than suppressing the warning. If a latest stable
package is intentionally incompatible, keep the previous version, explain the compatibility reason
in `CHANGELOG.md`, and add a regression test that captures the constraint.

Finally, verify that no stable direct reference remains outdated:

```bash
dotnet package list --project SharpCoder.slnx --outdated
```
