# ArcProbe real Level-5 format integration implementation plan

> **For agentic workers:** Execute this plan with Superpowers Subagent-Driven Development. Each task goes to a fresh implementation delegate, followed by a specification and code-quality review. The implementation delegate is `accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast` with Effort `xHigh`. The review delegate is `gpt-6.3-astra-fast` with Effort `Max`.

**Goal:** Add read-only support for real Level-5 `ARC0` archives and real `.cfg.bin` files while preserving every existing synthetic fixture and Phase 1–3 regression gate.

**Architecture:** Keep the existing `IArchiveDirectory`, `IReadOnlyVfs`, `CfgBinDocument`, and `DiagnosticResult` boundaries. Route real files to a Level-5 reader selected by complete header evidence. Keep synthetic readers for synthetic signatures. Decode the four ARC0 index streams with a reusable Level-5 compression decoder, retain only decoded indexes in memory, and open payloads through bounded shared-read file slices.

**Tech stack:** C# on .NET 8, `RandomAccess` or bounded `FileStream` slices, `System.Text.Encoding.CodePages` for CP932, xUnit, PowerShell verification scripts.

**Spec:** `docs/superpowers/specs/2026-12-28-arcprobe-real-format-design.md`

## Global constraints

- The real ROM at `D:\Project\Development\Yokai Mod Editor\ROM\0004000000155100\yw2_a.fa` is local-only and must never be committed.
- Normal CI uses generated non-copyrighted fixtures and does not require the real ROM, real Ghidra, real Rizin, or an external editor.
- Existing synthetic archive, CFG, CLI, MCP, WPF, save-gate, license, and Phase 3 tests must continue to pass.
- Real ARC0 selection requires a complete 72-byte header and monotonic offsets `0x48 <= directory_table <= directory_hash_table <= file_table <= name_table <= data_offset <= file_length`.
- The real ARC0 header fields are little-endian. `0x04` is `directory_table`, `0x08` is `directory_hash_table`, `0x0C` is `file_table`, `0x10` is `name_table`, and `0x14` is `data_offset`.
- ARC0 index streams use compression methods `0` None, `1` LZ10, `2` Huffman4, `3` Huffman8, and `4` RLE. Methods `5` through `7` return typed format errors.
- Real file payload offsets are `data_offset + file_row.offset`. File-name offsets are `directory.file_names + file_row.name`. Both calculations use `Int64` before bounds checks.
- Real archive names use CP932/Shift-JIS. Register `CodePagesEncodingProvider` before requesting encoding 932.
- Real archive support must not load a 940MB file into one `byte[]`. Index metadata is bounded and payloads are opened as read-only slices with explicit sharing.
- Real CFG parsing validates header, entries, string data, checksum/name dictionary, footer, encoding metadata, 16-byte alignment, and overlap/bounds rules.
- Real RDBN/RDBNP input must not fall through to the synthetic RDBN reader unless the complete synthetic header contract is satisfied.
- Real `.xi` and `.xa` entries are skipped or filtered by scope while their readers remain synthetic-only. They must not create format errors in the CFG-focused lint slice.
- No implementation task may add direct dependencies on Yokai Mod Editor or copy real strings, names, or payload bytes into a fixture or note.

## Preflight scan

| Task | Files/interfaces | Self-consistency ruling |
| --- | --- | --- |
| 1 | New compression decoder, tests, structural layout note | Clean. Decoder has a bounded output contract and independent method tests. |
| 2 | Archive factory, `Arc0VfsReader`, `ArchiveFileVfs`, `Level5Arc0Directory` | Clean. Real path loading is added without changing synthetic byte-array constructors. |
| 3 | `Level5CfgBinaryCodec`, `CfgBinDocument`, `CfgBinInspector`, validators | Clean. Codec produces the existing common document and preserves unknown/raw data. |
| 4 | `LintWorkspaceUseCase`, scope filtering, real asset skip behavior | Clean. Existing `auto/cfg/all` scope contract remains and only the real unsupported asset behavior changes. |
| 5 | Local verification script, README, complete regression gate | Clean. The script is opt-in for the real ROM and mandatory only for synthetic gates. |

Shared interface rulings are explicit. Task 1 produces the decoder consumed by Task 2. Task 2 produces a streaming archive directory consumed by Task 4. Task 3 produces a real CFG document consumed by existing validators and Task 4. Task 5 consumes all prior contracts and does not add parser behavior.

---

### Task 1: Add bounded Level-5 stream decoding and record the real layout

**Files:**
- Create: `src/ArcProbe.Vfs/Archives/Level5Compression.cs`
- Create: `tests/ArcProbe.Vfs.Tests/Archives/Level5CompressionTests.cs`
- Create: `tests/ArcProbe.Tests.Synthetic/Archives/Level5ArchiveFixtureBuilder.cs`
- Create: `docs/superpowers/notes/2026-12-28-arcprobe-real-format-layout.md`

**Interfaces:**
- Produce `Level5CompressionDecoder.Decode(ReadOnlySpan<byte> stream, int maximumOutputBytes, CancellationToken cancellationToken)` returning an owned `byte[]` for one bounded index stream.
- Produce explicit typed failures for unknown methods, truncated headers, output-size mismatch, back-reference overflow, invalid Huffman tree, and RLE output overflow.
- The fixture builder emits synthetic path names and payload bytes only. It never embeds text or bytes from the real ROM.

- [ ] **Step 1: Write failing compression tests**

Cover method 0 passthrough, Nintendo LZ10 literals and back-references, Huffman4 nibble output, Huffman8 byte output, RLE runs, output limit failure, method 5 rejection, truncated stream, invalid LZ10 distance, invalid Huffman tree, and cancellation.

- [ ] **Step 2: Run focused tests to verify failure**

```powershell
dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --filter Level5CompressionTests
```

Expected result is a compile failure because the decoder does not exist.

- [ ] **Step 3: Implement the decoder**

Read the 32-bit stream header as little-endian. Use `method = header & 0x7` and `declaredOutput = header >> 3`. Reject declared output above the configured limit. Keep all cursor arithmetic checked. For LZ10, reject a reference that points before the produced output. For Huffman, reject a tree node outside the encoded tree and stop exactly at the declared output size. For RLE, reject a run that exceeds the declared output size. Honor cancellation in every loop.

- [ ] **Step 4: Add the structural layout note**

Record only field offsets, types, counts, compression method codes, CRC32/hash rules, relative bases, and invariants observed from the local ROM. Do not record game strings or raw payload snippets.

- [ ] **Step 5: Run tests and commit**

```powershell
dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --filter Level5CompressionTests
git add src/ArcProbe.Vfs/Archives/Level5Compression.cs tests/ArcProbe.Vfs.Tests/Archives/Level5CompressionTests.cs tests/ArcProbe.Tests.Synthetic/Archives/Level5ArchiveFixtureBuilder.cs docs/superpowers/notes/2026-12-28-arcprobe-real-format-layout.md
git commit -m "feat: add bounded Level-5 stream decoder"
```

---

### Task 2: Implement streaming real ARC0 directory support

**Files:**
- Create: `src/ArcProbe.Vfs/Archives/Level5Arc0Directory.cs`
- Create: `src/ArcProbe.Vfs/Archives/ArchiveDirectoryFactory.cs`
- Modify: `src/ArcProbe.Vfs/Archives/Arc0VfsReader.cs`
- Modify: `src/ArcProbe.Vfs/Archives/ArchiveFileVfs.cs`
- Modify: `src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs`
- Modify: `src/ArcProbe.Application/UseCases/UiTraceServices.cs`
- Test: `tests/ArcProbe.Vfs.Tests/Archives/ArchiveVfsReaderTests.cs`
- Test: `tests/ArcProbe.Vfs.Tests/Archives/Level5Arc0DirectoryTests.cs`
- Test: `tests/ArcProbe.Application.Tests/UseCases/LintWorkspaceUseCaseTests.cs`

**Interfaces:**
- Keep `Arc0VfsReader(ReadOnlyMemory<byte>)` for synthetic tests.
- Add a path-based `ArchiveDirectoryFactory.OpenAsync(string archivePath, CancellationToken)` that reads only the prefix needed to classify the archive and returns an `IArchiveDirectory`.
- Add `Level5Arc0Directory.OpenReadAsync(string virtualPath, CancellationToken)` using a fresh `FileStream` slice with `FileShare.ReadWrite`, so no long-lived file handle remains after index construction.
- `ArchiveFileVfs` must use the factory and must not call `File.ReadAllBytesAsync` for a real ARC0 path.

- [ ] **Step 1: Add failing real-layout fixture tests**

Test complete 72-byte header selection, monotonic offset rejection, compressed table decoding, root path, CP932 path decoding, CRC32 hash ordering, directory/file count agreement, relative payload offsets, duplicate path rejection, overlapping payload rejection, and bounded stream reads. Assert that synthetic archive tests still use the synthetic constructor.

- [ ] **Step 2: Implement header and table parsing**

Read the 72-byte header with `RandomAccess.ReadAsync` or a bounded `FileStream`. Validate all table offsets and counts. Read each compressed stream range between its offset and the next offset, decode it through Task 1, and parse directory rows, hash rows, file rows, and the name table. Use `long` for `data_offset + file_offset` and reject any range outside the file length.

- [ ] **Step 3: Implement normalized path and slice reads**

Resolve directory paths from the CP932 name table. Resolve file names relative to each directory’s `file_names` base. Reject absolute paths, traversal segments, duplicate full paths, and missing NUL terminators. Return a bounded stream over the exact payload range.

- [ ] **Step 4: Migrate application archive loading**

Replace direct whole-file archive loads in `ArchiveFileVfs`, `LintWorkspaceUseCase`, and `UiTraceServices` with `ArchiveDirectoryFactory`. Preserve XPCK and synthetic behavior. Ensure the directory is disposed or its per-read streams are disposed before replacing an archive file.

- [ ] **Step 5: Run tests and commit**

```powershell
dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --filter "ArchiveVfsReaderTests|Level5Arc0DirectoryTests"
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter LintWorkspaceUseCaseTests
git add src/ArcProbe.Vfs src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs src/ArcProbe.Application/UseCases/UiTraceServices.cs tests/ArcProbe.Vfs.Tests tests/ArcProbe.Application.Tests/UseCases/LintWorkspaceUseCaseTests.cs
git commit -m "feat: add streaming real ARC0 directory reader"
```

---

### Task 3: Implement the real Level-5 CFG codec

**Files:**
- Create: `src/ArcProbe.Inspectors/CfgBin/Level5CfgBinaryCodec.cs`
- Modify: `src/ArcProbe.Inspectors/CfgBin/CfgBinDocument.cs`
- Modify: `src/ArcProbe.Inspectors/CfgBin/CfgBinInspector.cs`
- Modify: `src/ArcProbe.Inspectors/CfgBin/StringTableValidator.cs`
- Modify: `src/ArcProbe.Inspectors/CfgBin/AlignmentLinter.cs`
- Test: `tests/ArcProbe.Inspectors.Tests/CfgBin/CfgBinInspectorTests.cs`
- Create: `tests/ArcProbe.Inspectors.Tests/CfgBin/Level5CfgBinaryCodecTests.cs`

**Interfaces:**
- Produce a `Level5CfgBinaryCodec.Parse(ReadOnlyMemory<byte>)` result that fills the existing `CfgBinDocument` with encoding metadata, hash variant, string layout, checksum section, entries, padding, unknown regions, and structural issues.
- Select the real codec only when the complete real signature and region relationships are present.
- Route real `RDBN`/`RDBNP` input that fails the synthetic header contract to `L5-CFG-LEVEL5-UNSUPPORTED-RDBN`.

- [ ] **Step 1: Write failing codec tests**

Cover a valid real T2B layout with header, entries, string data, checksum/name dictionary, footer, and 16-byte padding. Cover CP932 and UTF-8 footer encoding ids, shared string offsets, zero-length string data, checksum mismatch, checksum region overlap, footer mismatch, non-standard padding warning, boundary misalignment error, and synthetic RDBN collision.

- [ ] **Step 2: Implement real section parsing**

Parse the real header and derive the five sections with checked offsets. Preserve all unknown bytes and original bytes. Decode strings with the document’s encoding metadata. Parse checksum/name dictionary records and verify CRC32 values. Distinguish alignment errors from non-standard padding values.

- [ ] **Step 3: Connect the inspector without changing downstream validators**

Make `CfgBinInspector` select the real codec, synthetic T2B/RDBN readers, or a typed unsupported-RDBN result. Keep `AlignmentLinter`, type validation, string validation, and relationship checks operating on the common document model.

- [ ] **Step 4: Run tests and commit**

```powershell
dotnet test tests/ArcProbe.Inspectors.Tests/ArcProbe.Inspectors.Tests.csproj --filter "CfgBinInspectorTests|Level5CfgBinaryCodecTests"
git add src/ArcProbe.Inspectors/CfgBin tests/ArcProbe.Inspectors.Tests/CfgBin
git commit -m "feat: add real Level-5 CFG codec"
```

---

### Task 4: Add real-asset lint scope and skip rules

**Files:**
- Modify: `src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs`
- Modify: `src/ArcProbe.Inspectors/CfgBin/CfgBinInspector.cs` if scope metadata is needed
- Test: `tests/ArcProbe.Application.Tests/UseCases/LintWorkspaceUseCaseTests.cs`
- Test: `tests/ArcProbe.Inspectors.Tests/CfgBin/CfgBinInspectorTests.cs`

**Interfaces:**
- Preserve existing `scope` values `auto`, `cfg`, and `all`.
- `cfg` limits real archive lint to `.cfg.bin` candidates and known CFG paths.
- `auto` selects CFG targets when a real archive contains mixed migrated/unmigrated assets.
- `all` may enumerate all paths but must emit informational skip diagnostics for real `.xi`/`.xa` entries whose codecs are not migrated. It must never convert those skips into format errors.

- [ ] **Step 1: Add failing scope tests**

Use a non-copyrighted mixed archive fixture containing one real CFG entry, one synthetic-only `.xi`, and one synthetic-only `.xa`. Assert `cfg` returns CFG diagnostics only, `auto` chooses CFG targets, and `all` returns informational skips for the unmigrated entries.

- [ ] **Step 2: Implement filtering and skip classification**

Use full normalized relative virtual paths, not bare file names. Preserve existing diagnostic severity and deterministic ordering.

- [ ] **Step 3: Run tests and commit**

```powershell
dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --filter LintWorkspaceUseCaseTests
dotnet test tests/ArcProbe.Inspectors.Tests/ArcProbe.Inspectors.Tests.csproj --filter CfgBinInspectorTests
git add src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs src/ArcProbe.Inspectors/CfgBin tests/ArcProbe.Application.Tests/UseCases/LintWorkspaceUseCaseTests.cs tests/ArcProbe.Inspectors.Tests/CfgBin/CfgBinInspectorTests.cs
git commit -m "feat: scope real archive lint to migrated assets"
```

---

### Task 5: Add local real-data verification and regression gates

**Files:**
- Create: `build/verify-real-format.ps1`
- Modify: `README.md`

**Interfaces:**
- `verify-real-format.ps1 -ArchivePath <absolute-path>` is opt-in and exits nonzero when the path is absent or any real-format assertion fails.
- The script records only file length, LastWriteTimeUtc, SHA-256, virtual path counts, structural offsets, compression methods, and diagnostic codes. It never emits game strings or payload bytes.

- [ ] **Step 1: Write the verification script tests/checks**

Validate absent path failure, real archive unchanged hash/length/timestamp, expected full virtual paths ending in `skill_text_ja.cfg.bin` and `chara_base_0.04c.cfg.bin`, successful bounded opens, real CFG parse state, and no `L5-ARCHIVE-001`. Use the supplied local path during development only.

- [ ] **Step 2: Implement local verification**

Run the CLI/Application boundary with the absolute archive path. Ensure temporary output is removed and no path under the repository is used for ROM copies.

- [ ] **Step 3: Run all gates and commit**

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-real-format.ps1 -ArchivePath 'D:\Project\Development\Yokai Mod Editor\ROM\0004000000155100\yw2_a.fa'
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-phase3.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File build/check-licenses.ps1
dotnet format ArcProbe.sln --verify-no-changes --no-restore --verbosity minimal
git diff --check
git add build/verify-real-format.ps1 README.md
git commit -m "test: verify real Arc0 and CFG formats locally"
```

## Final review and acceptance

After Task 5, generate a whole-branch review package from `b37d025` to HEAD. Delegate the whole-branch review to `gpt-6.3-astra-fast` with Effort `Max`. The review must explicitly check compression bounds, CRC32 ordering, CP932 decoding, relative offset bases, streaming memory behavior, Checksum sections, RDBN collision handling, unmigrated IMGC/ANMC skip behavior, and preservation of synthetic gates.

Do not merge or push until the review is clean. Record the accepted HEAD, local real-data verification result, synthetic Phase 3 gate result, license audit result, deferred observations, and any required manual invalidation instructions.
