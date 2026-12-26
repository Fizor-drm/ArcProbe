# 3DS / Level-5 統合解析スイート 仕様書（v1.0）

- **仮称プロダクト名**: **ArcProbe**（設計上のコードネーム。`BezelScope` / `Ayatori` / `CtrWeave` 等へ設定・名前空間置換可能）
- **対象プラットフォーム**: Windows 10 / 11 (x64)
- **推奨実装スタック**: C# (.NET 8+) 共通コアライブラリ ＋ CLI ＋ MCP Server（stdio / SSE）＋（任意）WPF GUI タブ統合
- **対象タイトルプロファイル例**: 3DS 版 Level-5 タイトル（初期プロファイル：`0004000000155100` / 更新データ `0004000E00155100`）

---

## 1. 目的と背景

### 1.1 解決する課題
従来の 3DS / Level-5 MOD 開発・リバースエンジニアリングでは、以下のツールと情報が分断されており、手作業での突き合わせや推測による手戻りが発生しやすい。

1. **バイナリ破壊リスクの事前検知不足**: `.cfg.bin`（`t2b` / `rdbn`）末尾の 16 バイト境界パディングずれや型ビット不整合など、1 箇所のフォーマット違反がゲーム全体のデータ読込破壊を引き起こす。
2. **アセット・スクリプト・機械語間の横断追跡（xref）の欠如**: キャラクター／妖怪 ID、`battle_command` ID、`.xq` スクリプト関数（`sub*****`）、UI レイアウト（`.xa` / `.xi`）、エフェクト／モデル（`.xc`）、および `code.bin`（＋`code.ips`）内のネイティブ定数テーブルを横断して整合性を検証する手段がない。
3. **静的解析と実機（エミュレータ）動的実測の往復コスト**: Ghidra・Rizin での静的解析結果と、Azahar `gdbstub`（`arm-none-eabi-gdb`）での戦闘中・メニュー表示中の実レジスタ／ヒープ値の照合が手作業になりやすく、推測実装を招く。

### 1.2 ゴール
既存コミュニティツール・汎用リバースエンジニアリングツールの**長所だけを統合（いいとこ取り）**し、以下を単一の基盤で提供する。

- パック前の**完全機械的なバイナリ構造バリデーション（Lint）**
- アーカイブ・設定値・スクリプト・UI・ネイティブコードを束ねる**横断リファレンス（Cross-Reference）検索**
- Rizin / Ghidra / XtractQuery / GDB を裏側で安全に自動制御する**静的・動的ハイブリッド解析ブリッジ**
- CLI・AI エージェント（MCP）・GUI から同一ロジックを呼び出せる**単一アプリケーション層**

### 1.3 スコープ外（Out of Scope / 厳守事項）
- **暗号化・DRM 回避機能の非搭載**: 暗号化された ROM / CIA の復号処理は一切実装しない（ユーザーが合法的に展開済みの復号ファイルのみを入力とする）。
- **セーブデータ改ざん・オンライン改変の除外**: セーブデータ編集機能および通信対戦・オンライン機能に関わる解析・改変は対象外とする。
- **著作物の非同梱**: ツール本体・リポジトリ・テストコードには実ゲームのバイナリ、テキスト、テクスチャ等の著作物を一切含めない。

---

## 2. アーキテクチャ不変条件（Design Invariants）

1. **単一アプリケーション層（Unified Application Layer）**
   - CLI・MCP サーバー・WPF GUI はすべて同一の `Application` レイヤのユースケースを呼び出す。インターフェースごとに独自の検証ロジックやパーサを持たせない。
2. **完全非破壊・仮想オーバーレイ原則（Read-Only Inputs & Virtual Overlay）**
   - バニラ資産および既存の MOD 出力ファイルを解析ツール側で直接書き換えない。
   - `code.ips` の適用や差分アーカイブの解決は、すべてメモリ上の仮想ストリーム（Virtual Memory / VFS Overlay）上で合成して評価する。
3. **ライセンス隔離原則（Clean-Room & Process Isolation）**
   - コアライブラリはクリーンな単一ライセンス（MIT / Apache-2.0 / 独自等）を維持する。
   - **GPL-3.0 系ツール**のソースコード流用および DLL リンク（静的・動的とも）を厳禁とする。フォーマット解析は公開仕様・実測に基づくクリーンルーム自前実装とし、既存ツール連携は標準入出力／一時ファイル／JSON を介した**外部プロセス実行アダプタ**として疎結合に分離する。
4. **合成テストフィクスチャ駆動（Synthetic Test Fixtures）**
   - 単体テスト・結合テストはすべてコード生成した最小限の模擬バイナリ（合成 `ARC0`、合成 `T2B`、模擬 16 バイト境界違反ファイル、モック GDB RSP サーバー等）で自動実行可能にする。

---

## 3. 「いいとこ取り」参照ツール・資産マトリクス

本ツールが設計・機能面で「いいとこ取り」する対象ツール、ライセンス、統合方式、および吸収する機能の対応表を以下に示す。

### 3.1 統合方式の定義
- **`Native 実装`**: 仕様・構造のみを参考に、C# コアライブラリへクリーンルーム実装して高速・型安全に組み込む。
- **`CLI アダプタ`**: 既存の導入済み実行ファイルを外部プロセスとして呼び出し、出力を構造化データ（JSON / AST）へ変換して取り込む。
- **`辞書 / スキーマ`**: コミュニティで整理された ID 定義・タグ定義・メモリマップ定義を外部設定ファイル（JSON / YAML / CSV）として読み込む仕組みを提供する。

### 3.2 Level-5 固有フォーマット・アセット解析系

| 参照ツール / 資料 | 対象領域 | ライセンス | 統合方式 | 吸収する「いいとこ（抽出機能）」 | 格納先モジュール |
| --- | --- | --- | --- | --- | --- |
| **YKW-Modding/yo-docs** | RomFS / ID / XQ 仕様 | 文書 / OSS | `辞書 / スキーマ` | `BtlCommand`・アイテム・マップ・フラグ・パラメータ ID 体系および RomFS パス規約の外部スキーマ定義化 | `SchemaRegistry` |
| **light8227/ykw-stuff** | ID 表 / タグ定義 | 文書 / OSS | `辞書 / スキーマ` | 未統合 ID 表（キャラ・技・ガシャ等）および `MyTags` 構造定義のインポート互換性 | `SchemaRegistry` |
| **onepiecefreak3/CfgBinEditor** | `.cfg.bin` (`t2b` / `rdbn`) | GPL-3.0 | `Native 実装` | エントリツリーの型ビット解釈（Int / Float / String オフセット）、タグ構造マッピング、未知領域の可視化 | `Inspector.CfgBin` |
| **Tiniifan/Nyanko** | `.cfg.bin` テキスト / CRC32 | GPL-3.0 | `Native 実装` | CRC32 ハッシュから元のキー文字列を特定する逆引き辞書＆パターン指定ブルートフォース解決器、話者/文字列メタデータ保持 | `Inspector.Crc32Solver` |
| **Tiniifan/Pingouin** ＆ **Kuriimu2** | `.fa` (`ARC0`) / `.xpck` / `.xi` | GPL-3.0 | `Native 実装` | ネストされたアーカイブ（`.fa` → `.xpck` → 内部ファイル）の再帰仮想マウント（展開レスでのストリーミング検査）と IMGC デコード | `Vfs.Level5Archive` |
| **IcySon55/Kuriimu (v1)** | レガシー `t2b` テキスト | GPL-3.0 | `Native 実装` | Kuriimu2 未対応パターンの `t2b` 文字列オフセット構造・エッジケースのフォールバック解釈 | `Inspector.CfgBin` |
| **onepiecefreak3/XtractQuery** | `.xq` (`XQ32`/`XSEQ`) / `.xs` | GPL-3.0 | `CLI アダプタ` | スクリプトの逆コンパイル実行、`methodMapping.json` による `sub*****` 命名解決、引数・呼び出しグラフ抽出 | `Adapters.XtractQuery` |
| **onepiecefreak3/Level5RessourceEditor** | `.xa` (`ANMC`) 2D UI | GPL-3.0 | `Native 実装` | メニュー画面等の 2D スプライト・セル分割・UV 座標・参照テクスチャインデックスの読み取り（アイコン出し分け調査用） | `Inspector.AnmcUi` |
| **Tiniifan/Level5ResourceEditor** (`StudioElevenLib`) | `.xc` 内 `RES.bin` / `XRES` | OSS | `Native 実装` | 3D モデル・エフェクトアーカイブ内の CRC32 リソース名テーブル（メッシュ・マテリアル・テクスチャ・アニメ）の欠落・参照整合性検査 | `Inspector.ResTable` |
| **Tiniifan/Albatross** | 妖怪ウォッチ統合 UX | OSS | `Native 実装` | ファイル単位ではなく「妖怪・技・モデル・アイコン」という**ドメイン単位**で関連データを一括串刺し表示するビュー設計 | `XrefEngine.DomainView` |
| **Tiniifan/YKWrandomizer** ＆ **yw-damage-calculator** | ステータス / ダメージ計算 | MIT 等 | `Native 実装` | Lv99 ステータス補間・技威力・妖気ゲージ消費量などのドメイン制約チェックと期待ダメージ試算ロジック | `Inspector.BalanceCheck` |
| **Tiniifan/studio_eleven** ＆ **Metanoia** | 3D モデル / ボーン制限 | OSS | `Native 実装` | フル 3D 編集は外部に任せ、ボーン数上限（24 ボーン制限等）・バウンディングボックス・スケール値のヘッダ軽量検査のみを吸収 | `Inspector.ModelHeader` |
| **onepiecefreak3/XFontEditor** | `.xf` フォント | GPL-3.0 | `Native 実装` | 追加テキストに含まれる文字コードが `.xf` グリフテーブルに存在するか（文字化け・空白化しないか）の事前チェック | `Inspector.GlyphCheck` |
| **Telmo26/ievr_cfg_bin_editor** | `T2B` / `RDBN` 型設計 | OSS | `Native 実装` | C# 以外の言語や外部ツールとも共通化しやすい、クリーンな AST（抽象構文木）ベースの `T2B`/`RDBN` 中間表現 | `Inspector.CfgBin` |

### 3.3 エフェクト・サウンド・ムービー周辺系

| 参照ツール / 資料 | 対象領域 | ライセンス | 統合方式 | 吸収する「いいとこ（抽出機能）」 | 格納先モジュール |
| --- | --- | --- | --- | --- | --- |
| **Switch-Toolbox** ＆ **gdkchan/SPICA** | `PTCL` / `BCH` / `H3D` | MIT / Unlicense | `Native 実装` | パーティクル（`PTCL`）・`BCH` ヘッダのエミッタ名／テクスチャ参照リスト抽出（エフェクト不発時のアセット側切り分け） | `Inspector.EffectHeader` |
| **Citric-Composer** ＆ **LoopingAudioConverter** | `.bcsar` / `.bcstm` | GPL-3.0 / MIT | `Native 実装` | 音声編集自体は行わず、`.bcsar` 内のシーケンス／ストリーム ID 存在確認（技 SE・ボイス ID のリンク切れ検知）のみを実装 | `Inspector.AudioIdCheck` |
| **AdibSurani/Mobius** | `.moflex` 映像 | GPL-3.0 | `CLI アダプタ` | 必要時のみ外部トランスコーダ／FFmpeg 連携でムービーファイルのストリーム破損有無を検査 | `Adapters.MediaCheck` |

### 3.4 3DS バイナリ・メモリ動的解析・パッチ開発系

| 参照ツール / 資料 | 対象領域 | ライセンス | 統合方式 | 吸収する「いいとこ（抽出機能）」 | 格納先モジュール |
| --- | --- | --- | --- | --- | --- |
| **ghidra-ctr-loader** | 3DS メモリマップ / IPC | GPL-3.0 / Apache | `Native 実装` + `CLI アダプタ` | `exheader.bin` から `.text` / `.rodata` / `.data` / `.bss` の仮想アドレス（`0x00100000〜`）を算出し、Rizin と Ghidra 双方で同一アドレス空間を共有させる構成 | `StaticBridge.CtrMemoryMap` |
| **Rizin (`0.9.1`)** ＆ **Cutter (`rz-ghidra`)** | ARM11 逆アセンブル / CFG | LGPL-3.0 / GPL-3.0 | `CLI アダプタ` | `rizin.exe` の JSON コマンド出力を用いたミリ秒単位の高速逆アセンブル、xref 検索、定数テーブル走査 | `Adapters.Rizin` |
| **Ghidra (`12.2`)** ＆ **LaurieWired/GhidraMCP** | 逆コンパイル / 型解析 | Apache-2.0 | `CLI アダプタ` | Headless / PyGhidra 経由での関数単位 C 疑似コード生成、構造体・関数シグネチャ適用、結果のローカル永続キャッシュと MCP 公開 | `Adapters.Ghidra` |
| **arm-none-eabi-gdb** ＆ **azahar-mcp** | 動的デバッグ / 実値採取 | GPL-3.0 / 自作 | `CLI アダプタ` | GDB Machine Interface (`--interpreter=mi3`) を制御する**非侵襲ワンショット採取**（ヒット時にレジスタ・スタック・指定メモリを JSON 化し即時 `detach`） | `DynamicProbe.GdbSession` |
| **David-Darras/ctr-heap-mapper** | 3DS `ExpHeap` 解析 | OSS | `Native 実装` | GDB や RAM ダンプから取得したポインタが属する `ExpHeap` メモリブロック（`DU` 使用中 / `RF` 空き、ブロックサイズ、先頭アドレス）を逆算し、構造体先頭オフセットを特定する機能 | `DynamicProbe.ExpHeapParser` |
| **David-Darras/ctrscope** | `code.bin` + `.cro` 統合 | OSS | `Native 実装` | `code.bin` 本体だけでなく `.cro`（動的モジュール）のエクスポート／インポート・vtable ポインタも含めた横断シンボル解決 | `StaticBridge.CroResolver` |
| **Kingcom/armips** ＆ **Magikoopa** ＆ **Flips** | コードフック / `code.ips` | MIT / OSS / GPL | `Native 実装` | `code.ips` レコードの展開・複数パッチ間のアドレス衝突検知・分岐命令（`B` / `BL`）のジャンプ先レンジ検証・フック領域の空き容量チェック | `ScriptPatchVerifier.IpsLint` |
| **CTRPluginFramework** / **ctr-plugin-toolkit** | ランタイム監視 | OSS | `辞書 / スキーマ` | GDB ブレークポイントだけでなく、継続監視したいアドレス群をウォッチリスト（JSON / チート形式互換）としてエクスポートする補助出力 | `DynamicProbe.WatchExporter` |
| **AlgebraManiacABC/3DS-Decomp-Pipeline** | シンボル CSV 連携 | OSS | `辞書 / スキーマ` | Ghidra 形式の `symbols.csv` を共通フォーマットとして採用し、Rizin・Ghidra・GDB トレースログのすべてで同じ関数名（例：`sub15470_Handler`）を表示 | `StaticBridge.SymbolStore` |
| **dnasdw/3dstool** ＆ **Project_CTR** | ExeFS / `code.bin` 圧縮 | MIT | `CLI アダプタ` | 圧縮済み `.code` の展開状態判定や `exheader.bin` メタ情報検証 | `StaticBridge.CtrHeader` |

### 3.5 バイナリ構造可視化・検証ルール系

| 参照ツール / 資料 | 対象領域 | ライセンス | 統合方式 | 吸収する「いいとこ（抽出機能）」 | 格納先モジュール |
| --- | --- | --- | --- | --- | --- |
| **WerWolv/ImHex** | パターン言語構造検証 | GPL-2.0 | `Native 実装` | 宣言的な構造プロファイル（オフセット、型、期待マジックナンバー、**16 バイト境界アライメント制約**、パディングバイト値 `0xFF`/`0x00` 規約）によるバイナリ自動アサーション | `Inspector.AlignmentRule` |

---

## 4. システム全体構成とモジュール設計

### 4.1 レイヤ構成図

```text
+-----------------------------------------------------------------------------------+
|                              Presentation / Entrypoints                           |
|  [ CLI (arcprobe.exe) ]   [ MCP Server (arcprobe-mcp) ]   [ WPF UI Tab (任意) ]   |
+-----------------------------------------+-----------------------------------------+
                                          | (DTO / UseCase 呼び出しのみ)
+-----------------------------------------v-----------------------------------------+
|                                 Application Layer                                 |
|  - LintWorkspaceUseCase          (アーカイブ・cfg.bin・IPS・UI 整合性一括検証)    |
|  - QueryXrefUseCase              (ID / スクリプト / UI / コード横断検索)          |
|  - AnalyzeStaticFunctionUseCase  (IPS 合成メモリ上の逆アセンブル・逆コンパイル)   |
|  - CaptureDynamicProbeUseCase    (Azahar GDB ワンショット採取 & 期待値 Diff)      |
|  - TraceMenuIconSourceUseCase    (メニュー画面別 .xq + .xa + .xi 参照経路特定)    |
+--------------------+--------------------+--------------------+--------------------+
                     |                    |                    |
      +--------------v-----+    +---------v--------+    +------v-------------+
      | Core Domain Engines|    | Virtual FS & Map |    | External Adapters  |
      | - CfgBinInspector  |    | - Arc0VfsReader  |    | - RizinCliAdapter  |
      | - AlignmentLinter  |    | - XpckVfsReader  |    | - GhidraAdapter    |
      | - Crc32Solver      |    | - IpsMemoryMap   |    | - GdbMiAdapter     |
      | - AnmcUiInspector  |    | - CroSymbolMap   |    | - XqCliAdapter     |
      | - ImgcAtlasChecker |    | - SqliteXrefDb   |    +--------------------+
      | - ExpHeapAnalyzer  |    +------------------+    (プロセス境界で完全分離)
      +--------------------+
```

### 4.2 推奨ソリューション・ディレクトリ構成（C# 実装例）

```text
ArcProbe/
├── src/
│   ├── ArcProbe.Domain/             # エンティティ、値オブジェクト（Address3DS, Crc32Id, Diagnostic）、共通インターフェース
│   ├── ArcProbe.Vfs/                # Read-Only 仮想ファイルシステム（ARC0/.fa, XPCK, IPS オーバーレイメモリ空間）
│   ├── ArcProbe.Inspectors/         # Native 実装パーサ＆リンタ（CfgBin, T2B 16B境界, IMGC .xi, ANMC .xa, RES.bin, ExpHeap）
│   ├── ArcProbe.Xref/               # 横断インデックス構築・SQLite/JSON クエリエンジン
│   ├── ArcProbe.Adapters/           # 外部ツール実行ラッパー（Rizin, Ghidra Headless, GDB/MI, XtractQuery）
│   ├── ArcProbe.Application/        # ユースケース層、キャッシュ制御、Static-Dynamic Diff 判定器
│   ├── ArcProbe.Cli/                # コマンドラインエントリポイント（JSON / Markdown / Table 出力対応）
│   └── ArcProbe.McpServer/          # AI エージェント向け MCP サーバー実装（Application 層を公開）
├── schemas/                         # ゲーム別プロファイル・辞書（ID 表、CRC32 辞書、symbols.csv、methodMapping.json）
└── tests/
    ├── ArcProbe.Tests.Synthetic/    # 合成バイナリ生成器（Synthetic Builders）
    ├── ArcProbe.Inspectors.Tests/   # アライメント違反・型ビット破壊検知テスト
    └── ArcProbe.Dynamic.Tests/      # モック GDB RSP / MI ストリームを用いた採取・自動デタッチ保証テスト
```

---

## 5. コアサブシステム詳細仕様

### 5.1 Module 1: バイナリ構造インスペクタ＆リンタ（`ArcProbe.Inspectors`）

パック後やゲーム起動後に発覚していたデータ破損を、**ミリ秒単位の静的チェックで 100% 事前検知**するモジュール。

1. **`CfgBin`（`T2B` / `RDBN`）厳密バリデータ**
   - **末尾およびセクション 16 バイト境界検査**:
     - `T2B` のエントリ領域終端、文字列テーブル終端、フッタ（`01 74 32 62 FE ...` 等）の開始オフセットおよびファイル全体長／ブロック境界が Level-5 仕様の 16 バイトアライメント（`offset % 16 == 0`）を満たしているかを検証する。
     - パディング領域の埋め値（`0xFF` 等）の規約逸脱を警告する。
   - **型ビットマスク＆オフセット範囲検査**:
     - 2 ビット単位の型記述子（`00`: String, `01`: Int, `10`: Float 等）と実パラメータ数の一致確認。
     - String 型オフセットが文字列テーブル範囲内かつ UTF-8 / Shift-JIS の有効な先頭バイト（前の文字列の `\0` 直後）を指しているかを検証する。
   - **レコード順序・親子参照検査**:
     - 例：`battle_command` の親コマンド（`v[15]` 等のサblist 参照インデックス／ID）と子リスト行数の整合性・並び順ルールをプロファイル定義と照合する。
2. **`IMGC`（`.xi`）＆ アトラスセル検査**
   - `face_icon.xi` 等のアトラス画像に対し、指定セル座標 `(col, row)`（例：`(20, 20)`）が画像寸法およびタイルグリッド範囲内に収まっているか、該当セルが完全透明（空白）になっていないかを検査する。
   - 独立テクスチャ（例：`x381000.xi`）のフォーマット・圧縮種別・解像度規約をバニラ同種ファイルと比較検証する。
3. **`ANMC`（`.xa`）2D UI レイアウト・スプライト参照抽出**
   - メニュー系アーカイブ内の `.xa` をパースし、使用しているテクスチャ名（CRC32 解決込み）、UV 矩形、セルインデックス計算用のスロット番号を JSON 化する。
   - これにより「バッグ」「大辞典」「にっきせんたく」「バトルサークル」の各画面がどの `.xa` と `.xq` の組み合わせでアイコンを描画しているかを機械的に一覧化する。
4. **`RES.bin` / エフェクト・モデルヘッダ軽量検査**
   - `.xc` 内の `RES.bin` に登録された CRC32 リソース名と実体チャンクの過不足を検査する。

---

### 5.2 Module 2: アセット横断リファレンスエンジン（`ArcProbe.Xref`）

ゲーム内の全識別子のつながりを有向グラフとして SQLite（ファイルキャッシュ）にインデックス化する。

#### 管理する主要ノードとエッジ
- **`CharaBase` / `CharaParam`（妖怪定義）**
  - `-> FaceIconCell (col, row)` / `-> IndependentIcon (.xi)`
  - `-> ModelArchive (.xc)`
  - `-> NormalAttackCommandId` / `-> TechniqueCommandId` / `-> SoultimateCommandId` / `-> SkillId`
- **`BattleCommand`（技・行動コマンド定義）**
  - `-> ChildCommandIds[]`（ランダム分岐・6属性派生等の子コマンド群）
  - `-> EffectId /Archive`
  - `-> XqHandlerFunction`（スクリプト側の処理関数・`sub15470` 等への入力値）
- **`XqScript`（`.xq` スクリプト関数・外部命令呼び出し）**
  - `-> CallsExternalSub (subId, args[])`
  - `-> ReferencesConstantId (int / crc32)`
  - `-> ControlsUiLayout (.xa)`
- **`NativeCode`（`code.bin` + `code.ips` + `.cro`）**
  - `-> ImmediateConstant / LookupTable (address, values[])`（例：特定の旧コマンド ID 群だけがハードコードされた分岐テーブルや上限値チェックの検出）

#### 代表的な診断クエリ
- **Diff Xref（新旧比較モード）**:
  - 「正常動作する既存 ID（例：旧コマンド `1626` 系）」と「新規追加した ID（例：新コマンド `1761` 系）」の参照グラフを比較し、**旧 ID 側には存在するが新 ID 側で登録が漏れているテーブル（`.xq` 内の分岐、`code.bin` 側のルックアップテーブル、エフェクト定義等）** を差分で列挙する。

---

### 5.3 Module 3: 3DS 静的解析ブリッジ（`ArcProbe.StaticBridge`）

1. **IPS オーバーレイ対応 3DS 仮想メモリ空間（`IpsMemoryMap`）**
   - バニラ `code.bin` と `exheader.bin` を読み込み、`.text` / `.rodata` / `.data` の各セクションを 3DS 実機と同じ仮想アドレス（`0x00100000〜`）に配置する。
   - 指定された `code.ips`（例：v6）をメモリ上で重ね合わせ、「ファイルオフセット ⇔ 3DS 仮想アドレス」の双方向変換および「どこがパッチ済み領域か」の属性タグを保持する。
2. **Rizin 高速アダプタ（`RizinCliAdapter`）**
   - 導入済みの `rizin.exe` に対し、セグメントマップコマンド（`om`）を自動生成して渡し、以下を高速実行する：
     - 指定アドレス（例：`0x004EBA0C`）周辺の ARM/Thumb 逆アセンブル（`pdj`）
     - 特定即値・テーブル値（例：旧コマンド ID `1626` = `0x065A`）のバイナリ・命令横断検索（`/vj`、`axtj`）
3. **Ghidra オンデマンド逆コンパイル＆キャッシュ（`GhidraAdapter`）**
   - `analyzeHeadless.bat`（または PyGhidra）を用い、指定した関数アドレスの C 疑似コードとローカル変数型情報を取得する。
   - 1 回取得した逆コンパイル結果と `symbols.csv`（関数名・構造体定義）はバイナリ SHA-256 ごとにローカルキャッシュし、2 回目以降は 0.1 秒未満で返却する。

---

### 5.4 Module 4: 非侵襲 GDB 動的ハーベスタ＆ヒープ解析（`ArcProbe.DynamicProbe`）

推測によるデバッグを根絶し、**「1 回の戦闘・画面遷移で確実に真値を採取してゲームを止めない」**ための動的解析エンジン。

1. **非侵襲ワンショット採取プロトコル（`GdbMiAdapter`）**
   - `arm-none-eabi-gdb.exe --interpreter=mi3 -nx` をバックグラウンド起動し、Azahar の `gdbstub`（例：`localhost:24689` 等、設定値可変）へ接続する。
   - **採取スペック（Probe Spec）**:
     - `target_address`: ブレーク対象アドレス（例：`0x004EBA0C`）および ARM/Thumb モード指定
     - `condition`（任意）: ヒット条件式（例：`$r0 == 1761`、または無条件で全ヒット採取）
     - `max_hits`: 最大採取回数（デフォルト `1`〜`8` 回。多段ヒットやランダム技の試行にも対応）
     - `capture_plan`: 採取するレジスタ一覧（`r0-r12, sp, lr, pc, cpsr`）、メモリダンプ式（例：`*($r0)@64`、`*($sp)@32`）、およびオプションの「関数 return 時の `r0`（戻り値）採取（`lr` への一時ブレーク自動設定）」
   - **フェイルセーフ規約**:
     - `max_hits` 到達時、タイムアウト時、またはユーザーキャンセル時は `try/finally` で必ず全ブレークポイントを削除（`-break-delete`）し、`detach` してから GDB プロセスを終了する。エミュレータを停止状態のまま放置しない。
2. **3DS `ExpHeap` ブロック逆算器（`ExpHeapParser`）**
   - 採取時のレジスタ（`r0`, `r4` 等）がヒープ領域（`0x08000000〜` / リニアメモリ等）を指している場合、近傍の `ExpHeap` メモリブロックヘッダ（使用中シグネチャ `DU` / 空き `RF`、ブロックサイズ、アライメント）を探索し、「そのポインタはサイズ何バイトの構造体の先頭から `+0xNN` バイト目を指しているか」を自動算出する。
3. **Static-vs-Dynamic 自動照合（`ProbeDiffAnalyzer`）**
   - 採取した実行時コマンド ID・テーブル検索結果（戻り値 `r0` が `0 / NULL` か有効ポインタか等）と、Module 2（`XrefEngine`）の静的期待値を突き合わせ、不発原因（「そもそも旧 ID が飛んでいる」「新 ID は飛んでいるが `0x004EBA0C` の検索結果が未登録エラーで返っている」等）を 1 行の結論として出力する。

---

### 5.5 Module 5: スクリプト＆パッチ検証器（`ArcProbe.ScriptPatchVerifier`）

1. **`XtractQuery` ラウンドトリップ管理**
   - `.xq` の逆コンパイル結果に対する構文検索と、編集後の再コンパイル時におけるスタックスロット・文字列エンコーディング（Shift-JIS / UTF-8）事故の検証を行う。
   - 判明した外部関数（例：`sub15470` の役割やメニュー画面判定関数）をプロジェクト共通の `methodMapping.json` に一元蓄積する。
2. **`code.ips` パッチ安全性リンタ**
   - `code.ips` の全レコードを列挙し、サイズ・SHA-256 記録、セクション境界越え、命令アライメント違反（ARM 4バイト / Thumb 2バイト境界ずれ）、`BL` ジャンプ範囲超過を検査する。

---

## 6. インターフェース仕様（CLI ＆ MCP ツール）

### 6.1 CLI コマンド体系（`arcprobe`）

すべてのサブコマンドは `--format json|table|md`（デフォルト `table`、プログラム連携時は `json`）をサポートし、終了コード `0`（正常）/ `1`（検証エラー検出）/ `2`（実行環境・設定エラー）を返す。

```bash
# 1. パック前・配備前の総合バイナリ検査（16B境界、型ビット、アトラス座標、IPS整合性）
arcprobe lint --profile yw2_shinuchi.json --target "D:/.../yw2_a.fa" --ips "D:/.../code.ips" --format json

# 2. 特定IDの横断リファレンス検索＆新旧比較（例：旧1626 と 新1761 の参照差分を一発抽出）
arcprobe xref compare --id-base 1626 --id-target 1761 --domain battle_command

# 3. メニューUI・アイコン参照経路トレース（残課題2：どの画面がどの .xq / .xa / .xi を読むか特定）
arcprobe ui-trace --texture "face_icon.xi" --compare-independent "x381000.xi"

# 4. IPSオーバーレイ済み静的コード解析（Rizin高速xref ＋ Ghidra疑似コード取得）
arcprobe static inspect --addr 0x004EBA0C --with-decompile --search-imm 1626,1761

# 5. 実機/エミュレータGDBワンショット実測（残課題1：ヒット時の引数と戻り値を採って即detach）
arcprobe probe once --addr 0x004EBA0C --capture-return --max-hits 3 --timeout-sec 30 --format json
```

### 6.2 MCP サーバー公開ツール一覧（`arcprobe-mcp`）

既存の `azahar-mcp` やエディタ MCP と並べて登録できるよう、責務が明確で副作用のない（Read-Only）ツール名とする。

| MCP ツール名 | 概要 | 主な入力パラメータ |
| --- | --- | --- |
| `arcprobe_lint_archive` | `.fa` / `.cfg.bin` / `.xi` / `code.ips` の構造・16バイト境界・参照整合性を一括検証 | `targetPath`, `ipsPath?`, `scope?` |
| `arcprobe_xref_query` | 指定 ID（妖怪・コマンド・アイテム・CRC32）の全参照箇所を横断検索 | `queryId`, `domain`, `includeNativeTables?` |
| `arcprobe_xref_diff_ids` | 動作実績のある基準 ID と新規 ID の参照グラフ差分（未登録テーブル等）を抽出 | `baseId`, `targetId`, `domain` |
| `arcprobe_ui_icon_trace` | 指定テクスチャ／セル座標を参照している全 `.xa` レイアウトと `.xq` スクリプトを列挙 | `textureName`, `cellX?`, `cellY?` |
| `arcprobe_static_function` | `code.ips` 適用後の仮想アドレスで逆アセンブル・xref・Ghidra C 疑似コードを取得 | `virtualAddress`, `decompile?` |
| `arcprobe_gdb_oneshot_probe` | Azahar `gdbstub` へ接続し、指定アドレスの引数レジスタ・戻り値・ヒープ構造体情報を採取後、即時 `detach` | `virtualAddress`, `condition?`, `captureReturn?`, `maxHits?`, `timeoutSec?` |

---

## 7. 設定ファイル＆出力データスキーマ

### 7.1 ワークスペースプロファイル（`workspace.profile.json`）

環境固有のフルパスをコードから完全に分離する。

```json
{
  "profileName": "yw2-shinuchi-jp",
  "titleIds": ["0004000000155100", "0004000E00155100"],
  "paths": {
    "vanillaFaPath": "D:/Project/Vanilla/yw2_a.fa",
    "vanillaCodeBinPath": "D:/Project/Vanilla/code.bin",
    "vanillaExheaderPath": "D:/Project/Vanilla/exheader.bin",
    "modFaPath": "D:/Azahar/load/mods/0004000000155100/romfs/yw2_a.fa",
    "modCodeIpsPath": "D:/Azahar/load/mods/0004000000155100/exefs/code.ips",
    "cacheDir": "D:/Project/Development/ArcProbe/.cache",
    "schemaDir": "D:/Project/Development/ArcProbe/schemas/yw2"
  },
  "externalTools": {
    "rizinExe": "C:/Program Files/Rizin/bin/rizin.exe",
    "ghidraHeadlessBat": "D:/Tools/ghidra_12.2_PUBLIC/support/analyzeHeadless.bat",
    "armGdbExe": "C:/Program Files/Arm/GNU Toolchain mingw-w64-x86_64-arm-none-eabi/16.2 rel1/bin/arm-none-eabi-gdb.exe",
    "xtractQueryExe": "D:/Tools/XtractQuery/XtractQuery.exe"
  },
  "gdbStub": {
    "host": "127.0.0.1",
    "port": 24689,
    "defaultTimeoutSec": 30
  }
}
```

### 7.2 共通診断レポートスキーマ（`DiagnosticResult`）

```json
{
  "summary": {
    "status": "FAILED",
    "errorCount": 1,
    "warningCount": 0,
    "elapsedMs": 412
  },
  "diagnostics": [
    {
      "code": "L5-T2B-ALIGN-001",
      "severity": "ERROR",
      "location": "yw2_a.fa://data/res/character/chara_param.cfg.bin#0x0004A2F4",
      "expected": "Footer block aligned to 16-byte boundary (0x0004A300)",
      "actual": "Offset 0x0004A2F4 (misaligned by +4 bytes)",
      "remediationHint": "Pad string table termination with 0xFF up to 16-byte boundary before writing T2B footer."
    }
  ]
}
```

### 7.3 動的プローブ採取結果スキーマ（`ProbeCaptureResult`）

```json
{
  "targetAddress": "0x004EBA0C",
  "symbolName": "BtlEffectOrCommandLookup",
  "detachedCleanly": true,
  "hits": [
    {
      "hitIndex": 1,
      "timestampUtc": "2026-12-26T13:20:05.120Z",
      "callerLr": "0x002A1488",
      "entryRegisters": {
        "r0": "0x08421A40",
        "r1": "0x000006E1",
        "r1_decimal": 1761
      },
      "returnRegisterR0": "0x00000000",
      "heapContext": {
        "pointer": "0x08421A40",
        "blockStart": "0x08421A00",
        "blockSize": "0x0120",
        "offsetInStruct": "0x0040",
        "signature": "DU"
      }
    }
  ]
}
```

---

## 8. 段階的実装ロードマップ（現在の残課題と直結した開発順）

実装コストを最小化しつつ、目の前の課題解決にすぐ使える順序で構築する。

### Phase 1：コア基盤 ＋ 動的プローブ ＋ BattleCommand 横断照合（最優先 MVP）
- **目的**: 「新 6 属性エフェクトが出ない問題」の一発確定と、今後の全ボス追加時の安全網を完成させる。
- **実装範囲**:
  1. `workspace.profile.json` 読込と `IpsMemoryMap`（`code.bin` + `code.ips` 仮想マッピング）
  2. `GdbMiAdapter` による非侵襲ワンショット採取（`probe once`：入口レジスタ＋`lr` 戻り値自動採取＋確実な `detach`）
  3. `RizinCliAdapter` による対象アドレス周辺の逆アセンブル・即値テーブル検索
  4. `CfgBinInspector`（16 バイト境界リンタ ＋ `battle_command` 親子チェーン比較 `xref compare`）

### Phase 2：UI アセット（`.xa` / `.xi`）＆ `.xq` スクリプト横断トレーサ
- **目的**: 「大辞典・にっきせんたく等は縁あり／バトルサークル・バッグは縁なし」の画面別アイコン出し分け箇所をピンポイントで特定する。
- **実装範囲**:
  1. `AnmcUiInspector`（`.xa` 内のテクスチャ参照・UV・セル計算スロット抽出）と `ImgcAtlasChecker`（`.xi` セル検証）
  2. `XqCliAdapter`（`XtractQuery` 連携によるメニュー系 `.xq` の一括逆コンパイルキャッシュとアイコン描画関数呼び出し箇所の抽出）
  3. `ui-trace` サブコマンドの実装

### Phase 3：Ghidra キャッシュ統合・`ExpHeap` 解析・MCP / GUI 統合
- **目的**: カブキロイド等の他ボス再開に向けた量産体制化と、既存 C# MOD エディタへの組み込み。
- **実装範囲**:
  1. `GhidraAdapter`（関数単位の逆コンパイル結果キャッシュと `symbols.csv` 双方向同期）
  2. `ExpHeapParser`（動的採取ポインタの構造体先頭・サイズ自動特定）
  3. `ArcProbe.McpServer` の公開および既存 MOD エディタの保存トランザクション前フックへの `LintWorkspaceUseCase` 統合

---

## 9. テスト・品質保証計画

1. **合成バイナリ単体テスト（`ArcProbe.Inspectors.Tests`）**
   - 正常な 16 バイト境界の最小合成 `T2B` で `PASS` すること。
   - 文字列テーブル長を +1〜+15 バイト変化させてパディングを省略した不正 `T2B` に対し、必ず `L5-T2B-ALIGN-001` を検出すること。
   - `code.ips` で Thumb 命令の奇数オフセットや範囲外ジャンプを与えた際に `IPS-ALIGN` / `IPS-RANGE` エラーを返すこと。
2. **GDB 非侵襲デタッチ保証テスト（`ArcProbe.Dynamic.Tests`）**
   - ローカル TCP ソケットで GDB RSP / MI の模擬応答を返すモックテストを用意し、「正常ヒット完了時」「タイムアウト発生時」「ターゲット不正終了時」の 3 パターンすべてでブレーク削除と `detach` コマンドが送出されることを自動検証する。
3. **ライセンス監査チェック**
   - `ArcProbe` ソリューション内の `csproj` 依存パッケージ（NuGet）に GPL / AGPL ライセンスのライブラリが含まれていないことをビルドスクリプトで検証する。
