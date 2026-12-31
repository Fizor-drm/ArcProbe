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
- 既存の IArchiveDirectory、IReadOnlyVfs、CfgBinDocument、DiagnosticResult、CLI exit code、MCP tool 名を変更しない。
- 暗号化 NCCH は復号せず、L5-CIA-NCCH-ENCRYPTED-001 を返す。
- すべての offset/size 計算は long と checked arithmetic で行う。
- 既存の ARC0、XPCK/XFSP、CFG、CLI、MCP、WPF、save-gate、license、Phase 3 回帰テストを維持する。

---

## File map

| Responsibility | Files |
| --- | --- |
| CIA header/content catalog | Create src/ArcProbe.Vfs/Archives/CiaVfsReader.cs, src/ArcProbe.Vfs/Archives/CiaContentCatalog.cs |
| CIA diagnostics and bounded source | Create src/ArcProbe.Vfs/Archives/CiaFormatException.cs, src/ArcProbe.Vfs/Archives/BoundedRandomAccessStream.cs |
| NCCH layout and encryption state | Create src/ArcProbe.Vfs/Archives/NcchVfsReader.cs, src/ArcProbe.Vfs/Archives/NcchLayout.cs |
| ExeFS | Create src/ArcProbe.Vfs/Archives/ExeFsDirectory.cs |
| RomFS | Create src/ArcProbe.Vfs/Archives/RomFsDirectory.cs |
| Input routing | Modify src/ArcProbe.Vfs/Archives/ArchiveDirectoryFactory.cs, src/ArcProbe.Vfs/Archives/ArchiveFileVfs.cs |
| Application and CLI target resolution | Modify src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs, src/ArcProbe.Application/UseCases/StaticCodeImageResolver.cs, src/ArcProbe.Cli/Commands/CommandFactory.cs |
| Diagnostics and tests | Create tests/ArcProbe.Vfs.Tests/Archives/CiaFixtureBuilder.cs and focused CIA/NCCH/ExeFS/RomFS tests |
| Application regression tests | Modify tests/ArcProbe.Application.Tests/UseCases/LintWorkspaceUseCaseTests.cs and AnalyzeStaticFunctionUseCaseTests.cs |
| Local verification | Create build/verify-real-cia.ps1 and update README.md with local-only usage |

Every task below includes the exact files and contracts needed by the next task.

---

## Task 1: Add CIA structural reader and non-copyrighted fixture builder

**Files:**
- Create src/ArcProbe.Vfs/Archives/CiaVfsReader.cs
- Create src/ArcProbe.Vfs/Archives/CiaContentCatalog.cs
- Create src/ArcProbe.Vfs/Archives/CiaFormatException.cs
- Create src/ArcProbe.Vfs/Archives/BoundedRandomAccessStream.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/CiaFixtureBuilder.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/CiaVfsReaderTests.cs

**Interfaces:**
- public sealed class CiaVfsReader : IArchiveDirectory
- public static Task<CiaVfsReader> OpenAsync(string ciaPath, CancellationToken cancellationToken)
- public IReadOnlyList<string> VirtualPaths { get; }
- public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken)
- internal enum NcchEncryptionState { Decrypted, Encrypted, Unknown }
- internal enum NcchKind { Executable, Data, Update, Unknown }
- internal sealed record CiaContentRecord(int ContentIndex, uint ContentId, long Offset, long Length, NcchKind Kind, NcchEncryptionState EncryptionState)
- internal static bool CiaVfsReader.CanOpen(ReadOnlySpan<byte> header, long fileLength)
- CiaFormatException exposes DiagnosticCode, Location, Expected, and Actual and maps to L5-CIA-* diagnostics.
- BoundedRandomAccessStream accepts a file path, absolute offset, bounded length, and FileShare.ReadWrite.

- [ ] Step 1: Write failing tests

Create a deterministic fixture builder that emits only numeric content IDs and generated payload bytes. Add tests for valid CIA headers, 64-byte section alignment, two non-overlapping content records, TMD/content-index agreement, truncated headers, section size overflow, content ranges outside the file, duplicate content IDs, missing index records, bounded stream isolation, and cancellation.

Run:

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --configuration Release --no-restore --filter CiaVfsReaderTests

Expected result is a compile failure because the CIA reader and fixture builder do not exist.

- [ ] Step 2: Implement the bounded source

Implement BoundedRandomAccessStream as a non-writable, seekable stream over RandomAccess.ReadAsync or an equivalent FileStream slice. Reject negative offsets, lengths larger than the source file, writes, and seeks outside the range. Use FileShare.ReadWrite and dispose handles when the bounded stream is disposed.

- [ ] Step 3: Implement CIA header and catalog parsing

CiaVfsReader.OpenAsync reads only the fixed header, aligned metadata tables, and content headers needed for catalog construction. Use BinaryPrimitives and checked long calculations. Reject malformed structures with L5-CIA-HEADER-001, L5-CIA-BOUNDARY-001, or L5-CIA-CONTENT-001. Store metadata and content records in immutable arrays. Do not expose certificate, ticket, or TMD bytes through a host path.

- [ ] Step 4: Run focused tests

Run the filter from Step 1. Expected result is that all CIA structural tests pass.

- [ ] Step 5: Commit

    git add src/ArcProbe.Vfs/Archives tests/ArcProbe.Vfs.Tests/Archives/Cia*
    git commit -m "feat: add bounded CIA container reader"

- [ ] Step 6: Review

Delegate the task diff to gpt-6.3-astra-fast with Effort Max. The review must verify checked arithmetic, 64-byte alignment, content catalog consistency, bounded stream isolation, and the absence of full-file buffering. Fix findings before Task 2.

## Task 2: Parse NCCH and expose decrypted ExeFS

**Files:**
- Create src/ArcProbe.Vfs/Archives/NcchLayout.cs
- Create src/ArcProbe.Vfs/Archives/NcchVfsReader.cs
- Create src/ArcProbe.Vfs/Archives/ExeFsDirectory.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/NcchVfsReaderTests.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/ExeFsDirectoryTests.cs

**Interfaces:**
- internal sealed record NcchLayout(long ContentOffset, long ContentLength, long ExeFsOffset, long ExeFsLength, long RomFsOffset, long RomFsLength, NcchKind Kind, NcchEncryptionState EncryptionState)
- internal static Task<NcchLayout> NcchVfsReader.ReadLayoutAsync(string ciaPath, CiaContentRecord content, CancellationToken cancellationToken)
- internal static Task<ExeFsDirectory> ExeFsDirectory.OpenAsync(string ciaPath, NcchLayout layout, CancellationToken cancellationToken)
- ExeFsDirectory exposes IReadOnlyList<string> VirtualPaths and Task<Stream> OpenReadAsync(string path, CancellationToken)

- [ ] Step 1: Write failing tests

Generate a decrypted NCCH with one ExeFS code.bin entry, an auxiliary entry, an encrypted flag, missing NCCH magic, an ExeFS entry outside the NCCH range, duplicate names, and names containing traversal or NUL bytes. Assert exact bounded code.bin bytes.

Run:

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --configuration Release --no-restore --filter "NcchVfsReaderTests|ExeFsDirectoryTests"

Expected result is a compile failure because NCCH and ExeFS readers do not exist.

- [ ] Step 2: Implement NCCH layout validation

Read the NCCH header through a bounded source. Validate magic, section offsets, section sizes, overlap, and content end using checked long arithmetic. Inspect encryption flags and return Encrypted without attempting cryptography. Throw CiaFormatException with L5-CIA-NCCH-BOUNDARY-001 for bounds, L5-CIA-NCCH-ENCRYPTED-001 for encrypted content, or L5-CIA-NCCH-UNSUPPORTED-001 for unsupported NCCH.

- [ ] Step 3: Implement ExeFS directory parsing

Parse the fixed ExeFS entry table. Normalize names to ASCII-compatible entry names, reject traversal and duplicate names, and create bounded streams for each entry. Expose code.bin only when it is an actual ExeFS entry.

- [ ] Step 4: Run focused tests

Run the filter from Step 1 and verify all NCCH and ExeFS tests pass.

- [ ] Step 5: Commit

    git add src/ArcProbe.Vfs/Archives/Ncch* src/ArcProbe.Vfs/Archives/ExeFs* tests/ArcProbe.Vfs.Tests/Archives/Ncch* tests/ArcProbe.Vfs.Tests/Archives/ExeFs*
    git commit -m "feat: expose decrypted NCCH ExeFS"

- [ ] Step 6: Review

The review delegate checks encryption-state handling, NCCH section bounds, ExeFS name normalization, duplicate detection, and bounded entry streams.

## Task 3: Expose RomFS and nested ArcProbe assets

**Files:**
- Create src/ArcProbe.Vfs/Archives/RomFsDirectory.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/RomFsDirectoryTests.cs
- Modify tests/ArcProbe.Vfs.Tests/Archives/CiaFixtureBuilder.cs

**Interfaces:**
- internal static Task<RomFsDirectory> RomFsDirectory.OpenAsync(string ciaPath, NcchLayout layout, CancellationToken cancellationToken)
- RomFsDirectory exposes IReadOnlyList<string> VirtualPaths and Task<Stream> OpenReadAsync(string path, CancellationToken)
- RomFS paths are rooted under romfs/ inside the CIA VFS.
- RomFsDirectory returns only bounded, read-only streams.

- [ ] Step 1: Write failing tests

Generate a RomFS with romfs/data/test.cfg.bin, romfs/data/yw2_a.fa, romfs/data/test.xa, nested directories, shared names, and an empty directory. Add malformed name offsets, directory cycles, file ranges outside RomFS, and traversal bytes. Assert deterministic sorted paths and exact bounded bytes for valid files. Assert L5-CIA-ROMFS-001 for malformed tree metadata.

- [ ] Step 2: Implement metadata and tree validation

Read only RomFS header and metadata regions first. Validate metadata offsets, name lengths, sibling/child links, parent links, cycles, maximum depth, and file ranges. Use an iterative tree walk with a visited set, checked arithmetic, and cancellation. Reject empty, rooted, backslash, dot, and dot-dot path components.

- [ ] Step 3: Implement file streams and path publication

Publish normalized content/<content-id>/romfs/<path> entries through CiaVfsReader. Preserve deterministic lexical order. Do not copy file payloads into memory.

- [ ] Step 4: Run focused tests

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --configuration Release --no-restore --filter RomFsDirectoryTests

Expected result is that all valid tree tests pass and malformed trees fail with L5-CIA-ROMFS-001.

- [ ] Step 5: Commit

    git add src/ArcProbe.Vfs/Archives/RomFs* tests/ArcProbe.Vfs.Tests/Archives/RomFs* tests/ArcProbe.Vfs.Tests/Archives/CiaFixtureBuilder.cs
    git commit -m "feat: expose decrypted NCCH RomFS"

- [ ] Step 6: Review

The review delegate checks cycle detection, metadata limits, path traversal prevention, bounded payload ranges, and no whole-RomFS buffering.

## Task 4: Route CIA through ArchiveDirectoryFactory and ArchiveFileVfs

**Files:**
- Modify src/ArcProbe.Vfs/Archives/ArchiveDirectoryFactory.cs
- Modify src/ArcProbe.Vfs/Archives/ArchiveFileVfs.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/CiaArchiveRoutingTests.cs

**Interfaces:**
- Extend ArchiveDirectoryFactory.OpenAsync(string archivePath, CancellationToken) to choose CIA by plausibility evidence.
- Add ArchiveDirectoryFactory.IsCiaHeader(ReadOnlySpan<byte> prefix, long fileLength).
- Add ArchiveDirectoryFactory.TryOpenSupportedContainerAsync(string path, CancellationToken) for application target resolution.
- ArchiveDirectoryFactory.IsRealFormat(IArchiveDirectory) returns true for CIA, ARC0, and XPCK real readers.
- Existing synthetic ARC0 and XPCK selection remains unchanged.

- [ ] Step 1: Write failing routing tests

Assert that a valid CIA opens through ArchiveDirectoryFactory.OpenAsync, valid ARC0 and XPCK still select their existing readers, malformed .cia returns L5-CIA-HEADER-001, random CFG-like data is not classified as CIA, and ArchiveFileVfs opens content/<id>/romfs/data/test.cfg.bin.

- [ ] Step 2: Implement detection and routing

Read only the smallest prefix required to establish CIA plausibility. If a path has .cia and plausibility fails, throw the typed CIA error instead of falling through to File.ReadAllBytesAsync and CFG inspection. Preserve all existing ARC0/XPCK branches and synthetic byte-array constructors.

- [ ] Step 3: Run the VFS suite

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj --configuration Release --no-restore --filter "CiaArchiveRoutingTests|ArchiveFileVfsTests|ArchiveVfsReaderTests"

Expected result is that all routing tests pass.

- [ ] Step 4: Commit

    git add src/ArcProbe.Vfs/Archives/ArchiveDirectoryFactory.cs src/ArcProbe.Vfs/Archives/ArchiveFileVfs.cs tests/ArcProbe.Vfs.Tests/Archives/CiaArchiveRoutingTests.cs
    git commit -m "feat: route CIA through archive factory"

- [ ] Step 5: Review

The review delegate checks synthetic compatibility, CIA plausibility false positives, error mapping, file sharing, and factory cancellation behavior.

## Task 5: Integrate CIA targets with lint and static inspect

**Files:**
- Modify src/ArcProbe.Application/UseCases/LintWorkspaceUseCase.cs
- Modify src/ArcProbe.Application/UseCases/StaticCodeImageResolver.cs
- Modify src/ArcProbe.Cli/Commands/CommandFactory.cs to add lint --scope and static inspect --target
- Create tests/ArcProbe.Application.Tests/UseCases/CiaLintWorkspaceUseCaseTests.cs
- Modify tests/ArcProbe.Application.Tests/UseCases/AnalyzeStaticFunctionUseCaseTests.cs

**Interfaces:**
- LintWorkspaceUseCase.ResolveTargetAsync uses TryOpenSupportedContainerAsync for CIA, ARC0, and XPCK.
- lint adds --scope and passes the selected value into LintWorkspaceRequest.Scope.
- static inspect adds optional --target. When present, it constructs an ArchiveFileVfs for that path; otherwise it keeps the profile-provided base VFS.
- StaticCodeImageResolver.ResolveAsync accepts a root code.bin alias and then falls back to the configured vanillaCodeBinPath.
- LintWorkspaceUseCase preserves auto, cfg, and all scope semantics.
- cfg scope selects only CIA RomFS paths ending in .cfg.bin.
- all scope validates nested ARC0/XPCK containers before applying the existing INFO skip for unmigrated IMGC/ANMC.
- L5-CIA-NCCH-ENCRYPTED-001 remains an input error and never invokes a decryption service.

- [ ] Step 1: Write failing application tests

Create tests for CLI lint --scope cfg on a synthetic CIA inspecting romfs/data/test.cfg.bin, lint --scope all validating nested test.xa and skipping an unsupported IMGC member only after parent validation, static inspect --target resolving root code.bin from CIA ExeFS, multiple code.bin candidates returning L5-CIA-CODE-AMBIGUOUS-001, malformed CIA failing with a CIA diagnostic instead of L5-CFG-LEVEL5-UNSUPPORTED-HEADER, encrypted NCCH failing before CFG inspectors or Rizin launch, and existing ARC0/direct CFG requests preserving baseline diagnostics.

Run:

    dotnet test tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --configuration Release --no-restore --filter "CiaLintWorkspaceUseCaseTests|AnalyzeStaticFunctionUseCaseTests"

Expected result is that tests fail because CIA target resolution is not wired.

- [ ] Step 2: Implement target resolution

Use the CIA VFS as the target.Vfs returned by ResolveTargetAsync. Keep ResolvedLintTarget.IsRealArchive true for CIA. Do not add a second lint path. Reuse existing WorkspaceIpsOverlay and ArchiveDirectoryFactory.VerifyXpckContainerIfPresentAsync.

- [ ] Step 3: Implement code.bin alias selection

During CIA catalog construction, expose root code.bin only for exactly one decrypted executable NCCH containing one ExeFS code entry. If zero or multiple candidates exist, preserve the explicit content path and return the typed ambiguity diagnostic when root resolution is requested.

- [ ] Step 4: Run focused application tests

Run the filter from Step 1 and verify every CIA test and existing static-analysis test passes.

- [ ] Step 5: Commit

    git add src/ArcProbe.Application src/ArcProbe.Cli/Commands/CommandFactory.cs tests/ArcProbe.Application.Tests/UseCases
    git commit -m "feat: lint and inspect decrypted CIA targets"

- [ ] Step 6: Review

The review delegate checks scope behavior, INFO skip ordering, code alias determinism, modCodeIpsPath overlays, and unchanged CLI/MCP contracts.

## Task 6: Add diagnostics, limits, and fixture regression coverage

**Files:**
- Modify src/ArcProbe.Vfs/Archives/CiaFormatException.cs
- Modify src/ArcProbe.Application/Archives/ArchiveDiagnosticMapper.cs
- Modify src/ArcProbe.Application/UseCases/UseCaseDiagnostics.cs
- Create tests/ArcProbe.Vfs.Tests/Archives/CiaLimitTests.cs
- Create tests/ArcProbe.Application.Tests/UseCases/CiaDiagnosticMappingTests.cs

**Interfaces:**
- Every CIA exception maps to a Diagnostic with a stable L5-CIA-* code.
- Limits are named constants in the CIA, NCCH, and RomFS readers and are testable.
- Diagnostics expose the failing virtual location and an actionable remediation hint.

- [ ] Step 1: Write failing tests

Cover content-count limit, ExeFS entry-count limit, RomFS metadata limit, path-length limit, integer overflow, cancellation, encrypted NCCH, unsupported NCCH, and multiple code.bin candidates. Assert severity Error and CLI status FAILED.

- [ ] Step 2: Implement typed mapping and limits

Convert parser exceptions into the existing diagnostic model without leaking raw host paths or payload bytes. Enforce limits before allocating metadata collections. Return cancellation unchanged.

- [ ] Step 3: Run focused diagnostic tests

    dotnet test tests/ArcProbe.Vfs.Tests/ArcProbe.Vfs.Tests.csproj tests/ArcProbe.Application.Tests/ArcProbe.Application.Tests.csproj --configuration Release --no-restore --filter "CiaLimitTests|CiaDiagnosticMappingTests"

Expected result is that all limit and mapping cases pass.

- [ ] Step 4: Commit

    git add src/ArcProbe.Vfs/Archives/CiaFormatException.cs src/ArcProbe.Application tests/ArcProbe.Vfs.Tests/Archives/CiaLimitTests.cs tests/ArcProbe.Application.Tests/UseCases/CiaDiagnosticMappingTests.cs
    git commit -m "test: harden CIA diagnostics and limits"

- [ ] Step 5: Review

The review delegate checks that limits are enforced before allocation, diagnostics do not include copyrighted bytes, and cancellation is not converted into a misleading format error.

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

- dotnet run --project src/ArcProbe.Cli -- lint --target <decrypted.cia> --scope cfg
- dotnet run --project src/ArcProbe.Cli -- static inspect --target <decrypted.cia> --addr <address>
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

Use the user-supplied local path through -CiaPath. Never hard-code the path. Confirm that input length, LastWriteTimeUtc, and SHA-256 are unchanged. Remove generated outputs after the run.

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
