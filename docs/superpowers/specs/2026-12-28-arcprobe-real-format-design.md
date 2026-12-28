# ArcProbe real Level-5 format integration design

## Status

Design for review. The approved direction is dual-format support with real-format readers alongside the existing synthetic readers.

## Context and evidence

The current `ArcProbe.Vfs` archive reader is a synthetic fixture reader. It expects `ARC0`, a two-byte version equal to `1`, and a ten-byte fixed header. The real `yw2_a.fa` at the local deployment path has a 940,264,500-byte payload and begins with:

- bytes `0..3`: `ARC0`
- bytes `4..7`: little-endian `0x48`, which is the `directory_table` stream offset in the fixed 72-byte header
- bytes `8..`: real archive metadata and payload values

The real payload contains embedded `.cfg.bin`, `IMGC00`, and `ANMC` signatures. The current CFG reader expects synthetic `T2B\0` or `RDBN` files with a 32-byte synthetic header. Real Level-5 CFG files use a header, entries, string data, a checksum/name dictionary section, and a footer with 16-byte alignment rules. Real RDBN/RDBNP files share the `RDBN` prefix with the synthetic fixture format and need explicit detection.

The local real ROM is an external input. It is never committed to the repository.

## Goals

1. Read real `ARC0` archives through the existing `IArchiveDirectory` boundary.
2. Expose normalized virtual paths and bounded read-only streams for real archive entries.
3. Parse real Level-5 `.cfg.bin` files through a dedicated codec.
4. Preserve existing synthetic archive and CFG fixture behavior.
5. Produce stable diagnostics for malformed, unsupported, truncated, overlapping, duplicate, or out-of-range data.
6. Verify the integration against the local `yw2_a.fa` without adding copyrighted assets to CI or git history.

## Out of scope for this slice

- Writing or patching real archives
- Repacking, recompressing, or encrypting archive payloads
- Replacing the existing IMGC or ANMC readers
- Adding a runtime dependency on Yokai Mod Editor
- Making a real ROM fixture part of normal CI
- Changing the MCP tool names or transport contracts

Static analysis remains a later integration step after the archive and CFG readers can open real inputs. This slice removes the archive-format blocker for lint and CFG inspection first. When lint traverses an archive, real `.xi` and `.xa` entries that still use synthetic-only codecs are skipped with an informational diagnostic or filtered by the existing `scope` contract. They must not produce a format error merely because their migration is scheduled for a later slice.

## Architecture

### Archive selection

`ArcProbe.Vfs.Archives.Arc0VfsReader` remains the public entry point. It reads and validates the complete 72-byte header before selecting one of two private implementations.

- `SyntheticArchiveDirectory` handles the existing synthetic ten-byte header and version `1` contract.
- `Level5Arc0Directory` handles the Level-5 header with these little-endian fields: `directory_table` at `0x04`, `directory_hash_table` at `0x08`, `file_table` at `0x0C`, `name_table` at `0x10`, `data_offset` at `0x14`, directory counts at `0x18` and `0x1A`, file count at `0x1C`, table buffer size at `0x20`, FILETIME at `0x28`, repeated counts at `0x38` and `0x3C`, and reserved words at `0x24` and `0x44`.

The real implementation must never route a real directory offset through the synthetic version check. It selects the real reader only after all table offsets are monotonic and satisfy `0x48 <= directory_table <= directory_hash_table <= file_table <= name_table <= data_offset <= file_length`. Both implementations satisfy `IArchiveDirectory` and expose sorted, normalized `VirtualPaths`.

### Real ARC0 directory

`Level5Arc0Directory` owns the real header and directory index parsing. It will use checked arithmetic and explicit upper bounds for entry count, path bytes, index bytes, and payload ranges. The four index regions are Level-5 compressed streams. Each stream begins with a 32-bit stream header whose low three bits select `None`, `Lz10`, `Huffman4`, `Huffman8`, or `Rle`, and whose remaining bits declare the decompressed size. Methods 0 through 4 are required. Methods 5 through 7 are typed format errors. The decoder enforces output limits, back-reference bounds, tree bounds, run-length bounds, and cancellation.

The decoded tables use the Level-5 models below. Each stream occupies the byte range from its table offset to the next table offset, with the name stream ending at `data_offset`. The decoder reads those ranges independently and verifies that each stream header's declared output size agrees with the corresponding table count and buffer limit.

- A directory row contains a CRC32 path hash, child range, file range, a file-name base offset, and a path-name offset.
- A file row contains a CRC32 bare-name hash, a name offset relative to its directory `file_names` region, a payload offset relative to `data_offset`, and a payload size.
- Directory and file hash tables are validated for unsigned CRC32 ordering and count consistency.
- Directory hashes are CRC32 values of full paths. File hashes are CRC32 values of bare file names. The CRC32 variant is recorded in the layout note and verified by the local probe.
- The root directory uses the Level-5 root hash and an empty path.
- Names are decoded as CP932/Shift-JIS. The process registers `CodePagesEncodingProvider` before requesting encoding 932.

- The path is relative and normalized with `/` separators.
- Duplicate paths are rejected.
- The real payload position is `data_offset + file_row.offset`, calculated as `Int64` before bounds checks.
- The file name position is `directory.file_names + file_row.name`.
- The data offset and length are inside the file and outside the directory metadata region.
- Integer overflow is converted into `ArchiveFormatException`.
- A malformed entry cannot make the reader access another entry or the host filesystem.
- `OpenReadAsync` returns a read-only bounded stream over the archive bytes.

The layout is frozen from the Level-5 model and cross-checked against multiple entries in the supplied `yw2_a.fa`. The probe note records offsets, types, counts, compression methods, hashes, and invariants only. It never stores game strings or raw payload fragments.

The archive implementation must not load a 940MB file into one `byte[]`. It reads the prefix through `RandomAccess` or a `MemoryMappedFile` long enough to decode all four index streams and keeps only the decoded index in memory. `OpenReadAsync` returns a bounded slice stream over a `FileStream` opened with an explicit sharing mode. The directory owns and disposes its file handle through a new `IDisposable`/`IAsyncDisposable` lifecycle contract. A 32MB prefix and decoded-table limit are the default safety bounds.

### Real CFG codec

Add `Level5CfgBinaryCodec` under `ArcProbe.Inspectors.CfgBin`. `CfgBinInspector` selects it when the real Level-5 header/footer evidence is present and selects the existing synthetic T2B/RDBN readers only when their complete synthetic header conditions are met. A real `RDBN`/`RDBNP` signature that does not satisfy the synthetic contract returns `L5-CFG-LEVEL5-UNSUPPORTED-RDBN` in this slice instead of entering the synthetic reader.

The real codec will model the leading Level-5 fields as little-endian values and preserve the footer encoding id, hash variant, and string layout in `CfgBinDocument`. It will locate and validate these regions in order: header, entries, string data, checksum/name dictionary, and footer. The checksum section contains entry-name CRC32 records and key strings. It will preserve unknown bytes and original input bytes in `CfgBinDocument`, as the existing readers do.

The codec validates all of the following before exposing entries to the existing validators.

- Header and region bounds
- Entry count and entry record bounds
- String offsets and string termination
- Checksum/name dictionary offsets, CRC32 values, and section size
- Footer signature and footer placement
- 16-byte alignment and required padding
- Duplicate or overlapping regions
- Unknown sections without rewriting them

The existing `AlignmentLinter`, `TypeDescriptorValidator`, `StringTableValidator`, and relationship checker consume the common document model. They do not know whether the source was synthetic T2B, RDBN, or real Level-5 CFG. `CfgBinDocument` carries encoding metadata so CP932 and UTF-8 files are decoded correctly. Shared string offsets and zero-length string regions are valid. Boundary misalignment is an error. Non-standard padding bytes with correct boundaries are warnings.

### Error model

Use the existing `ArchiveFormatException` boundary for archive failures. Add stable diagnostics for real-format failures while retaining the current `L5-ARCHIVE-001` category for the CLI and MCP error envelope. Include the table name and byte offset in the detailed message. Report CRC32 mismatch, unsigned hash-order violations, repeated count mismatch, overlapping payloads, and unsupported compression methods separately.

CFG structural errors remain `Diagnostic` values. Real-format-specific codes use the `L5-CFG-LEVEL5-*` prefix. Alignment failures continue to use `L5-T2B-ALIGN-001` when the violated rule is the shared 16-byte rule, so existing callers do not need a new severity mapping.

## Data flow

1. `WorkspaceProfileLoader` loads the existing profile.
2. `LintWorkspaceUseCase` resolves `yw2_a.fa` through `ArchiveFileVfs`.
3. `Arc0VfsReader` selects `Level5Arc0Directory` from the `0x48` header.
4. `CfgBinInspector` opens a real `.cfg.bin` virtual path through `IArchiveDirectory`.
5. `Level5CfgBinaryCodec` creates the common `CfgBinDocument`.
6. Existing lint validators produce diagnostics without mutating the archive.
7. CLI and MCP serialize the same `DiagnosticResult`.

## Compatibility rules

- Synthetic archive and CFG tests remain unchanged and continue to pass.
- Real-format support is additive. It does not reinterpret a valid synthetic fixture.
- `IArchiveDirectory`, `IReadOnlyVfs`, `CfgBinDocument`, and `DiagnosticResult` remain the integration boundaries.
- The real ROM path is supplied by a local-only verification command or environment variable. Normal CI uses generated non-copyrighted fixtures.

## Verification strategy

### Non-copyrighted fixtures

Add builders that generate the smallest valid real-layout ARC0 and Level-5 CFG byte sequences. Fixtures contain synthetic path names, synthetic bytes, and no game content. Add malformed variants for truncated headers, invalid offsets, duplicate paths, overlapping ranges, bad footer, invalid strings, bad compression headers, LZ10 back-reference overflow, invalid Huffman trees, RLE output overflow, checksum mismatches, RDBN collision, and alignment failures.

### Local real-data verification

Add an opt-in PowerShell verification command that accepts an absolute ROM path. It must fail clearly when the path is absent and must never copy the ROM into the repository. With the supplied `yw2_a.fa`, it verifies all of the following.

- The real ARC0 reader opens the archive.
- `VirtualPaths` contains the observed full relative CFG paths.
- The observed full relative paths ending in `skill_text_ja.cfg.bin` and `chara_base_0.04c.cfg.bin` can be opened.
- The CFG codec reaches a valid real-layout parse state.
- `L5-ARCHIVE-001` is not emitted for the real archive.
- The input file `Length`, `LastWriteTimeUtc`, and SHA-256 are unchanged.

### Acceptance gate

The implementation is accepted when the synthetic solution suite passes, the new real-layout fixture suite passes, and the local verification command succeeds against the supplied `yw2_a.fa`. The local command is evidence for deployment readiness and is not a required CI dependency.

## Risks and mitigations

- **Unknown directory fields**. Cross-check the Level-5 model against multiple entries and record only structural facts in the layout note.
- **Compression or packed directory data**. Implement the shared Level-5 decoder for methods 0 through 4 with explicit output limits.
- **Large archive memory use**. Keep only the decoded index in memory and return file slices from a shared-read file handle. Do not use a whole-file `byte[]`.
- **False positive format detection**. Require the complete real header evidence and a valid directory probe before selecting the real reader.
- **Unmigrated IMGC/ANMC formats**. Apply the lint `scope` filter or emit informational skip diagnostics for real `.xi`/`.xa` entries until their codecs are implemented.
- **File locking**. Open real archives with explicit `FileShare` and dispose the directory before repacking or replacing the file.
- **Regression in synthetic gates**. Keep the synthetic implementation and run all existing archive, inspector, CLI, and Phase 3 gates after each task.

## Decision

Proceed with dual-format readers. The first implementation task adds the reusable Level-5 stream decoder and records the ARC0 layout. The second task implements `Level5Arc0Directory` with streaming slices and CRC/index validation. The third task implements the real T2B codec with checksum/name dictionary and encoding metadata. The fourth task adds lint skip/scope behavior for unmigrated real IMGC/ANMC entries. A final task runs local real-data verification and the complete regression gates.
