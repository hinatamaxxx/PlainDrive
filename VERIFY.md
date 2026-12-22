# PlainDrive 第三者検証・監査ガイド（Don't Trust, Verify）

開発者：**ひなたMAX@hinatamaxxx**

PlainDrive は「開発者の説明を信じる」のではなく、**利用者自身と手元の AI（Claude / ChatGPT / Gemini 等）が公開ソースコード・自動検証（GitHub Actions）・実テストを直接確認できること**を前提に設計しています。

---

## 1. 手元の AI で第三者監査する（敵対的監査コピペ用プロンプト）

このリポジトリをお使いの AI（Claude Code / ChatGPT / Gemini 等）に読み込ませ、以下のプロンプトをそのまま貼り付けて監査できます。

> **コピペ用プロンプト**
>
> ```text
> あなたは独立したセキュリティ・ファイルシステム監査人です。
> この PlainDrive リポジトリのソースコード（src/）とテスト（tests/）を敵対的視点で直接検査し、開発者の主張に嘘や抜け穴がないか検証してください。
>
> 特に以下をコード上の根拠（ファイル名と行番号）付きで報告してください：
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
- `formal/` に純粋数学証明モジュール（`*.lean`）が同梱されている場合、同ワークフローで Lean 4.37.1 による証明検証も自動実行されます。

---

## 3. 検証範囲と誠実な境界（Fail-Closed 前提）

### コードと自動テストで客観担保していること
- **直接通信とローカル完結**：通信先はユーザーが設定した自身の Google API クライアント経由の Google ドライブ API（および Store 版の Microsoft Store ライセンス確認）のみ。開発者サーバーは存在しません。
- **ゴミ箱移動の強制**：`ArchitectureInvariantTests` により、Google ドライブへの恒久削除（`files.delete`）およびカスタム `appProperties` の混入を機械的に禁止しています。
- **セッション固定の重複名解決（fileId 束縛）**：Google ドライブ特有の同名ファイル・フォルダー衝突は `DriveNameCodec` と `PassthroughDriveBackend` により `fileId` 単位でセッション中固定され、エディタの原子的保存（名前変更＋新規作成）でも別ファイルへ昇格上書きしません。
- **アップロード整合性検証**：アップロード完了後にサイズ・MD5 チェックサム・保存先親フォルダーを照合し、不一致時はエラーとして切り取り元ファイルを保護します。
- **Google ドキュメント `.url` 保護**：Google ドキュメント／スプレッドシート／スライドの `.url` ショートカットは読み取り専用であり、PlainDrive の専用エクスプローラー・仮想 USB ドライブ・Cloud Files 同期フォルダーのすべてから削除・切り取りを拒否します。
- **未送信 RAM データの保護**：仮想 USB ドライブ（Dokan v2）で回線断や容量制限により未送信となった編集データは RAM に保持しつつ即座に通知し、アプリ終了・ドライブ削除・ログアウト前に 3 秒の即時再送を試みたうえで明示的な確認ダイアログを表示します。
- **決定論ステートマシン総当たり＆実 WPF 描画検証**：`ZeroGapModelCheckingAndDstTests`・`DeterministicStateMachineFuzzTests`・`UiVisualParityFormalTests`・`FullStackGuiAndGlueVerificationTests` により、非同期競合と UI レイアウト・ダイアログボタン配置を機械検証しています。

### OS・外部環境に依存する境界（事前にご理解いただく点）
- **非暗号化・生 Google ドライブ専用**：PlainDrive は暗号化を行わない生マウント専用アプリです（ローカル暗号化保管庫が必要な場合は姉妹アプリ CryptDrive をご利用ください）。
- **Dokan v2 ドライバー**：仮想 USB ドライブ機能にはユーザー別途導入の Dokan v2（LGPL / MIT）が必要です（PlainDrive 本体には同梱していません）。
- **Windows カーネル／Google ドライブ側の外部要因**：OS の強制電源断、ネットワーク障害の長期継続、Google 側アカウント停止や API クォータ制限、他社セキュリティソフトによるファイルロック等の外部環境要因はアプリ単体では完全制御できないため、未確認時は処理を進めず安全側へ倒す（Fail-Closed）設計としています。
