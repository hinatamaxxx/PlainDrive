# PlainDrive

**PlainDrive** は、**Google ドライブをローカル SSD 消費 0 バイトの外付け `D:` / `Z:` 仮想 USB ドライブとして直接マウント**できる Windows 11（64-bit）向けの買い切りアプリです。パソコン版 Google ドライブのキャッシュ肥大化から解放され、用途に応じて**仮想 USB ドライブ モード**と**追加ドライバー不要の標準モード**をドライブごとに選べます。

> **非暗号化・生マウント専用設計**：PlainDrive は Google ドライブ上のファイルを暗号化せず、そのままの形式（Web 版やスマートフォンの Google ドライブアプリからもそのまま閲覧・共有できる状態）でマウントします。

> **製品識別（非提携の明記）**：PlainDrive は個人開発者 **ひなたMAX@hinatamaxxx** が制作した独立した Windows アプリです。Google LLC（Google ドライブ）、Microsoft Corporation（Windows / Microsoft Store）、Dokan Project（Dokan Library）、rclone プロジェクトとは一切関係ありません。

---

## 主な特徴

### 1. ドライブごとに選べる 2 つのマウント方式

- **【仮想 USB ドライブ モード（`D:`〜`Z:`・別途導入の `Dokan Library v2` 利用）】**
  - HTTP `Range` リクエスト＋メモリ（RAM）上の 1 MiB スライディング先読みバッファで直接ストリーミングするため、**ファイル本体のローカル SSD 消費 0 バイト**。256 GB / 512 GB のノート PC でも大容量動画のシーク再生や大量の写真・素材整理が軽快です。
  - 16 MB 以下の直接編集・保存および大容量ファイルの新規ストリーミングアップロードに対応します。
  - **例外条件・制約**：設定・同期状態・診断ログ等の小さな管理データ（`%APPDATA%\PlainDrive`・`%LOCALAPPDATA%\PlainDrive`）、専用エクスプローラーからのファイル一時閲覧（`%TEMP%\PlainDrive-open`）、および「PC へ保存」書き出し時はローカルストレージを使用します。また、ローカル一時ファイルを作らないストリーミング方式のため、**16 MB を超える既存ファイルの部分上書き・追記や書き込み位置を巻き戻す直接書き出し（動画編集ソフトからの直接書き出し等）には非対応**です（一度 PC 側に保存してからコピーしてください）。
  - オープンソースの `Dokan Library v2`（LGPL / MIT）はアプリ本体には非同梱であり、利用者が別途導入した場合のみ Windows システムディレクトリ（`System32`）から絶対パスで読み込みます。
- **【標準モード（Windows 11 Cloud Files API `cldapi.dll` 直結）】**
  - **追加ドライバー不要・管理者権限不要**でインストール直後から利用可能。
  - Windows エクスプローラーの左サイドバーに標準統合され、`☁`（クラウドのみ）／`✓`（この PC に保存済み）の状態アイコンと、右クリック「空き領域を増やす」によるキャッシュ解放に対応します。

### 2. Google ドライブ特有の落とし穴を防ぐ設計

- **複数アカウントの Google ドライブをそのまま同時マウント**：個人用・仕事用など複数の Google アカウントへ同時ログインし、それぞれのアカウント全体のストレージ（マイドライブ全体）を 1 画面へ集約して同時マウントできます（誤ってマイドライブのルート自体を削除・改名できない安全設計）。
- **ログイン中常時マウント ＆ 使用中ファイル安全保護**：パスワード入力や毎回の手動接続は不要で、Google アカウントへログインしていれば起動と同時に自動マウント。一覧削除やアプリ終了時には転送中データや他アプリで使用中のファイルを `FileShare.None` と Windows Restart Manager で検知し、保存前のデータ破損事故を安全に防ぎます。
- **`rclone` 定石準拠の Windows 禁止文字 全角双方向変換 ＆ 同名重複ファイルの `fileId` 分離**：`:` `/` `*` `?` 等の禁止文字や予約名を決定論的・可逆に全角変換して無限再同期ループを防止。Google ドライブ特有の同一フォルダー内同名重複も不変の `fileId` で `<名前> (~<ID先頭8文字>)<拡張子>` として分離し、別ファイルの上書き・誤削除を防ぎます。
- **Google ドキュメント等の `.url` ショートカット表示トグル**：既定は非表示。設定でオンにすると Google ドキュメント・スプレッドシート・スライド等を読み取り専用の `.url` ショートカット（安全な `https://` URL のみ許可）として表示し、ダブルクリックで既定ブラウザーから開けます。
- **サーバーサイド 0 バイト瞬間移動・複製 ＆ ごみ箱移動のみ**：同一ドライブ内の移動・名前変更・複製はダウンロード 0 バイトのメタデータ操作で完結。削除は永久削除（`files.delete`）を一切使わず Google ドライブのごみ箱移動（`trashed=true`・30 日復元可能）のみを実行します。
- **タブ付き「PlainDrive エクスプローラー」＆ リアルタイム転送速度グラフ**：各ドライブカードの「PlainDriveで開く」から開ける Windows 11 風タブ付き専用エクスプローラーと、60fps 滑らか進捗バー・速度グラフ付き転送ウィンドウを同梱。

---

## 入手方法・無料デモ体験（Microsoft Store 独占配布）

- **月額なしの完全買い切り**：個人・法人・業務利用のいずれも可能。同じ Microsoft アカウントでサインインすれば別の Windows 11 PC でも「購入を復元」で利用できます。
- **設定不要のオンメモリ無料デモドライブ**：未購入初回ウィザードで**「設定せずにデモドライブを試す」**を選ぶと、OAuth クライアント設定も Google ログインも不要で、閲覧専用のオンメモリ デモドライブをすぐに体験できます。
- **誤購入防止の購入前 OAuth 簡易確認**：ご自身の Google ドライブを使う場合は、購入前に無料の個人用 Google Cloud デスクトップ OAuth クライアント JSON（[Google API 設定ガイド](docs/google-api-setup-guide.md)・無料 Chrome 拡張 Muse を使えば約 9〜10 分）を作成し、接続確認を行えます。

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
| ログイン有効期限 | 公開ステータス「テスト中」だと 7 日 | ガイドどおり「本番環境」にすれば再ログイン不要 |
| API 利用料 | 通常利用は無料 | 請求先アカウントを登録しなければ課金なし |

---

## プライバシー・セキュリティ設計・ローカル保存先・アンインストール

- **Microsoft Store 審査・署名配布**：Microsoft Store の認定審査・自動マルウェア検査を通過し、Microsoft デジタル署名が付与された MSIX パッケージのみで配布します（野良インストーラー非配布）。
- **開発者サーバーゼロ・テレメトリゼロ**：ファイル・トークン・利用統計を開発者サーバーへ一切送信しません（セッションリプレイ・解析 SDK ゼロ）。Google ドライブのデータは利用者の PC と Google 公式 API の間で直接 HTTPS 通信します。
- **OAuth・ローカル境界保護**：OAuth ループバックは `127.0.0.1`（既定ポート `47821`）排他バインド＋CSPRNG `state`＋PKCE（`S256`）で保護され、認証完了リダイレクト先として `plaindrive://auth-complete` を使用します。Windows DPAPI トークン保護、`System32` 固定の `dokan2.dll` 読み込み、既定の `CurrentSession` マウント分離（ドライブ設定で他セッション／サービス許可時を除く）、`https://` 限定の `.url` 起動ガード、`AppLog.Redacted` 匿名化ローカルログを実装しています。
- **全ソースコード公開＆脆弱性報告窓口**：GitHub 上で全ソースコードを公開して第三者による検証を可能にし、GitHub 公式の非公開脆弱性報告窓口（[SECURITY.md](SECURITY.md)）と依存ライブラリの脆弱性監視（Dependabot / Secret Scanning）を運用しています（※外部診断会社による有償の手動セキュリティ監査は未実施です）。
- **ローカル保存先**：
  - 設定・クライアント JSON：`%APPDATA%\PlainDrive`
  - DPAPI 保護 OAuth トークン・同期状態・匿名化診断ログ（`AppLog.Redacted`）：`%LOCALAPPDATA%\PlainDrive`
  - 標準モード既定フォルダー：`%USERPROFILE%\PlainDrive`
  - 専用エクスプローラー一時閲覧：`%TEMP%\PlainDrive-open`
- **アンインストール**：Windows の「設定」→「アプリ」から削除できます。Google ドライブ上のデータはそのまま残ります。標準モードでローカル保持した `%USERPROFILE%\PlainDrive` が不要な場合は手動で削除してください。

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
