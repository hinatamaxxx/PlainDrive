# PlainDrive 更新履歴（Changelog）

開発者：**ひなたMAX@hinatamaxxx**（英語表記：`hinatamaxxx`）  
対象 OS：Windows 11（64 ビット x64）／ 形式：非暗号化・生 Google ドライブ直接マウント専用

本ファイルは **最新バージョンを先頭（Newest-First）** に記録しています。各バージョンは **一般利用者向けの要約** と、第三者・AI 監査人向けの **変更されたモジュール・技術詳細（Changed Subsystems & Verification Evidence）** で構成されています。

- 公式 Web 版バージョン履歴：[docs/changelog.html](https://hinatamaxxx.github.io/PlainDrive/changelog.html)
- 検証設計・安全性証明の解説：[docs/verification.html](https://hinatamaxxx.github.io/PlainDrive/verification.html)
- 第三者検証・1 コマンド追試ガイド：[VERIFY.md](VERIFY.md)

---

## 1.1.12（2026-12-30）

### 利用者向け要約（Highlights）
- **Windows 11「Windows Update」風インライン更新 UX**：モーダルダイアログを廃し、画面上部 56px 固定高バナー（全状態でボタン位置ずれ `0.0 px`）で更新確認・ライブ進捗・`最終確認: YYYY/MM/DD HH:mm`・アプリ内更新完了バナー（`✓ バージョン X.Y.Z に更新しました`）を表示。権限が許す環境では `IStoreContext3` によりサイレント取得・適用し 2 段階 OS ポップアップを解消します。
- **2 端末同時編集・削除競合・255 文字ファイル名境界のデータ保護強化**：Google ドライブ側での複数端末同時上書き時に旧リビジョンを競合コピー退避（無通知上書きゼロ）、空フォルダー削除直後に別端末がファイルを足した場合の自動復帰（`UntrashAsync`）、HTTP 429/5xx リトライ前の版・名前・親フォルダー再検証、255 UTF-16 文字境界と絵文字（サロゲートペア）対応の重複名／競合コピー名調整、Windows 長パス（`longPathAware`）および Store 全 12 言語マニフェストに対応。
- **仮想 USB ドライブ（`Z:`）Store MSIX カスタムボリュームアイコン ＆ 安定性向上**：MSIX の `HKCU` レジストリ仮想化を回避しつつディスク書き込み 0 バイト・ワイルドカード一覧汚染なしで仮想 USB ドライブにカスタムアイコンを表示。未送信保存通知・メモリ書き込み排他・キャッシュ上限管理・大文字小文字リネーム保護（専用エクスプローラーの `F2` `Report.pdf` → `report.pdf` 自己衝突除外を含む）を改善しました。
- **抜本的な検証基盤の再設計（Zero-Loophole Mechanical Verification Overhaul）**：実 C# コードに対する Roslyn デュアル構成（`DEFAULT` + `STORE_BUILD`）CFG 支配・データフロー静的検証（**37 変異サボタージュ自己証明**）、全本番メソッド分割台帳監査、Lean 4.37.1 公開証明の **純粋数学・データ安全コア 11 モジュール** への精鋭化、実バイナリ `Kill-9` 強制終了・更新復帰検証を導入しました。

### 変更されたモジュール・技術詳細（Changed Subsystems & Verification Evidence）
- **2 端末同時編集・削除競合・リトライ安全境界**：
  - `src/CryptDrive/Vault/PassthroughDriveBackend.cs`, `src/CryptDrive/Vault/IVaultStorage.cs`, `src/CryptDrive/Vault/DriveBackendFactory.cs`, `src/CryptDrive/Google/DriveApi.cs`
  - 2 端末同時上書き時に `revisions.list` で直前リビジョンを検出して競合コピーへ退避（サイレント上書き防止）。空フォルダー削除直後の別端末追加を検知した際の `UntrashAsync` 救済、置換ロールバック強化、および HTTP `429` / `5xx` 再試行直前の `beforeRetry` 版番・名前・親フォルダー再検証を実装。
- **255 UTF-16 文字境界・サロゲートペア・長パス・12 言語マニフェスト対応**：
  - `src/CryptDrive/Vault/DriveNameCodec.cs`, `src/CryptDrive/Upload/TransferQueue.cs`, `src/CryptDrive/app.manifest`, `src/CryptDrive/CryptDrive.csproj`, `src/CryptDrive/StorePackage/AppxManifest.xml`
  - 255 UTF-16 コード単位境界でのエスケープ名・重複分離 ` (~id)`・競合コピーサフィックス付与を Unicode スカラー安全（サロゲートペア非分断）にクランプし全単射性を維持。`app.manifest` へ `longPathAware` を宣言し、Store MSIX マニフェストを全 12 言語対応へ更新。
- **Cloud Files API（標準モード）＆ 仮想 USB ドライブ（Dokan v2）堅牢化**：
  - `src/CryptDrive/Windows/CloudFilesProvider.cs`, `src/CryptDrive/Windows/FileHandles.cs`, `src/CryptDrive/Windows/LockedExplorerFolder.cs`, `src/CryptDrive/Windows/ShellSyncRootRegistration.cs`
  - `CfGetPlaceholderInfo`（`CF_PLACEHOLDER_BASIC_INFO`）による実 NTFS `USN` 比較、版番・`ObjectId` 束縛の `FetchDataAsync` ハイドレーション、`0/0` タイムスタンプ変化のみのプレースホルダー `IN_SYNC` 復旧と部分ダーティ状態の厳密分離、大文字小文字リネーム保護、リンク境界チェックを強化。
  - `src/CryptDrive/Windows/DokanUsbDriveProvider.cs`, `src/CryptDrive/Windows/AppIcon.cs`
  - 遅延 RAM 競合コミット失敗時の `RecordSaveFailureAndNotify` 発火保証、`RamCommitting` メモリ計上とオープンハンドル読み取り可視性の整合、通常・大文字小文字リネーム双方での `boundSourceObjectId` 無条件検証、キャッシュ上限管理、および RAM 上の合成 `\autorun.inf`＋`\.plaindrive-volume.ico`（ディスク書き込み 0 バイト・一覧非表示）による Store MSIX 仮想 USB カスタムボリュームアイコンを実装。
- **Windows Update 風インライン更新 UX ＆ 専用エクスプローラー改善**：
  - `src/CryptDrive/Windows/StorePackageUpdater.cs`, `src/CryptDrive/Windows/WinRt.cs`, `src/CryptDrive/Upload/CryptDriveWindow.Store.cs`, `src/CryptDrive/Upload/AppSettings.cs`, `src/CryptDrive/Upload/CryptDriveWindow.Settings.cs`
  - 56px 固定高トップバナー、`StorePackageUpdateStatus`（48 バイト WinRT 構造体）による実ダウンロード進捗表示、`IStoreContext3` サイレント取得・適用、最終確認日時の永続化、更新後初回起動の完了バナーを実装。
  - `src/CryptDrive/Explorer/VaultExplorerWindow.Operations.cs`, `src/CryptDrive/Windows/VaultFilesInUse.cs`, `src/CryptDrive/Windows/TrayApplication.cs`, `src/CryptDrive/Program.cs`
  - 専用エクスプローラーでの `F2` 大文字・小文字リネーム（例：`Report.pdf` → `report.pdf`）時の自己衝突除外、再起動後も残存する一時展開コピーの使用中検知強化、`StartupRegistration.ReadAsync()` 非同期化、非ブロッキングなクリップボード再試行を実装。
- **検証基盤の再設計（Verification Overhaul）**：
  - `formal/` を UI 定数・UI フラグの 2 モジュールを除いた **11 の純粋数学・データ安全 Lean 4.37.1 モジュール**（コア仕様 9 モジュール＋`EmitGoldenVectors.lean`＋`VerifyAll.lean`）へ精鋭化し、UI 寸法・視覚契約は実 WPF ウィンドウ描画テストへ完全一本化。
  - Roslyn デュアル構成（`DEFAULT` + `STORE_BUILD`）CFG 支配・`ISymbol`/メンバーパス束縛データフロー静的検証（`await` 分断・ハンドル閉鎖後の TOCTOU 失効検査を含む、**37 変異サボタージュで検証**）、全本番メソッド分割台帳監査、実バイナリ `Kill-9` 強制終了・更新復帰検証を整備。

---

## 1.1.11（2026-12-29）

### 利用者向け要約（Highlights）
- **標準モード（Cloud Files API）の未送信ローカル編集ファイル保護を強化**：ドライブ解除や同期フォルダー整理時に、`CfGetPlaceholderInfo` で部分同期・未同期（ダーティ）プレースホルダーを厳密判定し、未送信のローカル編集ファイルや 0 バイト編集ファイルの誤削除を防止。
- **クラウド削除・置換の親フォルダー（`ParentId`）・種別・コピーロールバック所有権検証**：ごみ箱移動・置換直前に `ParentId` とファイル／フォルダー種別一致をライブ照合し、コピー中断時のロールバック所有権検証も強化。
- **仮想 USB ハンドルの `ObjectId` 束縛 ＆ F2 リネーム時の誤移動防止**：Dokan ハンドル操作の `ObjectId` 束縛を強化し、専用エクスプローラーで `F2` 名前変更中に `Alt+↑` / `Alt+←` / `Alt+→` が誤爆しないようブロック。

### 変更されたモジュール・技術詳細（Changed Subsystems & Verification Evidence）
- `src/CryptDrive/Windows/CloudFilesProvider.cs`, `src/CryptDrive/Windows/FileHandles.cs`, `src/CryptDrive/Windows/LockedExplorerFolder.cs`, `src/CryptDrive/Upload/LocalCleanup.cs`：`CfGetPlaceholderInfo` による `0` バイト／部分同期ダーティプレースホルダーの非削除保証を徹底。
- `src/CryptDrive/Vault/PassthroughDriveBackend.cs`, `src/CryptDrive/Vault/IVaultBackend.cs`, `src/CryptDrive/Google/DriveApi.cs`：ライブ `ParentId`／種別一致検証とコピーロールバック所有権検証を実装。
- `src/CryptDrive/Windows/DokanUsbDriveProvider.cs`, `src/CryptDrive/Explorer/VaultExplorerWindow.cs`, `src/CryptDrive/Explorer/VaultExplorerWindow.Operations.cs`：ハンドル `ObjectId` 束縛と `F2` 改名中のグローバルナビゲーション遮断を実装。
- `formal/LicenseAndSisterKeyContract.lean`, `formal/VerifyAll.lean`：検証ベクターを更新。

---

## 1.1.10（2026-12-28）

### 利用者向け要約（Highlights）
- **VFS・Dokan・パススルーのデータ安全ハードニング ＆ 0 バイト読取最適化**：同期・キャッシュ・パススルー読み書きの競合箇所を一掃し、静的解析による並行ハザード 0 件を達成。
- **4 層テスト分類の整備**：検証テストを 4 階層（`Gate` / `Deep` / `LiveOs` / `Smoke`）へ明確に分類し、ヘッドレス CI での Dokan テスト再現性を向上。

### 変更されたモジュール・技術詳細（Changed Subsystems & Verification Evidence）
- `src/CryptDrive/Vault/PassthroughDriveBackend.cs`, `src/CryptDrive/Vault/DriveNameCodec.cs`, `src/CryptDrive/Vault/DriveBackendFactory.cs`, `src/CryptDrive/Windows/DokanUsbDriveProvider.cs`, `src/CryptDrive/Windows/CloudFilesProvider.cs`, `src/CryptDrive/Windows/SyncState.cs`：0 バイト読み取り最適化、並行ハザード解消、キャッシュ協調の堅牢化を実施。
- `src/CryptDrive/Google/DriveApi.cs`, `src/CryptDrive/Google/GoogleAccounts.cs`, `src/CryptDrive/Google/GoogleAuth.cs`, `src/CryptDrive/Windows/TrayApplication.cs`, `src/CryptDrive/Windows/TransferStatusWindow.cs`, `src/CryptDrive/Explorer/VaultExplorerWindow.Operations.cs`：複数アカウント・転送・UI 境界の整理を実施。

---

## 1.1.9（2026-12-28）

### 利用者向け要約（Highlights）
- **初回起動でメイン画面へ直行 ＆ 全 5 タブ常時操作可能**：体験版の上部案内バーに購入・復元・接続設定ウィザード導線を整理し、OAuth 未設定時の購入前確認ダイアログを追加。
- **12 言語 Microsoft Store 掲載情報 ＆ 60 枚のローカライズスクリーンショット整備**：全 12 言語の Store 掲載と Windows Server 2025 上での Cloud Files プレースホルダー・オプロック再オープン対応、公開検証キット同梱を完了。

### 変更されたモジュール・技術詳細（Changed Subsystems & Verification Evidence）
- `src/CryptDrive/Upload/CryptDriveWindow.cs`, `src/CryptDrive/Upload/CryptDriveWindow.Vaults.cs`, `src/CryptDrive/Upload/CryptDriveWindow.Store.cs`：メイン画面直行オンボーディング、永続ウィザードフレーム、ソフト購入前 OAuth 確認を実装。
- `src/CryptDrive/Windows/CloudFilesProvider.cs`, `src/CryptDrive/Windows/SyncRootManager.cs`, `src/CryptDrive/Vault/PassthroughDriveBackend.cs`, `src/CryptDrive/Windows/TrayApplication.cs`：Windows Server 2025 での `CfConvertToPlaceholder` / `CfSetPinState` 後の同一性検証付きオプロック再オープン、および USB 切替時の SyncRoot クリーンアップ直列化を実装。
- `formal/` 全モジュール・`golden-vectors.json` を公開検証キットへ同梱し、GitHub Actions（`verify.yml`）の Lean 4.37.1 カーネル監査と非スキップ監査を強制。

---

## 1.1.8（2026-12-23）

### 利用者向け要約（Highlights）
- **Fluent WPF 単一基盤の統一 ＆ 12 言語 UI 完全解禁**：全 12 言語の UI 表示と姉妹アプリ間 OAuth 接続キー共有に対応。
- **2 フェーズ Cloud Files・仮想 USB・MD5 照合・Google Docs `.url` 保護の根治**：親 ID 束縛・`SyncState` 競合・`DriveNameCodec` 重複分離・Google ドキュメント `.url` 誤削除境界を根治し、第三者追試ガイド `VERIFY.md` と `ZeroGapModelCheckingAndDstTests`（BFS／DST／サボタージュ自己証明）を公開。

### 変更されたモジュール・技術詳細（Changed Subsystems & Verification Evidence）
- `src/CryptDrive/Vault/PassthroughDriveBackend.cs`, `src/CryptDrive/Vault/DriveNameCodec.cs`, `src/CryptDrive/Windows/DokanUsbDriveProvider.cs`, `src/CryptDrive/Windows/CloudFilesProvider.cs`, `src/CryptDrive/Windows/SyncState.cs`：Dokan 親 ID 束縛・MD5 検証・Google Docs `.url` 読み取り専用境界・`SyncState` 競合・冗長 `bool` フラグ削除を実施。
- `src/CryptDrive/Upload/CryptDriveWindow.Account.cs`, `src/CryptDrive/Upload/CryptDriveWindow.Settings.cs`, `src/CryptDrive/Upload/CryptDriveWindow.Store.cs`, `src/CryptDrive/Upload/CryptDriveWindow.Vaults.cs`, `src/CryptDrive/Upload/Dialogs.cs`, `src/CryptDrive/Localization/*.json`：Fluent WPF 統一・12 言語 UI 解禁・姉妹 OAuth 共有を実装。
- `VERIFY.md`・`tests/CryptDrive.Tests/ZeroGapModelCheckingAndDstTests.cs` を導入。

---

## 1.1.7（2026-12-21）

### 利用者向け要約（Highlights）
- **Microsoft Store 製品版アドオン（`FullLicense` `9NZNNJ04829M`）紐づけ ＆ 公式サイト 12 言語公開**：公式サイトと 9 本の実践ガイドを 12 言語へ展開し、Microsoft Store 配信状態へ切替。
- **パススルー生ファイル耐性 ＆ 状態機械の大規模簡素化（-1,755 行）**：暗号化由来の不要コード・旧切断コードを除去し、親フォルダー移動・重複置換エッジケースの保護と Dokan 親消失時のルート退避を実装。

### 変更されたモジュール・技術詳細（Changed Subsystems & Verification Evidence）
- `src/CryptDrive/AppBrand.cs`, `src/CryptDrive/Windows/StoreLicense.cs`, `src/CryptDrive/Windows/StorePackageUpdater.cs`：`FullLicense` アドオン ID（`9NZNNJ04829M`）の紐づけと Store 検証を整備。
- `src/CryptDrive/Vault/PassthroughDriveBackend.cs`, `src/CryptDrive/Windows/CloudFilesProvider.cs`, `src/CryptDrive/Windows/DokanUsbDriveProvider.cs`, `src/CryptDrive/Explorer/VaultExplorerWindow.Operations.cs`：Cloud Files / Dokan 状態機械統合、リパースポイント保護、親移動・重複置換エッジケース保護を実装。
- `tests/CryptDrive.Tests/DocsCodeTruthInvariantTests.cs` を導入。

---

## 1.1.5 初版公開（2026-12-20）

### 利用者向け要約（Highlights）
- **PlainDrive 初版公開（Microsoft Store ID `9NVXQS885BFS`）**：Windows 11（64 ビット）向けに、Google ドライブ（マイドライブ全体）を暗号化せずそのままの形式で「仮想 USB ドライブ モード（`D:`〜`Z:`・Dokan Library v2 別途導入・ローカル SSD 消費 0 バイト）」または「標準モード（追加ドライバー不要の Cloud Files API）」で直接マウントできるアプリを初版公開。
- **1 アカウント＝マイドライブ全体常時マウント ＆ 複数アカウント同時対応**：設定不要・オフラインで動作するアプリ内蔵デモドライブ（`InMemoryDemoDriveBackend`）、rclone 定石準拠の可逆ファイル名コーデック（`DriveNameCodec`）、`fileId` 固定の重複名解決、1 MiB スライディング先読みストリーミング、ごみ箱移動限定削除（完全削除なし）、Google ドキュメント `.url` 読み取り専用保護を搭載。

### 変更されたモジュール・技術詳細（Changed Subsystems & Verification Evidence）
- `src/CryptDrive/Vault/PassthroughDriveBackend.cs`, `src/CryptDrive/Vault/DriveNameCodec.cs`, `src/CryptDrive/Vault/InMemoryDemoDriveBackend.cs`, `src/CryptDrive/Vault/DriveBackendFactory.cs`：非暗号化パススルーエンジン、可逆ファイル名コーデック、1 MiB スライディング先読み、内蔵デモドライブを実装。
- `src/CryptDrive/Windows/DokanUsbDriveProvider.cs`, `src/CryptDrive/Windows/CloudFilesProvider.cs`, `src/CryptDrive/Google/DriveApi.cs`, `src/CryptDrive/Google/GoogleAuth.cs`：HTTP/1.1 アップロード隔離、仮想 USB `Cleanup` 64 MiB RAM 保存救済、BYOK OAuth（`127.0.0.1`＋PKCE `S256`＋DPAPI）を実装。
- `src/CryptDrive/Explorer/VaultExplorerWindow.cs`, `src/CryptDrive/Upload/CryptDriveWindow.cs`, `src/CryptDrive/Windows/StorePackageUpdater.cs`：PlainDrive 専用エクスプローラー、1 アカウント全体マウント UI、Store インアプリ更新基盤を実装。
