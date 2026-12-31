# ArcProbe 復号済み CIA 直接解析実装計画

> For agentic workers: REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Each task goes to a fresh implementation delegate, followed by a specification and code-quality review. Steps use checkbox syntax for tracking.

**Goal:** 復号済み CIA を ArcProbe の直接入力として扱い、内部 NCCH の ExeFS/RomFS から既存の code.bin、ARC0、XPCK/XFSP、CFG reader へ接続する。

**Architecture:** CIA は読み取り専用の IArchiveDirectory として追加する。CIA reader は header と content catalog を検証し、NCCH reader が復号済み ExeFS/RomFS を bounded stream として公開する。既存の ARC0、XPCK/XFSP、CFG reader は下流で再利用し、暗号化処理は実装しない。

**Tech Stack:** C#、.NET 8、既存の IArchiveDirectory/IReadOnlyVfs、RandomAccess または bounded FileStream、System.Buffers.Binary、xUnit、既存の CLI/Application/MCP composition。

**Spec:** docs/superpowers/specs/2026-12-31-arcprobe-decrypted-cia-design.md

## Global Constraints

- 実装担当は gemini-helium、Effort High とする。
- コードレビュー担当は gpt-6.3-astra-fast、Effort Max とする。
- 実装タスクごとに実装担当の変更後、レビュー担当の二段階レビューを完了する。
- CIA、鍵、実ゲーム文字列、証明書、チケット、TMD、ペイロード断片はリポジトリへ追加しない。
- 指定された CIA はローカル opt-in 検証だけに使う。
- CIA 全体、NCCH 全体、RomFS 全体を単一 byte[] に読み込まない。
- CIA header は LE、TMD signature/content records は BE とし、ContentIndex bitmap は MSB-first で解釈する。
- NCCH media unit は 0x200L << Flags[6] とし、Flags[6] の範囲を検証してから checked shift を行う。
- ExeFS の実コード entry は .code とし、CompressExefsCode が on の場合は BLZ 展開後の code.bin alias を返す。
- RomFS は IVFC Level 3 physical offset と UTF-16LE metadata rules を検証する。
- nested ARC0/XPCK は IArchiveByteSource の bounded slice から開き、temporary extraction と全量 byte[] 化を行わない。
- 既存の IArchiveDirectory、IReadOnlyVfs、CfgBinDocument、DiagnosticResult、CLI exit code、MCP tool 名を変更しない。
- 暗号化 NCCH は復号せず、L5-CIA-NCCH-ENCRYPTED-001 を返す。
- すべての offset/size 計算は long と checked arithmetic で行う。
- 既存の ARC0、XPCK/XFSP、CFG、CLI、MCP、WPF、save-gate、license、Phase 3 回帰テストを維持する。

---

## File map

| Responsibility | Files |
| --- | --- |
| CIA header/content catalog | Create src/ArcProbe.Vfs/Archives/CiaVfsReader.cs, src/ArcProbe.Vfs/Archives/CiaContentCatalog.cs |
| random-access source | Create src/ArcProbe.Vfs/Archives/IArchiveByteSource.cs, src/ArcProbe.Vfs/Archives/FileRandomAccessSource.cs, src/ArcProbe.Vfs/Archives/BoundedRandomAccessStream.cs |
| CIA diagnostics | Create src/ArcProbe.Vfs/Archives/CiaFormatException.cs |
| NCCH, ExHeader, BLZ | Create src/ArcProbe.Vfs/Archives/NcchVfsReader.cs, src/ArcProbe.Vfs/Archives/NcchLayout.cs, src/ArcProbe.Vfs/Archives/BlzCompression.cs |
| ExeFS | Create src/ArcProbe.Vfs/Archives/ExeFsDirectory.cs |
| RomFS IVFC | Create src/ArcProbe.Vfs/Archives/RomFsDirectory.cs |
| nested ARC0/XPCK sources | Modify src/ArcProbe.Vfs/Archives/ArchiveDirectoryFactory.cs, Arc0VfsReader.cs, XpckVfsReader.cs, Level5Arc0Directory.cs, Level5XpckDirectory.cs |
| Application nested walk | Create src/ArcProbe.Application/UseCases/NestedContainerWalker.cs and tests |
| Application and CLI target resolution | Modify src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs, StaticCodeImageResolver.cs, src/ArcProbe.Cli/Commands/CommandFactory.cs |
| CIA fixture and VFS tests | Create tests/ArcProbe.Vfs.Tests/Archives/CiaFixtureBuilder.cs and focused CIA/NCCH/BLZ/ExeFS/RomFS/source tests |
| Application and CLI tests | Create tests/ArcProbe.Application.Tests/UseCases/CiaLintWorkspaceUseCaseTests.cs, modify tests/ArcProbe.Cli.Tests/CliContractTests.cs |
| Integration tests | Create tests/ArcProbe.Integrations.Tests/CiaInputIntegrationTests.cs |
| Local verification | Create build/verify-real-cia.ps1 and update README.md with local-only usage |

Every task below includes the exact files and contracts needed by the next task.

---

## Task 1: Add CIA structural reader and random-access source

**Files:**
- Create src/ArcProbe.Vfs/Archives/IArchiveByteSource.cs
- Create src/ArcProbe.Vfs/Archives/FileRandomAccessSource.cs
- Create src/ArcProbe.Vfs/Archives/BoundedRandomAccessStream.cs
- Create src/ArcProbe.Vfs/Archives/CiaVfsReader.cs
- Create src/ArcProbe.Vfs/Archives/CiaContentCatalog.cs
- Create src/ArcProbe.Vfs/Archives/CiaFormatException.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/CiaFixtureBuilder.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/CiaVfsReaderTests.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/RandomAccessSourceTests.cs

**Interfaces:**
- public interface IArchiveByteSource : IAsyncDisposable
- IArchiveByteSource exposes long Length, ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken), and Stream OpenSlice(long offset, long length)
- public sealed class CiaVfsReader : IArchiveDirectory
- public static Task<CiaVfsReader> OpenAsync(string ciaPath, CancellationToken cancellationToken)
- public IReadOnlyList<string> VirtualPaths { get; }
- public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken)
- internal enum TmdEncryptionState { Encrypted, Unencrypted, Unknown }
- internal sealed record CiaContentRecord(int ContentIndex, uint ContentId, ushort TmdContentType, long TmdContentSize, long Offset, long Length)
- internal static bool CiaVfsReader.CanOpen(ReadOnlySpan<byte> header, long fileLength)
- CiaFormatException exposes DiagnosticCode, Location, Expected, and Actual.

- [ ] Step 1: Restore and write failing tests

Run dotnet restore ArcProbe.sln once before the focused test command. Create a deterministic fixture builder with numeric content IDs and generated payload bytes. Cover CIA HeaderSize 0x2020, Type 0, 64-byte alignment, TMD big-endian signature variants, optional 0x700 certificate suffix, ContentIndex MSB-first bitmap, two non-overlapping content records, duplicate IDs, missing bitmap records, truncated headers, overflow, and bounded nested slices.

Run:

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --configuration Release --no-restore --filter "CiaVfsReaderTests|RandomAccessSourceTests"

Expected result is a compile failure because the new source and CIA reader do not exist.

- [ ] Step 2: Implement independent random-access sources

Implement FileRandomAccessSource with SafeFileHandle and RandomAccess.ReadAsync. Each stream keeps an independent local position. BoundedRandomAccessStream rejects negative offsets, writes, and seeks outside its range. OpenSlice creates an O(1) nested source using parent base offset and length. Do not use shared FileStream.Position.

- [ ] Step 3: Implement CIA and TMD parsing

Read at least 0x2020 bytes for plausibility. Parse CIA little-endian header fields and align certificate, ticket, TMD, meta, and content starts to 64 bytes. Parse TMD signature type and signature length 0x140 for 0x00010004, 0x240 for 0x00010003, or 0x80 for 0x00010005. Parse TMD header and 0x30-byte ContentChunkRecord fields as big-endian. Require TMD size >= signature length + 0x9C4 + ContentCount * 0x30. Accept a TMD whose chunk array is followed by an optional 0x700-byte certificate chain. Interpret the 0x2000-byte ContentIndex bitmap MSB-first. Store TMD encryption metadata in CiaContentRecord and leave NCCH classification to Task 2.

Reject malformed structures with L5-CIA-HEADER-001, L5-CIA-BOUNDARY-001, or L5-CIA-CONTENT-001. Store catalog records in immutable arrays. Do not expose certificate, ticket, or TMD bytes through a host path.

- [ ] Step 4: Run focused tests

Run the filter from Step 1. Expected result is that all CIA and source tests pass.

- [ ] Step 5: Commit

    git add src/ArcProbe.Vfs/Archives/IArchiveByteSource.cs src/ArcProbe.Vfs/Archives/FileRandomAccessSource.cs src/ArcProbe.Vfs/Archives/BoundedRandomAccessStream.cs src/ArcProbe.Vfs/Archives/CiaVfsReader.cs src/ArcProbe.Vfs/Archives/CiaContentCatalog.cs src/ArcProbe.Vfs/Archives/CiaFormatException.cs tests/ArcProbe.Vfs.Tests/Archives/CiaFixtureBuilder.cs tests/ArcProbe.Vfs.Tests/Archives/CiaVfsReaderTests.cs tests/ArcProbe.Vfs.Tests/Archives/RandomAccessSourceTests.cs
    git commit -m "feat: add bounded CIA container reader"

- [ ] Step 6: Review

Delegate the task diff to gpt-6.3-astra-fast with Effort Max. The review must verify CIA/TMD endian switching, signature lengths, optional certificate suffix, MSB-first bitmap, 64-byte alignment, checked arithmetic, independent random access, and absence of full-file buffering. Fix findings before Task 2.


## Task 2: Parse NCCH, ExHeader, ExeFS .code, and BLZ

**Files:**
- Create src/ArcProbe.Vfs/Archives/NcchLayout.cs
- Create src/ArcProbe.Vfs/Archives/NcchVfsReader.cs
- Create src/ArcProbe.Vfs/Archives/BlzCompression.cs
- Create src/ArcProbe.Vfs/Archives/ExeFsDirectory.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/NcchVfsReaderTests.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/ExeFsDirectoryTests.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/BlzCompressionTests.cs

**Interfaces:**
- internal enum NcchEncryptionState { Decrypted, Encrypted, Unknown }
- internal enum NcchKind { Executable, Data, Update, Unknown }
- internal sealed record NcchLayout(long ContentOffset, long ContentLength, long ExeFsOffset, long ExeFsLength, long RomFsOffset, long RomFsLength, NcchKind Kind, NcchEncryptionState EncryptionState, bool CompressExefsCode)
- internal static Task<NcchLayout> NcchVfsReader.ReadLayoutAsync(IArchiveByteSource ciaSource, CiaContentRecord content, CancellationToken cancellationToken)
- internal static Task<ExeFsDirectory> ExeFsDirectory.OpenAsync(IArchiveByteSource ciaSource, NcchLayout layout, CancellationToken cancellationToken)
- ExeFsDirectory exposes raw .code and decoded code.bin aliases through IReadOnlyList<string> VirtualPaths and Task<Stream> OpenReadAsync(string path, CancellationToken)

- [ ] Step 1: Write failing tests

Generate a decrypted executable NCCH with ExHeader SCI CompressExefsCode off and on, an ExeFS .code entry, an auxiliary entry, an encrypted TMD flag with plaintext NCCH, a missing NCCH magic, Flags[6] media-unit variants, an out-of-range ExeFS entry, duplicate names, and a name of exactly .code. Add BLZ literals, backward references, invalid footer, invalid distance, output-limit, and truncation tests.

Run:

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --configuration Release --no-restore --filter "NcchVfsReaderTests|ExeFsDirectoryTests|BlzCompressionTests"

Expected result is a compile failure because NCCH, ExeFS, and BLZ readers do not exist.

- [ ] Step 2: Implement NCCH layout and encryption evidence

Read NCCH through an IArchiveByteSource slice. Validate NCCH magic, ExHeader range, mediaUnit = 0x200L << Flags[6], section offsets, section sizes, overlap, and content end using checked long arithmetic. If magic is absent, use TMD ContentType bit 0 to distinguish encrypted from unsupported. If magic is present and Flags[7] NoCrypto bit 2 is clear, return L5-CIA-NCCH-ENCRYPTED-001. Record a TMD/NoCrypto mismatch as L5-CIA-CONTENT-002 warning when header evidence is otherwise readable. Never invoke decryption.

- [ ] Step 3: Implement ExeFS and BLZ

Parse the fixed ExeFS table with data offsets relative to ExeFS + 0x200. Accept .code as the physical entry name and preserve it as a raw path. Read ExHeader SCI +0x0D bit 0. When CompressExefsCode is on, apply BLZ backward LZ77 on demand and return the expanded bytes through the code.bin alias. Reject exact path segments . and .. while accepting the leading-dot .code name. Enforce BLZ footer, backward distance, output-size, and output-limit checks.

- [ ] Step 4: Run focused tests

Run the filter from Step 1 and verify NCCH, ExeFS, and BLZ tests pass.

- [ ] Step 5: Commit

    git add src/ArcProbe.Vfs/Archives/NcchLayout.cs src/ArcProbe.Vfs/Archives/NcchVfsReader.cs src/ArcProbe.Vfs/Archives/BlzCompression.cs src/ArcProbe.Vfs/Archives/ExeFsDirectory.cs tests/ArcProbe.Vfs.Tests/Archives/NcchVfsReaderTests.cs tests/ArcProbe.Vfs.Tests/Archives/ExeFsDirectoryTests.cs tests/ArcProbe.Vfs.Tests/Archives/BlzCompressionTests.cs
    git commit -m "feat: expose decrypted NCCH code and BLZ"

- [ ] Step 6: Review

The review delegate checks media-unit shifts, TMD/NCCH encryption precedence, ExHeader offset, .code normalization, BLZ bounds, and expanded code.bin behavior.


## Task 3: Parse RomFS IVFC and expose direct RomFS assets

**Files:**
- Create src/ArcProbe.Vfs/Archives/RomFsDirectory.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/RomFsDirectoryTests.cs
- Modify tests/ArcProbe.Vfs.Tests/Archives/CiaFixtureBuilder.cs

**Interfaces:**
- internal static Task<RomFsDirectory> RomFsDirectory.OpenAsync(IArchiveByteSource ciaSource, NcchLayout layout, CancellationToken cancellationToken)
- RomFsDirectory exposes IReadOnlyList<string> VirtualPaths and Task<Stream> OpenReadAsync(string path, CancellationToken)
- RomFS paths are rooted under romfs/ inside the CIA VFS.
- RomFsDirectory returns only bounded, read-only streams.

- [ ] Step 1: Write failing tests

Generate an IVFC RomFS with data/yw2_a.fa, data/test.cfg.bin, data/test.xa, nested directories, shared names, and an empty directory. Add malformed Level 3 logical/physical offset, odd UTF-16LE name length, invalid surrogate, embedded NUL, directory cycle, file range outside RomFS, and traversal cases. Assert deterministic sorted paths and exact bounded bytes.

Run:

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --configuration Release --no-restore --filter RomFsDirectoryTests

Expected result is a compile failure because the IVFC reader does not exist.

- [ ] Step 2: Implement IVFC Level 3 metadata validation

Read IVFC header, master hash size, level descriptors, and metadata regions through source slices. Compute Level 3 physical offset as AlignUp(0x60 + MasterHashSize, 1L << Level3BlockSizeLog2). Do not use the Level 3 logical offset as a physical seek. Validate table offsets relative to Level 3, file data relative to Level3PhysicalOffset + FileDataOffset, and all parent/child/sibling links with an iterative visited set.

Decode directory and file names as UTF-16LE with byte-length and four-byte padding rules. Reject odd lengths, invalid surrogates, embedded NUL, slash, backslash, cycles, duplicate normalized paths, and out-of-range file data with L5-CIA-ROMFS-001.

- [ ] Step 3: Implement file streams and path publication

Publish normalized content/<content-id>/romfs/<path> entries through CiaVfsReader. Preserve deterministic lexical order. Do not copy file payloads into memory.

- [ ] Step 4: Run focused tests

Run the filter from Step 1. Expected result is that all valid IVFC tree tests pass and malformed trees fail with L5-CIA-ROMFS-001.

- [ ] Step 5: Commit

    git add src/ArcProbe.Vfs/Archives/RomFsDirectory.cs tests/ArcProbe.Vfs.Tests/Archives/RomFsDirectoryTests.cs tests/ArcProbe.Vfs.Tests/Archives/CiaFixtureBuilder.cs
    git commit -m "feat: expose decrypted NCCH RomFS"

- [ ] Step 6: Review

The review delegate checks IVFC Level 3 physical offset, UTF-16LE byte lengths, cycle detection, metadata limits, path traversal prevention, bounded payload ranges, and no whole-RomFS buffering.


## Task 4: Add source-based ARC0/XPCK routing for nested containers

**Files:**
- Modify src/ArcProbe.Vfs/Archives/ArchiveDirectoryFactory.cs
- Modify src/ArcProbe.Vfs/Archives/ArchiveFileVfs.cs
- Modify src/ArcProbe.Vfs/Archives/Arc0VfsReader.cs
- Modify src/ArcProbe.Vfs/Archives/XpckVfsReader.cs
- Modify src/ArcProbe.Vfs/Archives/Level5Arc0Directory.cs
- Modify src/ArcProbe.Vfs/Archives/Level5XpckDirectory.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/CiaArchiveRoutingTests.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/NestedArchiveSourceTests.cs

**Interfaces:**
- Add ArchiveDirectoryFactory.OpenAsync(IArchiveByteSource source, string location, CancellationToken).
- Add ArchiveDirectoryFactory.VerifyXpckContainerAsync(IArchiveByteSource source, string location, CancellationToken).
- Add ArchiveDirectoryFactory.TryOpenSupportedContainerAsync(string path, CancellationToken).
- Add source overloads to Arc0VfsReader, XpckVfsReader, Level5Arc0Directory, and Level5XpckDirectory.
- ArchiveDirectoryFactory.IsCiaHeader(ReadOnlySpan<byte> prefix, long fileLength) reads 0x2020 bytes for CIA plausibility.
- ArchiveDirectoryFactory.IsRealFormat(IArchiveDirectory) returns true for CIA, ARC0, and XPCK real readers.
- Existing synthetic ARC0 and XPCK selection remains unchanged.

- [ ] Step 1: Write failing routing tests

Assert that a valid CIA opens through ArchiveDirectoryFactory.OpenAsync, a RomFS source slice opens nested ARC0 without extraction, a nested ARC0 member opens XPCK from another source slice, valid ARC0 and XPCK still select their existing readers, malformed .cia returns L5-CIA-HEADER-001, and random CFG-like data is not classified as CIA.

- [ ] Step 2: Implement source overloads

Replace path-only storage in real ARC0/XPCK readers with IArchiveByteSource storage. Read only bounded index tables into byte arrays. Open payloads from source.OpenSlice. Keep existing path overloads as file-backed adapters. Ensure every source owns or references an async-disposable handle with clear lifetime.

- [ ] Step 3: Implement CIA plausibility and routing

Read the 0x2020 CIA prefix and check HeaderSize, Type, ContentSize, 64-byte aligned final offset, and file length before selecting CiaVfsReader. If a .cia path fails plausibility, return L5-CIA-HEADER-001. Preserve synthetic ARC0 and XPCK branches and cancellation behavior.

- [ ] Step 4: Run the VFS suite

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --configuration Release --no-restore --filter "CiaArchiveRoutingTests|NestedArchiveSourceTests|ArchiveFileVfsTests|ArchiveVfsReaderTests"

Expected result is that all source-routing tests pass.

- [ ] Step 5: Commit

    git add src/ArcProbe.Vfs/Archives/ArchiveDirectoryFactory.cs src/ArcProbe.Vfs/Archives/ArchiveFileVfs.cs src/ArcProbe.Vfs/Archives/Arc0VfsReader.cs src/ArcProbe.Vfs/Archives/XpckVfsReader.cs src/ArcProbe.Vfs/Archives/Level5Arc0Directory.cs src/ArcProbe.Vfs/Archives/Level5XpckDirectory.cs tests/ArcProbe.Vfs.Tests/Archives/CiaArchiveRoutingTests.cs tests/ArcProbe.Vfs.Tests/Archives/NestedArchiveSourceTests.cs
    git commit -m "feat: route nested archives through bounded sources"

- [ ] Step 6: Review

The review delegate checks source lifetime, nested slice offsets, no FileStream.Position sharing, CIA plausibility false positives, synthetic compatibility, error mapping, and cancellation.


## Task 5: Integrate CIA targets, nested CFG walk, and CLI options

**Files:**
- Modify src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs
- Modify src/ArcProbe.Application/UseCases/StaticCodeImageResolver.cs
- Create src/ArcProbe.Application/UseCases/NestedContainerWalker.cs
- Create tests/ArcProbe.Application.Tests/UseCases/CiaLintWorkspaceUseCaseTests.cs
- Create tests/ArcProbe.Application.Tests/UseCases/NestedContainerWalkerTests.cs
- Modify tests/ArcProbe.Cli.Tests/CliContractTests.cs
- Modify src/ArcProbe.Cli/Commands/CommandFactory.cs to add lint --scope and static inspect --target

**Interfaces:**
- LintWorkspaceUseCase.ResolveTargetAsync uses TryOpenSupportedContainerAsync for CIA, ARC0, and XPCK.
- NestedContainerWalker recursively accepts an IArchiveDirectory and IArchiveByteSource-backed member stream, validates each parent with VerifyXpckContainerAsync, and yields outer and inner paths for CFG inspection.
- lint adds --scope and passes the selected value into LintWorkspaceRequest.Scope.
- static inspect adds optional --target. When present, it constructs an ArchiveFileVfs for that path; otherwise it keeps the profile-provided base VFS.
- --profile remains the default workspace.profile.json and is required for Rizin, address base, and modCodeIpsPath even when --target is supplied.
- StaticCodeImageResolver accepts expanded root code.bin and then falls back to the configured vanillaCodeBinPath.
- cfg scope selects direct CIA RomFS CFG paths and recursively walks nested .fa, .xa, .pck, and .xc containers.
- all scope validates nested ARC0/XPCK containers before applying the existing INFO skip for unmigrated IMGC/ANMC.
- L5-CIA-NCCH-ENCRYPTED-001 remains an input error and never invokes a decryption service.
- modCodeIpsPath is applied after .code BLZ expansion through the code.bin alias.

- [ ] Step 1: Write failing application and CLI tests

Create tests for CLI lint --scope cfg on a synthetic CIA inspecting a direct CFG and a CFG inside nested yw2_a.fa, lint --scope all validating nested test.xa and skipping an unsupported IMGC member only after parent validation, static inspect --target resolving root code.bin from a .code ExeFS entry with CompressExefsCode on, multiple code.bin candidates returning L5-CIA-CODE-AMBIGUOUS-001, malformed CIA failing with a CIA diagnostic instead of L5-CFG-LEVEL5-UNSUPPORTED-HEADER, encrypted NCCH failing before CFG inspectors or Rizin launch, --target without an explicit --profile using the default profile path, and existing ARC0/direct CFG requests preserving baseline diagnostics.

Run:

    dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj tests/ArcProbe.Cli.Tests/ArcProbe.Cli.Tests.csproj --configuration Release --no-restore --filter "CiaLintWorkspaceUseCaseTests|NestedContainerWalkerTests|CliContractTests"

Expected result is a compile failure because CIA target resolution and nested walking are not wired.

- [ ] Step 2: Implement target resolution and nested walking

Use CIA VFS as target.Vfs. Keep ResolvedLintTarget.IsRealArchive true for CIA. Do not add a second lint path. Reuse existing WorkspaceIpsOverlay and ArchiveDirectoryFactory.VerifyXpckContainerIfPresentAsync. For each direct RomFS container member, open a source slice and recurse through ARC0/XPCK/XFSP until CFG members are reached. Preserve outer and inner paths separately and produce outer!inner diagnostic locations.

- [ ] Step 3: Implement code alias and CLI options

Expose root code.bin only for exactly one decrypted executable CXI containing one physical .code entry. Decode BLZ on demand. Add lint --scope with auto, cfg, and all values. Add static inspect --target while retaining the default profile path and profile-provided Rizin/IPS settings.

- [ ] Step 4: Run focused application and CLI tests

Run the filter from Step 1 and verify every CIA, nested walk, CLI, and existing static-analysis test passes.

- [ ] Step 5: Commit

    git add src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs src/ArcProbe.Application/UseCases/StaticCodeImageResolver.cs src/ArcProbe.Application/UseCases/NestedContainerWalker.cs src/ArcProbe.Cli/Commands/CommandFactory.cs tests/ArcProbe.Application.Tests/UseCases/CiaLintWorkspaceUseCaseTests.cs tests/ArcProbe.Application.Tests/UseCases/NestedContainerWalkerTests.cs tests/ArcProbe.Cli.Tests/CliContractTests.cs
    git commit -m "feat: lint and inspect decrypted CIA targets"

- [ ] Step 6: Review

The review delegate checks scope behavior, recursive nested CFG coverage, INFO skip ordering, .code/BLZ alias determinism, modCodeIpsPath overlays, profile defaults, and unchanged CLI/MCP contracts.


## Task 6: Add diagnostics, limits, and fixture regression coverage

**Files:**
- Modify src/ArcProbe.Vfs/Archives/CiaFormatException.cs
- Modify src/ArcProbe.Application/Archives/ArchiveDiagnosticMapper.cs
- Modify src/ArcProbe.Application/UseCases/UseCaseDiagnostics.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/CiaLimitTests.cs
- Create tests/ArcProbe.Application.Tests/UseCases/CiaDiagnosticMappingTests.cs

**Interfaces:**
- Every CIA exception maps to a Diagnostic with a stable L5-CIA-* code.
- L5-CIA-CONTENT-002 is a warning when TMD encryption metadata conflicts with readable NCCH NoCrypto evidence.
- L5-CIA-NCCH-BLZ-001 covers BLZ footer, backward distance, output-size, and output-limit failures.
- Limits are named constants in the CIA, NCCH, BLZ, RomFS, and nested-container readers and are testable.
- Diagnostics expose outer and inner locations without leaking raw host paths or payload bytes.

- [ ] Step 1: Write failing tests

Cover content-count limit, TMD ContentSize overflow, ExeFS entry-count limit, BLZ output limit, RomFS IVFC metadata limit, path-length limit, integer overflow, cancellation, TMD/NoCrypto mismatch warning, encrypted NCCH, unsupported NCCH, nested container failure, and multiple code.bin candidates. Assert Error severity for failures, Warning severity for L5-CIA-CONTENT-002, and CLI status FAILED when any Error exists.

- [ ] Step 2: Implement typed mapping and limits

Convert parser exceptions into the existing diagnostic model without leaking raw host paths or payload bytes. Enforce limits before allocating metadata collections. Preserve nested outer!inner locations. Return cancellation unchanged.

- [ ] Step 3: Run focused diagnostic tests

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --configuration Release --no-restore --filter "CiaLimitTests|CiaDiagnosticMappingTests"

Expected result is that all limit, warning, and mapping cases pass.

- [ ] Step 4: Commit

    git add src/ArcProbe.Vfs/Archives/CiaFormatException.cs src/ArcProbe.Application/Archives/ArchiveDiagnosticMapper.cs src/ArcProbe.Application/UseCases/UseCaseDiagnostics.cs src/ArcProbe.Application tests/ArcProbe.Vfs.Tests/Archives/CiaLimitTests.cs tests/ArcProbe.Application.Tests/UseCases/CiaDiagnosticMappingTests.cs
    git commit -m "test: harden CIA diagnostics and limits"

- [ ] Step 5: Review

The review delegate checks that limits are enforced before allocation, diagnostics do not include copyrighted bytes, warnings do not mask errors, and cancellation is not converted into a misleading format error.

## Task 7: Add opt-in local verification and complete regression gates

**Files:**
- Create build/verify-real-cia.ps1
- Modify README.md
- Create tests/ArcProbe.Integrations.Tests/CiaInputIntegrationTests.cs only for generated fixture integration
- Do not add the supplied CIA or any real extracted file

**Interfaces:**
- build/verify-real-cia.ps1 -CiaPath <path> -ProfilePath <path> requires an explicit path and fails when the file is absent.
- The script records only metadata and aggregate counts.
- The script does not copy, rewrite, or commit the CIA.
- The script runs the CLI with lint --scope cfg and a static inspect smoke case using the CIA VFS.

- [ ] Step 1: Write the generated integration test

Use only the fixture builder. Assert a complete generated CIA flows through CLI/Application composition to CFG lint and static code resolution.

Run:

    dotnet test tests/ArcProbe.Integrations.Tests/ArcProbe.Integrations.Tests.csproj --configuration Release --no-restore --filter CiaInputIntegrationTests

Expected result is that the test fails until CLI/Application composition includes CIA routing.

- [ ] Step 2: Implement the opt-in script

The script checks Length, LastWriteTimeUtc, and SHA-256 before and after. It rejects paths outside the caller-provided local input. It writes aggregate JSON to a temporary output and removes it in a finally block. It never prints file contents, strings, keys, or raw payload bytes.

- [ ] Step 3: Update README

Document:

- dotnet run --project src/ArcProbe.Cli -- --profile <profile> lint --target <decrypted.cia> --scope cfg
- dotnet run --project src/ArcProbe.Cli -- --profile <profile> static inspect --target <decrypted.cia> --addr <address>
- encrypted NCCH behavior
- local-only real CIA policy
- generated fixture policy

- [ ] Step 4: Run complete verification

Run:

    dotnet build ArcProbe.sln --configuration Release --no-restore -warnaserror
    dotnet test ArcProbe.sln --configuration Release --no-restore
    git diff --check

Expected result is a build with 0 warnings and 0 errors, all tests passing, and a clean diff check.

- [ ] Step 5: Run local CIA verification only when the supplied path is available

Use the user-supplied local path through -CiaPath and the workspace profile through -ProfilePath. Never hard-code either path. Confirm that input length, LastWriteTimeUtc, and SHA-256 are unchanged. Remove generated outputs after the run.

- [ ] Step 6: Commit

    git add build/verify-real-cia.ps1 README.md tests/ArcProbe.Integrations.Tests/CiaInputIntegrationTests.cs
    git commit -m "docs: add decrypted CIA verification flow"

- [ ] Step 7: Review

The review delegate checks that the script is opt-in, no real data is tracked, CLI examples match actual options, and the full regression gate is complete.

## Final review and acceptance

1. Run git status --short and verify only the intended source, test, build, and documentation files are tracked.
2. Search for the supplied CIA filename, key names, game strings, and raw payload fragments. The search must return no tracked files.
3. Run the full Release build and test commands from Task 7.
4. Ask gpt-6.3-astra-fast with Effort Max for a whole-branch review against docs/superpowers/specs/2026-12-31-arcprobe-decrypted-cia-design.md.
5. Accept only when all task reviews are PASS, the full regression gate passes, and the local-only data policy is verified.
