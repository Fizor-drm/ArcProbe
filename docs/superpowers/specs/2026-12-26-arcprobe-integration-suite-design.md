# ArcProbe 統合解析スイート設計書

**文書状態**  承認済み設計

**設計日**  2026-12-26

**コードネーム**  ArcProbe

**対象仕様書**  `docs/ArcProbe_Specification_v1.0.md`

## 1. 目的と対象範囲

ArcProbe は、復号済みで合法的に展開された 3DS / Level-5 タイトルの資産を対象に、バイナリ構造検証、アセット横断参照、静的解析、動的プローブ、スクリプトとパッチの安全性検査を一つのアプリケーション層から提供する。対象プラットフォームは Windows 10 / 11 x64 とし、共通コアは C# と .NET 8 以上で実装する。

本設計は仕様書の全体を対象にする。Phase 1 から Phase 3 までを同じ契約の上に実装し、CLI、MCP Server、任意の WPF 統合が同じ Application ユースケースを呼び出す構成を採用する。

対象に含める機能は次のとおりとする。

- `.cfg.bin` の `T2B` / `RDBN` 構造、型ビット、文字列オフセット、親子参照、16 バイト境界を検査する。
- `.fa` / `ARC0`、`.xpck`、`.xi`、`.xa`、`.xc` 内のアセットを読み取り専用の仮想 VFS から検査する。
- キャラクター、コマンド、スクリプト、UI、エフェクト、モデル、ネイティブコードの参照グラフを SQLite にインデックス化する。
- `code.bin` と `code.ips` を仮想メモリに合成し、Rizin、Ghidra、GDB/MI、XtractQuery を外部プロセスアダプタとして利用する。
- CLI と MCP の出力を `DiagnosticResult`、`ProbeCaptureResult`、xref 結果に正規化する。

次の機能は対象外とする。

- 暗号化された ROM / CIA の復号や DRM 回避
- セーブデータ編集
- 通信対戦やオンライン機能の解析・改変
- 実ゲームのバイナリ、テキスト、テクスチャなどの著作物の同梱
- 解析ツールからバニラ資産や既存 MOD ファイルへ直接書き込む API

## 2. 設計判断

### 2.1 採用する構成

統合モジュラーモノリスを採用する。解析ロジックは一つの .NET ソリューションに集約し、外部ツールだけをプロセス境界で隔離する。これにより、CLI、MCP、WPF の検証とパーサを重複させず、仕様書の単一アプリケーション層を維持する。

プラグインホスト型は将来のタイトル追加に強いが、初期から契約のバージョニングと依存関係管理が必要になる。サービス分割型は障害隔離に利点があるが、ローカル配布と共通 Application ロジックの重複が増える。どちらも現在の MVP の速度とテスト容易性を損なうため採用しない。

### 2.2 アーキテクチャ不変条件

1. **単一 Application 層**  CLI、MCP、WPF は `ArcProbe.Application` のユースケースだけを呼び出す。
2. **読み取り専用入力**  入力資産を開くインターフェースに書き込み操作を定義しない。
3. **仮想オーバーレイ**  `code.ips` や差分アーカイブはメモリ上で合成し、元ファイルを変更しない。
4. **ライセンス隔離**  GPL-3.0 系ツールのソースコードを流用せず、DLL リンクも行わない。外部ツール連携は実行ファイル、標準入出力、一時ファイル、JSON の境界に限定する。
5. **合成フィクスチャ駆動**  自動テストはコード生成した最小バイナリ、モック GDB 応答、合成スキーマで実行できるようにする。
6. **決定的な成果物**  入力 SHA-256、プロファイル、スキーマ版、アダプタ設定を結果とキャッシュキーに含める。

## 3. ソリューション構成

```text
ArcProbe/
├── src/
│   ├── ArcProbe.Domain/
│   ├── ArcProbe.Vfs/
│   ├── ArcProbe.Inspectors/
│   ├── ArcProbe.Xref/
│   ├── ArcProbe.Adapters/
│   ├── ArcProbe.DynamicProbe/
│   ├── ArcProbe.Application/
│   ├── ArcProbe.Cli/
│   └── ArcProbe.McpServer/
├── schemas/
└── tests/
    ├── ArcProbe.Tests.Synthetic/
    ├── ArcProbe.Inspectors.Tests/
    ├── ArcProbe.Xref.Tests/
    ├── ArcProbe.Adapters.Tests/
    ├── ArcProbe.Application.Tests/
    └── ArcProbe.Dynamic.Tests/
```

### 3.1 プロジェクト責務

| プロジェクト | 責務 | 依存先 |
| --- | --- | --- |
| `ArcProbe.Domain` | 値オブジェクト、診断、プロファイル、xref 契約、共通インターフェース | なし |
| `ArcProbe.Vfs` | ARC0、XPCK、読み取り専用 VFS、IPS 仮想メモリ | `Domain` |
| `ArcProbe.Inspectors` | クリーンルームのバイナリパーサ、リンタ、軽量ヘッダ検査 | `Domain`, `Vfs` |
| `ArcProbe.Xref` | グラフ正規化、SQLite インデックス、検索、旧 ID と新 ID の差分 | `Domain`, `Vfs` |
| `ArcProbe.Adapters` | Rizin、Ghidra、GDB/MI、XtractQuery、メディア検査の外部プロセスアダプタ | `Domain` |
| `ArcProbe.DynamicProbe` | GDB 採取、ExpHeap 解析、Static と Dynamic の照合、ウォッチリスト出力 | `Domain`, `Vfs`, `Xref`, `Adapters` |
| `ArcProbe.Application` | ユースケース、診断集約、キャッシュ、Static と Dynamic の照合 | `Domain`, `Vfs`, `Inspectors`, `Xref`, `Adapters`, `DynamicProbe` |
| `ArcProbe.Cli` | コマンドライン解析、DTO 変換、JSON / table / Markdown 出力 | `Application` |
| `ArcProbe.McpServer` | MCP の stdio / SSE トランスポート、ツールの入力と出力変換 | `Application` |

`Domain` は外部プロセス、SQLite、CLI、MCP に依存しない。`Adapters` は GPL 系ツールのコードを参照せず、プロセス実行契約だけを実装する。`DynamicProbe` は `GdbMiAdapter` と `Xref` の結果を組み合わせ、動的採取に固有の解析を保持する。WPF は後から `Application` を参照する別プレゼンテーションプロジェクトとして追加する。

### 3.2 レイヤーとデータフロー

```text
CLI / MCP / optional WPF
          │ DTO と UseCase 呼び出し
          ▼
ArcProbe.Application
          │ オーケストレーション
   ┌──────┼────────┬───────────┐
   ▼      ▼        ▼           ▼
 Domain  Vfs   Inspectors    Xref
          │        │           │
          └────────┴─────┬─────┘
                        ▼
                 External Adapters
                 Rizin / Ghidra
                 GDB/MI / XtractQuery
```

処理順は、プロファイル読込、入力ハッシュ計算、仮想 VFS 構築、インスペクタとアダプタの実行、診断と xref の更新、結果のシリアライズとする。解析途中で入力ファイルのバイト列を変更しない。

## 4. ドメイン契約

### 4.1 共通インターフェース

```csharp
public interface IWorkspaceLoader
{
    Task<WorkspaceContext> LoadAsync(
        string profilePath,
        CancellationToken cancellationToken);
}

public interface IReadOnlyVfs
{
    Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken);
}

public interface IInspector
{
    Task<IReadOnlyList<Diagnostic>> InspectAsync(
        InspectionContext context,
        CancellationToken cancellationToken);
}

public interface IXrefIndexer
{
    Task<XrefSnapshot> BuildAsync(
        WorkspaceContext workspace,
        CancellationToken cancellationToken);
}

public interface IXrefQuery
{
    Task<XrefQueryResult> QueryAsync(
        XrefQuery query,
        CancellationToken cancellationToken);
}

public interface IStaticAnalyzer
{
    Task<StaticAnalysisResult> AnalyzeAsync(
        StaticFunctionRequest request,
        CancellationToken cancellationToken);
}

public interface IDynamicProbe
{
    Task<ProbeCaptureResult> CaptureAsync(
        ProbeSpec spec,
        CancellationToken cancellationToken);
}
```

`IReadOnlyVfs` は `OpenWrite`、`Delete`、`Replace` を公開しない。`IInspector` はファイルを修復せず、検出した問題を `Diagnostic` として返す。すべての非同期処理は `CancellationToken` を受け取り、上位のユースケースがタイムアウトを決定する。

### 4.2 診断モデル

`Diagnostic` は次のフィールドを持つ不変レコードとする。

- `Code`  例 `L5-T2B-ALIGN-001`、`IPS-ALIGN`、`IPS-RANGE`
- `Severity`  `INFO`、`WARNING`、`ERROR`
- `Location`  仮想 URI とオフセットを含む位置
- `Expected`  期待値または規約
- `Actual`  実測値
- `RemediationHint`  修正の手掛かり

`DiagnosticResult` は `summary.status`、`errorCount`、`warningCount`、`elapsedMs`、`diagnostics` を持つ。検証エラーがあっても、実行環境エラーと区別して返す。

### 4.3 ワークスペースと仮想 VFS

`workspace.profile.json` はプロファイル名、タイトル ID 配列、バニラ資産、MOD 資産、キャッシュ、スキーマ、外部ツール実行ファイル、GDB stub 接続先を保持する。環境固有のフルパスはコードに埋め込まない。

`Arc0VfsReader` と `XpckVfsReader` はネストされたアーカイブを展開せず、仮想パスからストリーミング読み取りを提供する。`IpsMemoryMap` は次の情報を保持する。

- `code.bin` のセクションと 3DS 仮想アドレスの対応
- `code.ips` の各レコードと適用後のバイト列
- ファイルオフセットから仮想アドレスへの変換
- 仮想アドレスからファイルオフセットへの変換
- パッチ済み領域を示す属性

各入力の SHA-256 は `WorkspaceContext` に記録し、同じ入力と設定の結果だけをキャッシュから再利用する。

### 4.4 結果型

`WorkspaceContext`、`InspectionContext`、`XrefSnapshot`、`XrefQueryResult`、`StaticAnalysisResult`、`UiTraceResult`、`ProbeCaptureResult` は不変の結果型とする。`XrefQueryResult` はノード、エッジ、入力ハッシュを含み、`StaticAnalysisResult` は逆アセンブル、xref、検索即値、任意の逆コンパイルを含む。`UiTraceResult` は `.xa`、`.xi`、`.xq` の参照経路とセル座標を含む。

## 5. コアサブシステム設計

### 5.1 `ArcProbe.Inspectors`

`CfgBinInspector` は `T2B` / `RDBN` のエントリ領域、文字列テーブル、フッタの開始位置とファイル長を 16 バイト境界で検査する。パディング値の規約、2 ビット型記述子、文字列オフセットの範囲とエンコーディング、`battle_command` の親子参照と順序を同じ診断モデルへ変換する。未知領域は保持して可視化し、根拠がない自動修復は行わない。

次のインスペクタを同じ読み取り専用契約で実装する。

- `ImgcAtlasChecker`  セル座標が画像寸法とタイルグリッドに収まり、完全透明セルでないことを確認する。
- `AnmcUiInspector`  `.xa` のテクスチャ CRC32、UV 矩形、セル計算スロットを抽出する。
- `ResTableInspector`  `.xc` 内 `RES.bin` の CRC32 リソース名と実体チャンクの過不足を確認する。
- `EffectHeaderInspector`  `PTCL` / `BCH` のエミッタ名とテクスチャ参照を抽出する。
- `AudioIdChecker`  `.bcsar` 内のシーケンスとストリーム ID の存在を確認する。
- `ModelHeaderInspector`  ボーン数、バウンディングボックス、スケール値を軽量検査する。
- `GlyphChecker` 追加テキストの文字が `.xf` のグリフテーブルにあることを確認する。
- `BalanceCheck` レベル、技威力、ゲージ消費などのプロファイル制約を検査する。
- `IpsLint` レコード境界、SHA-256、セクション境界、ARM / Thumb の命令境界、`B` / `BL` の到達範囲を検査する。

### 5.2 `ArcProbe.Xref`

xref は有向グラフとして保存する。ノードの種別は `CharaBase`、`CharaParam`、`BattleCommand`、`XqScript`、`NativeCode`、`FaceIconCell`、`IndependentIcon`、`ModelArchive`、`EffectArchive`、`UiLayout` とする。エッジには `References`、`CallsExternalSub`、`ControlsUiLayout`、`LookupTable` などの関係名と、引数やセル座標を JSON メタデータとして保持する。

SQLite の論理表は `Nodes`、`Edges`、`IndexMetadata` とする。`IndexMetadata` に入力 SHA-256、プロファイル、スキーマ版、生成日時を保存する。更新は一つのトランザクションで行い、失敗時は直前のスナップショットを可視状態として残す。

`IXrefQuery` は指定 ID の全参照、ドメイン絞り込み、ネイティブテーブルの包含を処理する。`xref compare` は基準 ID と対象 ID のグラフを正規化して比較し、基準側にあり対象側にない `.xq` 分岐、ネイティブ lookup table、エフェクト定義などを差分として返す。

### 5.3 `ArcProbe.Adapters` と静的解析

すべての外部プロセスは `IExternalProcessRunner` を経由する。実装は `ProcessStartInfo.ArgumentList` で引数を渡し、シェル文字列連結を使わない。プロファイルにある実行ファイルのパス、引数、標準出力と標準エラー、終了コード、経過時間、タイムアウトを `ProcessResult` に記録する。標準出力には上限を設け、タイムアウト時はプロセスツリーを終了する。

`RizinCliAdapter` は `IpsMemoryMap` のセグメントを `om` で設定し、`pdj`、`/vj`、`axtj` の JSON 出力を共通型へ変換する。`GhidraAdapter` は `analyzeHeadless.bat` または PyGhidra を関数単位で起動し、C 疑似コードと型情報をバイナリ SHA-256 ごとにキャッシュする。`symbols.csv` は Rizin、Ghidra、GDB の表示名を同期する入力として扱う。

### 5.4 `ArcProbe.DynamicProbe`

`GdbMiAdapter` は `arm-none-eabi-gdb.exe --interpreter=mi3 -nx` を起動し、設定された Azahar `gdbstub` へ接続する。`ProbeSpec` は対象アドレス、ARM / Thumb モード、条件式、最大ヒット数、レジスタ、メモリダンプ、戻り値採取を持つ。

採取処理は `try/finally` で囲む。正常ヒット、最大ヒット到達、タイムアウト、キャンセル、ターゲット異常終了の全経路で、ブレークポイント削除、`detach`、GDB プロセス終了を行う。`ProbeCaptureResult.detachedCleanly` が `false` の結果は成功扱いにしない。

`ExpHeapParser` は `DU` と `RF` のブロックヘッダ、ブロックサイズ、アライメントを用いて、採取ポインタのブロック先頭と構造体内オフセットを計算する。`ProbeDiffAnalyzer` は実行時のコマンド ID、戻り値、ヒープ情報と xref の静的期待値を突き合わせ、未登録テーブルや無効ポインタを一行の診断へ要約する。

### 5.5 スクリプト・パッチ検証機能

`XqCliAdapter` は XtractQuery を外部プロセスとして呼び出し、`.xq` の逆コンパイル、構文検索、再コンパイル前のスタックスロットと文字列エンコーディングの検査を行う。外部関数名と役割は `methodMapping.json` に保存する。

`IpsLint` は `code.ips` の全レコード、セクション境界、命令アライメント、分岐範囲、複数パッチ間のアドレス衝突を検査する。パッチの適用は `IpsMemoryMap` 内だけで行う。

この機能は `XqCliAdapter` を `ArcProbe.Adapters`、`IpsLint` を `ArcProbe.Inspectors` に配置し、仕様書の `ArcProbe.ScriptPatchVerifier` という論理モジュールを二つの責務境界へ分割する。

### 5.6 スキーマと補助アダプタ

`SchemaRegistry` は ID 表、CRC32 辞書、タグ定義、RomFS パス規約、`methodMapping.json`、`symbols.csv` を外部 JSON / YAML / CSV として読み込む。タイトル固有の値をコードへ埋め込まず、プロファイルから選択する。

`CtrMemoryMap` と `CroResolver` は `ArcProbe.StaticBridge` の機能として `IpsMemoryMap` と `symbols.csv` を補完する。`WatchExporter` は `ArcProbe.DynamicProbe` から JSON とチート形式互換の監視対象を出力する。`.moflex` のストリーム破損確認は `MediaCheck` として任意の CLI アダプタに留め、音声や映像の編集機能は持たせない。

## 6. Application ユースケース

`ArcProbe.Application` は次のユースケースを公開する。

| ユースケース | 入力 | 出力 |
| --- | --- | --- |
| `LintWorkspaceUseCase` | プロファイル、対象、IPS、検査スコープ | `DiagnosticResult` |
| `QueryXrefUseCase` | ID、ドメイン、ネイティブテーブル包含 | `XrefQueryResult` |
| `AnalyzeStaticFunctionUseCase` | 仮想アドレス、逆コンパイル有無、即値検索 | `StaticAnalysisResult` |
| `CaptureDynamicProbeUseCase` | `ProbeSpec`、タイムアウト | `ProbeCaptureResult` |
| `TraceMenuIconSourceUseCase` | テクスチャ名、セル座標、比較対象 | UI 参照経路結果 |

ユースケースは、入力検証、プロファイルの読み込み、必要なインスペクタとアダプタの選択、キャッシュ、診断集約、キャンセルを担当する。プレゼンテーション層にパーサ、ライセンス判定、独自の検証規則を置かない。

## 7. CLI と MCP のインターフェース

### 7.1 CLI

すべてのサブコマンドは `--format json|table|md` を受け付ける。既定値は `table` とし、プログラム連携では `json` を使用する。終了コードは `0` が正常、`1` が検証エラー検出、`2` が設定または実行環境エラーとする。

```text
arcprobe lint --profile <profile> --target <path> --ips <path> --format json
arcprobe xref compare --id-base <id> --id-target <id> --domain battle_command
arcprobe ui-trace --texture <name> --compare-independent <path>
arcprobe static inspect --addr <address> --with-decompile --search-imm <values>
arcprobe probe once --addr <address> --capture-return --max-hits <count> --timeout-sec <seconds> --format json
```

### 7.2 MCP Server

`ArcProbe.McpServer` は stdio と SSE の両トランスポートを提供し、次の Read-Only ツールを `Application` に接続する。

| ツール | 主な入力 |
| --- | --- |
| `arcprobe_lint_archive` | `targetPath`、`ipsPath?`、`scope?` |
| `arcprobe_xref_query` | `queryId`、`domain`、`includeNativeTables?` |
| `arcprobe_xref_diff_ids` | `baseId`、`targetId`、`domain` |
| `arcprobe_ui_icon_trace` | `textureName`、`cellX?`、`cellY?` |
| `arcprobe_static_function` | `virtualAddress`、`decompile?` |
| `arcprobe_gdb_oneshot_probe` | `virtualAddress`、`condition?`、`captureReturn?`、`maxHits?`、`timeoutSec?` |

MCP のエラー応答は、入力エラー、検証エラー、実行環境エラーを別の構造化フィールドで返す。ツールは入力資産、キャッシュ、プロファイルを変更しない。

## 8. 実装フェーズと受入条件

### Phase 1  コア基盤、動的プローブ、BattleCommand 横断照合

実装範囲はプロファイル読込、`IpsMemoryMap`、`GdbMiAdapter`、`RizinCliAdapter`、`CfgBinInspector`、BattleCommand の xref 比較、CLI の `lint`、`xref compare`、`static inspect`、`probe once` とする。

受入条件は次のとおりとする。

- 正常な合成 `T2B` が `PASS` になる。
- 文字列テーブル長を 1 から 15 バイト変えた合成 `T2B` が `L5-T2B-ALIGN-001` を検出する。
- 不正な Thumb オフセットと範囲外ジャンプが `IPS-ALIGN` または `IPS-RANGE` を返す。
- モック GDB の正常ヒット、タイムアウト、ターゲット異常終了の全経路でブレーク削除と `detach` が送信される。
- CLI が仕様どおりの終了コードと JSON を返す。

### Phase 2  UI アセットと XQ トレーサ

実装範囲は `AnmcUiInspector`、`ImgcAtlasChecker`、`XqCliAdapter`、メニュー UI の xref 拡張、`ui-trace` とする。合成 `.xa`、`.xi`、`.xq` のフィクスチャを作成し、テクスチャ、セル、UV、スクリプト関数の参照経路を再現可能にする。

受入条件は、セル範囲違反と完全透明セルを診断できること、`.xa` からテクスチャとセルスロットを抽出できること、`.xq` の外部関数呼び出しが xref に登録されること、`ui-trace` が参照経路を JSON で返すこととする。

### Phase 3  Ghidra、ExpHeap、MCP と GUI 統合

実装範囲は `GhidraAdapter` の関数単位キャッシュ、`ExpHeapParser`、`ArcProbe.McpServer`、既存 MOD エディタの保存トランザクション前フック、任意 WPF 接続とする。

受入条件は、同一 SHA-256 の二回目の Ghidra 要求がキャッシュから返ること、`DU` と `RF` の合成ヒープを正しく解釈すること、全 MCP ツールが Application の結果と一致すること、保存前フックがエラー時に保存を中止できることとする。

各Phaseは、合成フィクスチャ、ユニットテスト、契約テスト、ライセンス監査を通過してから次Phaseへ進む。外部ツールの実機確認は別の環境テストとして扱い、著作物を CI に持ち込まない。

## 9. エラー処理、ログ、キャッシュ

検証エラーは `DiagnosticResult` に集約し、実行環境エラーは CLI の終了コード 2 または MCP の環境エラーとして返す。外部プロセスの非ゼロ終了、タイムアウト、JSON 解析失敗は、実行ファイル、終了コード、経過時間、標準エラーの要約を含む診断に変換する。

ログにはプロファイル名、入力 SHA-256、仮想パス、アダプタ名、処理時間を記録する。認証情報はプロファイルに保存せず、標準出力へ出さない。キャッシュは入力ハッシュ、スキーマ版、アダプタバージョン、関連設定が一致した場合だけ有効とする。破損したキャッシュは削除せず無効扱いにして再生成する。

## 10. テストとライセンス監査

テストは次の層に分ける。

1. **ドメイン単体テスト**  値オブジェクト、診断、アドレス変換、プロファイル検証をメモリ上で検査する。
2. **インスペクタテスト**  合成 `ARC0`、`T2B`、16 バイト境界違反、`IMGC`、`ANMC`、`RES.bin`、IPS の最小バイナリで検査する。
3. **xref 統合テスト**  合成ノードとエッジを SQLite に構築し、検索と旧 ID／新 ID 差分を検査する。
4. **アダプタ契約テスト**  外部プロセスランナーを偽装し、引数、タイムアウト、標準出力上限、終了コード変換を検査する。Rizin、Ghidra、XtractQuery の実行ファイルは CI の必須依存にしない。
5. **動的プローブテスト**  ローカル TCP のモック GDB RSP / MI サーバーで、正常、タイムアウト、ターゲット終了を検査する。
6. **プレゼンテーション契約テスト**  CLI の終了コード、JSON スキーマ、MCP ツールの入力と出力が Application 結果と一致することを検査する。
7. **ライセンス監査**  `csproj` の NuGet 依存と配布物をスキャンし、GPL / AGPL ライブラリがコアまたは DLL 依存として入っていないことをビルド時に検査する。

## 11. 委任フロー

コード実装とコードレビューは、設計オーナーが作成した実装計画のタスク単位で、必ず次の担当へ委任する。

### 11.1 コード実装・修正担当

- **委任先**  `accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast`
- **Effort**  `xHigh`
- **担当範囲**  設計済みタスクのコード、テスト、必要な設定とドキュメントの変更。合成フィクスチャの追加、指定コマンドの実行、変更ファイルとテスト結果の報告を含む。
- **完了条件**  タスクの受入条件を満たす差分、実行した検証コマンド、結果、既知の制約を提出する。設計契約を変更する必要がある場合は、独断で変更せず設計オーナーへエスカレーションする。

### 11.2 コードレビュー担当

- **委任先**  `gpt-6.3-astra-fast`
- **Effort**  `Max`
- **担当範囲**  実装差分、契約整合性、読み取り専用性、仮想オーバーレイ、外部プロセスの終了処理、GDB の確実な `detach`、ライセンス、テスト網羅性を独立にレビューする。
- **完了条件**  Blocker が解消され、受入条件と品質ゲートを満たしたことを明示する。指摘が残る場合は修正要求として分類し、実装担当へ戻す。

### 11.3 タスクの進行手順

1. 設計オーナーが、入力、変更対象、インターフェース、受入条件、検証コマンドを実装タスクに固定する。
2. コード実装・修正担当へ委任し、差分とテスト証跡を受け取る。
3. コードレビュー担当へ独立レビューを委任する。
4. 指摘があればコード実装・修正担当へ戻し、修正後に同じレビュー担当が再確認する。
5. レビュー承認と品質ゲート通過を確認してから、次のタスクへ進む。

レビュー承認は実装の正しさだけでなく、仕様書のスコープ外機能を追加していないこと、著作物を同梱していないこと、外部ツールをコアへリンクしていないことも確認対象にする。

## 12. トレーサビリティ

| 仕様書の要求 | 本設計の対応 |
| --- | --- |
| 2 章のアーキテクチャ不変条件 | 2 章、3 章、4.3 節、9 章 |
| 3 章の参照ツール・資産マトリクス | 5 章の各サブシステムと外部アダプタ |
| 4 章のレイヤ構成とディレクトリ | 3 章、6 章 |
| 5 章のコアサブシステム | 5 章、8 章 |
| 6 章の CLI と MCP | 7 章 |
| 7 章の設定と出力スキーマ | 4.2 節、4.3 節、7 章、9 章 |
| 8 章の段階的ロードマップ | 8 章 |
| 9 章の品質保証 | 8 章、10 章、11 章 |

この設計書を実装計画へ変換する際は、Phase 1、Phase 2、Phase 3 を独立した作業群として扱い、各作業群のすべてのタスクに 11 章の委任フローを適用する。
