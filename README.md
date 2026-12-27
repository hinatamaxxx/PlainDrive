# PlainDrive

**PlainDrive** は、**Google ドライブをローカル SSD 消費 0 バイトの外付け `D:` / `Z:` 仮想 USB ドライブとして直接マウント**できる Windows 11（64-bit）向けの買い切りアプリです。パソコン版 Google ドライブのキャッシュ肥大化から解放され、用途に応じて**仮想 USB ドライブ モード**と**追加ドライバー不要の標準モード**をドライブごとに選べます。

> **非暗号化・生マウント専用設計**：PlainDrive は Google ドライブ上のファイルを暗号化せず、そのままの形式（Web 版やスマートフォンの Google ドライブアプリからもそのまま閲覧・共有できる状態）でマウントします。

> **製品識別（非提携の明記）**：PlainDrive は個人開発者 **ひなたMAX@hinatamaxxx** が制作した独立した Windows アプリです。Google LLC（Google ドライブ）、Microsoft Corporation（Windows / Microsoft Store）、Dokan Project（Dokan Library）、rclone プロジェクトとは一切関係ありません。

---

## 主な特徴

### 1. ドライブごとに選べる 2 つのマウント方式

- **【仮想 USB ドライブ モード（`D:`〜`Z:`・別途導入の `Dokan Library v2` 利用）】**
  - `Dokan Library v2` が導入済みの環境ではドライブ追加／自動登録時の初期選択となり、HTTP `Range` リクエスト＋メモリ（RAM）上の 1 MiB スライディング先読みバッファで直接ストリーミングするため、**ファイル本体のローカル SSD 消費 0 バイト**。256 GB / 512 GB のノート PC でも大容量動画のシーク再生や大量の写真・素材整理が軽快です。
  - 16 MiB（約 16.8 MB）以下の直接編集・保存および大容量ファイルの新規ストリーミングアップロードに対応します。
  - **例外条件・制約**：設定・同期状態・診断ログ等の小さな管理データ（`%APPDATA%\PlainDrive`・`%LOCALAPPDATA%\PlainDrive`）、専用エクスプローラーからのファイル一時閲覧（`%TEMP%\PlainDrive-open`）、および「PCへ保存…」書き出し時はローカルストレージを使用します。また、ローカル一時ファイルを作らないストリーミング方式のため、**16 MiB を超える既存ファイルの部分上書き・追記や書き込み位置を巻き戻す直接書き出し（動画編集ソフトからの直接書き出し等）には非対応**です（一度 PC 側に保存してからコピーしてください）。
  - オープンソースの `Dokan Library v2`（LGPL / MIT）はアプリ本体には非同梱であり、利用者が別途導入した場合のみ Windows システムディレクトリ（`System32`）から絶対パスで読み込みます。
- **【標準モード（Windows 11 Cloud Files API `cldapi.dll` 直結・Dokan 未導入時の既定）】**
  - **追加ドライバー不要・管理者権限不要**でインストール直後から利用可能（`Dokan Library v2` 未導入環境では既定のマウント方式として選択されます）。
  - Windows エクスプローラーの左サイドバーに標準統合され、`☁`（クラウドのみ）／`✓`（この PC に保存済み）の状態アイコンと、同期済みかつ未使用ファイルに対する右クリック「空き領域を増やす」によるキャッシュ解放に対応します。開いたファイル（接続中の `PlainDrive エクスプローラー` から開いたものを含む）、同期フォルダーへ新規保存・コピーしたファイル、および「このデバイス上に常に保持する」にしたファイルは `%USERPROFILE%\PlainDrive\<ドライブ名>` にローカル保存されます。

### 2. Google ドライブ特有の落とし穴を防ぐ設計

- **複数アカウントの Google ドライブをそのまま同時マウント**：個人用・仕事用など複数の Google アカウントへ同時ログインし、それぞれのアカウント全体のストレージ（マイドライブ全体）を 1 画面へ集約して同時マウントできます（アプリ側の固定アカウント数上限なし。仮想 USB 同時マウント数は空きドライブ文字 `D:`〜`Z:` 最大 23 文字の範囲内。誤ってマイドライブのルートそのものを削除・改名できない安全設計）。
- **ログイン中常時マウント ＆ 使用中ファイル安全保護**：パスワード入力や毎回の手動接続は不要で、Google アカウントへログインしていれば起動と同時に自動マウント。ドライブの「一覧から削除」・Google ログアウト・マウント方式切り替え時は転送中データ・未送信ファイル・他アプリで使用中のファイルがあると安全にブロックします。通知領域からのアプリ終了時は他アプリで使用中のファイルがあるとブロックし、転送が実行中の場合は確認ダイアログ（「実行中の転送も中止されます」）を表示して承認時のみ中止します（標準モードおよび `%TEMP%\PlainDrive-open` は `FileShare.None` と Windows Restart Manager で使用アプリを検知、仮想 USB モードは Dokan のオープンハンドル／書き込みセッション管理で検知）。
- **`rclone` 定石準拠の Windows 禁止文字 全角双方向変換 ＆ 同名重複ファイルの `fileId` 分離**：`:` `/` `*` `?` 等の禁止文字を対応する全角記号へ可逆変換し、元から含まれる全角記号や Windows 予約デバイス名（`CON`・`NUL` 等）はエスケープ接頭辞 `‛`（U+201B）、末尾スペースは `␠`、末尾ピリオドは `．` で区別（表示名は Unicode NFC 正規化）して無限再同期ループを防止。Google ドライブ特有の同一フォルダー内同名重複も、作成日時（`CreatedTime`）が最も古い正本（同時刻時は `fileId` 辞書順）を元の名前のまま残し、2 件目以降を不変の `fileId` で `<名前> (~<ID先頭8文字>)<拡張子>`（接頭辞衝突時は拡張／連番付与）として分離します（正本側が削除・移動・改名されると、残った重複ファイルが次回の一覧更新で元の名前に戻ります）。
- **Google ドキュメント等の `.url` ショートカット表示トグル**：既定は非表示。設定でオンにすると Google ドキュメント・スプレッドシート・スライド等を読み取り専用の `.url` ショートカット（安全な `https://` URL のみ許可）として表示し、ダブルクリックで既定ブラウザーから開けます。
- **サーバーサイド 0 バイト瞬間移動・複製 ＆ ごみ箱移動のみ**：`PlainDrive エクスプローラー` 内の同一ドライブ移動・名前変更・複製はダウンロード 0 バイトのサーバー側メタデータ操作で完結します（複製はファイル単位の `files.copy` 呼び出しとなり、フォルダー複製時は項目を順次複製して Google ドライブのショートカットや複製権限のない項目をスキップします。Windows 上の外部アプリからの読み書きコピーは通常の読み書き転送になります）。削除は永久削除 API（`files.delete`）を一切使用せず、Google ドライブのごみ箱移動（`trashed=true`）のみを行います（通常 30 日間、ごみ箱から完全削除されておらず復元権限がある場合に Google ドライブ側から復元可能）。
- **タブ付き「PlainDrive エクスプローラー」＆ リアルタイム転送速度グラフ**：各ドライブカードの「PlainDriveで開く」から開ける Windows 11 風タブ付き専用エクスプローラーと、60fps 滑らか進捗バー・速度グラフ付き転送ウィンドウを同梱。

---

## 入手方法・無料デモ体験（Microsoft Store 独占配布）

- **月額なしの完全買い切り**：個人・法人・業務利用のいずれも可能。同じ Microsoft アカウントでサインインすれば別の Windows 11 PC でも「購入を復元」で利用できます。
- **設定・ログイン不要の無料デモドライブ**：初回起動時にそのままメイン画面が開き、デモドライブカードの**「PlainDriveで開く」**から、OAuth クライアント設定も Google ログインもインターネット接続も不要で、閲覧専用のアプリ内蔵デモドライブをすぐに体験できます（外部アプリで開いた際の一時展開ファイルはウィンドウ終了時・ライセンス有効化時・次回起動時に自動整理・削除を実行します。※アプリ起動時の Microsoft Store ライセンス確認や、デモ内の `.url` ショートカットを開いた際のブラウザー表示を除く）。
- **購入前に無料で試せる OAuth 接続確認**：ご自身の Google ドライブを使う場合は、無料の個人用 Google Cloud デスクトップ OAuth クライアント JSON（[Google API 設定ガイド](docs/google-api-setup-guide.md)・無料 Chrome 拡張 Muse を使えば約 5〜10 分）を作成して接続します。設定は購入前でも購入後でも行え、購入前に「接続設定ウィザードを開く…」から無料で OAuth トークンエンドポイントでのキー確認を試せるほか、OAuth 未設定のまま「製品版を購入…」を押した場合は事前確認ダイアログで手順を案内します。

---

## 公式サイト・ドキュメント

- **公式サイト**：https://hinatamaxxx.github.io/PlainDrive/
- **Google Drive API 設定ガイド**：[Web 版](https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html) / [Markdown 版](docs/google-api-setup-guide.md)
- **サポート＆トラブル解決**：https://hinatamaxxx.github.io/PlainDrive/support.html
- **お問い合わせ・要望フォーム**：https://hinatamaxxx.github.io/PlainDrive/contact.html
- **プライバシーポリシー**：[Web 版](https://hinatamaxxx.github.io/PlainDrive/privacy.html) / [docs/privacy.html](docs/privacy.html)
- **セキュリティポリシー・脆弱性報告窓口**：[SECURITY.md](SECURITY.md)
- **仕様サマリー（llms.txt）**：[docs/llms.txt](docs/llms.txt)

---

## Google ドライブの制限

最新値は [Google Drive API の制限](https://developers.google.com/workspace/drive/api/guides/limits) をご確認ください。

| 制限項目 | 値 | PlainDrive での影響 |
| --- | --- | --- |
| アップロード量 | 1 アカウント 1 日 750 GB まで | 上限到達時は約 24 時間後に自動回復して再開可能（読み込み・移動・改名は対象外） |
| 保存容量 | Google アカウント容量（Gmail・フォトと共有） | 「アカウント」画面と通知領域パネルに空き容量を表示 |
| 最大ファイルサイズ | 1 ファイル 5 TB まで | 実用上の上限なし |
| 未検証アプリの上限 | 合計 100 ユーザーまで | 個人・家族・少人数利用では審査不要 |
| ログイン有効期限 | 公開ステータス「テスト中」だと 7 日 | ガイドどおり「本番環境」にすれば 7 日失効を回避可能（権限取り消しやトークン失効時は再ログインが必要） |
| API 利用料 | 通常利用は無料 | 請求先アカウントを登録しなければ課金なし |

---

## プライバシー・セキュリティ設計・ローカル保存先・アンインストール

- **Microsoft Store 審査・署名配布**：Microsoft Store の認定審査・自動マルウェア検査を経た Microsoft デジタル署名付き MSIX パッケージのみで配布します（Microsoft Store 公式配布・野良インストーラー非配布）。
- **開発者サーバーゼロ・テレメトリゼロ**：ファイル・トークン・利用統計を開発者サーバーへ一切送信しません（セッションリプレイ・解析 SDK ゼロ）。Google ドライブのデータは利用者の PC と Google 公式 API の間で直接 HTTPS 通信します。
- **OAuth・ローカル境界保護**：OAuth ループバックの `redirect_uri` は `http://127.0.0.1:47821`（使用中時は空きループバックポートへ自動フォールバック）に排他バインド＋CSPRNG `state`＋PKCE（`S256`）で保護し、認証完了後は `https://hinatamaxxx.github.io/PlainDrive/auth-complete.html`（またはローカル HTML フォールバック）経由で `plaindrive://auth-complete` を呼び出してアプリ画面へ戻ります。Windows DPAPI トークン保護、`System32` 固定の `dokan2.dll` 読み込み、既定の `CurrentSession` マウント分離（ドライブ設定で他セッション／サービス許可時を除く）、`https://` 限定の `.url` 起動ガードを実装しています。ローカル診断ログでは `AppLog.Redacted` に渡されたドライブ項目名・パスを `[item xxxxxxxx]` に置換（対象例外は `AppLog.Describe` で要約）して保存し、さらにアプリ内のサポート画面からコピーする際に `SanitizeDiagnosticLine` でメールアドレス・OAuth トークン・Windows SID・ユーザープロファイルパスを追加マスクします（共有時は生の `.log` ではなくアプリ内の診断コピーボタンを使用してください）。
- **全ソースコード公開＆脆弱性報告窓口**：GitHub 上で全ソースコードを公開して第三者による検証を可能にし、GitHub 公式の非公開脆弱性報告窓口（[SECURITY.md](SECURITY.md)）と依存ライブラリの脆弱性監視（Dependabot / Secret Scanning）を運用しています（※外部診断会社による有償の手動セキュリティ監査は未実施です）。
- **ローカル保存先**（※Microsoft Store 版 MSIX では Windows の仮想化により `%APPDATA%\PlainDrive` は `%LOCALAPPDATA%\Packages\hinatamaxxx.PlainDrive_5ge8cg72y6bre\LocalCache\Roaming\PlainDrive`、`%LOCALAPPDATA%\PlainDrive` は `...\LocalCache\Local\PlainDrive` 配下へリダイレクトされます）：
  - 設定・クライアント JSON：`%APPDATA%\PlainDrive`
  - DPAPI 保護 OAuth トークン・同期状態（`SyncState` は DPAPI 保護、変更フィードカーソルや一部マーカーはローカル平文）・診断ログ：`%LOCALAPPDATA%\PlainDrive`
  - 標準モード既定フォルダー：`%USERPROFILE%\PlainDrive`
  - デモドライブおよびオフラインフォールバック時の一時閲覧：`%TEMP%\PlainDrive-open`
- **アンインストール**：Windows の「設定」→「アプリ」から削除できます。Google ドライブ上のデータはそのまま残ります。標準モードを利用していた場合、事前に一覧からドライブを削除／ログアウトせずにアンインストールすると 0 バイトのプレースホルダーやローカル保持ファイルが `%USERPROFILE%\PlainDrive` に残ります（また自動整理時も未送信のローカル編集ファイルは保護のため残されます）。不要な残存フォルダーを手動削除する際は、未送信の必要なファイルが残っていないか確認・バックアップしてから削除してください。仮想 USB モード専用で運用していた場合はドライブ由来のファイルキャッシュは残りません。

---

## 開発者向け・ビルド方法・ライセンス

### 自分でビルドする場合（.NET 10 SDK が必要）

```powershell
dotnet build -c Release
dotnet test -c Release
.\Pack-StoreMsix.ps1 -AllowEmptyStoreId   # ローカル自己署名テスト用（Store 提出時は AppBrand.cs に Partner Center の Store ID を設定し、オプションを外して実行）
```

### ライセンス・免責事項

ソースコードは公開しており、誰でも閲覧・監査でき、**自分用にソースコードからビルドして使用することは個人・業務を問わず自由です**（[LICENSE.txt](LICENSE.txt)）。ビルド済みバイナリ・インストーラー・パッケージ・改変版の第三者への配布・公開・共有・販売は禁止しています。

PlainDrive は「現状のまま」（AS IS）で無保証にて提供されます。ただし、著作権者（ひなたMAX@hinatamaxxx）の故意または重大な過失による損害、および消費者契約法その他の法令により免責や責任制限が認められない場合を除き、軽過失に基づく損害賠償責任を負う場合の上限は、利用者が本ソフトウェアのライセンスに対して現実に支払った対価の額とします。重要なデータは利用者自身の責任で別の媒体にもバックアップしてください。

利用している第三者ライブラリ（`.NET Runtime / WPF / Windows Forms`、`Vanara`、`GitHub Octicons`、`DokanNet`、`LTRData.Extensions`）の著作権表示・MIT License 条項、Microsoft Store 自己完結パッケージ同梱の Windows ネイティブランタイムバイナリ（`coreclr.dll`・`Microsoft.DiaSymReader.Native.amd64.dll`・`PresentationNative_cor3.dll`・`vcruntime140_cor3.dll`・`wpfgfx_cor3.dll`・`D3DCompiler_47_cor3.dll`）に関する Microsoft 再配布ライセンス（`Microsoft .NET Library License` / `Microsoft Windows SDK License`）および同梱の `DOTNET-RUNTIME-THIRD-PARTY-NOTICES.TXT`、ならびに仕様参照先は [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) をご覧ください。
