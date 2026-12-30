# PlainDrive の内部構造

PlainDrive は、Google アカウント全体のストレージ（マイドライブ全体）を暗号化せずそのままの形式で、Windows 11 の **仮想 USB ドライブ（Dokan Library v2）** または **Windows エクスプローラー標準統合（Cloud Files API）** および **内蔵エクスプローラー（WPF Fluent 2）** から直接マウント・操作するクライアントアプリです。

このノートは、その内部設計を読むエンジニア向けの技術メモです。ファイルパスはアプリ本体のソースルートからの相対パスで示します。

---

## 全体像（デュアルマウント・パススルー構成）

```text
  仮想 USB ドライブ (D:〜Z:)         Windows エクスプローラー         PlainDrive エクスプローラー (WPF)
         │ Dokan v2 コールバック            │ cldapi コールバック                 │
         ▼                                 ▼                                    ▼
  Windows/DokanUsbDriveProvider.cs   Windows/CloudFilesProvider.cs     Explorer/VaultExplorerWindow.cs
         │                                 │                                    │
         └────────────────────────┬────────┴────────────────────────────────────┘
                                  ▼
                   Vault/DriveBackendFactory.cs (IVaultBackend / IVaultFileSystem)
                                  │  Windows パス（NFC 正規化済み）
                                  ▼
                   Vault/PassthroughDriveBackend.cs  +  Vault/DriveNameCodec.cs
                                  │  Google Drive fileId / 生ファイル名
                                  ▼
                   Google/DriveApi.cs  ──HTTPS (TLS)──▶  Google Drive API v3
```

ポイントは、**暗号化層・ローカルキャッシュ中間層・開発者サーバーを一切持たず**、単一プロセスから Google Drive API v3 へ直接ストリーミング接続していることです。

---

## 1. パススルーエンジンとファイル名コーデック（`Vault/`）

### 1.1 rclone 定石準拠の可逆ファイル名コーデック（`Vault/DriveNameCodec.cs`）

Google ドライブは Windows で禁止されている文字（`\ / : * ? " < > |`、制御文字、末尾の `.` や空白、`CON`・`NUL`・`COM1` 等の予約デバイス名）や Unicode NFD（Mac からのアップロード等）を含むファイル名を許容します。

`DriveNameCodec` はエスケープ文字 `Quote`（`U+201B` `‛`）を用いた厳密な全単射マッピング（`ToDriveName(ToWindowsName(s)) == s`）を実装しています。

- **ディレクトリ解決時の NFC 正規化（`ResolveDirectoryItems`）**：Google ドライブから返された名前を `ToWindowsName` で変換した直後に `NormalizationForm.FormC` へ正規化してから重複解決を行うため、Mac 由来の NFD 日本語ファイル名も Windows パスと確実に一致します（`Item.Name` は Google ドライブの生の名前を保持）。
- **非正規名の拒否（`IsCanonicalWindowsName`）**：ローカルから孤立した未エスケープの `‛` を含む名前が作成された場合、往復変換が一致しない非正規名として新規作成・アップロードを拒否し、重複アップロードのループを防ぎます。
- **同名重複の決定的分離**：Google ドライブの同一フォルダーに同名アイテムが複数存在する場合、作成日時（`CreatedUtc`）と `Id` の昇順で最古の 1 件に元の名前を与え、2 件目以降に ` (~<fileId先頭8文字>)` を付与して衝突なく分離します。別フォルダーへの移動・コピー時に名前を変更していない場合は元の `Item.Name` を復元します。
- **Google Workspace Web 専用アイテムの `.url` 化**：設定 `ShowGoogleDocsShortcuts` がオンのとき、`application/vnd.google-apps.*`（フォルダー・Drive ショートカット除く）を読み取り専用の `.url` インターネットショートカットとして仮想公開します。URL は `https://` のみを許可し、内蔵エクスプローラーでは非 `https://` の `.url` を `ShellExecute` せず確実にブロックします。

### 1.2 ストリーミング読み書き・変更フィード（`Vault/PassthroughDriveBackend.cs`）

- **1 MiB スライディング先読み読み取り（`PassthroughReadSession`）**：HTTP `Range` リクエストによる直接読み取り＋1 MiB 先読みバッファーで、大容量動画のシーク再生を低レイテンシーかつローカル SSD 消費 0 バイトで実現します。
- **0 バイトローカル SSD ストリーミングアップロード**：シーク可能ストリーム（専用エクスプローラーの `TransferQueue.PausingStream` も `CanSeek`/`Position`/`Seek` を透過委譲）は中間バッファなしで正確な `X-Upload-Content-Length` 付きの直接送信を行い、非シーク可能ストリームは 5 MiB + 1 B まで RAM バッファリング後に `multipart` または 16 MiB チャンクの `resumable` アップロードへ直結します。小ファイル（`<= 5 MiB`）の応答ロスト再照合ではごみ箱項目を除外し、同一平文上書き時の版前進（`priorItem`）と新規作成時の既存 ID 除外（`preExistingIds`）を検証します。
- **サーバーサイド 0 バイト移動・コピーおよび直近確定メタデータ最適化**：移動は `PATCH files/{id}?addParents=…&removeParents=…`、コピーは `POST files/{id}/copy` で完了します（フォルダーコピー時は `ShowGoogleDocsShortcuts` のオン／オフに関係なく配下の Google ドキュメント等もコピー対象に含めます）。重複分離（`IsDisambiguated`）のない単一ファイルが直近 `< 2,000 ms` 以内（`ConfirmedAtTick` / `ListedAtTick`）に Drive API で確定済みの場合、`SetModifiedTimeAsync` と `MoveAsync` は冗長な事前 `files.get` / `files.list` を省略して `PATCH` 1 往復で実行し、応答に対する `IsTarget` 事後検証（`Id`・`Size`・`Md5Checksum`・`Trashed`・`IsFolder`）と `ListedAtTick` を保持したインプレース `_dirCache` 更新を行います。
- **変更フィード差分同期と複数インスタンス間キャッシュ協調（`ChangedDirectoriesAsync` / `DriveBackendFactory`）**：`changes/startPageToken` と `changes?pageToken=…` を用いて他端末からの変更フォルダーだけをピンポイントで無効化し、カーソルは `%LOCALAPPDATA%\PlainDrive\changes\<hash>.txt` に保存します。`DriveBackendFactory` は稼働中の `PassthroughDriveBackend` インスタンスをカーソルファイル単位で弱参照追跡しており、ドライブが Windows エクスプローラー統合（`CloudFilesProvider`）または仮想 USB ドライブ（`DokanUsbDriveProvider`）としてマウントされている間は `VaultExplorerWindow.ReadChangesAsync` がポーリングをスキップして共有カーソルの奪い合いを防ぎ、アクティブなマウント側が取得した変更バッチと `nextPageToken` を稼働中の兄弟インスタンスへブロードキャストします（`NotifySiblingChangeBatch`）。ローカルからの変更操作時も `InvalidateSiblingDirectory`（無条件の即時再検索を伴う `SearchRefreshed` は発火せず `Changed` のみを通知し、変更フォルダーが検索範囲内にあるタブのみ `ScheduleReload` の 700 ms デバウンス後に再検索）、`DokanUsbDriveProvider.InvalidateVaultDirectory`、および `CloudFilesProvider.RefreshDirectoryAsync` により `_dirCache` を即時無効化しつつ、`_idToPath` と `Index.Entries` を保持して削除・差分解決の一貫性を維持します。

---

## 2. デュアルマウント（`Windows/`）

### 2.1 仮想 USB ドライブ モード（`Windows/DokanUsbDriveProvider.cs`）

- ユーザーが別途導入するオープンソースドライバー **Dokan Library v2**（`dokan2.dll`）を `Environment.SystemDirectory` フルパス固定で動的ロードし（DLL ハイジャック対策）、`D:`〜`Z:` の任意のドライブレターにマウントします。
- 16 MiB 以下のファイルは RAM 上でランダム読み書きに対応し、10 GB 以上の大容量ファイルを含む新規シーケンシャル書き出しおよび読み取りはローカル SSD 消費 0 バイトのまま Google Drive API へ直接ストリームします。一方、**16 MiB 超過の既存ファイルに対するインプレース部分ランダム上書きには非対応（`NotImplemented`）**のため、ローカルで保存・編集してからコピーするか、標準モードを利用します。
- 既定では `CurrentSession` スコープで他ユーザーセッションからの露出を防ぎます。共有フォルダー等で `IVaultBackend.IsReadOnlyAsync`（`DriveApi.CanEditFolderAsync` の `capabilities(canEdit,canAddChildren)`、または閲覧専用デモドライブ `InMemoryDemoDriveBackend`）が読み取り専用と確定した場合は、`DokanOptions.WriteProtection` を自動付与して読み取り専用としてマウントします。
- **`Cleanup` 保存失敗時の 64 MiB 上限インメモリ保留・自動再送・競合別名保存**：`Dokan` の `Cleanup` は `void` でアプリへ失敗を返せないため、16 MiB 以下の完全 RAM 編集（`_pipe is null && !IsFaulted && IsDirty`、削除予約・未完成事前予約を除く）がコミット失敗した場合は合計 64 MiB 上限の RAM 保留キュー（`PendingSave`、ローカルディスク書き出し厳禁、全解放経路で `CryptographicOperations.ZeroMemory` によるゼロ埋め・RAM 拡張時も旧バッファーをゼロ埋め）へ保護します。版競合・親フォルダー消失時は直ちに 1 回フラッシュし、R3-117 SHA-256 照合で応答喪失による重複競合コピーを防止、別内容なら `ConflictNames.Free`（`DriveNameCodec.AppendSuffixBeforeExtension` 経由で禁止文字・予約デバイス名・重複分離名も常に正規 Windows 名を維持）で競合別名保存（親消失時はルート直下へ退避）します。一時通信エラー（`403 rateLimitExceeded` / `userRateLimitExceeded` 含む）や上限内の容量不足（`DriveLimitException`、`storageQuotaExceeded` は `FlushFileBuffers` 等で `DokanResult.DiskFull` 返却、`WaitBeforeRetry` バックオフ付き）・権限不足は 15 秒周期およびアンマウント直後の最終フラッシュで再試行し、未書き込み書込オープンハンドル中のパスは見送り、`A → B → A` 連続保存の順序を維持します。実データ移動中（`IsActivelyMovingData`）と待機保留を含む `IsTransferring` を分離し、待機保留が PC スリープ（`ES_SYSTEM_REQUIRED`）やドライブ切断（`LockVaultAsync` / `ConfirmAndLockAllAsync`）を妨げない設計とし、切断時の最終フラッシュ後も残った未送信分は `ActivityLog` とトレイ通知（`SaveFailedNotification`）を発火してからゼロ埋め解放します。
- **読み取り版不一致時のキャッシュ無効化と変更通知**：`ReadFile` で `StorageFileChangedException` / `StorageConflictException` を検知した場合は親フォルダーのキャッシュを即時無効化します。15 秒周期の `RefreshLoopAsync` では変更フォルダーが 16 件以下なら個別フォルダー単位、17 件以上ならルートへ集約して `SHCNE_UPDATEDIR` を通知します。
- **ドライブ文字の空き判定・`DokanException` フォールバック・マウント後アイコン登録・アンマウント通知ガード**：空きドライブ文字の列挙（`CurrentOccupiedOsDriveMask` / `CurrentOccupiedDriveMask`）では `GetLogicalDrives`・`DriveInfo.GetDrives`・プロセス内予約に加え `QueryDosDeviceW`（`ERROR_INSUFFICIENT_BUFFER` を含む）で他アプリの定義済み DOS ドライブ文字を除外し、`DokanInstanceBuilder.Build` がドライブ文字／マウントポイント競合の `DokanException`（`DriveLetterError` / `MountError` / `MountPointError`）で失敗した場合は予約を解放して次の空き文字（`Z:`→`Y:`→`X:`…）へ自動フォールバックし、ドライバー／バージョンエラー（`VersionError` / `StartError` 等）は初回で即座に失敗させます（`MountWithFallbackCore` / `IsRetryableMountCollision`）。また `RegisterDriveIcon` は `.Build` 成功後のみ実行し、アンマウント時および起動失敗ロールバック時は `IsDriveLetterCurrentlyFreeOnOs` でドライブ文字が依然として OS 上で空いていることを確認できた場合のみ `SHCNE_DRIVEREMOVED` を発火して、並走アプリ（他の仮想ドライブ アプリ同時起動）や差し替えられた物理 USB ドライブをエクスプローラーから隠す競合を防ぎます。
- **ドライブ文字ごとの非破壊エクスプローラー アイコン登録 ＆ MSIX 合成ボリュームアイコン**：`DokanUsbDriveProvider` は、仮想 USB マウント成功後に `HKCU\Software\Classes\Applications\Explorer.exe\Drives\<letter>` を検査し、既に他アプリの管理値やユーザーのカスタム値・サブキーが存在する場合は上書きせずスキップします。所有可能な場合のみ `PlainDriveManaged = 1` および `DefaultIcon` を書き込み、アンマウント時および起動時の `CleanupStaleDriveIcons`（`CurrentOccupiedOsDriveMask` 使用）では `DeleteSubKeyTree` を一切使わず、`PlainDriveManaged` と自前アイコン値のみを値単位で除去します。さらに v1.1.12 以降は Microsoft Store（MSIX）版の `HKCU` レジストリ仮想化を回避するため、仮想ドライブ直下にディスク書き込み 0 バイト・ワイルドカード一覧非表示の RAM 専用合成ファイル `\autorun.inf`＋`\.plaindrive-volume.ico` を提供し、Store 版でもカスタムボリュームアイコンを表示します。なお、SyncRoot 用 `CLSID` および URI プロトコル登録は MSIX 版では書き込み自体を行いません。
- **`FlushFileBuffers` の同期コミット／ストリーム挙動**：宣言済みバイト数がすべて揃っている場合（16 MiB 以下の RAM バッファー、または宣言 EOF に達した事前サイズ指定ストリーム）は Google ドライブへ同期コミットします。RAM 上で事前サイズ指定の書き込みが宣言 EOF に達していない間は早計なクラウド確定を行わず成功を返し、16 MiB 超過のストリーミング パイプ書き込み中はパイプ バッファーをフラッシュして進行中のアップロード失敗を伝播させつつ、EOF または `Cleanup` 前に Drive オブジェクトを早計に確定・切り詰めしません。
- **同期完了ファーストパス・インプレース `_dirCache` 更新とケース衝突／ピアハンドル保護**：`WithTimeoutHeartbeatAsync` は同期完了時（`task.IsCompleted`）に 10 秒ハートビート `Timer` やロックを確保しないゼロアロケーションのファーストパスを通ります。通常ファイル移動（`MoveFileAsync`）では、ケース衝突および PlainDrive の重複分離名（`" (~"`）が無い場合に `_dirCache` をインプレース更新（`copy.Remove` 後の再登録で `.NET Dictionary(OrdinalIgnoreCase)` の旧キー大文字小文字保持を回避）し、移動直後の `FindFiles` 追加一覧を 0 回に抑えます。また `_dirCache`・`_dirGeneration`・`_dirLocks` を `StringComparer.Ordinal`、`_activeWrites` を `ParentOrdinalLeafIgnoreCaseComparer` とし、`LookupEntryAsync` による `CanonicalParent` 正規化および `AreSameFileIdentity`（`ObjectId`＋`Ordinal` 親一致）により、大文字小文字のみ異なる兄弟フォルダー（`Foo` / `foo`）や兄弟ファイル（`Report.txt` / `report.txt`）間でのゴースト表示・誤リネーム・タイムスタンプ委譲／ハンドル汚染を防ぎます。

### 2.2 標準モード：Windows エクスプローラー統合（`Windows/CloudFilesProvider.cs`）

- 追加ドライバー不要で、WinRT の `StorageProviderSyncRootManager`（`Windows/SyncRootManager.cs` による直接 vtable 呼び出し）および `cldapi.dll`（`CfConnectSyncRoot`）を用いてエクスプローラーのナビゲーション ウィンドウへ統合します。
- SyncRoot ID は `PlainDrive!<ユーザーSID>!<ルートSHA256先頭16桁>` の形式で、複数ドライブ・複数 Google アカウントを独立して同時マウントできます。
- 仮想 Google Docs `.url` プレースホルダーには `FileAttributes.ReadOnly` を付与し、ローカル変更によるアップロード無限再試行を防ぎます。
- 切断時（`LockedExplorerFolder.HideWhileLocked`）は接続解除後にクラウド専用プレースホルダーのみを除去し、ローカルに実データを持つファイルや未送信ファイルは保護します。また `HasUnsentFiles` は SyncRoot 解除後に Windows が `ReparsePoint` を外して残す 0 バイトの `Offline | RecallOnDataAccess` クラウドスタブを未送信ローカルファイル扱いせず、仮想 USB モード移行のブロックを防ぎます。
- `CloudHydrationPolicy` により、`SearchIndexer.exe`・`MsMpEng.exe`・`prevhost.exe` 等の暗黙ハイドレーションを拒否してオンライン専用ファイルの意図しない全件ダウンロードを防ぎます。
- **見直し周回と移動フォルダー同期の堅牢化**：長い見直し周回中は 1 分周期（`ChangesInterval`）で変更フィードを途中確認し、変更フォルダーを 1 ラウンド最大 1 回まで先頭優先・未処理子孫を `_failedDirectories` へ登録します。Cloud Files 固有エラー 363（`0x8007016B`）は毎分無限再試行を抑止して 45 分全体見直しへ委譲し、ローカル移動フォルダーの追加・列挙失敗時は `_rescanChanges = 1` を立てて次周期で確実に回収します。

---

## 3. Google Drive API v3 クライアントと認証（`Google/`）

- `Google/DriveApi.cs` は `SocketsHttpHandler` / `HttpClient` 上に実装した自前クライアントで、Google SDK への依存はありません。`Base`（`https://www.googleapis.com/drive/v3` のメタデータ・`alt=media` ダウンロード）では HTTP/2 多重化（`HttpVersion.Version20` + `RequestVersionOrLower`）を維持しつつ、`UploadBase`（`https://www.googleapis.com/upload/drive/v3`）およびリザューマブルアップロードのセッション要求（チャンク `PUT`・位置確認 `PUT`・中断 `DELETE`）は `rclone` 定石に従い HTTP/1.1（`HttpVersion.Version11` + `RequestVersionOrLower`）へ隔離しています。
- **認証（`Google/GoogleAuth.cs`）**：ユーザー自身の Google Cloud デスクトップ用 OAuth クライアント JSON（`%APPDATA%\PlainDrive\google-client.json`）を使い、`127.0.0.1` 排他バインド＋CSPRNG `state`＋PKCE（`S256`）で認証します。OAuth トークンは Windows DPAPI（`CRYPTPROTECT_UI_FORBIDDEN`）で保護し `%LOCALAPPDATA%\PlainDrive\google-accounts\` に保存します。
- **MIME 解決・再試行・サーキットブレーカー**：生ファイルアップロード時は `DriveApi.ContentTypeForName` で主要拡張子の標準 IANA MIME タイプ（未知拡張子は `application/octet-stream`）を `X-Upload-Content-Type`／Multipart ボディへ設定し、メタデータ JSON の `mimeType` は未設定のまま維持して Google ドキュメントへの意図しない自動変換を防ぎます。`429` / `5xx` / `rateLimitExceeded` は指数バックオフ＋ジッター＋上限回数で再試行し、`storageQuotaExceeded` / `dailyLimitExceeded` / `downloadQuotaExceeded` は即座に `DriveLimitException` として上位へ通知します。`cannotDownloadAbusiveFile`（403）は `acknowledgeAbuse=true` で無断バイパスせず、ブラウザー版 Google ドライブでの確認を案内する明示的な `DriveApiException` を送出します。

---

## 4. ライセンス・プライバシー・UI 設計

- **ライセンス分離（`Windows/StoreLicense.cs`・`Windows/MsixPackage.cs`・`AppBrand.cs`）**：Microsoft Store 版は無料本体＋買い切り永続アドオン（`FullLicense`）の fail-closed 構成です。未購入時・失効時は `NativeUnlock.SuspendForLicense` によりメモリ上のみでドライブ接続を保留し、`settings.json` のユーザー設定（`Disconnected`）は破壊しません。
- **診断ログの匿名化（`Windows/AppLog.cs`）**：ログ出力時はドライブ名・ファイルパス・SyncRoot ID（ユーザー SID 含む）を `AppLog.Redacted` で匿名化します。
- **内蔵エクスプローラー（`Explorer/VaultExplorerWindow.cs`・`VaultExplorerWindow.Operations.cs`）**：.NET 10 WPF Fluent テーマをベースに、タブ・アドレスバー・コマンドバー・検索・進捗ウィンドウ・ステージング型の上書きコピー（`ReplaceItemAsync`）を備えます。
- **ブランド・データ完全分離（`AppBrand.cs`）**：実行ファイル名（`PlainDrive.exe`）、URI スキーム（`plaindrive://`）、カーネルミューテックス、SyncRoot プレフィックス、設定・ログフォルダー、タスクバー AUMID を一元管理しています。
- **v1.1.12 の 2 端末競合保護・255 文字境界・インライン更新 UX**：`PassthroughDriveBackend.cs` / `DriveApi.cs` に `revisions.list` 前リビジョン競合コピー退避・空フォルダー削除後 `UntrashAsync` 救済・HTTP `429`/`5xx` 再試行前 `beforeRetry` 再検証を実装。`DriveNameCodec.cs` / `TransferQueue.cs` / `app.manifest` / `AppxManifest.xml` で 255 UTF-16 文字・サロゲートペア安全クランプ、`longPathAware`、および Store 全 12 言語マニフェストに対応。`CloudFilesProvider.cs` の実 NTFS `USN` 比較・版番固定 `FetchDataAsync`、`DokanUsbDriveProvider.cs` の `RecordSaveFailureAndNotify`・`RamCommitting` 計上・無条件 `boundSourceObjectId` 検証、`VaultExplorerWindow.Operations.cs` の `F2` 大文字・小文字リネーム自己衝突除外、および `StorePackageUpdater.cs` / `WinRt.cs` / `CryptDriveWindow.Store.cs` の 56px 固定高 Windows Update 風インライン更新（`IStoreContext3` サイレント適用）を実装しています。
