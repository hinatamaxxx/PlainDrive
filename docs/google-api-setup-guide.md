# 自分の Google API 接続キー（JSON）を用意する

PlainDrive でご自身の Google ドライブに接続するためのデスクトップ OAuth クライアント JSON を作成します（初回のみ・無料・クレジットカード登録不要）。

- **Web 版ガイド**：https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html

---

## 最終的にそろっているべき状態

| 項目 | あるべき状態 | 理由 |
| --- | --- | --- |
| プロジェクト | 自分の Google アカウント所有の専用プロジェクト（新規作成時の推奨名：`CryptDrive - PlainDrive`、ID 案：`cryptdrive-plaindrive-<英数字>`。既存の `CryptDrive - PlainDrive`／`PlainDrive`／`CryptDrive` プロジェクトがあれば再利用推奨） | 他用途と割り当て・設定を分離するため（Google Cloud の制約上、プロジェクト名に `/` は使用不可） |
| API | **Google Drive API** が有効 | ドライブの一覧取得・読み書き・変更フィード同期に必須 |
| ブランディング | アプリ名 `CryptDrive / PlainDrive`（姉妹アプリ `CryptDrive` とも同じ OAuth キーを自然なログイン画面表示で共用できる推奨名）、ホームページ `https://hinatamaxxx.github.io/PlainDrive/`、プライバシーポリシー `https://hinatamaxxx.github.io/PlainDrive/privacy.html`、承認済みドメイン `hinatamaxxx.github.io` | 未入力だと「アプリを公開」が有効にならないため |
| 対象（Audience） | ユーザーの種類「外部」、公開ステータス「**本番環境**」 | 「テスト中」のままだと 403 エラーになり、ログインも 7 日で失効するため |
| データアクセス（スコープ） | `https://www.googleapis.com/auth/drive` のみ | アカウント全体のストレージ（マイドライブ）の直接マウントに必要 |
| クライアント | 種類「**デスクトップ アプリ**」（名前 `CryptDrive - PlainDrive` 等） | `http://127.0.0.1:47821`（空きポート自動フォールバック）＋PKCE（S256）で認証を受け取るため |
| 課金・審査 | 請求先アカウントを登録しない・審査申請しない | 無料枠かつ個人・少人数（合計 100 人まで）の範囲で安全に利用するため |

---

## 手順

### 1. Chrome 拡張「Muse」で自動作成する（約 9〜10 分）

Google ドライブを使うアカウントで Chrome にログインし、Chrome 拡張機能の [Muse](https://chromewebstore.google.com/detail/muse-from-meta/jnakhhjmpmoohbjgfccbccfoifnmbdjd) に以下のプロンプトをそのまま貼り付けて実行します。

```text
Google Cloud で、PlainDrive（Google ドライブを外付け仮想 USB ドライブ／標準ドライブとしてマウントする Windows アプリ）用の Google Drive API（デスクトップ用 OAuth クライアント）を最初から最後まで自動でセットアップし、JSON キーをダウンロードしてください。

まずブラウザーで Google Cloud コンソール（https://console.cloud.google.com/）を開いてログイン状態を確認してください。
- Google にログインしていない場合は、Google Drive API を登録したい Google アカウントでログインするよう私に案内して待機してください。
- ログイン済みの場合は、現在ログイン中の Google アカウントを画面上で確認し、「現在ログイン中のこの Google アカウントで PlainDrive 用の Google Drive API を登録してよいですか？」と私に確認を取り、私が了承してから作業を開始してください。

PlainDrive の参照情報（Web にアクセスできる場合は最新のセットアップ手順ページ https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html を先に確認して画面名の変更があれば最新手順を優先し、ページを取得できない場合はこの指示文に書かれた以下の手順だけで進めてください）:
- 公式リポジトリ: https://github.com/hinatamaxxx/PlainDrive
- AI 向け導入仕様書（AGENTS.md）: https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
- セットアップ手順ページ: https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
- 仕様: PlainDrive は外部ソフトを介さず、Google Drive API と直接通信します。作成するのはデスクトップ アプリ用の OAuth クライアント（対象＝外部・本番環境、審査不要・課金不要、スコープ＝ https://www.googleapis.com/auth/drive のみ）です。今回の作業は Google Cloud 上の OAuth クライアント作成と JSON のダウンロードまでで、PlainDrive 本体のインストールは行いません。

既存プロジェクト・既存キーがある場合の判断（姉妹アプリ CryptDrive と共用可・重要）:
- 新しいプロジェクトを作る前に、プロジェクト選択一覧に既存の「CryptDrive - PlainDrive」「PlainDrive」（plaindrive-*）または姉妹アプリ「CryptDrive」（cryptdrive-*）プロジェクトがないか確認してください。すでに存在していた場合は勝手に新規作成も削除もせず、私に「既存の『<プロジェクト名>』（ID: <プロジェクトID>）が見つかりました。同じプロジェクトを再利用するのがおすすめです（手順 2〜7 の点検や、ブランディングのアプリ名を『CryptDrive / PlainDrive』へ更新することもできます）。再利用しますか？新しく作りますか？」と確認してください。
- すでにデスクトップ アプリの OAuth クライアントがある場合も勝手に削除せず、削除しても Google ドライブ上のファイルは消えない一方で他 PC のログインが切れる点を説明し、既存クライアントを残したまま新しく追加作成（例: CryptDrive-2 等・おすすめ）するか削除して作り直すか私に選んでもらってください。

最初から最後まで自動で整える状態:
1. プロジェクト: 新しいプロジェクトを作成（名前: CryptDrive - PlainDrive、ID の案: cryptdrive-plaindrive-<好きな英数字>）。既存プロジェクトを使う場合は先に確認してください。親リソースは「組織なし」のままとし、$300 無料トライアルの開始ボタンは絶対に押さないでください。
2. API: 「API とサービス」→「ライブラリ」で Google Drive API を有効にする。
3. 「Google Auth Platform」のブランディング: アプリ名に「CryptDrive / PlainDrive」（姉妹アプリ CryptDrive とも同じ JSON キーを自然なログイン画面表示で共用できる推奨名）を入力し、「ユーザー サポート メール」と「デベロッパーの連絡先情報」には、Google Cloud コンソールのプルダウンや画面に表示されている現在ログイン中の Google アカウントのメールアドレスを選択・入力する。ホームページに https://hinatamaxxx.github.io/PlainDrive/ 、プライバシー ポリシー リンクに https://hinatamaxxx.github.io/PlainDrive/privacy.html 、承認済みドメインに hinatamaxxx.github.io を入れて保存する（未入力だと「アプリを公開」が押せません）。
4. 対象（Audience）: ユーザーの種類は「外部」。作成後、公開ステータスで「アプリを公開」→「確認」を押して「本番環境」にする（テスト中のままだと 7 日でログインが切れ、未登録ユーザーは 403 エラーになります）。審査申請は行わない。
5. データ アクセス（スコープ）: https://www.googleapis.com/auth/drive のみを追加して保存する。ほかのスコープは追加しない。
6. クライアント: 種類「デスクトップ アプリ」、名前「CryptDrive - PlainDrive」（または「CryptDrive / PlainDrive」。既存クライアントを残して追加する場合は「CryptDrive-2」等）。「このクライアントを AI 搭載エージェントに使用する」にはチェックを入れない。作成直後のダイアログを閉じる前に「JSON をダウンロード」を押し、Downloads フォルダーに保存する。
7. 請求先アカウント（支払い方法）は登録しない。割り当ての引き上げも申請しない。

進め方の約束:
- 上の 1〜7 の画面操作は、あなたが最初から最後まで自動で進めてください。
- 私に確認や操作を求めるのは、最初の Google アカウント確認、Google アカウントへのログイン（パスワード・2 段階認証）、Google Cloud 初回の利用規約同意、またはブラウザーがダウンロード確認で止まった場合だけにしてください。
- 「テスト中」のまま作業を終えないでください。審査（検証）申請も送信しないでください。
- クライアント ID とクライアント シークレットの値はチャットやログに一切書かないでください。
- 画面の名称や場所が変わっていたら推測せず、Google 公式ドキュメント（https://developers.google.com/workspace/guides/create-credentials）で確認してから進めてください。
- 完了したら、上の 1〜7 がすべて整っていることと、JSON ファイルのダウンロードが完了したことを一覧で報告してください。
```

### 2. PlainDrive に JSON を登録してログインする

1. PlainDrive の設定ウィンドウで**「アカウント」→「Google ドライブ接続ガイドを開く…」→「JSON ファイルを選択…」**を選び、ダウンロードした JSON ファイルを登録します（未購入時は接続キーの登録と簡易確認まで行え、買い切り製品版 `FullLicense` の購入後に Google ログインとマウントが解放されます）。
2. 製品版ライセンス有効化後に Google ログインを開始すると、ブラウザーで Google の同意画面が開きます。「このアプリは Google で確認されていません」と表示されたら、左下の**「詳細」→「CryptDrive / PlainDrive（安全ではないページ）に移動」**と進み、Google ドライブのアクセス権限にチェックを入れて「次へ」を押します。
3. 認証完了後、ローカルループバック（`http://127.0.0.1:47821`、使用中時は空きループバックポート）から完了ページ（`https://hinatamaxxx.github.io/PlainDrive/auth-complete.html` またはローカル HTML フォールバック）へリダイレクトし、`plaindrive://auth-complete` でアプリへ戻ります。クライアント JSON は `%APPDATA%\PlainDrive\google-client.json`、OAuth トークンは Windows DPAPI で暗号化して `%LOCALAPPDATA%\PlainDrive\google-accounts\` に保存されます（※Microsoft Store 版 MSIX では Windows の仮想化により `%APPDATA%\PlainDrive` は `%LOCALAPPDATA%\Packages\hinatamaxxx.PlainDrive_5ge8cg72y6bre\LocalCache\Roaming\PlainDrive`、`%LOCALAPPDATA%\PlainDrive` は `...\LocalCache\Local\PlainDrive` 配下へリダイレクトされます）。

---

## うまくいかないとき

| 症状 | よくある原因と対処 |
| --- | --- |
| `redirect_uri_mismatch` | クライアントの種類が「デスクトップ アプリ」になっていません。デスクトップ アプリで作り直してください。 |
| `access_denied` / 約 7 日でログインが切れる | 公開ステータスが「テスト中」のままです。「対象」画面で**「アプリを公開」**を押して「本番環境」へ切り替えてください。 |
| `Google Drive API has not been used in project …` | Google Drive API が有効になっていません。ライブラリから有効にして数分後に再試行してください。 |
