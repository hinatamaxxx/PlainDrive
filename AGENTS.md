# PlainDrive 導入ガイド（AI エージェント向け / AGENTS.md）

この文書は、Claude・Codex・Antigravity などの AI エージェントが利用者と一緒に PlainDrive を導入するための仕様書です。利用者はリポジトリを渡して次のように依頼します。

> このリポジトリの PlainDrive を導入して。

エージェントはこの手順に沿って自律的に進めます。ただし「確認してから実行すること」に該当する場面では必ず事前に承認を得て、「利用者が行うこと」の場面では止めて利用者へ引き継いでください。

Google Cloud の画面構成は頻繁に変わります。ボタンの位置ではなく**最後にそろっているべき状態**をゴールにし、画面が異なるときは推測せず公式ドキュメントで確認してから進めてください。

---

## 進め方のルール

### エージェントが自律的に進めてよいこと

- 環境と状態の調査（OS バージョン、プロセス、`PlainDrive.exe status`、`gcloud` の有無、Dokan Library v2 導入有無など）
- 公式ドキュメント・手順ページの案内
- Google Cloud コンソールでの設定操作（ブラウザー操作ツールがあり、利用者が対象アカウントへログイン済みの場合）
- ダウンロード済み JSON の登録（`PlainDrive.exe register-google`）
- 導入完了の確認と結果報告

### 実行前に必ず利用者へ確認すること

- 使用する Google アカウント（アカウント全体のマイドライブをマウントします）
- Google Cloud プロジェクトを新規作成するか既存を使うか（新規の場合はプロジェクト ID と名前）
- OAuth 公開ステータスを「本番環境」へ切り替えること（テスト中のままだと 7 日でログインが切れます）
- ソフトウェアの購入・インストール（Microsoft Store からの PlainDrive 購入・インストール、仮想 USB モード用の Dokan Library v2、`gcloud` など）
- マウント方式の選択（仮想 USB ドライブ `D:`〜`Z:`／標準 Cloud Files モード）
- 任意設定（Google ドキュメント等の `.url` ショートカット表示、Windows サインイン時の自動起動など）
- ファイルの削除（ダウンロードした JSON キーの削除を含む）

### 原則として利用者本人が行うこと

次の場面では作業を止め、利用者本人に操作を依頼します。

- Microsoft Store でのサインイン・購入・インストール
- Google アカウントへのログイン、パスワード入力、2 段階認証
- 利用規約やポリシーへの同意（Google Cloud 初回同意、Google API ユーザーデータポリシーなど）
- PlainDrive の「Google にログイン」と同意画面（「詳細」→「CryptDrive / PlainDrive（安全ではないページ）に移動」→「Google ドライブ権限にチェックして次へ」）
- Windows のユーザーアカウント制御（UAC）の承認（Dokan Library v2 導入時など）

※ 内容と結果を明示したうえで、利用者からその操作を明示的に委任された場合のみ代行できます（許可はその 1 回限り）。購入操作やパスワード入力などツール・ポリシー上代行できない操作は常に利用者へ返します。代行時であっても、シークレットをチャットやログへ書き出してはいけません。

### 禁止事項（絶対にしてはいけないこと）

- Microsoft Store での購入操作を代行すること
- `client_id`・`client_secret`・OAuth トークンをチャット、ログ、スクリーンショット、GitHub へ出力すること
- `https://www.googleapis.com/auth/drive` 以外のスコープ（Gmail、カレンダーなど）を追加すること
- 請求先アカウント（支払い方法）を登録すること、割り当て引き上げを申請すること
- OAuth 公開ステータスを「テスト中」のまま終えること
- ドライブやアカウントの削除（「一覧から削除する…」「アカウントを削除…」）や Google ドライブ上のデータ上書きを無断で行うこと
- 開発用の実験機能（`PLAINDRIVE_EXPERIMENTAL=1`）を提案・有効化すること

---

## ステップ 1：現在の状態を調べる

1. **OS の確認**：Windows 11（64 ビット版）であることを確認します。
2. **インストール有無の確認**：公式配布の Microsoft Store 版は `Get-AppxPackage -Name hinatamaxxx.PlainDrive` で確認でき、ターミナルから `PlainDrive.exe`（パッケージ実行エイリアス）で呼び出せます。
3. **状態の取得**：出力は UTF-8 のため、Windows PowerShell 5.1 では先にエンコーディングを設定してパイプで受け取ります。

```powershell
[Console]::OutputEncoding = [Text.Encoding]::UTF8
PlainDrive.exe status | Out-String
```

| 出力行 | 意味 |
| --- | --- |
| `package: Microsoft Store (MSIX, …)` | Microsoft Store 版が導入済み |
| `edition: full (…)` | 製品版ライセンスが有効（全機能利用可） |
| `transport: Google Drive API (own client, project …)` | 自分の Google OAuth 接続キー（JSON）でログイン済み（ステップ 3・4 は省略可） |
| `google-client: yes (project …)` | 自分の Google OAuth 接続キー（JSON）が登録済み |
| `google-sign-in: yes` | Google へログイン済み |
| `- google-account: <メール>: Active` | 登録済みの各 Google アカウントと状態（`Active`＝ログイン中、`NeedsReauth (…)`＝再ログインが必要など） |
| `drives: N` | 登録済みのドライブ数と一覧 |

すでに完了しているステップは飛ばし、残りの手順だけを進めます。

---

## ステップ 2：PlainDrive を入れる

利用者の承認を得てから進めます。公式配布は **Microsoft Store** です。ビルドは不要で、管理者権限も要らず、.NET ランタイムも同梱され、更新は Microsoft Store から自動で届きます。

- 公式サイト：[https://hinatamaxxx.github.io/PlainDrive/](https://hinatamaxxx.github.io/PlainDrive/)
- 仮想 USB ドライブ モード（`D:`〜`Z:`）を使う場合のみ、別途オープンソースの **Dokan Library v2**（[dokan-dev/dokany](https://github.com/dokan-dev/dokany/releases)）をインストーラーから導入します。未導入でも標準モード（Windows エクスプローラー Cloud Files 統合）はそのまま使えます。

### 販売形態と事前準備の案内ポイント

- **本体無料ダウンロード＋買い切り永続アドオン（サブスクリプションなし）**：Microsoft Store から本体を無料でダウンロードでき、初回起動時にメイン画面へ表示されるデモドライブカードの「PlainDriveで開く」から、OAuth 接続キーの設定も Google ログインもなしで閲覧専用デモドライブをそのまま体験できます。
- **購入前に Google 接続キー（JSON）を準備できます**：ステップ 3 の個人用 Google Cloud デスクトップ OAuth キー（JSON）作成（約 9〜10 分・無料・クレジットカード不要）は、Microsoft Store で製品版を購入する前でも先に完了できます。

### ソースコードからの自分用ビルドについて

通常の導入は Microsoft Store 版を案内します。利用者から「ソースコードから自分でビルドしたい」と明確な希望があった場合のみ、`README.md` の手順を参照して利用者自身が使う PC 上でビルドします（自分で使うためのビルドは個人・業務を問わず自由ですが、ビルド済みバイナリの再配布・販売はできません：`LICENSE.txt`）。

---

## ステップ 3：Google Drive API 接続キー（JSON）を用意する

PlainDrive は開発者サーバーや共有キーを持たず、利用者自身の Google Cloud プロジェクトの「デスクトップ アプリ」用 OAuth キーで Google Drive API と直接 HTTPS 通信します。

### 最後にそろっているべき状態

| 項目 | あるべき状態 | 理由 |
| --- | --- | --- |
| プロジェクト | 利用者の Google アカウントが所有する専用プロジェクト（新規作成時の推奨名: `CryptDrive - PlainDrive`、ID 案: `cryptdrive-plaindrive-<英数字>`。既存の `CryptDrive - PlainDrive`／`PlainDrive`／`CryptDrive` プロジェクトがあれば再利用推奨） | 割り当てと権限を他用途と分けるため（Google Cloud の制約上、プロジェクト名に `/` は使用不可） |
| API | Google Drive API が有効 | ドライブの一覧取得・読み書き・変更フィードに必須 |
| ブランディング | アプリ名 `CryptDrive / PlainDrive`（姉妹アプリ `CryptDrive` とも同じ OAuth キーを自然なログイン画面表示で共用できる推奨名）、サポートメール・連絡先メール、ホームページ `https://hinatamaxxx.github.io/PlainDrive/`、プライバシー ポリシー `https://hinatamaxxx.github.io/PlainDrive/privacy.html`、承認済みドメイン `hinatamaxxx.github.io` | これらを保存しないと「アプリを公開」が有効にならないため |
| 対象（Audience） | ユーザーの種類「外部」、公開ステータス「本番環境」 | 「テスト中」だと 403 エラーや 7 日失効が起きるため |
| データアクセス（スコープ） | `https://www.googleapis.com/auth/drive` のみ（`openid`・`email` は自動要求のため追加不要） | アカウント全体のストレージ（マイドライブ）を直接マウントするため |
| クライアント | 種類「デスクトップ アプリ」（「AI 搭載エージェントに使用する」はオフ） | `http://127.0.0.1:47821`（空きポート自動フォールバック）と PKCE（S256）で認証を受け取るため |
| 登録 | `PlainDrive.exe register-google` で登録済み（キーは `%APPDATA%\PlainDrive\google-client.json`、トークンは DPAPI で `%LOCALAPPDATA%\PlainDrive\google-accounts\`。MSIX 版では `%LOCALAPPDATA%\Packages\hinatamaxxx.PlainDrive_5ge8cg72y6bre\LocalCache\Roaming\PlainDrive` および `...\LocalCache\Local\PlainDrive` 配下へ仮想化） | PlainDrive がここから読み込む |
| 課金・審査 | 請求先アカウント未登録、審査（検証）は申請しない | 無料枠で安全に個人・少人数（100 人まで）利用するため |

### 進め方

利用者自身が進める場合は [docs/google-api-setup-guide.md](docs/google-api-setup-guide.md)（Web 版：`https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html`）を案内します。エージェントが進める手順は次のとおりです。

1. **プロジェクト作成と API 有効化**：まず既存の `CryptDrive - PlainDrive`・`PlainDrive`・`CryptDrive` プロジェクトがないか確認し、新規作成する場合のみ作成します。`gcloud` が導入・ログイン済みならコマンドで作成できます。なければコンソールで作成します。
   ```powershell
   gcloud projects create <プロジェクトID> --name="CryptDrive - PlainDrive"
   gcloud services enable drive.googleapis.com --project=<プロジェクトID>
   ```
2. **Google Auth Platform の設定**（CLI 非対応のためブラウザー操作または利用者への案内）：
   - ブランディング：`https://console.cloud.google.com/auth/branding?project=<プロジェクトID>`
   - 対象：`https://console.cloud.google.com/auth/audience?project=<プロジェクトID>`（「アプリを公開」は確認後に実行）
   - データアクセス：`https://console.cloud.google.com/auth/scopes?project=<プロジェクトID>`
   - クライアント：`https://console.cloud.google.com/auth/clients?project=<プロジェクトID>`（デスクトップ アプリを作成し JSON をダウンロード）
3. **PlainDrive への登録**：
   ```powershell
   PlainDrive.exe register-google "<ダウンロードした JSON のパス>" | Out-String
   ```
   登録後、`status` の `google-client:` が `yes (project …, not signed in yet)` になります。ダウンロードした元 JSON を削除してよいか利用者へ確認してから片付けます。

公式リファレンス：[OAuth 同意画面](https://developers.google.com/workspace/guides/configure-oauth-consent) / [認証情報の作成](https://developers.google.com/workspace/guides/create-credentials) / [デスクトップアプリの OAuth](https://developers.google.com/identity/protocols/oauth2/native-app)

---

## ステップ 4：Google にログインする（利用者操作）

コマンドまたはアプリ画面からログインを開始します（有効時間は 5 分以内。**アプリ内の Google ログインおよびマウント実行には製品版ライセンス `FullLicense` が必要**です）。

```powershell
PlainDrive.exe sign-in | Out-String
```

ブラウザーで Google 同意画面が開いたら、利用者に次の操作を依頼します。

1. マウントしたい Google ドライブのアカウントを選ぶ。
2. 「このアプリは Google で確認されていません」と出たら**「詳細」→「CryptDrive / PlainDrive（安全ではないページ）に移動」→「Google ドライブ権限にチェックして次へ」**を押す（Google ドライブのチェックは外さない）。
3. 認証後はローカルループバック（`http://127.0.0.1:47821` 等）から完了ページ（`https://hinatamaxxx.github.io/PlainDrive/auth-complete.html` またはローカル HTML）へリダイレクトし、`plaindrive://auth-complete` でアプリへ戻ります。

完了後、`PlainDrive.exe status | Out-String` で `google-sign-in: yes` であることを確認します。なお、アプリ画面（GUI）から未登録アカウントでログインした場合は、そのアカウントのマイドライブ全体が自動登録されます（Dokan Library v2 導入済み環境では仮想 USB モード、未導入環境では標準モードを初期選択）。

---

## ステップ 5：ドライブを追加してマウントする

GUI ログイン時に未登録アカウントのマイドライブ全体が自動登録されますが、手動で追加する場合は設定ウィンドウの「ドライブ」ページから**「＋ ドライブを追加」**を押し、以下の内容を選びます（パスワード設定は不要です）。

- **マウント対象**：1 Google アカウント＝アカウント全体のストレージ（マイドライブ全体。複数アカウント同時マウントに対応）
- **マウント方式**（Dokan Library v2 導入済み環境では仮想 USB モードが初期選択、未導入環境では標準モードが既定）：
  - **仮想 USB ドライブ モード（`D:`〜`Z:`）**：Dokan Library v2 を利用し、16 MiB 以下の RAM ランダム読み書きおよび大容量ファイルのシーケンシャル書き出し・読み取りをローカル SSD 消費 0 バイトで処理（16 MiB 超過の既存ファイルへのインプレース部分ランダム上書き・追記は `NotImplemented` を返すため、ローカル編集後にコピーするか標準モードを利用）。
  - **標準モード（Windows エクスプローラー Cloud Files 統合）**：追加ドライバー不要でエクスプローラーのナビゲーション ウィンドウに統合。オフライン常時保持にも対応。
- **CLI での追加**：`PlainDrive.exe drive-vaults` で対象のマイドライブを確認し、`PlainDrive.exe add-drive [表示名] [--account <address>]` でも追加できます（**`FullLicense` が必要**。CLI `add-drive` は**標準モード**で登録されるため、仮想 USB モードにする場合は対象ドライブの「設定」から「仮想 USB ドライブとしてマウント」をオンにしてドライブ文字を選び、「OK（設定を適用）」を押します）。

---

## ステップ 6：任意の設定と基本操作の案内

- **常時マウント＆複数アカウント管理**：Google アカウントへログイン中は登録したドライブが自動でマウントされます。マウントを解除したい場合は、ドライブの「設定」から一覧より削除するか、「アカウント」ページから対象アカウントをログアウトしてください（転送中・ファイル使用中は安全のため自動ブロックされます）。
- **Google ドキュメント等のショートカット表示（既定オフ）**：「全般」ページのトグルをオンにすると、Google ドキュメント・スプレッドシート・スライドを読み取り専用の `.url` ショートカットとして表示し、ダブルクリックで既定のブラウザーから開けます。
- **PlainDrive エクスプローラー**：`PlainDrive.exe explore [ドライブ名]` または通知領域アイコンから開きます。ドラッグ＆ドロップによる一時コピーなしの直接アップロード、Google ドライブ内のサーバーサイド即時移動・コピー、検索、転送進捗ウィンドウを備えています。
- **インライン更新 ＆ 長パス対応（v1.1.12〜）**：Microsoft Store 版はアプリ上部の Windows Update 風インラインバナーから更新確認・適用でき、`longPathAware` と 255 UTF-16 文字境界・サロゲートペア対応の重複名クランプ、全 12 言語マニフェストに対応しています。

関連ドキュメント：[検証設計（verification.html）](https://hinatamaxxx.github.io/PlainDrive/verification.html) / [バージョン履歴（changelog.html）](https://hinatamaxxx.github.io/PlainDrive/changelog.html) / [VERIFY.md](https://github.com/hinatamaxxx/PlainDrive/blob/main/VERIFY.md) / [CHANGELOG.md](https://github.com/hinatamaxxx/PlainDrive/blob/main/CHANGELOG.md)

---

## ステップ 7：完了確認と報告

```powershell
PlainDrive.exe status | Out-String
```

`running: yes`、`google-client: yes`、`google-sign-in: yes`、ドライブ 1 件以上を確認し、実施内容と残っている任意設定を簡潔に報告します。

---

## うまくいかないとき

ログは Microsoft Store 版では `%LOCALAPPDATA%\Packages\hinatamaxxx.PlainDrive_5ge8cg72y6bre\LocalCache\Local\PlainDrive\logs`（通常パスは `%LOCALAPPDATA%\PlainDrive\logs`）に 1 日 1 ファイルで出力されます。ディスク上のログファイルは `AppLog.Redacted` に渡されたドライブ項目名・パスを `[item xxxxxxxx]` に置換（対象例外は `AppLog.Describe` で要約）して保存し、メールアドレス・OAuth トークン・Windows SID・ローカルのユーザープロファイルパスはアプリ内サポート画面の診断コピーボタン使用時に `SanitizeDiagnosticLine` で追加マスクされます（外部へ共有する際は生の `.log` ではなくアプリ内の診断コピーボタンを使用してください）。

| 症状 | よくある原因と対処 |
| --- | --- |
| `redirect_uri_mismatch` | クライアントの種類が「デスクトップ アプリ」ではない |
| `access_denied` / アプリを使えないと表示される | 公開ステータスが「テスト中」のまま。「対象」で「アプリを公開」を押す |
| `Google Drive API has not been used in project …` | Drive API が未有効。有効にして数分待つ |
| 7 日ほどでログインが切れる | 公開ステータスが「テスト中」のまま |
| Google ドライブへのアクセスが許可されませんでした | 同意画面で Google ドライブのチェックを外して許可した |
| `register-google` が拒否する | デスクトップ アプリ用の JSON（`"installed"` を含む）ではない |
| `Rate Limit Exceeded` / 一時的に混み合っています | 短時間の大量アクセス。PlainDrive が指数バックオフ＋ジッターで自動再試行する |
| 1 日のアップロード上限に達しました | Google ドライブの 1 日 750 GB 上限。約 24 時間後に再実行 |

---

## アンインストール

Windows の「設定」→「アプリ」→「インストールされているアプリ」から「PlainDrive」をアンインストールします。設定、Google 登録・ログイン情報、ログは削除されます（Google ドライブ上のファイルには影響しません）。標準モードでドライブを削除／ログアウトせずにアンインストールした場合は 0 バイトのプレースホルダーやローカルファイルが `%USERPROFILE%\PlainDrive` に残ります（また自動整理時も未送信のローカル編集ファイルは保護のため残されます）。手動削除する場合は未送信の必要なファイルがないか確認・バックアップしてから片付けてください。
