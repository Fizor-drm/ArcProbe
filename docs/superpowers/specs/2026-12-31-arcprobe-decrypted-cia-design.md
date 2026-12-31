# ArcProbe 復号済み CIA 直接解析設計

## Status

設計承認済み。実装方式は案1の CIA 入力アダプター方式を採用する。

実装担当は gemini-helium、Effort High とする。コードレビュー担当は gpt-6.3-astra-fast、Effort Max とする。各実装タスクは実装担当へ委任し、タスク単位でレビューを実施する。

## Context

ArcProbe は現在、合成 ARC0、実 Level-5 ARC0、XPCK/XFSP、CFG を読み取り専用で解析できる。入力経路は展開済みの yw2_a.fa、code.bin、.cfg.bin などを想定している。

ユーザーがこのセッションで指定した復号済み CIA をローカル専用入力として扱う。具体的な絶対パスは文書、コード、fixture に固定しない。

この CIA と内部コンテンツは著作物を含む可能性がある。ファイル、鍵、ゲーム内文字列、ペイロード断片はリポジトリへ追加しない。ローカル検証ログにはサイズ、件数、オフセット、マジック、ハッシュ、実行時間だけを記録する。

## Scope

### In scope

- CIA コンテナを保持したままの読み取り専用解析
- CIA ヘッダー、証明書領域、チケット領域、TMD 領域、メタ領域、コンテンツ索引、コンテンツ範囲の検証
- 内部 NCCH コンテンツの検出と境界検証
- NCCH の復号済み ExeFS / RomFS の読み取り
- ExeFS .code の BLZ 展開と code.bin alias
- RomFS IVFC Level 3 metadata の検証
- ExeFS の code.bin と RomFS の yw2_a.fa、.cfg.bin、.xa、.pck、.xc の仮想パス公開
- RomFS 内の ARC0、XPCK/XFSP nested container の bounded source 走査
- 既存の ARC0、XPCK/XFSP、CFG reader の再利用
- lint と static inspect の CIA 直接入力
- 合成 CIA/NCCH/ExeFS/RomFS fixture による CI 回帰テスト
- 指定された復号済み CIA を使うローカル opt-in 検証

### Out of scope

- CIA、NCCH、ExeFS、RomFS の書き換え、再パック、暗号化
- AES 鍵の探索、鍵管理、暗号解除処理
- CIA 署名の暗号学的検証
- 実 CIA やゲーム由来の文字列、証明書、TMD、チケット、ペイロードを fixture に含めること
- 未復号 NCCH の自動復号
- IMGC00、ANMC、XPCK 内部の未移行 codec の実装
- 既存 MCP の transport や tool 名の変更

## Goals

1. lint --target <decrypted.cia> で CIA 内 RomFS の CFG を検査できる。
2. static inspect --target <decrypted.cia> で ExeFS の code.bin を解決できる。
3. CIA の破損、範囲外、重複、暗号化、未対応形式を安定した診断として返す。
4. 既存の ARC0、XPCK/XFSP、CFG、CLI、MCP、WPF の回帰ゲートを維持する。
5. 大容量 CIA と NCCH を単一の巨大 byte[] に読み込まない。
6. 実データを CI とリポジトリから分離する。

## Architecture

### Component boundaries

- ArcProbe.Vfs
  - CiaVfsReader
  - CiaContentCatalog
  - NcchVfsReader
  - ExeFsDirectory
  - RomFsDirectory
  - CIA/NCCH bounded stream
- ArcProbe.Application
  - supported-container detection
  - target resolution
  - CIA virtual path selection
  - code image resolution
  - lint scope integration
- ArcProbe.Cli
  - lint --target accepts .cia and lint --scope accepts auto, cfg, or all
  - static inspect adds an optional --target .cia input while preserving profile fallback
  - existing JSON and exit-code contracts remain unchanged
- ArcProbe.Inspectors
  - existing CFG codec and validators consume streams exposed by the CIA VFS

IReadOnlyVfs と IArchiveDirectory の既存境界を維持する。CIA は IArchiveDirectory を実装し、VirtualPaths に NCCH の ExeFS/RomFS paths を公開する。既存の ArchiveFileVfs は ArchiveDirectoryFactory.OpenAsync を通じて CIA、ARC0、XPCK/XFSP を同じ入力契約で扱う。

### CIA container contract

CiaVfsReader.OpenAsync(string ciaPath, CancellationToken) は次を行う。

1. 固定部と 0x2020 バイトの CIA header をストリームから読み込む。
2. CIA header の little-endian fields、HeaderSize == 0x2020、Type == 0、ContentSize > 0 を検証する。
3. certificate、ticket、TMD、meta の各領域を 64-byte 境界へ AlignUp して checked long で計算する。
4. CIA header +0x20 の 0x2000-byte ContentIndex bitmap を MSB-first で解釈する。TMD に存在する全 chunk ではなく、bitmap で有効な content index だけが CIA payload に存在する。
5. TMD は signature type に応じた可変署名長を読み、TMD header と ContentChunkRecord を big-endian で解釈する。RSA-2048 type 0x00010004 は 0x140 bytes、RSA-4096 type 0x00010003 は 0x240 bytes、ECDSA type 0x00010005 は 0x80 bytes の signature length とする。ContentCount、ContentId、ContentIndex、ContentType、ContentSize を検証する。TMD の最低サイズは signature length + 0x9C4 + ContentCount * 0x30 とし、chunk 配列の後ろに任意の 0x700-byte certificate chain がある TMD も受け入れる。
6. 各 content の範囲が CIA の終端内にあり、隣接 content の開始位置が 64-byte 境界に揃うことを検証する。
7. TMD の ContentType bit 0 を CIA 層の暗号化状態として記録する。ContentIndex、ContentId、TmdContentType、TmdContentSize、Offset、Length だけを CiaContentRecord に保持し、NCCH の種類と NCCH 層暗号化状態は Task 2 の NcchVfsReader に委ねる。
8. NCCH と ExeFS/RomFS の詳細メタデータは content ごとに遅延解析する。付属 Manual/DLP CFA の不正が本体 CXI の catalog 構築を巻き添えにしない。
9. content id は ToString("x8", CultureInfo.InvariantCulture) の 8 桁小文字16進で仮想パスへ入れる。

署名は暗号学的に検証しない。署名領域が存在すること、TMD と索引の範囲、コンテンツ ID、ContentIndex、ContentSize の整合性を検証する。署名不一致を成功条件にしない。

CIA に固定 ASCII magic はないため、plausibility detector は少なくとも 0x2020 bytes を読み、HeaderSize == 0x2020、Type == 0、ContentSize > 0、64-byte AlignUp 後の最終オフセットが file length 以下であることを確認する。拡張子 .cia でこの条件を満たさない場合は CFG reader へフォールバックしない。

### NCCH contract

NcchVfsReader は CIA 内の一つの NCCH 範囲を bounded random-access source として読み込む。

- NCCH magic の位置、header fields、extended header の範囲を検証する。
- NCCH の media unit は 0x200L << Flags[6] とし、Flags[6] の許容範囲を検証してから checked shift を行う。Extended Header Size は byte 単位として扱う。
- ExeFS、RomFS、Plain、Logo の offset/size は media unit から byte offset へ変換し、NCCH content end 内、相互非重複であることを検証する。
- NCCH magic がない場合、TMD ContentType bit 0 が立っていれば L5-CIA-NCCH-ENCRYPTED-001、立っていなければ L5-CIA-NCCH-UNSUPPORTED-001 を返す。
- NCCH magic があっても Flags[7] の NoCrypto bit 2 が 0 なら L5-CIA-NCCH-ENCRYPTED-001 を返す。
- TMD bit と NoCrypto が矛盾する場合、NCCH header evidence を優先して復号済み content を読めるようにし、L5-CIA-CONTENT-002 の warning を記録する。両方の evidence が暗号化を示す場合だけ error にする。
- NoCrypto が立っていても ExeFS table や RomFS IVFC magic が壊れている場合は暗号化の自動推定をせず、L5-CIA-NCCH-BOUNDARY-001 または L5-CIA-ROMFS-001 を返す。
- コンテンツ範囲外、オーバーフロー、重複する section は L5-CIA-NCCH-BOUNDARY-001 を返す。
- 暗号化解除、AES-CTR、TitleKey AES-CBC は実装しない。

### ExeFS and code image

ExeFS の物理 entry name は .code である。展開ツールが code.bin と呼ぶ慣習を VFS の alias として扱う。

- content/<content-id>/exefs/.code は raw ExeFS entry として公開する。
- content/<content-id>/exefs/code.bin は .code への正規 alias として公開する。
- ExHeader の System Control Info の CompressExefsCode flag（SCI +0x0D bit 0）を読み取る。
- flag が off の場合、code.bin alias は .code の bounded stream をそのまま返す。
- flag が on の場合、code.bin alias は BLZ backward LZ77 をオンデマンド展開し、展開後サイズ上限を検証してから返す。raw .code は保持する。
- BLZ footer、逆方向参照、展開後サイズ、整数 overflow、出力上限を検証する。
- ExeFS の名前検証は exact "." と ".." だけを拒否し、先頭ドットを含む .code は受理する。NUL、slash、backslash、重複名は拒否する。
- 唯一の復号済み executable CXI から展開可能な code.bin が一つだけ見つかる場合、root alias code.bin を公開する。候補が複数ある場合は L5-CIA-CODE-AMBIGUOUS-001 を返す。
- StaticCodeImageResolver と modCodeIpsPath overlay は常に展開後の code.bin alias に適用する。

### RomFS IVFC and paths

RomFS は NCCH RomFS region の先頭から次の順で検証する。

- IVFC magic、version、master hash size、level descriptors を検証する。
- Level 3 physical offset は AlignUp(0x60 + MasterHashSize, 1L << Level3BlockSizeLog2) として計算する。IVFC header の Level 3 logical offset を物理 seek position として使わない。
- Level 3 metadata table は Level3PhysicalOffset + TableOffset、file data は Level3PhysicalOffset + FileDataOffset + FileEntry.DataOffset を基準にする。
- directory/file name は UTF-16LE、NameLength は byte length、4-byte padding、NUL 終端なしとして検証する。奇数 length、不正な surrogate、embedded NUL、slash、backslash は L5-CIA-ROMFS-001 を返す。
- parent/child/sibling link は各 metadata table 先頭基準、0xffffffff 終端として扱う。cycle、範囲外 link、重複 normalized path は拒否する。

CIA VFS の正規化仮想パスは次の形式にする。

- content/<content-id>/exefs/.code
- content/<content-id>/exefs/code.bin
- content/<content-id>/romfs/<relative-path>

### Input routing and nested containers

ArchiveDirectoryFactory に CIA の plausibility detector を追加する。CIA、ARC0、XPCK/XFSP は共通の bounded random-access source から開けるようにする。

- OpenAsync(string path, CancellationToken) は file-backed source を作り、既存の path API を維持する。
- OpenAsync(IArchiveByteSource source, string location, CancellationToken) と VerifyXpckContainerAsync(IArchiveByteSource source, string location, CancellationToken) を追加し、CIA RomFS の nested .fa、.xa、.pck、.xc を一時ファイルや全量 byte[] なしで開く。
- Level5Arc0Directory と Level5XpckDirectory は source overload を持ち、index table だけを上限付き byte[] にし、payload は source slice を返す。
- BoundedRandomAccessStream は SafeFileHandle + RandomAccess.ReadAsync に限定し、独立した _position を持つ。親 source の base offset と length を加算した O(1) nested slice を作れる。
- LintWorkspaceUseCase.ResolveTargetAsync は ARC0/XPCK/XFSP の magic 分岐だけに依存しない。CIA の不正 header は CFG file として誤認せず L5-CIA-HEADER-001 を返す。

### Lint and static inspection

- scope=cfg
  - CIA VFS の direct RomFS paths を選択する。
  - .fa、.xa、.pck、.xc の nested container を NestedContainerWalker で再帰的に開き、内部の .cfg.bin まで検査する。
  - nested location は outer path と inner path を別フィールドで保持し、diagnostic location に outer!inner 形式で表示する。VFS の normalized path に colon や .. を入れない。
  - CFG reader へ bounded stream を渡す。
- scope=all
  - CIA、RomFS、内部 ARC0、XPCK/XFSP を順に検証する。
  - 親コンテナの header、index、全 member range を検証した後、未移行の IMGC/ANMC だけに既存の INFO skip 規則を適用する。
- static inspect
  - --target がある場合は target CIA の VFS を使う。--target がない場合は profile の vanillaFaPath を使う。
  - CIA VFS の root code.bin alias を優先する。
  - alias がない場合は content/<content-id>/exefs/code.bin の明示パスを使える。
  - --profile は省略時も workspace.profile.json を既定値とし、Rizin executable、address base、modCodeIpsPath を供給する。--target 単独で profile を不要にはしない。
  - modCodeIpsPath overlay は展開後の code.bin alias に適用する。

### Diagnostics

追加する診断コードは次の通り。

| Code | 用途 |
| --- | --- |
| L5-CIA-HEADER-001 | CIA ヘッダー不足、サイズ、バージョン、plausibility 不整合 |
| L5-CIA-BOUNDARY-001 | CIA 領域やコンテンツ範囲の外側参照 |
| L5-CIA-CONTENT-001 | TMD、索引、コンテンツ ID/サイズ/endianness の不整合 |
| L5-CIA-CONTENT-002 | TMD encryption bit と NCCH NoCrypto の矛盾を示す warning |
| L5-CIA-NCCH-BOUNDARY-001 | NCCH section、media unit、offset、overlap の不整合 |
| L5-CIA-NCCH-ENCRYPTED-001 | TMD または NCCH evidence が暗号化を示す |
| L5-CIA-NCCH-UNSUPPORTED-001 | NCCH magic がなく TMD も暗号化を示さない形式 |
| L5-CIA-NCCH-BLZ-001 | BLZ footer、逆方向参照、展開後サイズの不整合 |
| L5-CIA-CODE-AMBIGUOUS-001 | code.bin 候補が複数で選択不能 |
| L5-CIA-ROMFS-001 | RomFS IVFC、Level 3 tree、UTF-16LE name、range が不正 |

既存の CLI exit code は維持する。入力破損は 1、実行環境不足は 2、成功は 0 とする。warning は既存の DiagnosticSeverity.Warning として保持する。

### Resource and safety limits

- CIA 全体、NCCH 全体、RomFS 全体を byte[] にしない。
- CIA header、TMD index、NCCH header、ExeFS table、RomFS IVFC metadata、ARC0/XPCK index table だけを上限付きで保持する。
- 最大 content count、最大 ExeFS entry count、最大 RomFS metadata bytes、最大 virtual path length、最大 BLZ output bytes を定数化する。
- すべての offset/size 計算は long と checked arithmetic を使う。
- CancellationToken をファイル読み込み、NCCH 検査、BLZ 展開、RomFS tree walk、nested container walk に渡す。
- FileShare.ReadWrite を使い、読み取り後にファイルをロックし続けない。
- SafeFileHandle + RandomAccess.ReadAsync を使い、共有 FileStream.Position の競合を作らない。
- temporary extraction を行わず、bounded source と nested slice で下流 reader に渡す。

## Data flow

    decrypted.cia
      -> CiaVfsReader
      -> CiaContentCatalog
      -> NcchVfsReader
          -> ExeFS directory
              -> code.bin alias -> StaticCodeImageResolver -> Rizin
          -> RomFS directory
              -> yw2_a.fa -> Arc0VfsReader
              -> .cfg.bin -> Level5CfgBinaryCodec
              -> .xa/.pck/.xc -> XPCK/XFSP reader

## Verification strategy

### Non-copyrighted fixtures

CI では次の生成 fixture を使う。

- 最小 CIA header
- 2 つの content record
- 1 つの復号済み NCCH
- ExeFS に .code と小さな auxiliary entry。CompressExefsCode の off/on と BLZ fixture を含む
- IVFC RomFS に data/yw2_a.fa、data/test.cfg.bin、data/test.xa、data/test.pck
- TMD の BE fields、可変署名長、optional certificate suffix、MSB-first content index、正常・不一致 variants
- NCCH Flags[6] media unit、NoCrypto、TMD encryption mismatch、section overlap、IVFC Level 3 offset、UTF-16LE path traversal、truncated CIA variants

fixture builder は決定的な bytes を生成し、ゲーム由来の名称、文字列、証明書、チケット、TMD は使用しない。

### Local verification

指定された復号済み CIA を CI 外で opt-in 検証する。検証は次だけを記録する。

- LastWriteTimeUtc
- length
- SHA-256
- CIA content count
- NCCH count
- ExeFS/RomFS entry count
- nested ARC0/XPCK container count
- code.bin 解決結果
- yw2_a.fa、CFG、XPCK の検査件数
- peak working set
- elapsed time

実 CIA はコピー、改変、再パックせず、検証後もリポジトリに残さない。

## Acceptance gate

- 復号済み CIA を lint --scope cfg へ渡し、RomFS 直下と nested yw2_a.fa 内の CFG を検査できる。
- static inspect が CIA 内 ExeFS の .code を展開後 code.bin として解決できる。
- 内部 yw2_a.fa を nested bounded source から ARC0 reader で開ける。
- CIA、TMD、NCCH、BLZ、ExeFS、IVFC RomFS、nested ARC0/XPCK の破損 fixture が対応する診断コードで失敗する。
- 暗号化 NCCH は鍵を要求せず、明確な未対応診断を返す。
- 既存の全回帰テストが成功する。
- Release build が警告 0、エラー 0 で完了する。
- 実 CIA、鍵、文字列、ペイロードが git status、git diff、fixture、ログに現れない。

## Risks and mitigations

- CIA ヘッダーの variation は plausibility detector と typed diagnostics で閉じ込める。
- 複数 NCCH の code.bin 衝突は alias を生成せず、明示的な ambiguity error にする。
- RomFS metadata の巨大化は metadata limit と streaming walk で抑える。
- 復号済みと誤認した暗号化 NCCH は flag と header evidence の両方で拒否する。
- 既存 ARC0/XPCK routing の回帰は factory と application の両方に合成 CIA tests を置く。

## Decision

案1の CIA 入力アダプター方式で進める。CIA reader は暗号解除を担当せず、復号済み NCCH の読み取り専用境界を ArcProbe の既存 VFS と解析器へ接続する。
