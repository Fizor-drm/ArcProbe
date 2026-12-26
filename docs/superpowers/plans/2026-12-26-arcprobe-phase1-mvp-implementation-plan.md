# ArcProbe Phase 1 MVP Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the Phase 1 MVP that loads a workspace profile, evaluates a read-only IPS virtual memory map, lints synthetic `T2B` / `RDBN` data, compares BattleCommand references, runs Rizin and GDB/MI through isolated adapters, and exposes the core CLI commands.

**Architecture:** Keep domain contracts free of process and database dependencies. Put read-only byte access and IPS overlays in `ArcProbe.Vfs`, native format checks in `ArcProbe.Inspectors`, SQLite graph operations in `ArcProbe.Xref`, external process control in `ArcProbe.Adapters`, GDB orchestration in `ArcProbe.DynamicProbe`, and all workflows in `ArcProbe.Application`. `ArcProbe.Cli` only parses arguments and formats Application results.

**Tech Stack:** C# with .NET 8 or later, `System.Text.Json`, `Microsoft.Data.Sqlite` 8.0.11, `System.CommandLine` 2.0.0-beta4.22272.1, xUnit 2.9.2, `xunit.runner.visualstudio` 2.8.2, `coverlet.collector` 6.0.2, and `System.Diagnostics.Process` with `ArgumentList`.

**Spec:** [ArcProbe integration suite design](../specs/2026-12-26-arcprobe-integration-suite-design.md), based on [ArcProbe Specification v1.0](../../ArcProbe_Specification_v1.0.md)

## Global Constraints

- Target Windows 10 / 11 x64 and C# on .NET 8 or later.
- Keep vanilla and MOD inputs read-only. Apply `code.ips` only in an in-memory virtual overlay.
- Do not implement encryption, DRM bypass, save-data editing, or online modification.
- Do not include game binaries, game text, textures, or other copyrighted assets in the repository or tests.
- Do not link GPL / AGPL source or DLLs into the solution. Run Rizin, GDB, and other external tools through process adapters that exchange JSON, standard input, standard output, or temporary files.
- Make unit and integration tests pass with generated synthetic fixtures and mocked external tools.
- CLI formats are `json`, `table`, and `md`. Exit code `0` means success, `1` means validation errors, and `2` means configuration or environment errors.
- GDB cleanup must delete temporary breakpoints, send `detach`, and terminate the GDB process on success, timeout, cancellation, and target failure.
- Code implementation and correction are delegated to `accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast` with Effort `xHigh`.
- Code review is delegated to `gpt-6.3-astra-fast` with Effort `Max` after every implementation task and after every correction cycle.

---

### Task 1: Bootstrap the solution and test projects

**Files:**
- Create: `global.json`
- Create: `Directory.Build.props`
- Create: `Directory.Packages.props`
- Create: `ArcProbe.sln`
- Create: `src/ArcProbe.Domain/ArcProbe.Domain.csproj`
- Create: `src/ArcProbe.Vfs/ArcProbe.Vfs.csproj`
- Create: `src/ArcProbe.Inspectors/ArcProbe.Inspectors.csproj`
- Create: `src/ArcProbe.Xref/ArcProbe.Xref.csproj`
- Create: `src/ArcProbe.Adapters/ArcProbe.Adapters.csproj`
- Create: `src/ArcProbe.DynamicProbe/ArcProbe.DynamicProbe.csproj`
- Create: `src/ArcProbe.Application/ArcProbe.Application.csproj`
- Create: `src/ArcProbe.Cli/ArcProbe.Cli.csproj`
- Create: `tests/ArcProbe.Tests.Synthetic/ArcProbe.Tests.Synthetic.csproj`
- Create: `tests/ArcProbe.Domain.Tests/ArcProbe.Domain.Tests.csproj`
- Create: `tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj`
- Create: `tests/ArcProbe.Inspectors.Tests/ArcProbe.Inspectors.Tests.csproj`
- Create: `tests/ArcProbe.Xref.Tests/ArcProbe.Xref.Tests.csproj`
- Create: `tests/ArcProbe.Adapters.Tests/ArcProbe.Adapters.Tests.csproj`
- Create: `tests/ArcProbe.Dynamic.Tests/ArcProbe.Dynamic.Tests.csproj`
- Create: `tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj`
- Create: `tests/ArcProbe.Cli.Tests/ArcProbe.Cli.Tests.csproj`

**Interfaces:**
- `Domain` has no project references.
- `Vfs`, `Inspectors`, and `Xref` reference `Domain`.
- `Adapters` references `Domain`.
- `DynamicProbe` references `Domain`, `Vfs`, `Xref`, and `Adapters`.
- `Application` references `Domain`, `Vfs`, `Inspectors`, `Xref`, `Adapters`, and `DynamicProbe`.
- `Cli` references `Application`.
- Each test project references exactly the production project it tests and `ArcProbe.Tests.Synthetic` when fixtures are needed.

- [ ] **Step 1: Create the solution skeleton**

Run:

```bash
dotnet new sln -n ArcProbe
dotnet new classlib -n ArcProbe.Domain -o src/ArcProbe.Domain -f net8.0
dotnet new classlib -n ArcProbe.Vfs -o src/ArcProbe.Vfs -f net8.0
dotnet new classlib -n ArcProbe.Inspectors -o src/ArcProbe.Inspectors -f net8.0
dotnet new classlib -n ArcProbe.Xref -o src/ArcProbe.Xref -f net8.0
dotnet new classlib -n ArcProbe.Adapters -o src/ArcProbe.Adapters -f net8.0
dotnet new classlib -n ArcProbe.DynamicProbe -o src/ArcProbe.DynamicProbe -f net8.0
dotnet new classlib -n ArcProbe.Application -o src/ArcProbe.Application -f net8.0
dotnet new console -n ArcProbe.Cli -o src/ArcProbe.Cli -f net8.0
dotnet new classlib -n ArcProbe.Tests.Synthetic -o tests/ArcProbe.Tests.Synthetic -f net8.0
dotnet new xunit -n ArcProbe.Domain.Tests -o tests/ArcProbe.Domain.Tests -f net8.0
dotnet new xunit -n ArcProbe.Vfs.Tests -o tests/ArcProbe.Vfs.Tests -f net8.0
dotnet new xunit -n ArcProbe.Inspectors.Tests -o tests/ArcProbe.Inspectors.Tests -f net8.0
dotnet new xunit -n ArcProbe.Xref.Tests -o tests/ArcProbe.Xref.Tests -f net8.0
dotnet new xunit -n ArcProbe.Adapters.Tests -o tests/ArcProbe.Adapters.Tests -f net8.0
dotnet new xunit -n ArcProbe.Dynamic.Tests -o tests/ArcProbe.Dynamic.Tests -f net8.0
dotnet new xunit -n ArcProbe.Application.Tests -o tests/ArcProbe.Application.Tests -f net8.0
dotnet new xunit -n ArcProbe.Cli.Tests -o tests/ArcProbe.Cli.Tests -f net8.0
```

- [ ] **Step 2: Add project references and central package versions**

Add every project to `ArcProbe.sln` with `dotnet sln ArcProbe.sln add`, then add the dependency graph listed above with `dotnet add reference`. Add `Microsoft.Data.Sqlite` to `ArcProbe.Xref`, `System.CommandLine` to `ArcProbe.Cli`, and the xUnit runner and coverlet packages to every xUnit project. Put the package versions from the Tech Stack section in `Directory.Packages.props`. Set `TreatWarningsAsErrors` and nullable reference types in `Directory.Build.props`.

- [ ] **Step 3: Add a smoke test and run it**

Create `tests/ArcProbe.Domain.Tests/SmokeTests.cs` with `Assert.True(typeof(object).Assembly is not null)`, add the test project to the solution, and run:

```bash
dotnet restore ArcProbe.sln
dotnet test tests/ArcProbe.Domain.Tests/ArcProbe.Domain.Tests.csproj
```

Expected result is one passing test and no compiler warnings.

- [ ] **Step 4: Commit the bootstrap**

```bash
git add global.json Directory.Build.props Directory.Packages.props ArcProbe.sln src tests
git commit -m "build: bootstrap ArcProbe phase one solution"
```

### Task 2: Implement domain diagnostics and immutable contracts

**Files:**
- Create: `src/ArcProbe.Domain/Diagnostics/DiagnosticSeverity.cs`
- Create: `src/ArcProbe.Domain/Diagnostics/Diagnostic.cs`
- Create: `src/ArcProbe.Domain/Diagnostics/DiagnosticSummary.cs`
- Create: `src/ArcProbe.Domain/Diagnostics/DiagnosticResult.cs`
- Create: `src/ArcProbe.Domain/Workspace/WorkspaceProfile.cs`
- Create: `src/ArcProbe.Domain/Workspace/WorkspaceContext.cs`
- Create: `src/ArcProbe.Domain/Addresses/Address3DS.cs`
- Create: `src/ArcProbe.Domain/Identifiers/Crc32Id.cs`
- Create: `src/ArcProbe.Domain/Contracts/IReadOnlyVfs.cs`
- Create: `src/ArcProbe.Domain/Contracts/IInspector.cs`
- Create: `src/ArcProbe.Domain/Contracts/IXrefIndexer.cs`
- Create: `src/ArcProbe.Domain/Contracts/IXrefQuery.cs`
- Create: `src/ArcProbe.Domain/Contracts/IStaticAnalyzer.cs`
- Create: `src/ArcProbe.Domain/Contracts/IDynamicProbe.cs`
- Test: `tests/ArcProbe.Domain.Tests/Diagnostics/DiagnosticResultTests.cs`
- Test: `tests/ArcProbe.Domain.Tests/Addresses/Address3DSTests.cs`

**Interfaces:**
- `Diagnostic` is an immutable record with `Code`, `Severity`, `Location`, `Expected`, `Actual`, and `RemediationHint`.
- `DiagnosticResult` contains `Status`, `ErrorCount`, `WarningCount`, `ElapsedMs`, and `IReadOnlyList<Diagnostic>`.
- `Address3DS` exposes `FromUInt32`, `ToUInt32`, and `AddSignedOffset` and rejects overflow.
- Every async contract accepts a `CancellationToken` and returns the result types named in the design document.

- [ ] **Step 1: Write failing diagnostic tests**

```csharp
[Fact]
public void ErrorDiagnosticSetsFailedSummary()
{
    var result = DiagnosticResult.From(
        TimeSpan.FromMilliseconds(12),
        [new Diagnostic("L5-T2B-ALIGN-001", DiagnosticSeverity.Error,
            "memory://fixture#0x10", "offset % 16 == 0", "0x11", "add padding")]);

    Assert.Equal("FAILED", result.Status);
    Assert.Equal(1, result.ErrorCount);
    Assert.Equal(0, result.WarningCount);
}
```

Run `dotnet test tests/ArcProbe.Domain.Tests/ArcProbe.Domain.Tests.csproj --filter DiagnosticResultTests`. It must fail because the records do not exist yet.

- [ ] **Step 2: Implement the records and value objects**

Use `record` or `record struct` with init-only members. `DiagnosticResult.From` counts errors and warnings without mutating the input list. `Address3DS.AddSignedOffset` throws `ArgumentOutOfRangeException` when the result is outside `uint` range.

- [ ] **Step 3: Implement the public contracts**

Define the interfaces exactly as the design document. Keep process-specific types out of `Domain`. Put `ProbeSpec`, `StaticFunctionRequest`, and `XrefQuery` in `Domain.Contracts` as immutable records.

- [ ] **Step 4: Run the focused tests**

```bash
dotnet test tests/ArcProbe.Domain.Tests/ArcProbe.Domain.Tests.csproj --filter "FullyQualifiedName~DiagnosticResultTests|FullyQualifiedName~Address3DSTests"
```

Expected result is PASS with nullable and analyzer warnings at zero.

- [ ] **Step 5: Commit the domain contracts**

```bash
git add src/ArcProbe.Domain tests/ArcProbe.Domain.Tests
git commit -m "feat: add ArcProbe domain diagnostics and contracts"
```

### Task 3: Load and validate workspace profiles

**Files:**
- Create: `src/ArcProbe.Application/Workspace/WorkspaceProfileLoader.cs`
- Create: `src/ArcProbe.Application/Workspace/WorkspaceProfileValidationException.cs`
- Modify: `src/ArcProbe.Application/ArcProbe.Application.csproj`
- Create: `tests/ArcProbe.Application.Tests/Workspace/WorkspaceProfileLoaderTests.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/Profiles/ProfileJsonBuilder.cs`

**Interfaces:**
- `WorkspaceProfileLoader.LoadAsync(string profilePath, CancellationToken)` returns `WorkspaceProfile`.
- The loader parses `profileName`, `titleIds`, `paths`, `externalTools`, and `gdbStub` without resolving environment-specific paths.
- Missing JSON sections and empty required path values raise `WorkspaceProfileValidationException` with a field name and a stable diagnostic code.

- [ ] **Step 1: Write profile loader tests**

Cover a valid profile, missing `paths.vanillaCodeBinPath`, an invalid `gdbStub.port`, and a profile that contains optional `modCodeIpsPath` as `null`. Assert that optional values remain optional and required fields produce `L5-PROFILE-001`.

- [ ] **Step 2: Run the tests to verify failure**

```bash
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter WorkspaceProfileLoaderTests
```

Expected result is FAIL with the loader type missing.

- [ ] **Step 3: Implement strict JSON parsing**

Use `System.Text.Json` with case-sensitive property names, reject trailing garbage, and map JSON values into immutable domain records. Do not check that external executables exist in the loader. That check belongs to the process runner so profile parsing remains deterministic.

- [ ] **Step 4: Verify valid and invalid cases**

Run the focused test command again. Expected result is PASS with explicit assertions for each validation code.

- [ ] **Step 5: Commit the profile loader**

```bash
git add src/ArcProbe.Application/Workspace tests/ArcProbe.Application.Tests/Workspace tests/ArcProbe.Tests.Synthetic/Profiles
git commit -m "feat: add workspace profile loading"
```

### Task 4: Build read-only VFS and IPS virtual memory

**Files:**
- Create: `src/ArcProbe.Vfs/ReadOnly/MemoryReadOnlyVfs.cs`
- Create: `src/ArcProbe.Vfs/ReadOnly/OverlayReadOnlyVfs.cs`
- Create: `src/ArcProbe.Vfs/Archives/IArchiveDirectory.cs`
- Create: `src/ArcProbe.Vfs/Archives/Arc0VfsReader.cs`
- Create: `src/ArcProbe.Vfs/Archives/XpckVfsReader.cs`
- Create: `src/ArcProbe.Vfs/Ips/IpsRecord.cs`
- Create: `src/ArcProbe.Vfs/Ips/IpsParser.cs`
- Create: `src/ArcProbe.Vfs/Ips/IpsMemoryMap.cs`
- Create: `src/ArcProbe.Vfs/Ips/MemorySegment.cs`
- Create: `src/ArcProbe.Vfs/Hashing/Sha256Hasher.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/Archives/SyntheticArc0Builder.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/Ips/SyntheticIpsBuilder.cs`
- Test: `tests/ArcProbe.Vfs.Tests/ReadOnly/OverlayReadOnlyVfsTests.cs`
- Test: `tests/ArcProbe.Vfs.Tests/Ips/IpsMemoryMapTests.cs`

**Interfaces:**
- `IReadOnlyVfs.OpenReadAsync` returns a seekable read stream and has no write or delete method.
- `IpsMemoryMap.ReadByte`, `ReadBytes`, `FileOffsetToVirtualAddress`, and `VirtualAddressToFileOffset` are deterministic for mapped sections.
- `IpsRecord` stores offset, payload, and whether the record came from a patch file.

- [ ] **Step 1: Write read-only and address-map tests**

```csharp
[Fact]
public async Task OverlayReadsPatchBytesWithoutChangingBase()
{
    var baseVfs = new MemoryReadOnlyVfs(new Dictionary<string, byte[]> { ["code.bin"] = [0x10, 0x20] });
    var overlay = new OverlayReadOnlyVfs(baseVfs, new Dictionary<string, byte[]> { ["code.bin"] = [0x10, 0x99] });

    await using var stream = await overlay.OpenReadAsync("code.bin", CancellationToken.None);
    Assert.Equal(new byte[] { 0x10, 0x99 }, await ReadAllAsync(stream));
    await using var original = await baseVfs.OpenReadAsync("code.bin", CancellationToken.None);
    Assert.Equal(new byte[] { 0x10, 0x20 }, await ReadAllAsync(original));
}
```

Add tests for a 16-byte section starting at virtual address `0x00100000`, an IPS replacement at file offset `0x04`, and an unmapped address that raises `KeyNotFoundException`.

- [ ] **Step 2: Run the tests to verify failure**

```bash
dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --filter "FullyQualifiedName~OverlayReadOnlyVfsTests|FullyQualifiedName~IpsMemoryMapTests"
```

Expected result is FAIL with missing readers and map types.

- [ ] **Step 3: Implement memory VFS and overlay semantics**

Copy input bytes into immutable arrays when constructing `MemoryReadOnlyVfs`. Have the overlay resolve a patched path first, then delegate to the base VFS. Do not expose the backing arrays.

- [ ] **Step 4: Implement IPS parser and virtual address conversion**

Parse the IPS records required by the synthetic builder, retain the original file offset and payload, and apply records to a copied memory segment. Reject records outside the segment with `IPS-RANGE` data returned by the caller rather than truncating them. Keep patch metadata separate from bytes so static analysis can report patched regions.

- [ ] **Step 5: Add ARC0 and XPCK reader seams**

Implement `Arc0VfsReader` and `XpckVfsReader` behind an `IArchiveDirectory` seam. The synthetic builders must expose nested paths without writing extracted files. Unsupported or malformed headers return a stable `L5-ARCHIVE-001` diagnostic through the Application layer.

- [ ] **Step 6: Run focused and full VFS tests**

```bash
dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj
```

Expected result is PASS, including a test that verifies the base array is unchanged after an overlay read.

- [ ] **Step 7: Commit the VFS and IPS map**

```bash
git add src/ArcProbe.Vfs tests/ArcProbe.Vfs.Tests tests/ArcProbe.Tests.Synthetic/Archives tests/ArcProbe.Tests.Synthetic/Ips
git commit -m "feat: add read-only VFS and IPS memory map"
```

### Task 5: Implement `CfgBin` linting and BattleCommand relationship checks

**Files:**
- Create: `src/ArcProbe.Inspectors/CfgBin/CfgBinDocument.cs`
- Create: `src/ArcProbe.Inspectors/CfgBin/T2bReader.cs`
- Create: `src/ArcProbe.Inspectors/CfgBin/RdbnReader.cs`
- Create: `src/ArcProbe.Inspectors/CfgBin/CfgBinInspector.cs`
- Create: `src/ArcProbe.Inspectors/CfgBin/AlignmentLinter.cs`
- Create: `src/ArcProbe.Inspectors/CfgBin/TypeDescriptorValidator.cs`
- Create: `src/ArcProbe.Inspectors/CfgBin/StringTableValidator.cs`
- Create: `src/ArcProbe.Inspectors/CfgBin/BattleCommandRelationshipChecker.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/CfgBin/SyntheticT2bBuilder.cs`
- Create: `tests/ArcProbe.Inspectors.Tests/CfgBin/CfgBinInspectorTests.cs`

**Interfaces:**
- `CfgBinInspector.InspectAsync(InspectionContext, CancellationToken)` returns `L5-T2B-ALIGN-001` for a footer or section not aligned to 16 bytes.
- `TypeDescriptorValidator` validates the 2-bit descriptor sequence against the actual parameter count.
- `StringTableValidator` ensures every string offset is within the string table and begins after a NUL boundary with valid UTF-8 or Shift-JIS lead bytes.
- `BattleCommandRelationshipChecker` compares parent IDs, child indexes, and child counts using a supplied profile rule.

- [ ] **Step 1: Write the alignment and type-bit tests**

Generate one valid synthetic T2B, then create 15 variants by changing the string table length from `+1` through `+15` without adding padding. Assert that each variant contains exactly one `L5-T2B-ALIGN-001` error. Add tests for a string offset outside the table and a descriptor count mismatch.

- [ ] **Step 2: Run the inspector tests to verify failure**

```bash
dotnet test tests/ArcProbe.Inspectors.Tests/ArcProbe.Inspectors.Tests.csproj --filter CfgBinInspectorTests
```

Expected result is FAIL because the reader and inspector are absent.

- [ ] **Step 3: Implement the synthetic format and parser boundaries**

Make `SyntheticT2bBuilder` write a header, entry region, string table, padding, and footer using explicit little-endian offsets. `T2bReader` must preserve unknown bytes in `CfgBinDocument` and must never rewrite the input stream.

- [ ] **Step 4: Implement validators and diagnostics**

Run alignment, padding-value, descriptor, string-offset, and parent-child checks in a deterministic order. Return diagnostics with the virtual URI and byte offset. Use `ERROR` for structural violations and `WARNING` for a non-standard padding byte that does not make the file unreadable.

- [ ] **Step 5: Run the full inspector suite**

```bash
dotnet test tests/ArcProbe.Inspectors.Tests/ArcProbe.Inspectors.Tests.csproj
```

Expected result is PASS for valid T2B, all 15 alignment variants, type-bit mismatch, invalid string offset, and BattleCommand parent-child mismatch.

- [ ] **Step 6: Commit the CfgBin inspector**

```bash
git add src/ArcProbe.Inspectors/CfgBin tests/ArcProbe.Inspectors.Tests/CfgBin tests/ArcProbe.Tests.Synthetic/CfgBin
git commit -m "feat: add CfgBin alignment and relationship linting"
```

### Task 6: Add the safe external process runner and Rizin adapter

**Files:**
- Create: `src/ArcProbe.Adapters/Processes/ProcessSpec.cs`
- Create: `src/ArcProbe.Adapters/Processes/ProcessResult.cs`
- Create: `src/ArcProbe.Adapters/Processes/IExternalProcessRunner.cs`
- Create: `src/ArcProbe.Adapters/Processes/ExternalProcessRunner.cs`
- Create: `src/ArcProbe.Adapters/Rizin/RizinCliAdapter.cs`
- Create: `src/ArcProbe.Adapters/Rizin/RizinJsonModels.cs`
- Test: `tests/ArcProbe.Adapters.Tests/Processes/ExternalProcessRunnerTests.cs`
- Test: `tests/ArcProbe.Adapters.Tests/Rizin/RizinCliAdapterTests.cs`

**Interfaces:**
- `ProcessSpec` stores executable path, argument list, working directory, environment overrides, timeout, and maximum captured bytes.
- `IExternalProcessRunner.RunAsync(ProcessSpec, CancellationToken)` returns `ProcessResult` with exit code, stdout, stderr, duration, and `TimedOut`.
- `RizinCliAdapter.DisassembleAsync` and `SearchImmediateValuesAsync` accept `IpsMemoryMap` and return typed JSON models.

- [ ] **Step 1: Write process safety tests**

Use a test executable that prints a known string and a second one that sleeps past a 50 ms timeout. Assert that arguments remain separate, the timeout terminates the process, stdout is capped, and the result contains the exit code.

- [ ] **Step 2: Run the tests to verify failure**

```bash
dotnet test tests/ArcProbe.Adapters.Tests/ArcProbe.Adapters.Tests.csproj --filter ExternalProcessRunnerTests
```

Expected result is FAIL with missing runner types.

- [ ] **Step 3: Implement `ExternalProcessRunner`**

Use `ProcessStartInfo.ArgumentList`, `UseShellExecute = false`, redirected standard streams, a linked cancellation token, and a process-tree kill on timeout. Never concatenate arguments into a shell command. Enforce the output byte cap while reading streams.

- [ ] **Step 4: Implement the Rizin JSON adapter**

Generate the `om`, `pdj`, `/vj`, and `axtj` command sequence from the virtual map. Parse only JSON output into `RizinDisassembly`, `RizinSearchHit`, and `RizinXref` records. Treat non-zero exit or malformed JSON as a typed adapter error.

- [ ] **Step 5: Run adapter tests and commit**

```bash
dotnet test tests/ArcProbe.Adapters.Tests/ArcProbe.Adapters.Tests.csproj
git add src/ArcProbe.Adapters tests/ArcProbe.Adapters.Tests
git commit -m "feat: add safe process runner and Rizin adapter"
```

### Task 7: Implement the GDB/MI one-shot probe with guaranteed detach

**Files:**
- Create: `src/ArcProbe.Adapters/Gdb/GdbMiCommand.cs`
- Create: `src/ArcProbe.Adapters/Gdb/GdbMiResponse.cs`
- Create: `src/ArcProbe.Adapters/Gdb/GdbMiAdapter.cs`
- Create: `src/ArcProbe.DynamicProbe/GdbOneShotProbe.cs`
- Create: `src/ArcProbe.DynamicProbe/ProbeCaptureResult.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/Gdb/MockGdbMiServer.cs`
- Test: `tests/ArcProbe.Dynamic.Tests/GdbOneShotProbeTests.cs`

**Interfaces:**
- `GdbMiAdapter` starts `arm-none-eabi-gdb.exe --interpreter=mi3 -nx`, connects to the configured host and port, and exposes command/response methods.
- `GdbOneShotProbe.CaptureAsync(ProbeSpec, CancellationToken)` returns `ProbeCaptureResult` with `TargetAddress`, `Hits`, `DetachedCleanly`, and error diagnostics.
- Cleanup is idempotent and can run after a partially established session.

- [ ] **Step 1: Write the three lifecycle tests**

With `MockGdbMiServer`, test a normal hit, a timeout before a hit, and a target termination. Each test must assert that `-break-delete` is sent before `-target-detach`, the process receives termination, and `DetachedCleanly` is true only when the detach acknowledgement is received.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Dynamic.Tests/ArcProbe.Dynamic.Tests.csproj --filter GdbOneShotProbeTests
```

Expected result is FAIL because the session and probe types do not exist.

- [ ] **Step 3: Implement MI framing and command serialization**

Parse MI result records by token and class, preserve raw text for diagnostics, and expose typed register and memory values. Serialize the capture plan for `r0-r12`, `sp`, `lr`, `pc`, `cpsr`, optional memory expressions, and optional return capture.

- [ ] **Step 4: Implement the one-shot lifecycle**

Create the breakpoint, wait for the configured hit condition, capture registers and memory, optionally set a temporary return breakpoint, and execute cleanup from `finally`. Cancellation must trigger the same cleanup path as timeout.

- [ ] **Step 5: Run focused and full dynamic tests**

```bash
dotnet test tests/ArcProbe.Dynamic.Tests/ArcProbe.Dynamic.Tests.csproj
dotnet test tests/ArcProbe.Adapters.Tests/ArcProbe.Adapters.Tests.csproj
```

Expected result is PASS with cleanup assertions visible in test output.

- [ ] **Step 6: Commit the GDB probe**

```bash
git add src/ArcProbe.Adapters/Gdb src/ArcProbe.DynamicProbe tests/ArcProbe.Dynamic.Tests tests/ArcProbe.Tests.Synthetic/Gdb
git commit -m "feat: add non-invasive GDB MI one-shot probe"
```

### Task 8: Build the SQLite xref index, queries, and ID diff

**Files:**
- Create: `src/ArcProbe.Xref/Model/XrefNode.cs`
- Create: `src/ArcProbe.Xref/Model/XrefEdge.cs`
- Create: `src/ArcProbe.Xref/Model/XrefSnapshot.cs`
- Create: `src/ArcProbe.Xref/Storage/XrefDatabase.cs`
- Create: `src/ArcProbe.Xref/Indexing/XrefIndexer.cs`
- Create: `src/ArcProbe.Xref/Queries/XrefQueryService.cs`
- Create: `src/ArcProbe.Xref/Queries/XrefDiffService.cs`
- Test: `tests/ArcProbe.Xref.Tests/Storage/XrefDatabaseTests.cs`
- Test: `tests/ArcProbe.Xref.Tests/Queries/XrefDiffServiceTests.cs`

**Interfaces:**
- `XrefNode` has `Id`, `Kind`, `DomainKey`, `SourceUri`, `ContentHash`, and metadata JSON.
- `XrefEdge` has source, target, relation, and argument metadata.
- `XrefDatabase` creates `Nodes`, `Edges`, and `IndexMetadata` tables and updates them in one transaction.
- `XrefDiffService.Compare` returns edges present for the base ID and absent for the target ID.

- [ ] **Step 1: Write storage and diff tests**

Insert a `BattleCommand` 1626 graph with child, effect, and XQ edges and a target graph for 1761 missing the XQ edge. Assert that the diff reports the missing relation and includes both source URIs.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Xref.Tests/ArcProbe.Xref.Tests.csproj --filter "FullyQualifiedName~XrefDatabaseTests|FullyQualifiedName~XrefDiffServiceTests"
```

Expected result is FAIL with missing database and query services.

- [ ] **Step 3: Implement schema creation and transactional writes**

Use parameterized `Microsoft.Data.Sqlite` commands. Add unique constraints for node identity and edge identity. Store the input hashes and schema version in `IndexMetadata`.

- [ ] **Step 4: Implement query and diff normalization**

Normalize node IDs by domain and key, traverse only requested relationships, and sort results by source URI, relation, and target key for deterministic JSON.

- [ ] **Step 5: Run tests and commit**

```bash
dotnet test tests/ArcProbe.Xref.Tests/ArcProbe.Xref.Tests.csproj
git add src/ArcProbe.Xref tests/ArcProbe.Xref.Tests
git commit -m "feat: add SQLite xref graph and ID diff"
```

### Task 9: Orchestrate Phase 1 use cases

**Files:**
- Create: `src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs`
- Create: `src/ArcProbe.Application/UseCases/QueryXrefUseCase.cs`
- Create: `src/ArcProbe.Application/UseCases/AnalyzeStaticFunctionUseCase.cs`
- Create: `src/ArcProbe.Application/UseCases/CaptureDynamicProbeUseCase.cs`
- Create: `src/ArcProbe.Application/Composition/ApplicationServices.cs`
- Create: `tests/ArcProbe.Application.Tests/UseCases/LintWorkspaceUseCaseTests.cs`
- Create: `tests/ArcProbe.Application.Tests/UseCases/CaptureDynamicProbeUseCaseTests.cs`

**Interfaces:**
- `LintWorkspaceUseCase.ExecuteAsync` runs configured inspectors and returns `DiagnosticResult`.
- `QueryXrefUseCase.ExecuteAsync` delegates to `IXrefQuery` and returns deterministic results.
- `AnalyzeStaticFunctionUseCase.ExecuteAsync` overlays IPS before calling `IStaticAnalyzer`.
- `CaptureDynamicProbeUseCase.ExecuteAsync` passes profile timeout and `ProbeSpec` to `IDynamicProbe` and preserves cleanup status.

- [ ] **Step 1: Write use-case tests with fakes**

Create fake VFS, inspector, static analyzer, xref query, and dynamic probe implementations. Assert that a lint error changes only `DiagnosticResult.Status`, a static request receives the overlay, and a dirty detach result is returned as an environment error.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter UseCases
```

Expected result is FAIL with missing use cases.

- [ ] **Step 3: Implement composition and use cases**

Register production implementations through `ApplicationServices`. Keep orchestration in Application and return domain result types. Map `WorkspaceProfileValidationException`, adapter failures, and cancellation to stable diagnostics.

- [ ] **Step 4: Run Application tests**

```bash
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj
```

Expected result is PASS and no test reaches a real external executable.

- [ ] **Step 5: Commit the Application layer**

```bash
git add src/ArcProbe.Application tests/ArcProbe.Application.Tests
git commit -m "feat: add Phase 1 application use cases"
```

### Task 10: Expose the Phase 1 CLI

**Files:**
- Modify: `src/ArcProbe.Cli/Program.cs`
- Create: `src/ArcProbe.Cli/Commands/CommandFactory.cs`
- Create: `src/ArcProbe.Cli/Formatting/OutputFormat.cs`
- Create: `src/ArcProbe.Cli/Formatting/ResultFormatter.cs`
- Create: `src/ArcProbe.Cli/ExitCode.cs`
- Test: `tests/ArcProbe.Cli.Tests/CliContractTests.cs`

**Interfaces:**
- Commands are `lint`, `xref compare`, `static inspect`, and `probe once` with the flags defined in the design document.
- `ResultFormatter` writes valid JSON, table, or Markdown without changing the underlying result.
- The process returns exit code `0`, `1`, or `2` according to the global constraints.

- [ ] **Step 1: Write CLI contract tests**

Invoke the command root with an in-memory Application fixture. Assert that `lint --format json` emits a `summary` and `diagnostics` property, `xref compare` accepts `--id-base 1626 --id-target 1761 --domain battle_command`, and a validation error returns `1`.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Cli.Tests/ArcProbe.Cli.Tests.csproj --filter CliContractTests
```

Expected result is FAIL because commands and formatters are absent.

- [ ] **Step 3: Implement command parsing and formatters**

Use `System.CommandLine` options that map directly to Application request records. Keep path validation and all inspection rules in Application. Table output must include code, severity, location, and remediation. Markdown output must be stable across runs.

- [ ] **Step 4: Verify exit codes with a built executable**

```bash
dotnet build src/ArcProbe.Cli/ArcProbe.Cli.csproj --configuration Release
dotnet run --project src/ArcProbe.Cli/ArcProbe.Cli.csproj -- lint --profile tests/fixtures/valid.profile.json --target tests/fixtures/valid.arc0 --format json
```

Expected result is exit code `0` for the valid synthetic fixture. Use a misaligned fixture to verify exit code `1` and a missing executable profile to verify exit code `2`.

- [ ] **Step 5: Commit the CLI**

```bash
git add src/ArcProbe.Cli tests/ArcProbe.Cli.Tests
git commit -m "feat: add Phase 1 ArcProbe CLI"
```

### Task 11: Add Phase 1 quality gates and license audit

**Files:**
- Create: `build/verify-phase1.ps1`
- Create: `build/check-licenses.ps1`
- Create: `build/allowed-licenses.json`
- Create: `tests/ArcProbe.Tests.Synthetic/README.md`
- Modify: `README.md`

**Interfaces:**
- `verify-phase1.ps1` and `check-licenses.ps1` return a zero exit code only when all Phase 1 checks pass.
- The synthetic fixture policy is documented for implementers and reviewers.

**Interfaces:**
- `build/verify-phase1.ps1` runs restore, build, all tests, and the CLI synthetic smoke checks and fails on any nonzero command.
- `build/check-licenses.ps1` reads `dotnet list package --include-transitive`, compares package IDs and declared licenses with `allowed-licenses.json`, and exits nonzero for GPL or AGPL.

- [ ] **Step 1: Write the license allowlist and synthetic fixture policy**

Allow only MIT, Apache-2.0, BSD-2-Clause, BSD-3-Clause, and ISC for NuGet dependencies. Document that real title assets are prohibited and all fixtures are generated by builders in `ArcProbe.Tests.Synthetic`.

- [ ] **Step 2: Implement the verification scripts**

Have `verify-phase1.ps1` invoke `dotnet test ArcProbe.sln --configuration Release --collect:"XPlat Code Coverage"` and the CLI smoke commands. Have `check-licenses.ps1` print the offending package ID and license before exiting with code `1`.

- [ ] **Step 3: Run the complete gate**

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-phase1.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File build/check-licenses.ps1
```

Expected result is PASS with no copyrighted files and no disallowed dependency.

- [ ] **Step 4: Commit the gate**

```bash
git add build README.md tests/ArcProbe.Tests.Synthetic/README.md
git commit -m "test: add Phase 1 verification and license gates"
```

### Task 12: Phase 1 handoff and independent review

**Files:**
- Review: all Phase 1 commits and the design document
- Update: `docs/superpowers/plans/2026-12-26-arcprobe-phase1-mvp-implementation-plan.md` only if a discovered contract correction is required

**Interfaces:**
- The handoff artifact contains the accepted commit SHA, test commands, gate results, review findings, and correction status.

- [ ] **Step 1: Delegate implementation and correction work**

Send each task to `accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast` with Effort `xHigh`. Require the task commit, focused test output, full gate output where applicable, and changed-file list.

- [ ] **Step 2: Delegate the independent review**

Send the complete Phase 1 diff to `gpt-6.3-astra-fast` with Effort `Max`. Require findings grouped as blocker, required correction, or observation. Review must explicitly check read-only behavior, IPS overlay isolation, GDB cleanup, exit codes, synthetic-only tests, and package licenses.

- [ ] **Step 3: Correct and re-review blockers**

Return each blocker to the implementation delegate, rerun the affected focused test and `build/verify-phase1.ps1`, then send the new diff to the same reviewer for confirmation.

- [ ] **Step 4: Record the Phase 1 acceptance**

Record the accepted commit SHA, test commands, license audit result, and any explicitly accepted observations in the implementation tracking record before starting Phase 2.
