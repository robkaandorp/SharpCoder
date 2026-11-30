---
name: build
description: How to build the project. Use this when you need to compile or build the codebase.
---

# Build Skill

## How to Build

**Prerequisite:** If `command -v dotnet` fails, load and follow the `install-dotnet-sdk` skill first; do not record the exit-127 run as a build result.

Build the solution:

```bash
dotnet build SharpCoder.slnx
```

`SharpCoder.slnx` now includes `src/SharpCoder.Cli` and every test project. Use the .NET 11 SDK
pinned by the repository `global.json`; all projects target `net11.0`.

If the build fails, read the error messages carefully and fix the issues before proceeding.
