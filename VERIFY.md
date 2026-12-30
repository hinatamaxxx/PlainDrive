# PlainDrive 第三者検証・確認ガイド

開発者：**ひなたMAX@hinatamaxxx**

PlainDrive はコードと検証方法をすべて公開しているので、**利用者自身や手元の AI（Claude / ChatGPT / Gemini 等）に公開ソースコード・自動検証（GitHub Actions）・実テストをそのまま読み込ませて確認してもらって大丈夫です**。もし不具合や検証の不備が見つかったら、GitHub Issues や Security Advisories から教えてもらえると助かります。

---

## 1. 手元の AI にリポジトリを読み込ませて確認する（コピペ用プロンプト）

このリポジトリをお使いの AI（Claude Code / ChatGPT / Gemini 等）に読み込ませ、以下のプロンプトをそのまま貼り付けて確認できます。

> **コピペ用プロンプト**
>
> ```text
> この PlainDrive 公開リポジトリのソースコード（src/）とテスト（tests/）を第三者の視点でじっくり確認してください。
> もし不具合や仕様との食い違い、検証の不備があれば、コード上の根拠（ファイル名と行番号）付きで教えてください。
> 1. テレメトリ・開発者サーバー送信の有無：Google API と Microsoft Store 以外の不審な外部送信先がないか。
> 2. OAuth 認証の安全性：127.0.0.1 ループバック排他バインド、PKCE (S256)、CSPRNG state 一致検証、ローカル DPAPI 保存が行われているか。
> 3. データ消失・破壊防止：
>    - Google ドライブ削除がすべてごみ箱移動（TrashAsync / trashed=true）であり、完全削除（files.delete）を一切呼んでいないか。
>    - Google ドキュメント等の .url ショートカットが読み取り専用として保護され、削除・切り取りで元ドキュメントをごみ箱へ送らないか。
>    - 同名ファイル（fileId 衝突）がセッション中に自動昇格して別ファイルを上書きしないか（DriveNameCodec / PassthroughDriveBackend）。
>    - 移動アップロード時の元ファイル削除前に、アップロード後のサイズ・MD5 チェックサム・親フォルダーおよび元ファイルの更新時刻・サイズ一致を検証しているか。
>    - Cloud Files（エクスプローラー統合）で、オンライン専用プレースホルダーのルート外移動や非空フォルダー削除時にクラウド側を先走って削除しないか。
>    - 仮想 USB ドライブ（Dokan v2）で回線切断や容量制限により未送信の保存データが RAM に残っている場合、即座に通知され、終了・削除・ログアウト前に警告確認が入るか。
> 4. テストの形骸化チェック：Skip 属性やテスト専用バイパス分岐（IsRunningInTest 等）が本番コードに混入していないか。
> ```

---

## 2. 1 コマンドで手元追試する（Windows 10 / 11 + .NET 10 SDK）

PowerShell でリポジトリ直下にて以下を実行すると、アーキテクチャ不変条件・決定論ステートマシン総当たり・UI 視覚レイアウト契約・Cloud Files 実 OS テストを含む全自動検証をそのまま追試できます。

```powershell
dotnet test CryptDrive.slnx -c Release --filter "FullyQualifiedName!~OutOfProcess_"
```

- 同じコマンドが公開リポジトリの改ざん不能な GitHub Actions（[.github/workflows/verify.yml](.github/workflows/verify.yml)）でも毎リリース自動実行されます。
- `verify.yml` は `permissions: contents: read` の検証専用ワークフローであり、非 Store バイナリのビルド・リリース配布は一切行いません。
- `formal/` には **Lean 4.37.1 純粋数学・データ安全コア 11 モジュール**（コア仕様 9 モジュール＋`EmitGoldenVectors.lean`＋`VerifyAll.lean`、`sorry` 0 件・独自公理 0 件）を収録しており、同ワークフローで自動検証されます（UI レイアウト検証は実 WPF ウィンドウ描画テストで直接実施）。
- 検証の仕組み全体（一般向けの概要と技術詳細）は [docs/verification.html](https://hinatamaxxx.github.io/PlainDrive/verification.html)、全バージョンの更新履歴は [CHANGELOG.md](CHANGELOG.md)（Web 版：[docs/changelog.html](https://hinatamaxxx.github.io/PlainDrive/changelog.html)）に公開しています。

---

## 3. 検証範囲と外部環境の境界（Fail-Closed 前提）

### コードと自動テストで客観担保していること（v1.1.12 の 4 つの検証ゲート）
- **全コードの機械検査（本番コードの全メソッド台帳監査 ＆ 実 C# 状態機械・実画面テスト）**：十数万行の本番コードを読み飛ばしなく一通り確認するため、全メソッドを機械的にリストアップして台帳化し一通り確認。あわせて `ZeroGapModelCheckingAndDstTests`・`DeterministicStateMachineFuzzTests`・`UiVisualParityFormalTests`・`FullStackGuiAndGlueVerificationTests`・`ArchitectureInvariantTests` による機械検証を実施。
- **削除・上書きの安全チェック（実 C# CFG 支配・対象束縛データフロー静的検証＋37 変異サボタージュ自己証明）**：`DEFAULT` と `STORE_BUILD` の両ビルド構成に対し、Roslyn `ControlFlowGraph` と `ISymbol`／メンバーパス束縛で破壊的シンク支配ガード・`await` 分断／ハンドル閉鎖 TOCTOU 失効・ロック規律を検査（わざとバグを仕込んだ 37 種類の偽バグ変異体すべてで赤になることを自己証明）。
- **名前変換・同期計算の数学検証（Lean 4.37.1 純粋数学・データ安全コア `formal/*.lean`・11 モジュール ＋ ゴールデンベクター突合）**：任意長同期ログ準同型再生、HTTP 308 分割アップロード停止性、可逆ファイル名コーデック、仮想 FS・削除安全契約を数学証明し、C# テストで実コード出力と生バイト照合。
- **実際の環境での動作テスト（実バイナリ `Kill-9` 強制終了・更新復帰 ＆ 実 Windows Cloud Files API ＆ 実 Google ドライブ 2 端末同時競合検証）**：実プロセス強制終了からの復帰、実 `cldapi.dll` 操作、および 2 端末同時上書き（`revisions.list` 競合退避）・空フォルダー削除直後の追加ファイル救済（`UntrashAsync`）を実環境で検証。
- **直接通信とローカル完結**：通信先はユーザーが設定した自身の Google API クライアント経由の Google ドライブ API（および Store 版の Microsoft Store ライセンス確認）のみ。開発者サーバーは存在しません。
- **ゴミ箱移動の強制**：`ArchitectureInvariantTests` により、Google ドライブへの恒久削除（`files.delete`）およびカスタム `appProperties` の混入を機械的に禁止しています。
- **セッション固定の重複名解決（fileId 束縛）**：Google ドライブ特有の同名ファイル・フォルダー衝突は `DriveNameCodec` と `PassthroughDriveBackend` により `fileId` 単位でセッション中固定され、255 UTF-16 文字・サロゲートペア境界でも安全にクランプされ、エディタの原子的保存でも別ファイルへ昇格上書きしません。
- **アップロード整合性検証**：アップロード完了後にサイズ・MD5 チェックサム・保存先親フォルダーを照合し、不一致時はエラーとして切り取り元ファイルを保護します。
- **Google ドキュメント `.url` 保護**：Google ドキュメント／スプレッドシート／スライドの `.url` ショートカットは読み取り専用であり、PlainDrive の専用エクスプローラー・仮想 USB ドライブ・Cloud Files 同期フォルダーのすべてから削除・切り取りを拒否します。
- **未送信 RAM データの保護**：仮想 USB ドライブ（Dokan v2）で回線断や容量制限により未送信となった編集データは RAM に保持しつつ即座に通知し、アプリ終了・ドライブ削除・ログアウト前に 3 秒の即時再送を試みたうえで明示的な確認ダイアログを表示します。

### OS・外部環境に依存する境界（事前にご理解いただく点）
- **非暗号化・生 Google ドライブ専用**：PlainDrive は暗号化を行わない生マウント専用アプリです（ローカル暗号化保管庫が必要な場合は姉妹アプリ CryptDrive をご利用ください）。
- **Dokan v2 ドライバー**：仮想 USB ドライブ機能にはユーザー別途導入の Dokan v2（LGPL / MIT）が必要です（PlainDrive 本体には同梱していません）。
- **Windows カーネル／Google ドライブ側の外部要因**：OS の強制電源断、ネットワーク障害の長期継続、Google 側アカウント停止や API クォータ制限、他社セキュリティソフトによるファイルロック等の外部環境要因はアプリ単体では完全制御できないため、未確認時は処理を進めず安全側へ倒す（Fail-Closed）設計としています。
