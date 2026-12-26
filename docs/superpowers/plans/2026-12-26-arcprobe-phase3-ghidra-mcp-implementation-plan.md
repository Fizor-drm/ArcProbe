# ArcProbe Phase 3 Ghidra, Dynamic Heap, and MCP Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Complete the ArcProbe suite with cached Ghidra analysis, `ExpHeap` pointer interpretation, static-versus-dynamic diffing, a read-only MCP Server, and an explicit pre-save lint gate for MOD editor integrations.

**Architecture:** Extend the existing `ArcProbe.Adapters` process boundary with a Ghidra headless adapter and keep cache metadata in `ArcProbe.Application`. Put `ExpHeapParser`, `ProbeDiffAnalyzer`, and watch export in `ArcProbe.DynamicProbe`. Implement MCP transport and tool routing in a thin `ArcProbe.McpServer` project that calls Application use cases. Keep editor and WPF integrations as adapters around the same use cases.

**Tech Stack:** Existing .NET 8 solution from Phases 1 and 2, `System.Text.Json`, `Microsoft.Data.Sqlite` 8.0.11, `System.Diagnostics.Process`, ASP.NET Core shared framework for SSE hosting, xUnit 2.9.2, and generated synthetic heap, symbol, and MCP fixtures.

**Spec:** [ArcProbe integration suite design](../specs/2026-12-26-arcprobe-integration-suite-design.md), based on [ArcProbe Specification v1.0](../../ArcProbe_Specification_v1.0.md)

## Global Constraints

- Phases 1 and 2 must be accepted and their verification gates must pass before Phase 3 starts.
- Target Windows 10 / 11 x64 and C# on .NET 8 or later.
- Keep `code.bin`, `code.ips`, Ghidra caches, and heap captures read-only from the perspective of the source workspace. Write only to the configured cache directory.
- Do not implement encryption, DRM bypass, save-data editing, or online modification.
- Do not include game binaries, game text, textures, RAM dumps, or other copyrighted assets in the repository or tests.
- Do not link GPL / AGPL source or DLLs into the solution. Ghidra, Rizin, GDB, and XtractQuery remain external process adapters.
- Use generated synthetic `ExpHeap`, `symbols.csv`, Ghidra JSON, and MCP JSON-RPC fixtures for automated tests.
- MCP tools are Read-Only and must return Application results without duplicating inspection logic.
- GDB cleanup must delete temporary breakpoints, send `detach`, and terminate the GDB process on success, timeout, cancellation, and target failure.
- Code implementation and correction are delegated to `accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast` with Effort `xHigh`.
- Code review is delegated to `gpt-6.3-astra-fast` with Effort `Max` after every implementation task and after every correction cycle.

---

### Task 1: Add Ghidra headless adapter and binary-hash cache

**Files:**
- Create: `src/ArcProbe.Adapters/Ghidra/GhidraRequest.cs`
- Create: `src/ArcProbe.Adapters/Ghidra/GhidraResult.cs`
- Create: `src/ArcProbe.Adapters/Ghidra/GhidraHeadlessAdapter.cs`
- Create: `src/ArcProbe.Application/Caching/AnalysisCacheKey.cs`
- Create: `src/ArcProbe.Application/Caching/AnalysisCacheStore.cs`
- Create: `src/ArcProbe.Application/StaticBridge/SymbolStore.cs`
- Test: `tests/ArcProbe.Adapters.Tests/Ghidra/GhidraHeadlessAdapterTests.cs`
- Test: `tests/ArcProbe.Application.Tests/Caching/AnalysisCacheStoreTests.cs`
- Test: `tests/ArcProbe.Application.Tests/StaticBridge/SymbolStoreTests.cs`

**Interfaces:**
- `GhidraHeadlessAdapter.DecompileAsync(GhidraRequest, CancellationToken)` invokes `analyzeHeadless.bat` or PyGhidra through `IExternalProcessRunner` and returns C pseudo-code, local types, and function metadata.
- `AnalysisCacheKey` includes input SHA-256, virtual address, Ghidra version, symbols hash, and request options.
- `AnalysisCacheStore.GetAsync` and `PutAsync` persist JSON atomically under the configured cache directory.
- `SymbolStore` imports and exports the shared `symbols.csv` mapping used by Rizin, Ghidra, and GDB outputs.

- [ ] **Step 1: Write adapter and cache tests**

Have a fake runner return a Ghidra JSON document for address `0x004EBA0C`. Assert that the adapter passes the project directory, binary path, and address as separate arguments. Call the cache twice and assert that the second call does not invoke the runner. Corrupt a cache file and assert that it is ignored and replaced.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Adapters.Tests/ArcProbe.Adapters.Tests.csproj --filter GhidraHeadlessAdapterTests
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter "FullyQualifiedName~AnalysisCacheStoreTests|FullyQualifiedName~SymbolStoreTests"
```

Expected result is FAIL because the adapter and cache types are absent.

- [ ] **Step 3: Implement the cache key and atomic store**

Serialize cache keys in a canonical order, write to a temporary file in the same directory, flush, and replace the target file. Store the adapter version and schema version beside the result so stale caches are invalidated.

- [ ] **Step 4: Implement Ghidra invocation and result parsing**

Use `IExternalProcessRunner` with an explicit timeout and output cap. Parse only the documented JSON fields and retain raw output in a diagnostic when parsing fails. Never load Ghidra DLLs into the ArcProbe process.

- [ ] **Step 5: Implement symbol CSV synchronization**

Parse `address,symbolName,kind` rows, reject duplicate addresses with `L5-SYMBOL-001`, and provide deterministic export sorted by numeric address.

- [ ] **Step 6: Run tests and commit**

```bash
dotnet test tests/ArcProbe.Adapters.Tests/ArcProbe.Adapters.Tests.csproj --filter GhidraHeadlessAdapterTests
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter "FullyQualifiedName~AnalysisCacheStoreTests|FullyQualifiedName~SymbolStoreTests"
git add src/ArcProbe.Adapters/Ghidra src/ArcProbe.Application/Caching src/ArcProbe.Application/StaticBridge tests/ArcProbe.Adapters.Tests/Ghidra tests/ArcProbe.Application.Tests/Caching tests/ArcProbe.Application.Tests/StaticBridge
git commit -m "feat: add cached Ghidra headless adapter"
```

### Task 2: Implement `ExpHeap` parsing and pointer context

**Files:**
- Create: `src/ArcProbe.DynamicProbe/Heap/ExpHeapBlock.cs`
- Create: `src/ArcProbe.DynamicProbe/Heap/ExpHeapParser.cs`
- Create: `src/ArcProbe.DynamicProbe/Heap/HeapPointerContext.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/Heap/SyntheticExpHeapBuilder.cs`
- Test: `tests/ArcProbe.Dynamic.Tests/Heap/ExpHeapParserTests.cs`

**Interfaces:**
- `ExpHeapParser.FindContainingBlock(ReadOnlySpan<byte> capture, Address3DS pointer)` returns `HeapPointerContext` with `BlockStart`, `BlockSize`, `OffsetInStruct`, `Signature`, and allocation state.
- Recognize `DU` as an in-use block and `RF` as a free block. Reject malformed sizes and unaligned headers with stable diagnostics.

- [ ] **Step 1: Write heap parsing tests**

Build a synthetic heap with a `DU` block at `0x08421A00`, size `0x0120`, and a pointer at `0x08421A40`. Assert an offset of `0x0040`. Add a free `RF` block, a pointer outside all blocks, a truncated header, and a block size that exceeds the capture.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Dynamic.Tests/ArcProbe.Dynamic.Tests.csproj --filter ExpHeapParserTests
```

Expected result is FAIL because the parser is absent.

- [ ] **Step 3: Implement checked block walking**

Read block headers using little-endian primitives, validate header and block bounds before advancing, and use `Address3DS` checked arithmetic. Return an explicit `NotFound` context for a pointer outside the captured heap.

- [ ] **Step 4: Run tests and commit**

```bash
dotnet test tests/ArcProbe.Dynamic.Tests/ArcProbe.Dynamic.Tests.csproj --filter ExpHeapParserTests
git add src/ArcProbe.DynamicProbe/Heap tests/ArcProbe.Dynamic.Tests/Heap tests/ArcProbe.Tests.Synthetic/Heap
git commit -m "feat: add ExpHeap pointer context parser"
```

### Task 3: Add Static-versus-Dynamic diff and watch export

**Files:**
- Create: `src/ArcProbe.DynamicProbe/Diff/ProbeDiffAnalyzer.cs`
- Create: `src/ArcProbe.DynamicProbe/Diff/ProbeDiffConclusion.cs`
- Create: `src/ArcProbe.DynamicProbe/Watch/WatchEntry.cs`
- Create: `src/ArcProbe.DynamicProbe/Watch/WatchExporter.cs`
- Modify: `src/ArcProbe.DynamicProbe/ProbeCaptureResult.cs`
- Test: `tests/ArcProbe.Dynamic.Tests/Diff/ProbeDiffAnalyzerTests.cs`
- Test: `tests/ArcProbe.Dynamic.Tests/Watch/WatchExporterTests.cs`

**Interfaces:**
- `ProbeDiffAnalyzer.Compare(ProbeCaptureResult, XrefSnapshot, StaticAnalysisResult)` returns a conclusion code, one-line message, and supporting references.
- `WatchExporter.ExportJson` and `ExportCheatFormat` accept a stable list of addresses and preserve order.

- [ ] **Step 1: Write diff and watch tests**

Create a probe with `r1_decimal = 1761`, return `0`, and a static xref with no lookup edge. Assert conclusion `NATIVE_LOOKUP_UNREGISTERED`. Add a valid lookup case and an invalid pointer case. Assert JSON and cheat-format watch output contain the same three addresses in input order.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Dynamic.Tests/ArcProbe.Dynamic.Tests.csproj --filter "FullyQualifiedName~ProbeDiffAnalyzerTests|FullyQualifiedName~WatchExporterTests"
```

Expected result is FAIL because diff and watch services are absent.

- [ ] **Step 3: Implement deterministic diff rules**

Evaluate static registration, dynamic return value, heap pointer context, and xref lookup in this order. Return a single conclusion code plus the evidence list, without inventing a cause when evidence is incomplete.

- [ ] **Step 4: Implement watch exporters**

Serialize virtual addresses as uppercase hexadecimal strings, include symbol names when available, and escape all JSON strings. Keep the cheat format writer separate from JSON so neither format changes the other.

- [ ] **Step 5: Run tests and commit**

```bash
dotnet test tests/ArcProbe.Dynamic.Tests/ArcProbe.Dynamic.Tests.csproj
git add src/ArcProbe.DynamicProbe tests/ArcProbe.Dynamic.Tests
git commit -m "feat: add static dynamic diff and watch export"
```

### Task 4: Add the MCP domain DTOs and Application tool facade

**Files:**
- Create: `src/ArcProbe.Application/Mcp/McpToolDescriptor.cs`
- Create: `src/ArcProbe.Application/Mcp/McpToolRequest.cs`
- Create: `src/ArcProbe.Application/Mcp/McpToolResponse.cs`
- Create: `src/ArcProbe.Application/Mcp/ArcProbeToolFacade.cs`
- Test: `tests/ArcProbe.Application.Tests/Mcp/ArcProbeToolFacadeTests.cs`

**Interfaces:**
- `ArcProbeToolFacade` exposes exactly `arcprobe_lint_archive`, `arcprobe_xref_query`, `arcprobe_xref_diff_ids`, `arcprobe_ui_icon_trace`, `arcprobe_static_function`, and `arcprobe_gdb_oneshot_probe`.
- Each descriptor includes a name, description, JSON input schema, and `ReadOnly = true`.
- `InvokeAsync` validates the schema, maps the request to an existing Application use case, and returns a JSON-serializable response or a typed error.

- [ ] **Step 1: Write facade tests**

Assert that all six tool names are present, an unknown tool returns a structured `METHOD_NOT_FOUND` error, a missing required field returns `INVALID_PARAMS`, and a valid lint call invokes the fake `LintWorkspaceUseCase` exactly once.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter ArcProbeToolFacadeTests
```

Expected result is FAIL because the facade is absent.

- [ ] **Step 3: Implement descriptors and routing**

Use `System.Text.Json` source-generated or explicit DTOs for the six schemas. Reuse Application request records and result formatters. Do not call inspectors, adapters, or databases directly from the facade.

- [ ] **Step 4: Run tests and commit**

```bash
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter ArcProbeToolFacadeTests
git add src/ArcProbe.Application/Mcp tests/ArcProbe.Application.Tests/Mcp
git commit -m "feat: add ArcProbe MCP tool facade"
```

### Task 5: Implement stdio and SSE MCP transports

**Files:**
- Create: `src/ArcProbe.McpServer/ArcProbe.McpServer.csproj`
- Create: `src/ArcProbe.McpServer/Program.cs`
- Create: `src/ArcProbe.McpServer/Protocol/JsonRpcRequest.cs`
- Create: `src/ArcProbe.McpServer/Protocol/JsonRpcResponse.cs`
- Create: `src/ArcProbe.McpServer/Transport/StdioTransport.cs`
- Create: `src/ArcProbe.McpServer/Transport/SseTransport.cs`
- Create: `src/ArcProbe.McpServer/McpServerHost.cs`
- Create: `tests/ArcProbe.McpServer.Tests/ArcProbe.McpServer.Tests.csproj`
- Test: `tests/ArcProbe.McpServer.Tests/StdioTransportTests.cs`
- Test: `tests/ArcProbe.McpServer.Tests/SseTransportTests.cs`
- Test: `tests/ArcProbe.McpServer.Tests/McpProtocolContractTests.cs`

**Interfaces:**
- stdio reads one JSON-RPC message per line and writes one response per line without logging to stdout.
- SSE exposes an HTTP endpoint for server-sent events and a POST endpoint for JSON-RPC messages. The HTTP host uses ASP.NET Core shared framework and binds only to configured addresses.
- Both transports call the same `ArcProbeToolFacade` and produce identical tool results.
- The server supports `initialize`, `notifications/initialized`, `tools/list`, and `tools/call` before accepting tool requests.

- [ ] **Step 1: Write protocol and transport tests**

Send `initialize`, `notifications/initialized`, `tools/list`, and `tools/call` JSON-RPC requests through an in-memory stream and assert the result shape, request ID echo, invalid JSON error, and no stdout logging. For SSE, use `TestServer` to assert `text/event-stream` and the same tool result body.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.McpServer.Tests/ArcProbe.McpServer.Tests.csproj
```

Expected result is FAIL because the server project and transports are absent.

- [ ] **Step 3: Implement JSON-RPC routing and stdio host**

Implement request IDs, the initialization handshake, `tools/list`, `tools/call`, `-32600` invalid request, `-32601` method not found, and `-32602` invalid params. Route only through `ArcProbeToolFacade`.

- [ ] **Step 4: Implement SSE host**

Use ASP.NET Core minimal hosting. Emit one event per response, close connections on cancellation, and ensure server logs go to stderr. Configure host and port through command-line options or the workspace profile, never through hard-coded production addresses.

- [ ] **Step 5: Run transport tests and commit**

```bash
dotnet test tests/ArcProbe.McpServer.Tests/ArcProbe.McpServer.Tests.csproj
git add src/ArcProbe.McpServer tests/ArcProbe.McpServer.Tests ArcProbe.sln
git commit -m "feat: add read-only MCP stdio and SSE server"
```

### Task 6: Add the pre-save lint gate for MOD editor integrations

**Files:**
- Create: `src/ArcProbe.Integrations/ArcProbe.Integrations.csproj`
- Create: `src/ArcProbe.Integrations/Save/SaveLintRequest.cs`
- Create: `src/ArcProbe.Integrations/Save/SaveLintDecision.cs`
- Create: `src/ArcProbe.Integrations/Save/ModEditorSaveLintGate.cs`
- Create: `tests/ArcProbe.Integrations.Tests/ArcProbe.Integrations.Tests.csproj`
- Test: `tests/ArcProbe.Integrations.Tests/ModEditorSaveLintGateTests.cs`

**Interfaces:**
- `ModEditorSaveLintGate.CheckAsync(SaveLintRequest, CancellationToken)` calls `LintWorkspaceUseCase` and returns `Allow`, `Block`, or `EnvironmentFailure` with diagnostics.
- `SaveLintRequest` contains profile path, target archive, optional IPS, and editor transaction ID.
- The gate never writes files and is safe to call more than once for one transaction.

- [ ] **Step 1: Write save gate tests**

Use fake lint results to assert that a clean result allows saving, an error diagnostic blocks saving, and a profile or external-tool failure returns `EnvironmentFailure`. Call the gate twice with the same transaction ID and assert that each result is deterministic.

- [ ] **Step 2: Run tests to verify failure**

```bash
dotnet test tests/ArcProbe.Integrations.Tests/ArcProbe.Integrations.Tests.csproj --filter ModEditorSaveLintGateTests
```

Expected result is FAIL because the integration project is absent.

- [ ] **Step 3: Implement the gate and project references**

Reference only `ArcProbe.Application` and `ArcProbe.Domain`. Return a blocking decision for any `ERROR` diagnostic and an environment failure for an unavailable required adapter. Do not add editor-specific dependencies.

- [ ] **Step 4: Run tests and commit**

```bash
dotnet test tests/ArcProbe.Integrations.Tests/ArcProbe.Integrations.Tests.csproj --filter ModEditorSaveLintGateTests
git add src/ArcProbe.Integrations tests/ArcProbe.Integrations.Tests ArcProbe.sln
git commit -m "feat: add MOD editor pre-save lint gate"
```

### Task 7: Add the optional WPF Application host seam

**Files:**
- Create: `src/ArcProbe.WpfHost/ArcProbe.WpfHost.csproj`
- Create: `src/ArcProbe.WpfHost/App.xaml`
- Create: `src/ArcProbe.WpfHost/App.xaml.cs`
- Create: `src/ArcProbe.WpfHost/MainWindow.xaml`
- Create: `src/ArcProbe.WpfHost/MainWindow.xaml.cs`
- Create: `tests/ArcProbe.WpfHost.Tests/ArcProbe.WpfHost.Tests.csproj`
- Create: `tests/ArcProbe.WpfHost.Tests/WpfHostCompositionTests.cs`

**Interfaces:**
- The WPF host references `ArcProbe.Application` only through dependency injection and does not contain parser or validation logic.
- The first tab displays `DiagnosticResult` and `UiTraceResult` from a fake Application service. It does not load a real title asset in tests.

- [ ] **Step 1: Write composition tests**

On a Windows target, instantiate the host composition with a fake `LintWorkspaceUseCase` and assert that the view model receives a result. Keep UI tests limited to view-model composition so CI does not require an interactive desktop.

- [ ] **Step 2: Run the host test**

```bash
dotnet test tests/ArcProbe.WpfHost.Tests/ArcProbe.WpfHost.Tests.csproj --framework net8.0-windows
```

Expected result is FAIL because the host project is absent.

- [ ] **Step 3: Implement the thin host**

Use `net8.0-windows`, enable WPF, register Application services, and render diagnostic rows with code, severity, location, and remediation. Keep all business rules in Application.

- [ ] **Step 4: Run the host test and commit**

```bash
dotnet test tests/ArcProbe.WpfHost.Tests/ArcProbe.WpfHost.Tests.csproj --framework net8.0-windows
git add src/ArcProbe.WpfHost tests/ArcProbe.WpfHost.Tests ArcProbe.sln
git commit -m "feat: add optional WPF application host"
```

### Task 8: Run Phase 3 quality gates and independent review

**Files:**
- Create: `build/verify-phase3.ps1`
- Modify: `README.md`
- Review: all Phase 3 source, tests, the Phase 1 and Phase 2 gates, and the design document

**Interfaces:**
- `verify-phase3.ps1` returns zero only when all phase tests, MCP transport checks, cache checks, save-gate checks, and license audit pass.
- The final acceptance artifact records the accepted commit SHA, test evidence, review findings, and explicitly non-blocking observations.

- [ ] **Step 1: Add the Phase 3 verification script**

Run `dotnet test ArcProbe.sln --configuration Release`, the MCP stdio contract smoke test, the SSE in-memory test, the Ghidra cache test, the ExpHeap test, the save-gate test, and the Phase 1 license audit. The script must fail on the first nonzero command.

- [ ] **Step 2: Run the complete gate**

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-phase3.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File build/check-licenses.ps1
```

Expected result is PASS without real binaries, RAM dumps, or external-tool DLLs in the repository.

- [ ] **Step 3: Delegate implementation and correction work**

Send each task to `accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast` with Effort `xHigh`. Require focused tests, the complete Phase 3 gate, and a changed-file list.

- [ ] **Step 4: Delegate independent review**

Send the Phase 3 diff to `gpt-6.3-astra-fast` with Effort `Max`. Require explicit checks for cache invalidation, process isolation, heap bounds, GDB cleanup, MCP Read-Only behavior, JSON-RPC errors, SSE cancellation, save-gate fail-closed behavior, WPF boundary, and license restrictions.

- [ ] **Step 5: Correct blockers and record final acceptance**

Return blockers to the implementation delegate, rerun affected tests and the Phase 3 gate, request re-review from the same reviewer, and record the accepted commit SHA, test evidence, and known non-blocking observations.
