# ArcProbe Phase 2 UI and XQ Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Extend the Phase 1 MVP with `.xa` ANMC layout inspection, `.xi` IMGC atlas validation, XtractQuery-backed `.xq` analysis, UI-specific xref edges, and the `ui-trace` CLI command.

**Architecture:** Keep binary parsing in `ArcProbe.Inspectors`, XtractQuery process control in `ArcProbe.Adapters`, UI graph normalization in `ArcProbe.Xref`, and tracing orchestration in `ArcProbe.Application`. UI assets remain read-only and all `.xq` output is treated as untrusted external-process data.

**Tech Stack:** Existing .NET 8 solution from Phase 1, `System.Text.Json`, `System.Buffers.Binary`, `Microsoft.Data.Sqlite` 8.0.11, xUnit 2.9.2, and the Phase 1 `IExternalProcessRunner`.

**Spec:** [ArcProbe integration suite design](../specs/2026-12-26-arcprobe-integration-suite-design.md), based on [ArcProbe Specification v1.0](../../ArcProbe_Specification_v1.0.md)

## Global Constraints

- Phase 1 must be accepted and its verification gate must pass before Phase 2 starts.
- Target Windows 10 / 11 x64 and C# on .NET 8 or later.
- Keep all `.xa`, `.xi`, `.xq`, and archive inputs read-only. Do not write a decompiled or extracted asset back to the source archive.
- Do not implement encryption, DRM bypass, save-data editing, or online modification.
- Do not include game binaries, game text, textures, or other copyrighted assets in the repository or tests.
- Do not link GPL / AGPL source or DLLs into the solution. XtractQuery must run through `IExternalProcessRunner` and exchange JSON or temporary files only.
- Use generated synthetic ANMC, IMGC, and XQ fixtures for automated tests.
- `ui-trace` must return deterministic JSON, table, and Markdown representations through the shared formatter and must preserve CLI exit codes `0`, `1`, and `2`.
- Code implementation and correction are delegated to `accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast` with Effort `xHigh`.
- Code review is delegated to `gpt-6.3-astra-fast` with Effort `Max` after every implementation task and after every correction cycle.

---

### Task 1: Add schema registry and UI domain records

**Files:**
- Create: `src/ArcProbe.Domain/Schema/SchemaRegistryProfile.cs`
- Create: `src/ArcProbe.Domain/Schema/SchemaRegistry.cs`
- Create: `src/ArcProbe.Domain/Ui/TextureReference.cs`
- Create: `src/ArcProbe.Domain/Ui/UiLayoutReference.cs`
- Create: `src/ArcProbe.Domain/Ui/UiTraceResult.cs`
- Create: `src/ArcProbe.Domain/Xref/XqCallReference.cs`
- Test: `tests/ArcProbe.Domain.Tests/Schema/SchemaRegistryTests.cs`
- Test: `tests/ArcProbe.Domain.Tests/Ui/UiTraceResultTests.cs`

**Interfaces:**
- `SchemaRegistry.LoadAsync(string schemaDirectory, CancellationToken)` loads ID dictionaries, CRC32 names, `methodMapping.json`, and `symbols.csv` without embedding title-specific values in code.
- `UiLayoutReference` stores layout URI, texture name, UV rectangle, cell coordinates, and slot index.
- `UiTraceResult` stores the requested texture and cell, matching layouts, script calls, and diagnostics.

- [ ] **Step 1: Write schema and trace result tests**

Create temporary synthetic files for `crc32.json`, `methodMapping.json`, and `symbols.csv`. Assert that the registry resolves a CRC32 to a name and that an absent optional dictionary produces a warning instead of an exception. Assert that `UiTraceResult` sorts layout paths and script calls.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Domain.Tests/ArcProbe.Domain.Tests.csproj --filter "FullyQualifiedName~SchemaRegistryTests|FullyQualifiedName~UiTraceResultTests"
```

Expected result is FAIL because the records and registry do not exist.

- [ ] **Step 3: Implement immutable records and registry loading**

Use `System.Text.Json` for JSON dictionaries and a line parser for `symbols.csv`. Keep unknown schema fields ignored, preserve source file paths in diagnostics, and make the registry immutable after loading.

- [ ] **Step 4: Run focused tests and commit**

```bash
dotnet test tests/ArcProbe.Domain.Tests/ArcProbe.Domain.Tests.csproj --filter "FullyQualifiedName~SchemaRegistryTests|FullyQualifiedName~UiTraceResultTests"
git add src/ArcProbe.Domain/Schema src/ArcProbe.Domain/Ui src/ArcProbe.Domain/Xref tests/ArcProbe.Domain.Tests/Schema tests/ArcProbe.Domain.Tests/Ui
git commit -m "feat: add UI domain records and schema registry"
```

### Task 2: Implement IMGC atlas cell validation

**Files:**
- Create: `src/ArcProbe.Inspectors/Imgc/ImgcHeader.cs`
- Create: `src/ArcProbe.Inspectors/Imgc/ImgcAtlas.cs`
- Create: `src/ArcProbe.Inspectors/Imgc/ImgcAtlasChecker.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/Imgc/SyntheticImgcBuilder.cs`
- Test: `tests/ArcProbe.Inspectors.Tests/Imgc/ImgcAtlasCheckerTests.cs`

**Interfaces:**
- `ImgcAtlasChecker.InspectAsync(Stream, IReadOnlyList<CellCoordinate>, CancellationToken)` returns diagnostics and cell metadata.
- A cell is valid only when its rectangle lies inside the image dimensions and its sampled pixels are not fully transparent.
- A comparison request can compare format, compression, and resolution against a synthetic baseline descriptor without opening a real game asset.

- [ ] **Step 1: Write cell-range and transparency tests**

Build a `20 x 20` atlas with one opaque cell at `(0, 0)` and one fully transparent cell at `(1, 0)`. Assert that `(0, 0)` passes, `(1, 0)` returns `L5-IMGC-EMPTY-001`, and `(20, 0)` returns `L5-IMGC-CELL-001`.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Inspectors.Tests/ArcProbe.Inspectors.Tests.csproj --filter ImgcAtlasCheckerTests
```

Expected result is FAIL because the IMGC reader is absent.

- [ ] **Step 3: Implement header parsing and cell sampling**

Parse dimensions, tile size, pixel format, compression flag, and pixel payload from the synthetic IMGC contract. Use checked arithmetic for cell rectangles and stream reads. Never allocate a full decoded texture when the cell can be sampled from the encoded fixture.

- [ ] **Step 4: Implement diagnostics and baseline comparison**

Return stable locations in the form `virtual-uri#cell=<x>,<y>`. Emit `WARNING` for a format or compression difference and `ERROR` for an out-of-range or fully transparent requested cell.

- [ ] **Step 5: Run tests and commit**

```bash
dotnet test tests/ArcProbe.Inspectors.Tests/ArcProbe.Inspectors.Tests.csproj --filter ImgcAtlasCheckerTests
git add src/ArcProbe.Inspectors/Imgc tests/ArcProbe.Inspectors.Tests/Imgc tests/ArcProbe.Tests.Synthetic/Imgc
git commit -m "feat: add IMGC atlas cell checks"
```

### Task 3: Implement ANMC layout reference extraction

**Files:**
- Create: `src/ArcProbe.Inspectors/Anmc/AnmcLayout.cs`
- Create: `src/ArcProbe.Inspectors/Anmc/AnmcUiInspector.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/Anmc/SyntheticAnmcBuilder.cs`
- Test: `tests/ArcProbe.Inspectors.Tests/Anmc/AnmcUiInspectorTests.cs`

**Interfaces:**
- `AnmcUiInspector.InspectAsync(Stream, SchemaRegistry, CancellationToken)` returns `UiLayoutReference` records.
- A layout reference includes texture CRC32, resolved texture name when available, UV rectangle, cell coordinate, and slot index.

- [ ] **Step 1: Write extraction tests**

Create a synthetic layout containing two texture references, one known CRC32 and one unknown CRC32. Assert that both references are returned, the known name is resolved, the unknown name remains the hexadecimal CRC32, and UV coordinates are normalized to the source dimensions.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Inspectors.Tests/ArcProbe.Inspectors.Tests.csproj --filter AnmcUiInspectorTests
```

Expected result is FAIL because the ANMC parser is absent.

- [ ] **Step 3: Implement bounded ANMC parsing**

Parse only the layout header, texture reference table, UV rectangles, and slot numbers required by the design. Preserve unknown chunks as offsets and lengths. Reject a reference that points outside the stream with `L5-ANMC-REF-001`.

- [ ] **Step 4: Verify extraction and commit**

```bash
dotnet test tests/ArcProbe.Inspectors.Tests/ArcProbe.Inspectors.Tests.csproj --filter AnmcUiInspectorTests
git add src/ArcProbe.Inspectors/Anmc tests/ArcProbe.Inspectors.Tests/Anmc tests/ArcProbe.Tests.Synthetic/Anmc
git commit -m "feat: add ANMC UI reference extraction"
```

### Task 4: Add the XtractQuery process adapter

**Files:**
- Create: `src/ArcProbe.Adapters/XtractQuery/XtractQueryRequest.cs`
- Create: `src/ArcProbe.Adapters/XtractQuery/XtractQueryResult.cs`
- Create: `src/ArcProbe.Adapters/XtractQuery/XqCliAdapter.cs`
- Create: `src/ArcProbe.Adapters/XtractQuery/MethodMappingStore.cs`
- Test: `tests/ArcProbe.Adapters.Tests/XtractQuery/XqCliAdapterTests.cs`
- Test: `tests/ArcProbe.Adapters.Tests/XtractQuery/MethodMappingStoreTests.cs`

**Interfaces:**
- `XqCliAdapter.DecompileAsync(string xqPath, CancellationToken)` uses the Phase 1 `IExternalProcessRunner` and returns functions, calls, constants, and raw source locations.
- `MethodMappingStore.Resolve(string subId)` returns a mapped method name or the original `subId`.
- The adapter has no reference to XtractQuery assemblies or GPL source code.

- [ ] **Step 1: Write adapter contract tests**

Use a fake process runner that returns a JSON document containing `sub15470`, two arguments, and one constant. Assert that the adapter passes the executable path and xq path as separate arguments, maps the function name, and returns a typed parse error for malformed JSON.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Adapters.Tests/ArcProbe.Adapters.Tests.csproj --filter "FullyQualifiedName~XqCliAdapterTests|FullyQualifiedName~MethodMappingStoreTests"
```

Expected result is FAIL because the adapter and mapping store are absent.

- [ ] **Step 3: Implement the request, result, and mapping types**

Keep raw external JSON separate from normalized records. Store `methodMapping.json` in the schema directory and return a warning for an unmapped method instead of guessing its meaning.

- [ ] **Step 4: Implement the process invocation**

Call the configured executable through `IExternalProcessRunner`, enforce a timeout from the workspace profile, cap output, and preserve the external exit code in a typed adapter error.

- [ ] **Step 5: Run adapter tests and commit**

```bash
dotnet test tests/ArcProbe.Adapters.Tests/ArcProbe.Adapters.Tests.csproj --filter "FullyQualifiedName~XqCliAdapterTests|FullyQualifiedName~MethodMappingStoreTests"
git add src/ArcProbe.Adapters/XtractQuery tests/ArcProbe.Adapters.Tests/XtractQuery
git commit -m "feat: add XtractQuery adapter and method mappings"
```

### Task 5: Extend the xref graph with UI and XQ edges

**Files:**
- Create: `src/ArcProbe.Xref/Indexing/UiXrefIndexer.cs`
- Create: `src/ArcProbe.Xref/Indexing/XqXrefIndexer.cs`
- Modify: `src/ArcProbe.Xref/Model/XrefNode.cs`
- Modify: `src/ArcProbe.Xref/Model/XrefEdge.cs`
- Modify: `src/ArcProbe.Xref/Queries/XrefQueryService.cs`
- Test: `tests/ArcProbe.Xref.Tests/Indexing/UiXrefIndexerTests.cs`
- Test: `tests/ArcProbe.Xref.Tests/Indexing/XqXrefIndexerTests.cs`

**Interfaces:**
- `UiXrefIndexer` converts `UiLayoutReference` into `UiLayout` and `FaceIconCell` nodes and creates `ControlsUiLayout` and `ReferencesTexture` edges.
- `XqXrefIndexer` converts XQ function calls and constants into `XqScript`, `CallsExternalSub`, `ReferencesConstantId`, and `ControlsUiLayout` edges.
- Query results are sorted by source URI, relation, and target key.

- [ ] **Step 1: Write graph indexing tests**

Index one synthetic `.xa` that references `face_icon.xi` cell `(20, 20)` and one XQ function that selects that layout. Assert that a query for `face_icon.xi` returns both the layout and script path, with the cell coordinates in edge metadata.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Xref.Tests/ArcProbe.Xref.Tests.csproj --filter "FullyQualifiedName~UiXrefIndexerTests|FullyQualifiedName~XqXrefIndexerTests"
```

Expected result is FAIL because UI and XQ indexers are absent.

- [ ] **Step 3: Implement indexers and query filtering**

Reuse the Phase 1 database transaction and node identity rules. Add relation names as constants so CLI and MCP output cannot drift. Keep unresolvable CRC32 values as stable hexadecimal keys.

- [ ] **Step 4: Run tests and commit**

```bash
dotnet test tests/ArcProbe.Xref.Tests/ArcProbe.Xref.Tests.csproj --filter "FullyQualifiedName~UiXrefIndexerTests|FullyQualifiedName~XqXrefIndexerTests"
git add src/ArcProbe.Xref tests/ArcProbe.Xref.Tests
git commit -m "feat: index UI and XQ cross references"
```

### Task 6: Add the UI trace Application use case

**Files:**
- Create: `src/ArcProbe.Application/UseCases/TraceMenuIconSourceUseCase.cs`
- Create: `src/ArcProbe.Application/Requests/UiTraceRequest.cs`
- Test: `tests/ArcProbe.Application.Tests/UseCases/TraceMenuIconSourceUseCaseTests.cs`

**Interfaces:**
- `TraceMenuIconSourceUseCase.ExecuteAsync(UiTraceRequest, CancellationToken)` runs ANMC extraction, IMGC cell validation, XQ analysis, and xref query in the requested workspace.
- `UiTraceRequest` has `TextureName`, optional `CellX`, optional `CellY`, optional independent comparison path, and profile path.
- The use case returns `UiTraceResult` and never edits the source archive.

- [ ] **Step 1: Write orchestration tests with fakes**

Set up fake ANMC, IMGC, XQ, and xref services. Assert that an explicit cell is passed to IMGC, that an empty result is returned when no layout references the texture, and that an adapter timeout becomes a `DiagnosticSeverity.Error` with an environment error code.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter TraceMenuIconSourceUseCaseTests
```

Expected result is FAIL because the use case does not exist.

- [ ] **Step 3: Implement the use case and composition registration**

Resolve a texture name through `SchemaRegistry`, query UI and XQ edges, validate requested cells, and attach all diagnostics to the result. Use the comparison path only for format and resolution checks.

- [ ] **Step 4: Run tests and commit**

```bash
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter TraceMenuIconSourceUseCaseTests
git add src/ArcProbe.Application/UseCases/TraceMenuIconSourceUseCase.cs src/ArcProbe.Application/Requests/UiTraceRequest.cs tests/ArcProbe.Application.Tests/UseCases
git commit -m "feat: add UI icon trace use case"
```

### Task 7: Expose `ui-trace` through the CLI

**Files:**
- Modify: `src/ArcProbe.Cli/Commands/CommandFactory.cs`
- Modify: `src/ArcProbe.Cli/Formatting/ResultFormatter.cs`
- Test: `tests/ArcProbe.Cli.Tests/UiTraceCommandTests.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/Ui/UiTraceFixtureBuilder.cs`

**Interfaces:**
- Command syntax is `arcprobe ui-trace --texture <name> --cell-x <x> --cell-y <y> --compare-independent <path> --format json`.
- `--cell-x` and `--cell-y` are optional together. Supplying only one returns exit code `2`.
- JSON output includes `textureName`, `layouts`, `scripts`, `diagnostics`, and `comparison`.

- [ ] **Step 1: Write command contract tests**

Assert the valid command returns exit code `0`, a missing cell pair returns `2`, an absent texture returns `1`, and `--format md` contains a stable heading with the texture name.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Cli.Tests/ArcProbe.Cli.Tests.csproj --filter UiTraceCommandTests
```

Expected result is FAIL because the command is absent.

- [ ] **Step 3: Implement command binding and output**

Bind options to `UiTraceRequest`, call the Application use case, and reuse the Phase 1 formatter. Do not add parser or validation logic to the CLI beyond option shape validation.

- [ ] **Step 4: Run CLI tests and synthetic smoke test**

```bash
dotnet test tests/ArcProbe.Cli.Tests/ArcProbe.Cli.Tests.csproj --filter UiTraceCommandTests
dotnet run --project src/ArcProbe.Cli/ArcProbe.Cli.csproj -- ui-trace --texture face_icon.xi --format json
```

Expected result is PASS with deterministic JSON for the generated fixture.

- [ ] **Step 5: Commit the CLI command**

```bash
git add src/ArcProbe.Cli tests/ArcProbe.Cli.Tests tests/ArcProbe.Tests.Synthetic/Ui
git commit -m "feat: add ui-trace CLI command"
```

### Task 8: Run Phase 2 quality gates and review

**Files:**
- Create: `build/verify-phase2.ps1`
- Modify: `README.md`
- Review: all Phase 2 source, tests, and the Phase 1 gate

**Interfaces:**
- `verify-phase2.ps1` returns zero only when Phase 1 and Phase 2 tests, CLI smoke checks, and license audit pass.
- The review artifact records the accepted commit SHA and all blocker resolutions.

- [ ] **Step 1: Add the Phase 2 verification script**

Run `dotnet test ArcProbe.sln --configuration Release`, the `ui-trace` synthetic smoke command, and the Phase 1 license audit. Fail if any test or command exits nonzero.

- [ ] **Step 2: Run the complete Phase 2 gate**

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-phase2.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File build/check-licenses.ps1
```

Expected result is PASS with no real title assets in the repository.

- [ ] **Step 3: Delegate implementation and correction work**

Send each task to `accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast` with Effort `xHigh`. Require focused tests, the complete Phase 2 gate, and a changed-file list.

- [ ] **Step 4: Delegate independent review**

Send the Phase 2 diff to `gpt-6.3-astra-fast` with Effort `Max`. Require explicit checks for cell bounds, transparency handling, ANMC offset bounds, XQ process isolation, deterministic xref output, CLI exit codes, and license restrictions.

- [ ] **Step 5: Correct blockers and record acceptance**

Return blockers to the implementation delegate, rerun the focused test and Phase 2 gate, request a re-review from the same reviewer, and record the accepted commit SHA and test evidence before Phase 3.
