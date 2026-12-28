# ArcProbe

ArcProbe is a read-only workspace inspection CLI for reverse-engineering workflows. Phase 1 provides the domain, archive and virtual-file readers, CFG inspectors, cross-reference storage and queries, external-process adapters, dynamic-probe boundaries, and a `System.CommandLine` CLI. Phase 2 adds ANMC layout inspection, IMGC atlas validation, XtractQuery-backed XQ analysis, UI and XQ cross-reference edges, and the `ui-trace` command. Phase 3 adds the cached Ghidra process adapter, ExpHeap pointer interpretation, static-versus-dynamic analysis helpers, a read-only MCP server, an explicit MOD save-lint gate, and an optional WPF application host.

## Requirements

- .NET SDK 8.0.425 or a compatible patch release selected by `global.json`
- PowerShell for the verification scripts

Rizin, GDB, and Ghidra are not required for the verification gates. Their integration paths are exercised through synthetic adapters and fixtures.

## Phase 1 verification

Run the complete gate from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-phase1.ps1
```

The script resolves the repository root from its own location, then runs `dotnet restore`, a Release build, `dotnet test ArcProbe.sln --configuration Release --collect:"XPlat Code Coverage"`, and executable CLI smoke checks. The smoke checks generate temporary synthetic inputs for a successful lint (exit code `0`), an invalid CFG validation failure (exit code `1`), and a missing-profile environment failure (exit code `2`). Temporary inputs are removed when the script finishes, and the script stops with a nonzero exit code if any required command fails.

To run from another current directory, pass an absolute path to the script:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File 'C:\path\to\ArcProbe\build\verify-phase1.ps1'
```

Before running commands, the gate backs up each project's complete existing `bin`, `obj`, and `TestResults` trees. Its `finally` path removes new smoke inputs and output roots, then restores every pre-existing tree exactly, including user files and empty directories. Generated output is never committed.

Artifact cleanup never follows or replaces a reparse point. A junction, symbolic link, or other `ReparsePoint` used as a root or found below `bin`, `obj`, or `TestResults` causes the gate to fail closed with a nonzero exit before that link or anything it targets is modified.

The smoke path does not require or launch Rizin, GDB, or Ghidra. Real title files are prohibited; see [the synthetic fixture policy](tests/ArcProbe.Tests.Synthetic/README.md).

## Phase 2 verification

Run the complete Phase 2 gate from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-phase2.ps1
```

The script resolves the repository root from its own location and fails fast on the first unsuccessful check. It runs the Phase 1 verification gate, the dependency license audit, `dotnet test ArcProbe.sln --configuration Release`, and deterministic executable `ui-trace` smoke checks. The synthetic `ui-trace` cases verify a successful trace (exit code `0`), a missing-texture validation failure (exit code `1`), and a missing-profile environment failure (exit code `2`); the successful command is also repeated to verify identical JSON output.

To run it from another current directory, pass an absolute path to the script:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File 'C:\path\to\ArcProbe\build\verify-phase2.ps1'
```

The Phase 2 gate writes only generated synthetic ANMC, IMGC, ARC0, profile, and schema data to a temporary directory, then removes it. It does not read or require real title assets, Rizin, GDB, Ghidra, XtractQuery, or any external GPL tool. See [the synthetic fixture policy](tests/ArcProbe.Tests.Synthetic/README.md).

Before its own Release test run, the gate takes the same hardened `bin`, `obj`, and `TestResults` snapshot used by Phase 1. Its `finally` path removes newly generated roots and restores every pre-existing tree, including user files and empty directories. A reparse point at or below one of those roots fails the gate closed before the link or its target is modified.

## Phase 3 verification

Run the complete Phase 3 gate from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-phase3.ps1
```

The script resolves the repository root from its own location and fails fast on the first unsuccessful check. It first verifies that the MCP server, MOD save-gate integration, and WPF host projects and their test projects are included in `ArcProbe.sln`, with each test project marked for VSTest. It then runs the dependency license audit, `dotnet test ArcProbe.sln --configuration Release`, and focused Release test runs for the MCP stdio contract, JSON-RPC errors, in-memory SSE transport, Ghidra adapter/cache/MCP composition, GDB cleanup diagnostics, ExpHeap bounds, and MOD save-gate behavior. Each focused run must produce a non-empty TRX result in which every selected test passed; a filter that matches no tests fails the gate.

The gate uses generated in-memory data and fake process runners. It does not require a real title binary, RAM dump, Ghidra installation, external-tool DLL, or visible WPF desktop session. Like the earlier gates, it snapshots and restores each project's existing `bin`, `obj`, and `TestResults` trees and fails closed on reparse points.

To run it from another current directory, pass an absolute path to the script:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File 'C:\path\to\ArcProbe\build\verify-phase3.ps1'
```

## Local real-format verification

Real title data is an opt-in local input and is never copied into the repository or required by the synthetic gates. Supply the absolute path to a real `ARC0` archive to verify the production archive reader, the two observed CFG target paths, real CFG parsing, and `cfg` plus `auto` lint behavior:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-real-format.ps1 -ArchivePath '<absolute-path-to-yw2_a.fa>'
```

The archive path must be fully qualified: drive-relative forms such as `C:foo`, drive-rooted forms such as `/foo`, and incomplete UNC forms such as `\\foo` are rejected. The script checks that the input length, `LastWriteTimeUtc`, and SHA-256 remain unchanged. It creates a temporary verification harness and all MSBuild output and restore intermediates under the system temporary directory, removes them when finished, and does not modify repository `bin`, `obj`, or `TestResults` trees. It reports only counts, structural offsets, compression method codes, hashes, booleans, diagnostic codes, and the aggregate result. It never prints game strings, full virtual paths, payload bytes, or hexadecimal dumps.

Real `.xi` (IMGC) and `.xa` (ANMC) assets remain informational skips because those codecs are still synthetic-only. Lint's `all` scope reports them with `L5-LINT-SKIP-001`; the `cfg` and `auto` scopes lint migrated real `.cfg.bin` assets without treating unmigrated `.xi` or `.xa` entries as format errors.

## MCP server

Build the solution, then start the line-delimited JSON-RPC server over stdio with an explicit workspace profile:

```powershell
dotnet build ArcProbe.sln --configuration Release
dotnet run --project src/ArcProbe.McpServer/ArcProbe.McpServer.csproj --configuration Release --no-build -- --transport stdio --profile '<path-to-workspace-profile.json>'
```

For HTTP/SSE, choose every listen address explicitly. There is no default production address:

```powershell
dotnet run --project src/ArcProbe.McpServer/ArcProbe.McpServer.csproj --configuration Release --no-build -- --transport sse --profile '<path-to-workspace-profile.json>' --url http://127.0.0.1:8080
```

The SSE event stream is at `/sse`. Its `endpoint` event supplies the `/messages?sessionId=...` URL that receives JSON-RPC POST requests. The server exposes the six read-only tools `arcprobe_lint_archive`, `arcprobe_xref_query`, `arcprobe_xref_diff_ids`, `arcprobe_ui_icon_trace`, `arcprobe_static_function`, and `arcprobe_gdb_oneshot_probe`. `arcprobe_static_function` with `decompile=true` requires `externalTools.ghidraHeadlessBat`, runs Ghidra through the configured process boundary, and caches its pseudocode under the profile cache directory; without that setting it fails closed instead of labeling Rizin disassembly as decompilation. Stdio writes only protocol responses to stdout; diagnostics and SSE host logging go to stderr.

The optional `ArcProbe.WpfHost` project is a presentation seam with injected application services. `dotnet run --project src/ArcProbe.WpfHost/ArcProbe.WpfHost.csproj --configuration Release` opens the host without a configured service, so analysis actions report that an application service must be injected. An embedding application constructs `App` with `ApplicationServices` or `WpfHostComposition.FromApplicationServices`; the WPF project does not discover profiles or perform parsing itself.

## License gate

Run the dependency license audit from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/check-licenses.ps1
```

The script restores the solution, reads `dotnet list ArcProbe.sln package --include-transitive`, and fails closed if any dependency row cannot be parsed. It classifies each actual nuspec declaration and checks every resolved direct and transitive package ID against `build/allowed-licenses.json`. The approved set is fixed at MIT, Apache-2.0, BSD-2-Clause, BSD-3-Clause, and ISC; the allowlist cannot authorize a sixth classification. It prints each offending package ID, version, and declared license, then returns a nonzero exit code for GPL/AGPL/LGPL variants, unknown or unapproved classifications, unallowlisted package IDs, or declarations that differ from the reviewed allowlist.

To invoke it from another current directory, use an absolute script path:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File 'C:\path\to\ArcProbe\build\check-licenses.ps1'
```

Like the verification gate, the license audit backs up each project's complete existing `bin`, `obj`, and `TestResults` trees. Its `finally` path removes new output roots and restores pre-existing trees exactly.

It uses the same fail-closed reparse-point checks during snapshot, backup, cleanup, and restoration.

The license audit runs its negative self-tests on every invocation. To run only those checks, use `build/check-licenses.ps1 -SelfTest`.
