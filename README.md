# ArcProbe

ArcProbe is a read-only workspace inspection CLI for reverse-engineering workflows. Phase 1 provides the domain, archive and virtual-file readers, CFG inspectors, cross-reference storage and queries, external-process adapters, dynamic-probe boundaries, and a `System.CommandLine` CLI.

## Requirements

- .NET SDK 8.0.425 or a compatible patch release selected by `global.json`
- PowerShell for the verification scripts

Rizin, GDB, and Ghidra are not required for the Phase 1 verification gate. Their integration paths are exercised through synthetic adapters and fixtures.

## Phase 1 verification

Run the complete gate from any directory:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-phase1.ps1
```

The script resolves the repository root from its own location, then runs `dotnet restore`, a Release build, `dotnet test ArcProbe.sln --configuration Release --collect:"XPlat Code Coverage"`, and executable CLI smoke checks. The smoke checks generate temporary synthetic inputs for a successful lint (exit code `0`), an invalid CFG validation failure (exit code `1`), and a missing-profile environment failure (exit code `2`). Temporary inputs are removed when the script finishes, and the script stops with a nonzero exit code if any required command fails.

The smoke path does not require or launch Rizin, GDB, or Ghidra. Real title files are prohibited; see [the synthetic fixture policy](tests/ArcProbe.Tests.Synthetic/README.md).

## License gate

Run the dependency license audit from any directory:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/check-licenses.ps1
```

The script restores the solution, reads `dotnet list package --include-transitive`, and checks every resolved direct and transitive package ID plus its declared NuGet license metadata against `build/allowed-licenses.json`. The allowlist permits only MIT, Apache-2.0, BSD-2-Clause, BSD-3-Clause, and ISC. It prints each offending package ID, version, and declared license, then returns a nonzero exit code for GPL/AGPL-family licenses, unknown declarations, unallowlisted package IDs, or declarations that differ from the reviewed allowlist.
