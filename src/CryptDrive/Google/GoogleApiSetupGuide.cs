using System.Diagnostics;
using System.Text.Json;

namespace CryptDrive.Google;

/// <summary>
/// docs\google-api-setup-guide.md, which tells how to make one's own Google API client (a desktop app's OAuth client):
/// shipped next to PlainDrive.exe, and on GitHub for a copy built from source. The prompt for an AI
/// assistant in it is also here, for the window's "プロンプトをコピー" button (a test keeps the two the same).
/// </summary>
public static class GoogleApiSetupGuide
{
    public const string FileName = "google-api-setup-guide.md";
    public const string HtmlFileName = "google-api-setup-guide.html";
    public const string PromptsFileName = "ai-prompts.json";

    /// <summary>Live web guide hosted on GitHub Pages of the public repository (main branch /docs folder), updatable anytime without shipping a new app version.</summary>
    public const string OnlineUrl = "https://hinatamaxxx.github.io/PlainDrive/" + HtmlFileName;

    /// <summary>Live plain-text Muse setup prompts JSON hosted on GitHub Pages, updatable anytime without rebuilding MSIX.</summary>
    public const string PromptsOnlineUrl = "https://hinatamaxxx.github.io/PlainDrive/" + PromptsFileName;

    /// <summary>Required top-level "schema" value in <see cref="PromptsOnlineUrl"/> so captive portals or unrelated JSON are rejected.</summary>
    public const string PromptsSchemaMarker = "plaindrive-ai-prompts-1";

    internal const int MaxPromptsBytes = 256 * 1024;
    internal const int MaxSinglePromptChars = 32 * 1024;

    /// <summary>Chrome Web Store URL for the free Muse browser extension used in Mode A automated setup.</summary>
    public const string MuseStoreUrl = "https://chromewebstore.google.com/detail/muse-from-meta/jnakhhjmpmoohbjgfccbccfoifnmbdjd";

    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromMilliseconds(1500) };
    private static readonly HttpClient PromptHttp = new() { Timeout = TimeSpan.FromSeconds(2) };

    /// <summary>The shipped Markdown guide (docs\ next to PlainDrive.exe).</summary>
    public static string LocalPath => Path.Combine(AppContext.BaseDirectory, "docs", FileName);

    /// <summary>The shipped fallback HTML guide (docs\ next to PlainDrive.exe, used before GitHub Pages is live or when offline).</summary>
    public static string LocalHtmlPath => Path.Combine(AppContext.BaseDirectory, "docs", HtmlFileName);

    /// <summary>Live web setup guide URL with the user's current UI language query parameter.</summary>
    internal static string LocalizedOnlineUrl => OnlineUrl + "?lang=" + Uri.EscapeDataString(Loc.EffectiveLanguage);

    /// <summary>
    /// Opens the live web setup guide (<see cref="OnlineUrl"/> with ?lang=&lt;language&gt;) so Google Cloud UI changes can be updated on
    /// the web without rebuilding PlainDrive; falls back to the local HTML copy only if the web page is not live yet (404) or unreachable.
    /// The check (up to 1.5 s) runs on the thread pool, so the window never freezes while it waits; the page is opened back on
    /// the caller's (UI) thread, where the caller's try/catch around the await sees a failure to open it.
    /// </summary>
    public static async Task OpenAsync()
    {
        var webTarget = LocalizedOnlineUrl;
        if (await IsWebGuideLiveAsync())
        {
            Process.Start(new ProcessStartInfo(webTarget) { UseShellExecute = true });
            return;
        }
        // Offline: the shipped copy (or a source build's repository copy), else the web URL; never another folder's docs\.
        var html = ResolveLocalHtml(AppContext.BaseDirectory);
        Process.Start(new ProcessStartInfo(html ?? webTarget) { UseShellExecute = true });
    }

    /// <summary>
    /// The local HTML guide to open when the web guide is not reachable, or null for the web URL. Only two places are trusted:
    /// docs\ next to PlainDrive.exe (<see cref="LocalHtmlPath"/>, shipped by the pack scripts), and the docs\ of the repository
    /// a source build runs from: the nearest ancestor folder that holds PlainDrive.slnx itself. Any other ancestor's docs\
    /// (C:\docs can be made by any user of this PC) is never opened.
    /// </summary>
    internal static string? ResolveLocalHtml(string baseDirectory)
    {
        var shipped = Path.Combine(baseDirectory, "docs", HtmlFileName);
        if (File.Exists(shipped)) return shipped;
        for (var folder = new DirectoryInfo(baseDirectory); folder is not null; folder = folder.Parent)
        {
            if (!File.Exists(Path.Combine(folder.FullName, "src", "Directory.Build.props"))) continue;
            var repository = Path.Combine(folder.FullName, "docs", HtmlFileName);
            return File.Exists(repository) ? repository : null;
        }
        return null;
    }

    private static async Task<bool> IsWebGuideLiveAsync()
    {
        try
        {
            // Task.Run: even SendAsync's synchronous start (proxy discovery, DNS) stays off the UI thread.
            return await Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, OnlineUrl);
                using var response = await ProbeHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                return response.IsSuccessStatusCode;
            });
        }
        catch (Exception) { return false; }
    }

    /// <summary>First 3 lines of <see cref="Prompt"/> so the user can see what will be copied before clicking Copy.</summary>
    public static string PromptPreview
    {
        get
        {
            var lines = Prompt.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return string.Join("\n", lines.Take(3)) + "\n…";
        }
    }

    /// <summary>
    /// The prompt the window copies, localized for the current UI language (<see cref="PromptFor"/>).
    /// </summary>
    public static string Prompt => PromptFor(Loc.EffectiveLanguage);

    /// <summary>Normalizes <paramref name="language"/> to one of the 12 prompt language keys.</summary>
    public static string PromptLanguageKey(string? language) => language switch
    {
        "ja" => "ja",
        "de" => "de",
        "ko" => "ko",
        "zh-Hans" => "zh-Hans",
        "zh-Hant" => "zh-Hant",
        "es" => "es",
        "pt-BR" => "pt-BR",
        "fr" => "fr",
        "id" => "id",
        "th" => "th",
        "vi" => "vi",
        _ => "en",
    };

    /// <summary>Returns the Muse / browser-AI setup prompt localized for <paramref name="language"/>.</summary>
    public static string PromptFor(string? language) => PromptLanguageKey(language) switch
    {
        "ja" => AiPrompt,
        "de" => AiPromptGerman,
        "ko" => AiPromptKorean,
        "zh-Hans" => AiPromptSimplifiedChinese,
        "zh-Hant" => AiPromptTraditionalChinese,
        "es" => AiPromptSpanish,
        "pt-BR" => AiPromptPortuguese,
        "fr" => AiPromptFrench,
        "id" => AiPromptIndonesian,
        "th" => AiPromptThai,
        "vi" => AiPromptVietnamese,
        _ => AiPromptEnglish,
    };

    /// <summary>
    /// Fetches the latest plain-text Muse setup prompt for <paramref name="language"/> from GitHub Pages
    /// (<see cref="PromptsOnlineUrl"/>), falling back silently to the built-in localized <see cref="PromptFor"/>
    /// on any network error, timeout, invalid schema, missing language key, or oversized response.
    /// </summary>
    public static async Task<string> FetchLatestPromptAsync(string? language = null, HttpClient? httpClient = null, CancellationToken cancellationToken = default)
    {
        var key = PromptLanguageKey(language ?? Loc.EffectiveLanguage);
        var fallback = PromptFor(key);
        var client = httpClient ?? PromptHttp;
        try
        {
            // Task.Run: keep synchronous proxy discovery / DNS off the WPF UI thread.
            return await Task.Run(async () =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                var ct = timeout.Token;

                using var request = new HttpRequestMessage(HttpMethod.Get, PromptsOnlineUrl);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxPromptsBytes)
                    return fallback;

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var ms = new MemoryStream();
                var buffer = new byte[8192];
                var total = 0;
                while (true)
                {
                    var maxRead = Math.Min(buffer.Length, MaxPromptsBytes + 1 - total);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, maxRead), ct).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > MaxPromptsBytes) return fallback;
                    ms.Write(buffer, 0, read);
                }
                if (total == 0) return fallback;

                using var doc = JsonDocument.Parse(ms.ToArray());
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return fallback;
                if (!doc.RootElement.TryGetProperty("schema", out var schemaEl)
                    || schemaEl.ValueKind != JsonValueKind.String
                    || !string.Equals(schemaEl.GetString(), PromptsSchemaMarker, StringComparison.Ordinal))
                    return fallback;
                if (!doc.RootElement.TryGetProperty("prompts", out var promptsEl) || promptsEl.ValueKind != JsonValueKind.Object)
                    return fallback;
                if (!promptsEl.TryGetProperty(key, out var langEl) || langEl.ValueKind != JsonValueKind.String)
                    return fallback;

                var text = langEl.GetString();
                if (string.IsNullOrWhiteSpace(text) || text.Length > MaxSinglePromptChars || text.Contains('\0'))
                    return fallback;
                return text;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) { return fallback; }
    }

    /// <summary>The guide's Muse / browser-AI end-to-end setup prompt, word for word.</summary>
    public const string AiPrompt = """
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
        """;

    /// <summary><see cref="AiPrompt"/> in English.</summary>
    public const string AiPromptEnglish = """
        Please automatically set up the Google Drive API (Desktop app OAuth client) in Google Cloud for PlainDrive (a Windows app that mounts Google Drive directly as a virtual USB drive or Windows Explorer drive) from start to finish in the browser, and download the JSON key file.

        First, open the Google Cloud console (https://console.cloud.google.com/) in the browser and check the sign-in status:
        - If no Google account is signed in, ask me to sign in with the Google account where I want to register the Google Drive API and wait until I finish signing in.
        - If a Google account is already signed in, check the currently signed-in Google account shown on screen, ask me: "Is it okay to register the Google Drive API for PlainDrive under this currently signed-in Google account?", and begin the setup only after I confirm.

        Reference information for PlainDrive (if you can access the web, check the latest setup guide page https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html first and prioritize any updated steps there; if that page cannot be fetched, complete everything using the instructions in this prompt alone):
        - Official repository: https://github.com/hinatamaxxx/PlainDrive
        - AI agent setup spec (AGENTS.md): https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - Setup guide page: https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - Spec: PlainDrive talks directly to the Google Drive API with no helper software. Create a Desktop app OAuth client with Audience = External and In production (no verification, no billing) and scope = https://www.googleapis.com/auth/drive only. This task only sets up the OAuth client in Google Cloud and downloads its JSON; do not install PlainDrive.

        Checking for existing projects and OAuth clients (reusable across sister apps CryptDrive & PlainDrive — IMPORTANT):
        - Before creating a new project, check the Google Cloud project selector for any existing "CryptDrive - PlainDrive", "PlainDrive" (plaindrive-*), or sister-app "CryptDrive" (cryptdrive-*) project. If found, do NOT create a new one or delete it on your own—ask me and recommend reusing that existing project (inspecting steps 2–7 and optionally updating Branding App name to "CryptDrive / PlainDrive").
        - If a "Desktop app" OAuth client already exists in that project, do NOT delete it on your own: explain that deleting an OAuth client never deletes Google Drive files but will sign out other PCs using that old key, and let me choose between adding a second Desktop app client (e.g. "CryptDrive-2", recommended) or deleting and recreating it.

        Target final state to complete end to end:
        1. Project: create a new project (name: CryptDrive - PlainDrive, suggested ID: cryptdrive-plaindrive-<letters-and-digits>). Ask me first before reusing an existing project. Keep Location as "No organization", and NEVER click the $300 free trial activation button.
        2. API: enable Google Drive API under "APIs & Services" → "Library".
        3. Branding under "Google Auth Platform": set App name to "CryptDrive / PlainDrive" (recommended so the exact same OAuth JSON key works across both sister apps PlainDrive and CryptDrive with natural sign-in branding), and for both "User support email" and "Developer contact information", select or enter the email address of the currently signed-in Google account shown in the Google Cloud console dropdown/screen. Set Application home page to https://hinatamaxxx.github.io/PlainDrive/ , Privacy policy link to https://hinatamaxxx.github.io/PlainDrive/privacy.html , and Authorized domains to hinatamaxxx.github.io , then save (required before "Publish app" is enabled).
        4. Audience: set User type to "External". After creation, click "Publish app" → "Confirm" to switch Publishing status to "In production" (leaving it in Testing causes 403 errors and 7-day token expiry). Do not submit for verification.
        5. Data access (scopes): add only https://www.googleapis.com/auth/drive and save. Do not add any other scope.
        6. Client: type "Desktop app", name "CryptDrive - PlainDrive" (or "CryptDrive / PlainDrive", or "CryptDrive-2" when adding alongside an existing client). Leave "Use this client for an AI-powered agent" unchecked. Right after creation, click "Download JSON" before closing the dialog and save it into Downloads.
        7. Do not attach a billing account or payment method, and do not request a quota increase.

        Ground rules:
        - Handle steps 1–7 end to end automatically in the browser.
        - Stop and ask me ONLY for the initial Google account confirmation, Google account sign-in (password / 2-Step Verification), initial Google Cloud Terms of Service consent, or if the browser blocks/prompts to confirm the file download.
        - Do not finish while Publishing status is still "Testing", and do not submit the app for verification.
        - Never print or paste the client ID or client secret into chat or logs.
        - If a screen or menu name has changed, do not guess—check Google's official documentation (https://developers.google.com/workspace/guides/create-credentials) first.
        - When finished, report a checklist confirming items 1–7 and that the JSON file download is complete.
        """;

    /// <summary><see cref="AiPrompt"/> in German.</summary>
    public const string AiPromptGerman = """
        Bitte richte in Google Cloud automatisch von Anfang bis Ende im Browser die Google Drive API (OAuth-Client vom Typ Desktop-App) für PlainDrive (eine Windows-App zum direkten Einbinden von Google Drive als virtuelles USB-Laufwerk oder Windows-Explorer-Laufwerk) ein und lade die JSON-Schlüsseldatei herunter.

        Öffne zuerst die Google Cloud Console (https://console.cloud.google.com/) im Browser und prüfe den Anmeldestatus:
        - Wenn kein Google-Konto angemeldet ist, bitte mich, mich mit dem Google-Konto anzumelden, für das die Google Drive API registriert werden soll, und warte, bis ich angemeldet bin.
        - Wenn bereits ein Google-Konto angemeldet ist, prüfe das aktuell auf dem Bildschirm angezeigte Google-Konto, frage mich: „Soll die Google Drive API für PlainDrive unter diesem aktuell angemeldeten Google-Konto registriert werden?“, und starte die Einrichtung erst nach meiner Bestätigung.

        Referenzinformationen zu PlainDrive (wenn du auf das Web zugreifen kannst, prüfe zuerst die aktuelle Einrichtungsanleitung unter https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html und gib dortigen Aktualisierungen Vorrang; falls die Seite nicht abrufbar ist, führe alles ausschließlich anhand der folgenden Anweisungen in diesem Prompt aus):
        - Offizielles Repository: https://github.com/hinatamaxxx/PlainDrive
        - Einrichtungs-Spezifikation für KI-Agenten (AGENTS.md): https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - Einrichtungsanleitung: https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - Spezifikation: PlainDrive kommuniziert direkt mit der Google Drive API ohne zusätzliche Hilfssoftware. Erstelle einen OAuth-Client vom Typ Desktop-App (Zielgruppe = Extern / External, In Produktion / In production, keine Verifizierung, keine Abrechnung, Bereich/Scope = ausschließlich https://www.googleapis.com/auth/drive). Diese Aufgabe umfasst nur die Einrichtung des OAuth-Clients in Google Cloud und den Download der JSON-Datei; installiere PlainDrive selbst nicht.

        Prüfung vorhandener Projekte und OAuth-Clients (mit Schwester-App CryptDrive gemeinsam nutzbar – WICHTIG):
        - Prüfe vor dem Anlegen eines neuen Projekts die Projektauswahl auf vorhandene Projekte „CryptDrive - PlainDrive“, „PlainDrive“ (plaindrive-*) oder der Schwester-App „CryptDrive“ (cryptdrive-*). Falls vorhanden, lege nichts eigenmächtig neu an und lösche nichts, sondern frage mich und empfehle die Wiederverwendung (inkl. Prüfung der Punkte 2–7 und optionaler Aktualisierung des Branding-App-Namens auf „CryptDrive / PlainDrive“).
        - Falls bereits ein Desktop-App-OAuth-Client existiert, lösche ihn nicht ohne Rücksprache: erkläre, dass das Löschen keine Google-Drive-Dateien entfernt, aber andere PCs abmeldet, und lass mich wählen zwischen einem zusätzlichen Client (z. B. „CryptDrive-2“, empfohlen) oder Löschen und Neuerstellen.

        Zielzustand, der von Anfang bis Ende automatisch eingerichtet werden soll:
        1. Projekt: Neues Projekt erstellen (Name: CryptDrive - PlainDrive, ID-Vorschlag: cryptdrive-plaindrive-<Buchstaben-und-Ziffern>). Frage vorher nach, falls ein vorhandenes Projekt verwendet werden soll. Speicherort (Location) auf „Keine Organisation (No organization)“ belassen und NIEMALS auf die Schaltfläche für das $300-Testguthaben klicken.
        2. API: Google Drive API unter „APIs & Dienste (APIs & Services)“ → „Bibliothek (Library)“ aktivieren.
        3. Branding unter „Google Auth Platform“: Als App-Name (App name) „CryptDrive / PlainDrive“ eingeben (empfohlen, damit derselbe OAuth-JSON-Schlüssel mit passendem Anmeldenamen auch in der Schwester-App CryptDrive nutzbar ist). Bei „E-Mail-Adresse für Nutzersupport (User support email)“ und „Kontaktinformationen des Entwicklers (Developer contact information)“ die E-Mail-Adresse des aktuell angemeldeten Google-Kontos auswählen bzw. eingeben, die im Dropdown/Bildschirm der Google Cloud Console angezeigt wird. Als Startseite der Anwendung (Application home page) https://hinatamaxxx.github.io/PlainDrive/ , als Link zur Datenschutzerklärung (Privacy policy link) https://hinatamaxxx.github.io/PlainDrive/privacy.html und als autorisierte Domain (Authorized domains) hinatamaxxx.github.io eintragen und speichern (erforderlich, damit „App veröffentlichen (Publish app)“ aktiviert wird).
        4. Zielgruppe (Audience): Nutzertyp auf „Extern (External)“ setzen. Nach dem Erstellen unter Veröffentlichungsstatus auf „App veröffentlichen (Publish app)“ → „Bestätigen (Confirm)“ klicken, um auf „In Produktion (In production)“ umzustellen (im Status „Test (Testing)“ treten 403-Fehler auf und Tokens laufen nach 7 Tagen ab). Keine Verifizierung beantragen.
        5. Datenzugriff (Data access / Scopes): Ausschließlich https://www.googleapis.com/auth/drive hinzufügen und speichern. Keine weiteren Bereiche hinzufügen.
        6. Client (Clients): Typ „Desktop-App (Desktop app)“, Name „CryptDrive - PlainDrive“ (oder „CryptDrive / PlainDrive“ bzw. „CryptDrive-2“ beim Hinzufügen neben einem vorhandenen Client). Das Kontrollkästchen „Diesen Client für einen KI-gestützten Agenten verwenden (Use this client for an AI-powered agent)“ NICHT aktivieren. Direkt nach dem Erstellen noch vor dem Schließen des Dialogs auf „JSON herunterladen (Download JSON)“ klicken und im Ordner Downloads speichern.
        7. Kein Rechnungskonto (keine Zahlungsmethode) verknüpfen und keine Kontingenterhöhung beantragen.

        Spielregeln:
        - Führe die Schritte 1–7 automatisch von Anfang bis Ende im Browser aus.
        - Stoppe und frage mich NUR bei der anfänglichen Bestätigung des Google-Kontos, bei der Anmeldung am Google-Konto (Passwort / Bestätigung in zwei Schritten), bei der erstmaligen Zustimmung zu den Nutzungsbedingungen von Google Cloud oder falls der Browser eine Download-Bestätigung anfordert.
        - Beende die Aufgabe nicht, solange der Veröffentlichungsstatus noch „Test (Testing)“ ist, und reiche die App nicht zur Verifizierung ein.
        - Gib die Client-ID und das Client-Secret niemals im Chat oder in Protokollen aus.
        - Wenn sich ein Bildschirm- oder Menüname geändert hat, rate nicht, sondern prüfe zuerst die offizielle Google-Dokumentation (https://developers.google.com/workspace/guides/create-credentials).
        - Wenn alles abgeschlossen ist, erstelle eine Checkliste, die bestätigt, dass die Punkte 1–7 vollständig eingerichtet sind und der Download der JSON-Datei abgeschlossen ist.
        """;

    /// <summary><see cref="AiPrompt"/> in Korean.</summary>
    public const string AiPromptKorean = """
        Google Cloud에서 PlainDrive(Google 드라이브를 가상 USB 드라이브 또는 Windows 탐색기 드라이브로 직접 마운트하는 Windows 앱)용 Google Drive API(데스크톱 앱 OAuth 클라이언트)를 처음부터 끝까지 브라우저에서 자동으로 설정하고 JSON 키 파일을 다운로드해 주세요.

        먼저 브라우저에서 Google Cloud 콘솔(https://console.cloud.google.com/)을 열어 로그인 상태를 확인해 주세요:
        - Google에 로그인되어 있지 않다면 Google Drive API를 등록할 Google 계정으로 로그인하도록 안내하고 제가 로그인을 마칠 때까지 기다려 주세요.
        - 이미 로그인되어 있다면 화면에 표시된 현재 로그인 중인 Google 계정을 확인하고, "현재 로그인 중인 이 Google 계정으로 PlainDrive용 Google Drive API를 등록해도 될까요?"라고 물어본 뒤 제가 승인한 다음에 작업을 시작해 주세요.

        PlainDrive 참조 정보(웹에 접속할 수 있다면 먼저 최신 설정 가이드 페이지 https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html 를 확인하여 화면 이름 등의 변경 사항이 있으면 최신 절차를 우선 따르고, 페이지를 불러올 수 없는 경우에만 이 프롬프트에 적힌 아래 지침만으로 진행해 주세요):
        - 공식 저장소: https://github.com/hinatamaxxx/PlainDrive
        - AI 에이전트용 설정 사양서(AGENTS.md): https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - 설정 가이드 페이지: https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - 사양: PlainDrive는 별도의 보조 소프트웨어 없이 Google Drive API와 직접 통신합니다. 생성할 항목은 데스크톱 앱(Desktop app)용 OAuth 클라이언트(대상 = 외부/External · 프로덕션/In production, 심사 불필요·결제 불필요, 범위 = https://www.googleapis.com/auth/drive 만 추가)입니다. 이번 작업은 Google Cloud에서 OAuth 클라이언트를 만들고 JSON을 다운로드하는 것까지이며, PlainDrive 본체는 설치하지 않습니다.

        기존 프로젝트·기존 OAuth 클라이언트 확인(자매 앱 CryptDrive와 공용 가능·중요):
        - 새 프로젝트를 만들기 전에 Google Cloud 프로젝트 선택 목록에 기존 'CryptDrive - PlainDrive', 'PlainDrive'(plaindrive-*) 또는 자매 앱 'CryptDrive'(cryptdrive-*) 프로젝트가 있는지 확인하세요. 이미 있다면 임의로 새로 만들거나 삭제하지 말고, 해당 기존 프로젝트 재사용을 권장하며 저에게 확인해 주세요(2~7단계 점검 및 원할 경우 브랜딩 앱 이름을 'CryptDrive / PlainDrive'로 업데이트).
        - 이미 '데스크톱 앱' OAuth 클라이언트가 있다면 임의로 삭제하지 말고, 삭제해도 Google 드라이브 파일은 지워지지 않지만 다른 PC의 로그인이 해제됨을 설명한 뒤 기존 클라이언트를 유지하고 새로 추가('CryptDrive-2' 등·추천)할지 삭제 후 재발급할지 선택하게 해 주세요.

        처음부터 끝까지 자동으로 완료할 최종 상태:
        1. 프로젝트: 새 프로젝트 생성(이름: CryptDrive - PlainDrive, ID 제안: cryptdrive-plaindrive-<영문과숫자>). 기존 프로젝트를 재사용할 경우 먼저 확인해 주세요. 위치(Location)는 "조직 없음(No organization)"으로 두고, $300 무료 평가판 시작 버튼은 절대 누르지 마세요.
        2. API: "API 및 서비스(APIs & Services)" → "라이브러리(Library)"에서 Google Drive API를 사용(Enable) 설정합니다.
        3. "Google Auth Platform"의 브랜딩(Branding): 앱 이름(App name)에 "CryptDrive / PlainDrive"(자매 앱 CryptDrive와도 동일한 OAuth JSON 키를 자연스러운 로그인 화면 표시로 함께 쓸 수 있는 권장 이름)를 입력하고, "사용자 지원 이메일(User support email)"과 "개발자 연락처 정보(Developer contact information)"에는 Google Cloud 콘솔 드롭다운이나 화면에 표시된 현재 로그인 중인 Google 계정의 이메일 주소를 선택·입력합니다. 애플리케이션 홈페이지(Application home page)에 https://hinatamaxxx.github.io/PlainDrive/ , 개인정보 처리방침 링크(Privacy policy link)에 https://hinatamaxxx.github.io/PlainDrive/privacy.html , 승인된 도메인(Authorized domains)에 hinatamaxxx.github.io 를 입력하고 저장합니다(미입력 시 "앱 게시(Publish app)"가 활성화되지 않습니다).
        4. 대상(Audience): 사용자 유형을 "외부(External)"로 설정합니다. 생성 후 게시 상태에서 "앱 게시(Publish app)" → "확인(Confirm)"을 눌러 "프로덕션(In production)"으로 전환합니다("테스트(Testing)" 상태로 두면 403 오류가 발생하고 7일마다 로그인이 만료됩니다). 인증 심사는 신청하지 마세요.
        5. 데이터 액세스(Data access / Scopes): https://www.googleapis.com/auth/drive 만 추가하고 저장합니다. 다른 범위는 추가하지 마세요.
        6. 클라이언트(Clients): 유형 "데스크톱 앱(Desktop app)", 이름 "CryptDrive - PlainDrive"(또는 "CryptDrive / PlainDrive", 기존 클라이언트를 유지하며 추가할 때는 "CryptDrive-2" 등). "AI 기반 에이전트에 이 클라이언트 사용(Use this client for an AI-powered agent)"은 체크하지 않습니다. 생성 직후 팝업을 닫기 전에 "JSON 다운로드(Download JSON)"를 눌러 Downloads 폴더에 저장합니다.
        7. 결제 계정(결제 수단)은 등록하지 마세요. 할당량 증가도 요청하지 마세요.

        진행 규칙:
        - 위 1~7단계 화면 조작은 처음부터 끝까지 브라우저에서 자동으로 진행해 주세요.
        - 저에게 확인이나 조작을 요청하는 경우는 최초 Google 계정 확인, Google 계정 로그인(비밀번호·2단계 인증), Google Cloud 최초 서비스 약관 동의, 또는 브라우저가 파일 다운로드 확인으로 멈춘 경우에만 한정해 주세요.
        - 게시 상태가 "테스트(Testing)"인 채로 작업을 끝내지 마세요. 인증(검증) 심사도 제출하지 마세요.
        - 클라이언트 ID와 클라이언트 보안 비밀번호(Client secret) 값은 채팅이나 로그에 절대 적지 마세요.
        - 화면 명칭이나 위치가 바뀌었다면 추측하지 말고 Google 공식 문서(https://developers.google.com/workspace/guides/create-credentials)에서 확인한 뒤 진행해 주세요.
        - 완료되면 위 1~7이 모두 설정되었음과 JSON 파일 다운로드가 완료되었음을 목록으로 보고해 주세요.
        """;

    /// <summary><see cref="AiPrompt"/> in Simplified Chinese.</summary>
    public const string AiPromptSimplifiedChinese = """
        请在浏览器中全程自动完成 Google Cloud 上的配置，为 PlainDrive（一款将 Google 云端硬盘直接挂载为虚拟 USB 驱动器或 Windows 资源管理器驱动器的 Windows 应用）启用 Google Drive API（桌面应用 OAuth 客户端），并下载 JSON 密钥文件。

        请先在浏览器中打开 Google Cloud 控制台（https://console.cloud.google.com/）并检查登录状态：
        - 如果尚未登录 Google 账号，请提示我使用要注册 Google Drive API 的 Google 账号登录，并等待我完成登录。
        - 如果已经登录，请确认屏幕上显示的当前已登录 Google 账号，向我询问：“是否可以使用当前登录的此 Google 账号为 PlainDrive 注册 Google Drive API？”，并在获得我确认后再开始操作。

        PlainDrive 参考信息（如果可以访问网页，请先查看最新配置指南页面 https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html ，若界面名称或步骤有更新请优先遵循最新说明；如果无法获取该页面，请仅依据本提示词中的以下步骤完成全部操作）：
        - 官方仓库：https://github.com/hinatamaxxx/PlainDrive
        - AI 代理配置规范（AGENTS.md）：https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - 配置指南页面：https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - 规格说明：PlainDrive 不通过任何外部辅助软件，直接与 Google Drive API 通信。需要创建的是桌面应用（Desktop app）OAuth 客户端（目标对象 = 外部/External、正式版/In production，无需审核、无需绑定结算方式，权限范围仅限 https://www.googleapis.com/auth/drive）。本次任务仅在 Google Cloud 中创建 OAuth 客户端并下载 JSON 文件，不需要安装 PlainDrive 本体。

        检查现有项目与 OAuth 客户端（可与姊妹应用 CryptDrive 共用・重要）：
        - 创建新项目前，请先检查 Google Cloud 项目选择器中是否已存在“CryptDrive - PlainDrive”、“PlainDrive”（plaindrive-*）或姊妹应用“CryptDrive”（cryptdrive-*）项目。如已存在，切勿擅自新建或删除，请向我确认并推荐直接复用该项目（顺便检查第 2–7 项，并可按需将品牌宣传应用名称更新为“CryptDrive / PlainDrive”）。
        - 若项目中已有“桌面应用”OAuth 客户端，切勿擅自删除：请说明删除密钥不会删除 Google 云端硬盘文件，但会使使用旧密钥的其他电脑掉线，让我选择保留旧客户端并新增一个（如“CryptDrive-2”，推荐）还是删除重建。

        需要全程自动完成的目标状态：
        1. 项目：新建一个项目（名称：CryptDrive - PlainDrive，建议 ID：cryptdrive-plaindrive-<自定义字母和数字>）。如果要使用已有项目，请先向我确认。位置（Location）保持“无组织（No organization）”，绝对不要点击 $300 免费试用激活按钮。
        2. API：在“API 和服务（APIs & Services）” → “库（Library）”中启用（Enable）Google Drive API。
        3. “Google Auth Platform”的“品牌宣传（Branding）”：将应用名称（App name）设为“CryptDrive / PlainDrive”（推荐，可与姊妹应用 CryptDrive 共用同一份 OAuth JSON 密钥并自然显示登录名称），在“用户支持电子邮件（User support email）”和“开发者联系信息（Developer contact information）”中选择或填写 Google Cloud 控制台下拉菜单或页面上显示的当前已登录 Google 账号邮箱。将应用首页（Application home page）设为 https://hinatamaxxx.github.io/PlainDrive/ ，隐私权政策链接（Privacy policy link）设为 https://hinatamaxxx.github.io/PlainDrive/privacy.html ，已获授权的网域（Authorized domains）设为 hinatamaxxx.github.io ，然后保存（未填写这些信息将无法点击“发布应用（Publish app）”）。
        4. 目标对象（Audience）：将用户类型设为“外部（External）”。创建后，在发布状态下点击“发布应用（Publish app）” → “确认（Confirm）”，将状态切换为“正式版（In production）”（停留在“测试中（Testing）”会导致 403 错误且 7 天后登录失效）。不要提交应用验证审核。
        5. 数据访问权限（Data access / Scopes）：仅添加 https://www.googleapis.com/auth/drive 并保存，不要添加其他权限范围。
        6. 客户端（Clients）：类型选择“桌面应用（Desktop app）”，名称填“CryptDrive - PlainDrive”（或“CryptDrive / PlainDrive”；保留现有客户端另行新增时可用“CryptDrive-2”等）。不要勾选“将此客户端用于 AI 代理（Use this client for an AI-powered agent）”。创建完成后，在关闭弹窗前立即点击“下载 JSON（Download JSON）”并保存到 Downloads 文件夹。
        7. 不要绑定结算账号（付款方式），也不要申请提高配额。

        操作约定：
        - 请在浏览器中全程自动完成以上第 1–7 步的页面操作。
        - 仅在首次确认 Google 账号、登录 Google 账号（输入密码或两步验证）、首次同意 Google Cloud 服务条款，或浏览器弹出文件下载确认而暂停时，才向我请求确认或操作。
        - 切勿在发布状态仍为“测试中（Testing）”时结束操作，也不要提交应用验证审核。
        - 切勿在聊天或日志中输出或粘贴客户端 ID 或客户端密钥（Client secret）的值。
        - 如果页面名称或菜单位置发生变化，请勿猜测，先查阅 Google 官方文档（https://developers.google.com/workspace/guides/create-credentials）后再继续。
        - 完成后，请以清单形式汇报以上第 1–7 项均已配置完毕，并确认 JSON 文件已下载完成。
        """;

    /// <summary><see cref="AiPrompt"/> in Traditional Chinese.</summary>
    public const string AiPromptTraditionalChinese = """
        請在瀏覽器中全程自動完成 Google Cloud 的設定，為 PlainDrive（一款將 Google 雲端硬碟直接掛載為虛擬 USB 磁碟機或 Windows 檔案總管磁碟機的 Windows 應用程式）建立 Google Drive API（電腦版應用程式 OAuth 用戶端），並下載 JSON 金鑰檔案。

        請先在瀏覽器中開啟 Google Cloud 控制台（https://console.cloud.google.com/）並確認登入狀態：
        - 如果尚未登入 Google 帳戶，請引導我使用要註冊 Google Drive API 的 Google 帳戶登入，並等待我完成登入。
        - 如果已經登入，請確認畫面上顯示的目前登入 Google 帳戶，向我詢問：「是否可以使用目前登入的這個 Google 帳戶為 PlainDrive 註冊 Google Drive API？」，待我確認後再開始作業。

        PlainDrive 參考資訊（若可以存取網頁，請先檢視最新設定指南頁面 https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html ，若畫面名稱或步驟有更新請優先依最新說明操作；若無法取得該頁面，請僅依本提示詞中的以下步驟完成全部作業）：
        - 官方儲存庫：https://github.com/hinatamaxxx/PlainDrive
        - AI 代理程式設定規格書（AGENTS.md）：https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - 設定指南頁面：https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - 規格說明：PlainDrive 不經由外部輔助軟體，直接與 Google Drive API 通訊。需建立的是電腦版應用程式（Desktop app）OAuth 用戶端（目標對象＝外部／External、正式版／In production，免審查、免綁定帳單，範圍僅限 https://www.googleapis.com/auth/drive）。本次作業僅限於在 Google Cloud 建立 OAuth 用戶端並下載 JSON 檔案，不需安裝 PlainDrive 本體。

        檢查既有專案與 OAuth 用戶端（可與姊妹應用 CryptDrive 共用・重要）：
        - 建立新專案前，請先檢查 Google Cloud 專案選擇器中是否已存在「CryptDrive - PlainDrive」、「PlainDrive」（plaindrive-*）或姊妹應用「CryptDrive」（cryptdrive-*）專案。若已存在，切勿擅自新建或刪除，請向我確認並建議直接重複使用該專案（順帶檢查第 2–7 項，並可依需求將品牌宣傳應用程式名稱更新為「CryptDrive / PlainDrive」）。
        - 若專案中已有「桌面應用程式」OAuth 用戶端，切勿擅自刪除：請說明刪除金鑰不會刪除 Google 雲端硬碟檔案，但會讓使用舊金鑰的其他電腦登出，讓我選擇保留舊用戶端並新增一個（如「CryptDrive-2」，推薦）或刪除重建。

        需要全程自動完成的最終狀態：
        1. 專案：建立新專案（名稱：CryptDrive - PlainDrive，建議 ID：cryptdrive-plaindrive-<自訂英數字>）。若要沿用現有專案，請先向我確認。位置（Location）維持「無機構（No organization）」，絕對不要點擊 $300 免費試用啟用按鈕。
        2. API：在「API 和服務（APIs & Services）」 → 「程式庫（Library）」中啟用（Enable）Google Drive API。
        3. 「Google Auth Platform」的「品牌宣傳（Branding）」：將應用程式名稱（App name）設為「CryptDrive / PlainDrive」（推薦，可與姊妹應用 CryptDrive 共用同一份 OAuth JSON 金鑰並自然顯示登入名稱），在「使用者支援電子郵件（User support email）」與「開發人員聯絡資訊（Developer contact information）」中選擇或輸入 Google Cloud 控制台下拉選單或畫面上顯示的目前登入 Google 帳戶電子郵件地址。將應用程式首頁（Application home page）設為 https://hinatamaxxx.github.io/PlainDrive/ ，隱私權政策連結（Privacy policy link）設為 https://hinatamaxxx.github.io/PlainDrive/privacy.html ，已授權網域（Authorized domains）設為 hinatamaxxx.github.io ，然後儲存（未填寫將無法點擊「發布應用程式（Publish app）」）。
        4. 目標對象（Audience）：將使用者類型設為「外部（External）」。建立後，於發布狀態下點擊「發布應用程式（Publish app）」 → 「確認（Confirm）」，將狀態切換為「正式版（In production）」（停留在「測試中（Testing）」會發生 403 錯誤且權杖會在 7 天後失效）。請勿提交驗證審查。
        5. 資料存取權（Data access / Scopes）：僅新增 https://www.googleapis.com/auth/drive 並儲存，不要新增其他範圍。
        6. 用戶端（Clients）：類型選擇「電腦版應用程式（Desktop app）」，名稱輸入「CryptDrive - PlainDrive」（或「CryptDrive / PlainDrive」；保留既有客戶端另行新增時可用「CryptDrive-2」等）。不要勾選「將此用戶端用於 AI 代理程式（Use this client for an AI-powered agent）」。建立完成後，在關閉對話方塊前立即點擊「下載 JSON（Download JSON）」並儲存至 Downloads 資料夾。
        7. 不要連結帳單帳戶（付款方式），也不要申請提高配額。

        作業約定：
        - 請在瀏覽器中全程自動完成以上第 1–7 步的畫面操作。
        - 僅在最初確認 Google 帳戶、登入 Google 帳戶（密碼與兩步驟驗證）、首次同意 Google Cloud 服務條款，或瀏覽器因下載確認而暫停時，才向我請求確認或操作。
        - 請勿在發布狀態仍為「測試中（Testing）」時結束作業，也不要送出應用程式驗證審查。
        - 請勿在聊天或記錄中輸出或貼上用戶端 ID 或用戶端密碼（Client secret）的值。
        - 若畫面名稱或位置有所變更，請勿猜測，先查閱 Google 官方文件（https://developers.google.com/workspace/guides/create-credentials）後再繼續。
        - 完成後，請以清單回報以上第 1–7 項皆已設定完成，並確認 JSON 檔案已下載完成。
        """;

    /// <summary><see cref="AiPrompt"/> in Spanish.</summary>
    public const string AiPromptSpanish = """
        Por favor, configura automáticamente de principio a fin en el navegador la API de Google Drive (cliente OAuth de tipo «App de escritorio» / «Desktop app») en Google Cloud para PlainDrive (una aplicación de Windows para montar Google Drive directamente como unidad USB virtual o unidad de Windows Explorer) y descarga el archivo JSON de la clave.

        Primero, abre Google Cloud Console (https://console.cloud.google.com/) en el navegador y verifica el estado de inicio de sesión:
        - Si no hay ninguna cuenta de Google con sesión iniciada, indícame que inicie sesión con la cuenta de Google en la que deseo registrar la API de Google Drive y espera hasta que termine de iniciar sesión.
        - Si ya hay una cuenta de Google con sesión iniciada, comprueba en pantalla la cuenta de Google actual, pregúntame: «¿Deseas registrar la API de Google Drive para PlainDrive en esta cuenta de Google con sesión iniciada?» y comienza la configuración solo después de que yo confirme.

        Información de referencia de PlainDrive (si tienes acceso a la web, consulta primero la página de guía de configuración más reciente en https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html y da prioridad a cualquier paso actualizado allí; si no se puede acceder a esa página, completa todo usando únicamente las instrucciones de este texto):
        - Repositorio oficial: https://github.com/hinatamaxxx/PlainDrive
        - Especificación de configuración para agentes de IA (AGENTS.md): https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - Página de guía de configuración: https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - Especificación: PlainDrive se comunica directamente con la API de Google Drive sin software intermedio. Crea un cliente OAuth de tipo «App de escritorio» (Desktop app) con Público (Audience) = Externo (External) y En producción (In production) (sin verificación ni facturación) y alcance (scope) = únicamente https://www.googleapis.com/auth/drive. Esta tarea solo consiste en crear el cliente OAuth en Google Cloud y descargar su JSON; no instales PlainDrive.

        Comprobación de proyectos y clientes OAuth existentes (reutilizable entre apps hermanas CryptDrive y PlainDrive — IMPORTANTE):
        - Antes de crear un proyecto nuevo, revisa el selector de proyectos de Google Cloud por si ya existe «CryptDrive - PlainDrive», «PlainDrive» (plaindrive-*) o de la app hermana «CryptDrive» (cryptdrive-*). Si existe, NO crees otro ni lo borres por tu cuenta: pregúntame y recomienda reutilizarlo (revisando los pasos 2–7 y ofreciendo actualizar el Nombre de la app en Marca a «CryptDrive / PlainDrive»).
        - Si ya hay un cliente OAuth de tipo «App de escritorio», NO lo borres sin preguntar: explica que borrarlo nunca elimina archivos de Google Drive, pero cerrará sesión en otros PCs que usen esa clave, y déjame elegir entre añadir un segundo cliente (p. ej. «CryptDrive-2», recomendado) o borrar y crear uno nuevo.

        Estado final que debes configurar automáticamente de principio a fin:
        1. Proyecto: crea un proyecto nuevo (nombre: CryptDrive - PlainDrive, ID sugerido: cryptdrive-plaindrive-<letras-y-dígitos>). Pregúntame primero si vas a reutilizar un proyecto existente. Mantén Ubicación (Location) en «Sin organización» («No organization») y NUNCA hagas clic en el botón para activar la prueba gratuita de $300.
        2. API: habilita Google Drive API en «APIs y servicios» («APIs & Services») → «Biblioteca» («Library»).
        3. Desarrollo de la marca (Branding) en «Google Auth Platform»: establece el Nombre de la app (App name) en «CryptDrive / PlainDrive» (recomendado para reutilizar la misma clave JSON en PlainDrive y su app hermana CryptDrive con marca natural al iniciar sesión), y tanto en «Correo electrónico de asistencia al usuario» («User support email») como en «Información de contacto del desarrollador» («Developer contact information»), selecciona o ingresa el correo electrónico de la cuenta de Google con sesión iniciada actualmente que aparece en el menú desplegable o en la pantalla de Google Cloud Console. Establece la página principal de la aplicación en https://hinatamaxxx.github.io/PlainDrive/ , el enlace a la política de privacidad en https://hinatamaxxx.github.io/PlainDrive/privacy.html y los dominios autorizados en hinatamaxxx.github.io , y luego guarda (es obligatorio para habilitar «Publicar aplicación» / «Publish app»).
        4. Público (Audience): establece el tipo de usuario en «Externo» («External»). Después de crearlo, en Estado de publicación haz clic en «Publicar aplicación» («Publish app») → «Confirmar» («Confirm») para cambiar el estado a «En producción» («In production») (dejarlo en Prueba provoca errores 403 y vencimiento de sesión a los 7 días). No lo envíes a verificación.
        5. Acceso a los datos (alcances / scopes): agrega únicamente https://www.googleapis.com/auth/drive y guarda. No agregues ningún otro alcance.
        6. Cliente: tipo «App de escritorio» («Desktop app»), nombre «CryptDrive - PlainDrive» (o «CryptDrive / PlainDrive», o «CryptDrive-2» al añadir junto a uno existente). Deja desmarcada la casilla «Usar este cliente para un agente impulsado por IA» («Use this client for an AI-powered agent»). Justo después de crearlo, haz clic en «Descargar JSON» («Download JSON») antes de cerrar el cuadro de diálogo y guárdalo en la carpeta Descargas (Downloads).
        7. No vincules ninguna cuenta de facturación ni método de pago, y no solicites aumento de cuota.

        Reglas de ejecución:
        - Realiza los pasos 1 a 7 automáticamente de principio a fin en el navegador.
        - Detente y pídeme intervención ÚNICAMENTE para la confirmación inicial de la cuenta de Google, el inicio de sesión en Google (contraseña o verificación en 2 pasos), la aceptación inicial de los Términos de Servicio de Google Cloud o si el navegador muestra un aviso para confirmar la descarga del archivo.
        - No termines mientras el estado de publicación siga en «Prueba» («Testing»), ni envíes la aplicación a verificación.
        - Nunca escribas ni pegues el ID de cliente ni el secreto de cliente en el chat ni en registros.
        - Si el nombre o la ubicación de una pantalla cambió, no adivines: consulta primero la documentación oficial de Google (https://developers.google.com/workspace/guides/create-credentials).
        - Al terminar, entrega una lista de verificación confirmando que los puntos 1 a 7 están completos y que el archivo JSON se descargó correctamente.
        """;

    /// <summary><see cref="AiPrompt"/> in Brazilian Portuguese.</summary>
    public const string AiPromptPortuguese = """
        Configure automaticamente do início ao fim no navegador, no Google Cloud, a Google Drive API (cliente OAuth do tipo App para computador) para o PlainDrive (um aplicativo Windows para montar o Google Drive diretamente como unidade USB virtual ou unidade no Explorador do Windows) e faça o download do arquivo de chave JSON.

        Primeiro, abra o Console do Google Cloud (https://console.cloud.google.com/) no navegador e verifique o status de login:
        - Se não houver nenhuma Conta do Google conectada, peça que eu faça login com a Conta do Google na qual desejo registrar a Google Drive API e aguarde até que eu conclua o login.
        - Se já houver uma Conta do Google conectada, verifique a Conta do Google exibida na tela, pergunte: "Posso registrar a Google Drive API para o PlainDrive nesta Conta do Google conectada no momento?" e só inicie a configuração após a minha confirmação.

        Informações de referência do PlainDrive (se você tiver acesso à web, verifique primeiro a página mais recente do guia de configuração em https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html e dê prioridade a quaisquer passos atualizados; se não for possível acessar essa página, conclua tudo usando apenas as instruções deste prompt):
        - Repositório oficial: https://github.com/hinatamaxxx/PlainDrive
        - Especificação de configuração para agentes de IA (AGENTS.md): https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - Página do guia de configuração: https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - Especificação: o PlainDrive se comunica diretamente com a Google Drive API, sem nenhum software intermediário. Crie um cliente OAuth do tipo App para computador (Desktop app) com Público-alvo = Externo (External) e Em produção (In production) — sem envio para verificação e sem faturamento — e escopo = apenas https://www.googleapis.com/auth/drive. Esta tarefa cobre apenas a criação do cliente OAuth no Google Cloud e o download do arquivo JSON; não instale o PlainDrive.

        Verificação de projetos e clientes OAuth existentes (reutilizável nos apps irmãos CryptDrive e PlainDrive — IMPORTANTE):
        - Antes de criar um novo projeto, verifique no seletor do Google Cloud se já existe "CryptDrive - PlainDrive", "PlainDrive" (plaindrive-*) ou do app irmão "CryptDrive" (cryptdrive-*). Se existir, NÃO crie outro nem exclua por conta própria: pergunte-me e recomende reutilizar esse projeto (verificando os passos 2–7 e oferecendo atualizar o Nome do app no Branding para "CryptDrive / PlainDrive").
        - Se já existir um cliente OAuth "App para computador", NÃO o exclua sem perguntar: explique que excluir a chave nunca apaga arquivos do Google Drive, mas desconecta outros PCs que a usam, e deixe-me escolher entre adicionar um novo cliente (ex.: "CryptDrive-2", recomendado) ou excluir e recriar.

        Estado final que deve ser configurado automaticamente do início ao fim:
        1. Projeto: crie um novo projeto (nome: CryptDrive - PlainDrive; sugestão de ID: cryptdrive-plaindrive-<letras-e-números>). Pergunte antes caso queira reutilizar um projeto existente. Mantenha o Local (Location) como "Sem organização (No organization)" e NUNCA clique no botão de ativação da avaliação gratuita de US$ 300.
        2. API: ative a Google Drive API em "APIs e serviços (APIs & Services)" → "Biblioteca (Library)".
        3. Branding (Identidade visual) em "Google Auth Platform": defina o Nome do app (App name) como "CryptDrive / PlainDrive" (recomendado para reutilizar a mesma chave JSON no PlainDrive e no app irmão CryptDrive com marca natural no login). Em "E-mail para suporte ao usuário (User support email)" e "Informações de contato do desenvolvedor (Developer contact information)", selecione ou insira o endereço de e-mail da Conta do Google conectada exibido no menu suspenso ou na tela do Console do Google Cloud. Defina a Página inicial do aplicativo (Application home page) como https://hinatamaxxx.github.io/PlainDrive/ , o Link da Política de Privacidade (Privacy policy link) como https://hinatamaxxx.github.io/PlainDrive/privacy.html e os Domínios autorizados (Authorized domains) como hinatamaxxx.github.io , e salve (obrigatório para habilitar "Publicar aplicativo").
        4. Público-alvo (Audience): defina o Tipo de usuário como "Externo (External)". Após criar, clique em "Publicar aplicativo (Publish app)" → "Confirmar (Confirm)" para mudar o status de publicação para "Em produção (In production)" (deixar em "Em teste / Testing" causa erros 403 e expiração do login em 7 dias). Não envie para verificação.
        5. Acesso a dados (Data access / Escopos): adicione apenas https://www.googleapis.com/auth/drive e salve. Não adicione nenhum outro escopo.
        6. Clientes (Clients): tipo "App para computador (Desktop app)", nome "CryptDrive - PlainDrive" (ou "CryptDrive / PlainDrive", ou "CryptDrive-2" ao adicionar junto a um existente). Deixe desmarcada a opção "Usar este cliente para um agente com tecnologia de IA (Use this client for an AI-powered agent)". Logo após a criação, antes de fechar a caixa de diálogo, clique em "Fazer download do JSON (Download JSON)" e salve o arquivo na pasta Downloads.
        7. Não vincule nenhuma conta de faturamento nem forma de pagamento, e não solicite aumento de cota.

        Regras de execução:
        - Execute os passos 1 a 7 automaticamente do início ao fim no navegador.
        - Pare e peça minha intervenção APENAS para a confirmação inicial da Conta do Google, login na Conta do Google (senha / verificação em duas etapas), aceitação inicial dos Termos de Serviço do Google Cloud ou caso o navegador solicite confirmação para o download do arquivo.
        - Não finalize a tarefa enquanto o status de publicação ainda estiver em "Em teste (Testing)" e não envie o app para verificação.
        - Nunca exiba nem cole o ID do cliente ou a chave secreta do cliente no chat ou em logs.
        - Se o nome de alguma tela ou menu tiver mudado, não adivinhe: consulte primeiro a documentação oficial do Google (https://developers.google.com/workspace/guides/create-credentials).
        - Ao concluir, apresente uma lista confirmando que os itens 1 a 7 foram todos configurados e que o download do arquivo JSON foi concluído.
        """;

    /// <summary><see cref="AiPrompt"/> in French.</summary>
    public const string AiPromptFrench = """
        Veuillez configurer automatiquement de bout en bout dans le navigateur l’API Google Drive (client OAuth de type « Application de bureau ») sur Google Cloud pour PlainDrive (une application Windows pour monter Google Drive directement comme lecteur USB virtuel ou lecteur Explorateur Windows), puis télécharger le fichier clé JSON.

        Commencez par ouvrir la console Google Cloud (https://console.cloud.google.com/) dans le navigateur et vérifiez l’état de connexion :
        - Si aucun compte Google n’est connecté, demandez-moi de me connecter avec le compte Google sur lequel je souhaite enregistrer l’API Google Drive et attendez que j’aie terminé la connexion.
        - Si un compte Google est déjà connecté, vérifiez le compte Google actuellement connecté affiché à l’écran, demandez-moi : « Puis-je enregistrer l’API Google Drive pour PlainDrive sur ce compte Google actuellement connecté ? », et ne commencez la configuration qu’après ma confirmation.

        Informations de référence pour PlainDrive (si vous avez accès au Web, consultez d’abord la dernière version de la page du guide de configuration https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html et donnez la priorité aux étapes mises à jour qui y figurent ; si cette page est inaccessible, effectuez tout uniquement à l’aide des instructions ci-dessous) :
        - Dépôt officiel : https://github.com/hinatamaxxx/PlainDrive
        - Spécification d’installation pour agents IA (AGENTS.md) : https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - Page du guide de configuration : https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - Spécification : PlainDrive communique directement avec l’API Google Drive sans logiciel intermédiaire. Créez un client OAuth de type « Application de bureau » (Desktop app) avec Audience = Externe (External) et état En production (In production), sans demande de validation ni facturation, et avec uniquement le champ d’application (scope) https://www.googleapis.com/auth/drive . Cette tâche se limite à créer le client OAuth sur Google Cloud et à télécharger son fichier JSON ; n’installez pas PlainDrive.

        Vérification des projets et clients OAuth existants (réutilisable entre les apps sœurs CryptDrive et PlainDrive — IMPORTANT) :
        - Avant de créer un projet, vérifiez dans le sélecteur Google Cloud s’il existe déjà un projet « CryptDrive - PlainDrive », « PlainDrive » (plaindrive-*) ou de l’app sœur « CryptDrive » (cryptdrive-*). S’il existe, ne créez pas de nouveau projet et ne supprimez rien sans accord : demandez-moi et recommandez de le réutiliser (en vérifiant les étapes 2–7 et en proposant de mettre à jour le nom de l’application dans Branding vers « CryptDrive / PlainDrive »).
        - Si un client OAuth « Application de bureau » existe déjà, ne le supprimez pas sans accord : expliquez que sa suppression n’efface aucun fichier Google Drive mais déconnectera les autres PC utilisant l’ancienne clé, et laissez-moi choisir entre ajouter un second client (ex. « CryptDrive-2 », recommandé) ou supprimer et recréer.

        État final à configurer automatiquement de bout en bout :
        1. Projet : créez un nouveau projet (nom : CryptDrive - PlainDrive, ID suggéré : cryptdrive-plaindrive-<lettres-et-chiffres>). Demandez-moi d’abord avant de réutiliser un projet existant. Laissez l’emplacement sur « Aucune organisation » (No organization) et ne cliquez JAMAIS sur le bouton d’activation de l’essai gratuit de 300 $.
        2. API : activez Google Drive API dans « API et services » (APIs & Services) → « Bibliothèque » (Library).
        3. Branding dans « Google Auth Platform » : définissez le nom de l’application (App name) sur « CryptDrive / PlainDrive » (recommandé pour réutiliser la même clé JSON sur PlainDrive et l’app sœur CryptDrive avec un affichage naturel à la connexion). Pour « Adresse e-mail d’assistance utilisateur » (User support email) et « Coordonnées du développeur » (Developer contact information), sélectionnez ou saisissez l’adresse e-mail du compte Google actuellement connecté affiché dans le menu déroulant ou à l’écran de la console Google Cloud. Définissez la page d’accueil de l’application (Application home page) sur https://hinatamaxxx.github.io/PlainDrive/ , le lien vers les règles de confidentialité (Privacy policy link) sur https://hinatamaxxx.github.io/PlainDrive/privacy.html et les domaines autorisés (Authorized domains) sur hinatamaxxx.github.io , puis enregistrez (indispensable pour activer « Publier l’application » / Publish app).
        4. Audience : définissez le type d’utilisateur sur « Externe » (External). Après la création, dans l’état de publication, cliquez sur « Publier l’application » (Publish app) → « Confirmer » (Confirm) pour passer en mode « En production » (In production) (si l’application reste en mode Test, les connexions expirent au bout de 7 jours et les utilisateurs non inscrits reçoivent une erreur 403). Ne soumettez pas l’application à la validation.
        5. Accès aux données (Data access / Scopes) : ajoutez uniquement https://www.googleapis.com/auth/drive et enregistrez. N’ajoutez aucun autre champ d’application.
        6. Clients : type « Application de bureau » (Desktop app), nom « CryptDrive - PlainDrive » (ou « CryptDrive / PlainDrive », ou « CryptDrive-2 » en ajout à côté d’un client existant). Laissez la case « Utiliser ce client pour un agent basé sur l’IA » (Use this client for an AI-powered agent) décochée. Juste après la création, avant de fermer la boîte de dialogue, cliquez sur « Télécharger le fichier JSON » (Download JSON) et enregistrez-le dans le dossier Téléchargements (Downloads).
        7. N’associez aucun compte de facturation (mode de paiement) et ne demandez aucune augmentation de quota.

        Règles de déroulement :
        - Effectuez automatiquement de bout en bout les étapes 1 à 7 dans le navigateur.
        - Arrêtez-vous pour me demander une confirmation ou une action UNIQUEMENT pour la confirmation initiale du compte Google, la connexion au compte Google (mot de passe / validation en deux étapes), l’acceptation initiale des conditions d’utilisation de Google Cloud, ou si le navigateur demande une confirmation pour le téléchargement du fichier.
        - Ne terminez pas la tâche tant que l’état de publication est encore « Test » (Testing), et ne soumettez pas l’application à la validation.
        - N’écrivez et ne collez jamais l’ID client ni le code secret du client dans le chat ou les journaux.
        - Si le nom ou l’emplacement d’un écran ou d’un menu a changé, ne devinez pas : vérifiez d’abord dans la documentation officielle de Google (https://developers.google.com/workspace/guides/create-credentials).
        - Une fois terminé, fournissez une liste de contrôle confirmant que les points 1 à 7 sont tous configurés et que le téléchargement du fichier JSON est terminé.
        """;

    /// <summary><see cref="AiPrompt"/> in Indonesian.</summary>
    public const string AiPromptIndonesian = """
        Tolong siapkan Google Drive API (klien OAuth aplikasi Desktop) secara otomatis dari awal hingga akhir di browser pada Google Cloud untuk PlainDrive (aplikasi Windows untuk memasang Google Drive secara langsung sebagai drive USB virtual atau drive Windows Explorer), lalu unduh file kunci JSON-nya.

        Pertama, buka konsol Google Cloud (https://console.cloud.google.com/) di browser dan periksa status login:
        - Jika belum ada akun Google yang login, minta saya untuk login menggunakan akun Google yang ingin saya daftarkan untuk Google Drive API dan tunggu sampai saya selesai login.
        - Jika sudah ada akun Google yang login, periksa akun Google yang sedang login di layar, lalu tanyakan kepada saya: "Apakah boleh mendaftarkan Google Drive API untuk PlainDrive menggunakan akun Google yang sedang login ini?", dan mulai penyiapan hanya setelah saya menyetujuinya.

        Informasi referensi untuk PlainDrive (jika Anda dapat mengakses web, periksa terlebih dahulu halaman panduan penyiapan terbaru di https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html dan prioritaskan langkah terbaru jika ada perubahan nama layar; jika halaman tersebut tidak dapat diambil, selesaikan semuanya hanya dengan mengikuti instruksi di bawah ini):
        - Repositori resmi: https://github.com/hinatamaxxx/PlainDrive
        - Spesifikasi penyiapan untuk agen AI (AGENTS.md): https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - Halaman panduan penyiapan: https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - Spesifikasi: PlainDrive berkomunikasi langsung dengan Google Drive API tanpa perangkat lunak perantara. Buat klien OAuth bertipe Aplikasi desktop (Desktop app) dengan Audiens = Eksternal (External) dan Dalam produksi (In production) (tanpa verifikasi, tanpa penagihan), serta cakupan (scope) = https://www.googleapis.com/auth/drive saja. Tugas ini hanya mencakup pembuatan klien OAuth di Google Cloud dan pengunduhan file JSON-nya; jangan menginstal PlainDrive.

        Pemeriksaan proyek & klien OAuth yang sudah ada (dapat dipakai bersama aplikasi saudara CryptDrive & PlainDrive — PENTING):
        - Sebelum membuat proyek baru, periksa pemilih proyek Google Cloud apakah sudah ada proyek "CryptDrive - PlainDrive", "PlainDrive" (plaindrive-*), atau aplikasi saudara "CryptDrive" (cryptdrive-*). Jika ditemukan, JANGAN membuat proyek baru atau menghapusnya sendiri—tanyakan kepada saya dan sarankan untuk memakai ulang proyek tersebut (memeriksa langkah 2–7 serta menawarkan pembaruan Nama aplikasi Branding ke "CryptDrive / PlainDrive").
        - Jika sudah ada klien OAuth "Aplikasi desktop", JANGAN menghapusnya sendiri: jelaskan bahwa menghapus klien tidak menghapus file Google Drive tetapi akan memutus login di PC lain, lalu biarkan saya memilih menambah klien baru (mis. "CryptDrive-2", disarankan) atau menghapus lalu membuat ulang.

        Kondisi akhir yang harus disiapkan otomatis dari awal hingga akhir:
        1. Proyek: Buat proyek baru (nama: CryptDrive - PlainDrive, saran ID: cryptdrive-plaindrive-<huruf-dan-angka>). Tanyakan kepada saya terlebih dahulu jika ingin menggunakan proyek yang sudah ada. Biarkan Lokasi (Location) pada "Tidak ada organisasi (No organization)", dan JANGAN PERNAH mengeklik tombol aktivasi uji coba gratis $300.
        2. API: Aktifkan Google Drive API melalui "API & Layanan (APIs & Services)" → "Pustaka (Library)".
        3. Pencitraan merek (Branding) di bawah "Google Auth Platform": Isi Nama aplikasi (App name) dengan "CryptDrive / PlainDrive" (disarankan agar kunci JSON OAuth yang sama dapat dipakai bersama di PlainDrive dan aplikasi saudara CryptDrive dengan tampilan login alami), lalu untuk "Email dukungan pengguna (User support email)" dan "Informasi kontak developer (Developer contact information)", pilih atau masukkan alamat email akun Google yang sedang login yang tampil pada dropdown/layar konsol Google Cloud. Isi Halaman beranda aplikasi (Application home page) dengan https://hinatamaxxx.github.io/PlainDrive/ , Tautan kebijakan privasi (Privacy policy link) dengan https://hinatamaxxx.github.io/PlainDrive/privacy.html , dan Domain resmi (Authorized domains) dengan hinatamaxxx.github.io , lalu simpan (wajib diisi agar tombol "Publikasikan aplikasi / Publish app" dapat ditekan).
        4. Audiens (Audience): Atur Jenis pengguna menjadi "Eksternal (External)". Setelah dibuat, pada status publikasi klik "Publikasikan aplikasi (Publish app)" → "Konfirmasi (Confirm)" untuk mengubahnya ke "Dalam produksi (In production)" (jika dibiarkan dalam status "Pengujian / Testing", login akan kedaluwarsa setiap 7 hari dan pengguna yang tidak terdaftar akan terkena error 403). Jangan mengajukan verifikasi.
        5. Akses data (Data access / cakupan): Tambahkan hanya https://www.googleapis.com/auth/drive lalu simpan. Jangan menambahkan cakupan lain apa pun.
        6. Klien (Clients): Tipe "Aplikasi desktop (Desktop app)", nama "CryptDrive - PlainDrive" (atau "CryptDrive / PlainDrive", atau "CryptDrive-2" saat menambah di samping klien lama). Jangan centang "Gunakan klien ini untuk agen yang didukung AI (Use this client for an AI-powered agent)". Segera setelah dibuat, sebelum menutup dialog, klik "Download JSON" dan simpan ke folder Downloads.
        7. Jangan mendaftarkan akun penagihan (metode pembayaran) dan jangan mengajukan peningkatan kuota.

        Aturan pelaksanaan:
        - Lakukan langkah 1–7 di atas secara otomatis dari awal hingga akhir di browser.
        - Berhenti dan minta konfirmasi atau tindakan dari saya HANYA untuk: konfirmasi akun Google di awal, login akun Google (kata sandi / Verifikasi 2 Langkah), persetujuan Persyaratan Layanan Google Cloud pertama kali, atau jika browser berhenti untuk meminta konfirmasi pengunduhan file.
        - Jangan mengakhiri pekerjaan selama status publikasi masih "Pengujian (Testing)", dan jangan mengirimkan permohonan verifikasi aplikasi.
        - Jangan pernah menulis atau menempelkan ID Klien (Client ID) maupun Rahasia Klien (Client secret) ke dalam chat atau log.
        - Jika nama layar atau letak menu berubah, jangan menebak—periksa terlebih dahulu dokumentasi resmi Google (https://developers.google.com/workspace/guides/create-credentials).
        - Setelah selesai, laporkan daftar periksa yang memastikan langkah 1–7 sudah beres seluruhnya dan pengunduhan file JSON telah selesai.
        """;

    /// <summary><see cref="AiPrompt"/> in Thai.</summary>
    public const string AiPromptThai = """
        โปรดตั้งค่า Google Drive API (ไคลเอ็นต์ OAuth สำหรับแอปเดสก์ท็อป) บน Google Cloud ให้โดยอัตโนมัติตั้งแต่ต้นจนจบในเบราว์เซอร์ สำหรับ PlainDrive (แอป Windows สำหรับเมาต์ Google Drive โดยตรงเป็นไดรฟ์ USB เสมือนหรือไดรฟ์ Windows Explorer) และดาวน์โหลดไฟล์คีย์ JSON

        ขั้นแรก ให้เปิด Google Cloud Console (https://console.cloud.google.com/) ในเบราว์เซอร์และตรวจสอบสถานะการลงชื่อเข้าใช้:
        - หากยังไม่ได้ลงชื่อเข้าใช้บัญชี Google โปรดแจ้งให้ฉันลงชื่อเข้าใช้ด้วยบัญชี Google ที่ต้องการลงทะเบียน Google Drive API แล้วรอจนกว่าฉันจะลงชื่อเข้าใช้เสร็จ
        - หากลงชื่อเข้าใช้บัญชี Google อยู่แล้ว ให้ตรวจสอบบัญชี Google ที่กำลังลงชื่อเข้าใช้บนหน้าจอ แล้วถามฉันว่า "ต้องการลงทะเบียน Google Drive API สำหรับ PlainDrive ด้วยบัญชี Google ที่กำลังลงชื่อเข้าใช้อยู่นี้ใช่หรือไม่" และเริ่มดำเนินการหลังจากที่ฉันยืนยันแล้วเท่านั้น

        ข้อมูลอ้างอิงของ PlainDrive (หากสามารถเข้าถึงเว็บได้ โปรดตรวจสอบหน้าคู่มือการตั้งค่าล่าสุดที่ https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html ก่อนและยึดตามขั้นตอนล่าสุดหากชื่อหน้าจอเปลี่ยนไป แต่หากไม่สามารถดึงหน้านั้นได้ ให้ดำเนินการทั้งหมดให้เสร็จสิ้นโดยใช้คำสั่งด้านล่างนี้เพียงอย่างเดียว):
        - คลังข้อมูลอย่างเป็นทางการ: https://github.com/hinatamaxxx/PlainDrive
        - เอกสารข้อกำหนดการตั้งค่าสำหรับ AI (AGENTS.md): https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - หน้าคู่มือการตั้งค่า: https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - ข้อกำหนด: PlainDrive สื่อสารกับ Google Drive API โดยตรงโดยไม่ผ่านซอฟต์แวร์เสริมใดๆ ให้สร้างไคลเอ็นต์ OAuth ประเภทแอปเดสก์ท็อป (กลุ่มเป้าหมาย = ภายนอก / External, สถานะ = ใช้งานจริง / In production, ไม่ต้องส่งตรวจสอบ, ไม่ต้องผูกการเรียกเก็บเงิน และขอบเขต = https://www.googleapis.com/auth/drive เท่านั้น) งานครั้งนี้ครอบคลุมเพียงการสร้างไคลเอ็นต์ OAuth บน Google Cloud และการดาวน์โหลดไฟล์ JSON เท่านั้น ไม่ต้องติดตั้งตัวแอป PlainDrive

        การตรวจสอบโปรเจกต์และไคลเอ็นต์ OAuth เดิม (ใช้ร่วมกับแอปพี่น้อง CryptDrive ได้ — สำคัญ):
        - ก่อนสร้างโปรเจกต์ใหม่ ให้ตรวจสอบรายการเลือกโปรเจกต์ใน Google Cloud ว่ามี “CryptDrive - PlainDrive”, “PlainDrive” (plaindrive-*) หรือแอปพี่น้อง “CryptDrive” (cryptdrive-*) อยู่แล้วหรือไม่ หากพบ ห้ามสร้างใหม่หรือลบทิ้งเอง ให้ถามและแนะนำให้ใช้โปรเจกต์เดิมซ้ำ (ตรวจสอบขั้น 2–7 และเสนออัปเดตชื่อแอปใน Branding เป็น “CryptDrive / PlainDrive”)
        - หากมีไคลเอ็นต์ OAuth ประเภท “แอปเดสก์ท็อป” อยู่แล้ว ห้ามลบเอง อธิบายว่าการลบจะไม่ลบไฟล์ใน Google Drive แต่จะทำให้พีซีเครื่องอื่นที่ใช้คีย์เดิมต้องเข้าสู่ระบบใหม่ และให้ผมเลือกระหว่างเพิ่มไคลเอ็นต์ใหม่คู่กัน (เช่น “CryptDrive-2” แนะนำ) หรือลบแล้วสร้างใหม่

        สถานะสุดท้ายที่ต้องตั้งค่าให้ครบถ้วนโดยอัตโนมัติตั้งแต่ต้นจนจบ:
        1. โปรเจกต์: สร้างโปรเจกต์ใหม่ (ชื่อ: CryptDrive - PlainDrive, ID แนะนำ: cryptdrive-plaindrive-<ตัวอักษรภาษาอังกฤษและตัวเลขตามต้องการ>) หากจะใช้โปรเจกต์เดิมให้ถามยืนยันก่อน คงค่าตำแหน่ง (Location) ไว้เป็น "ไม่มีองค์กร (No organization)" และห้ามคลิกปุ่มเริ่มทดลองใช้ฟรี $300 เด็ดขาด
        2. API: เปิดใช้งาน Google Drive API ในเมนู "API และบริการ (APIs & Services)" → "ไลบรารี (Library)"
        3. การสร้างแบรนด์ (Branding) ภายใต้ "Google Auth Platform": กรอกชื่อแอป (App name) เป็น "CryptDrive / PlainDrive" (แนะนำเพื่อให้ใช้ไฟล์ JSON OAuth เดียวกันได้ทั้ง PlainDrive และแอปพี่น้อง CryptDrive ด้วยชื่อหน้าจอลงชื่อเข้าใช้ที่เหมาะสม) และสำหรับทั้ง "อีเมลสนับสนุนผู้ใช้ (User support email)" และ "ข้อมูลติดต่อของนักพัฒนาซอฟต์แวร์ (Developer contact information)" ให้เลือกหรือกรอกที่อยู่อีเมลของบัญชี Google ที่กำลังลงชื่อเข้าใช้ซึ่งแสดงอยู่ในรายการแบบเลื่อนลงหรือบนหน้าจอ Google Cloud Console ใส่หน้าแรกของแอปพลิเคชัน (Application home page) เป็น https://hinatamaxxx.github.io/PlainDrive/ ลิงก์นโยบายความเป็นส่วนตัว (Privacy policy link) เป็น https://hinatamaxxx.github.io/PlainDrive/privacy.html และโดเมนที่ได้รับอนุญาต (Authorized domains) เป็น hinatamaxxx.github.io แล้วบันทึก (หากไม่กรอกจะไม่สามารถกด "เผยแพร่แอป (Publish app)" ได้)
        4. กลุ่มเป้าหมาย (Audience): ตั้งประเภทผู้ใช้เป็น "ภายนอก (External)" หลังจากสร้างแล้ว ในส่วนสถานะการเผยแพร่ ให้คลิก "เผยแพร่แอป (Publish app)" → "ยืนยัน (Confirm)" เพื่อเปลี่ยนเป็น "ใช้งานจริง (In production)" (หากปล่อยไว้ในสถานะทดสอบ โทเค็นจะหมดอายุใน 7 วัน และผู้ใช้ที่ไม่ได้ลงทะเบียนจะพบข้อผิดพลาด 403) ไม่ต้องส่งคำขอตรวจสอบยืนยันแอป
        5. การเข้าถึงข้อมูล (ขอบเขต / Scopes): เพิ่มเฉพาะ https://www.googleapis.com/auth/drive เท่านั้นแล้วบันทึก ห้ามเพิ่มขอบเขตอื่นใด
        6. ไคลเอ็นต์ (Clients): ประเภท "แอปเดสก์ท็อป (Desktop app)" ชื่อ "CryptDrive - PlainDrive" (หรือ "CryptDrive / PlainDrive" หรือ "CryptDrive-2" เมื่อเพิ่มคู่กับของเดิม) ห้ามทำเครื่องหมายที่ช่อง "ใช้ไคลเอ็นต์นี้สำหรับเอเจนต์ที่ขับเคลื่อนด้วย AI (Use this client for an AI-powered agent)" ทันทีหลังสร้างเสร็จ ก่อนปิดหน้าต่างโต้ตอบ ให้คลิก "ดาวน์โหลด JSON (Download JSON)" และบันทึกไว้ในโฟลเดอร์ Downloads
        7. ไม่ต้องผูกบัญชีสำหรับการเรียกเก็บเงิน (วิธีการชำระเงิน) และไม่ต้องส่งคำขอเพิ่มโควต้า

        ข้อตกลงในการดำเนินการ:
        - ดำเนินการตามขั้นตอนที่ 1–7 ข้างต้นในเบราว์เซอร์ให้ครบถ้วนโดยอัตโนมัติตั้งแต่ต้นจนจบ
        - หยุดเพื่อขอให้ฉันยืนยันหรือดำเนินการเฉพาะในกรณีต่อไปนี้เท่านั้น: การยืนยันบัญชี Google ครั้งแรก, การลงชื่อเข้าใช้บัญชี Google (รหัสผ่าน / การยืนยันแบบ 2 ขั้นตอน), การยอมรับข้อกำหนดในการให้บริการของ Google Cloud ครั้งแรก หรือกรณีที่เบราว์เซอร์หยุดรอการยืนยันการดาวน์โหลดไฟล์
        - ห้ามจบงานในขณะที่สถานะการเผยแพร่ยังเป็น "ทดสอบ (Testing)" และห้ามส่งคำขอตรวจสอบยืนยันแอป
        - ห้ามพิมพ์หรือวางค่า Client ID และ Client Secret ลงในแชทหรือบันทึกใดๆ เด็ดขาด
        - หากชื่อหน้าจอหรือตำแหน่งเมนูเปลี่ยนไป ห้ามคาดเดาเอง ให้ตรวจสอบจากเอกสารทางการของ Google (https://developers.google.com/workspace/guides/create-credentials) ก่อนแล้วจึงดำเนินการต่อ
        - เมื่อดำเนินการเสร็จสิ้น โปรดสรุปรายงานเป็นรายการยืนยันว่าขั้นตอนที่ 1–7 เรียบร้อยครบถ้วนและการดาวน์โหลดไฟล์ JSON เสร็จสมบูรณ์แล้ว
        """;

    /// <summary><see cref="AiPrompt"/> in Vietnamese.</summary>
    public const string AiPromptVietnamese = """
        Hãy tự động thiết lập từ đầu đến cuối trên trình duyệt Google Drive API (OAuth client cho ứng dụng máy tính - Desktop app) trong Google Cloud cho PlainDrive (ứng dụng Windows gắn trực tiếp Google Drive như ổ USB ảo hoặc ổ Windows Explorer), sau đó tải xuống tệp khóa JSON.

        Trước tiên, hãy mở Google Cloud Console (https://console.cloud.google.com/) trên trình duyệt và kiểm tra trạng thái đăng nhập:
        - Nếu chưa đăng nhập tài khoản Google nào, hãy hướng dẫn tôi đăng nhập bằng tài khoản Google mà tôi muốn đăng ký Google Drive API và chờ cho đến khi tôi đăng nhập xong.
        - Nếu đã đăng nhập, hãy kiểm tra tài khoản Google hiện đang đăng nhập hiển thị trên màn hình, hỏi tôi: "Bạn có đồng ý đăng ký Google Drive API cho PlainDrive bằng tài khoản Google hiện đang đăng nhập này không?", và chỉ bắt đầu thao tác sau khi tôi xác nhận.

        Thông tin tham khảo về PlainDrive (nếu bạn có thể truy cập web, hãy kiểm tra trước trang hướng dẫn thiết lập mới nhất tại https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html và ưu tiên các bước đã cập nhật nếu tên màn hình thay đổi; nếu không thể tải trang đó, hãy hoàn tất toàn bộ chỉ bằng các hướng dẫn bên dưới):
        - Kho mã nguồn chính thức: https://github.com/hinatamaxxx/PlainDrive
        - Tài liệu đặc tả thiết lập cho AI agent (AGENTS.md): https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md
        - Trang hướng dẫn thiết lập: https://hinatamaxxx.github.io/PlainDrive/google-api-setup-guide.html
        - Đặc tả kỹ thuật: PlainDrive giao tiếp trực tiếp với Google Drive API mà không cần phần mềm trung gian. Bạn cần tạo một OAuth client loại Ứng dụng máy tính (Desktop app) với Đối tượng (Audience) = Bên ngoài (External) và Đang hoạt động (In production) (không cần gửi xét duyệt, không cần gắn thanh toán), chỉ dùng duy nhất phạm vi (scope) = https://www.googleapis.com/auth/drive. Công việc lần này chỉ gồm tạo OAuth client trên Google Cloud và tải tệp JSON về; không cài đặt ứng dụng PlainDrive.

        Kiểm tra dự án và máy khách OAuth hiện có (dùng chung được với ứng dụng chị em CryptDrive — QUAN TRỌNG):
        - Trước khi tạo dự án mới, hãy kiểm tra danh sách chọn dự án trên Google Cloud xem đã có “CryptDrive - PlainDrive”, “PlainDrive” (plaindrive-*) hay ứng dụng chị em “CryptDrive” (cryptdrive-*) chưa. Nếu có, KHÔNG tự ý tạo mới hay xóa—hãy hỏi tôi và khuyên dùng lại dự án đó (kiểm tra bước 2–7 và đề xuất cập nhật Tên ứng dụng ở Branding thành “CryptDrive / PlainDrive”).
        - Nếu đã có OAuth client loại “Ứng dụng máy tính”, KHÔNG tự ý xóa: hãy giải thích việc xóa không làm mất tệp Google Drive nhưng sẽ làm các máy tính khác dùng khóa cũ bị đăng xuất, rồi để tôi chọn thêm một client mới (vd. “CryptDrive-2”, khuyên dùng) hay xóa để tạo lại.

        Trạng thái đích cần hoàn tất tự động từ đầu đến cuối:
        1. Dự án (Project): Tạo một dự án mới (Tên: CryptDrive - PlainDrive, gợi ý ID: cryptdrive-plaindrive-<chữ-cái-và-số>). Nếu muốn dùng lại dự án có sẵn, hãy hỏi xác nhận tôi trước. Giữ Vị trí (Location) ở mức "Không có tổ chức (No organization)", và TUYỆT ĐỐI KHÔNG bấm vào nút kích hoạt gói dùng thử miễn phí $300.
        2. API: Bật Google Drive API tại mục "API và dịch vụ (APIs & Services)" → "Thư viện (Library)".
        3. Xây dựng thương hiệu (Branding) trong "Google Auth Platform": Đặt Tên ứng dụng (App name) là "CryptDrive / PlainDrive" (khuyến nghị để dùng chung cùng một khóa JSON OAuth cho cả PlainDrive và ứng dụng chị em CryptDrive với tên đăng nhập tự nhiên). Với cả "Email hỗ trợ người dùng (User support email)" và "Thông tin liên hệ của nhà phát triển (Developer contact information)", hãy chọn hoặc nhập địa chỉ email của tài khoản Google đang đăng nhập hiển thị trên menu thả xuống/màn hình của Google Cloud Console. Nhập Trang chủ ứng dụng (Application home page) là https://hinatamaxxx.github.io/PlainDrive/ , Đường liên kết đến chính sách quyền riêng tư (Privacy policy link) là https://hinatamaxxx.github.io/PlainDrive/privacy.html , Miền được ủy quyền (Authorized domains) là hinatamaxxx.github.io rồi lưu lại (bắt buộc phải điền để nút "Xuất bản ứng dụng (Publish app)" có thể bấm được).
        4. Đối tượng (Audience): Chọn Loại người dùng là "Bên ngoài (External)". Sau khi tạo xong, tại phần Trạng thái xuất bản (Publishing status), bấm "Xuất bản ứng dụng (Publish app)" → "Xác nhận (Confirm)" để chuyển sang "Đang hoạt động (In production)" (nếu để ở chế độ Thử nghiệm / Testing thì phiên đăng nhập sẽ hết hạn sau 7 ngày và người dùng chưa thêm vào danh sách thử nghiệm sẽ gặp lỗi 403). Không gửi yêu cầu xác minh (verification).
        5. Quyền truy cập dữ liệu (Data access / Scopes): Chỉ thêm duy nhất https://www.googleapis.com/auth/drive rồi lưu lại. Không thêm bất kỳ phạm vi nào khác.
        6. Máy khách (Clients): Chọn loại "Ứng dụng máy tính (Desktop app)", đặt tên là "CryptDrive - PlainDrive" (hoặc "CryptDrive / PlainDrive", hoặc "CryptDrive-2" khi thêm cùng client cũ). KHÔNG đánh dấu vào ô "Sử dụng máy khách này cho tác nhân hỗ trợ AI (Use this client for an AI-powered agent)". Ngay sau khi tạo xong, trước khi đóng hộp thoại, hãy bấm "Tải xuống JSON (Download JSON)" và lưu vào thư mục Downloads.
        7. Không liên kết tài khoản thanh toán (phương thức thanh toán) và không gửi yêu cầu tăng hạn mức (quota).

        Nguyên tắc thực hiện:
        - Hãy tự động thực hiện toàn bộ các bước 1–7 từ đầu đến cuối trên trình duyệt.
        - Chỉ dừng lại hỏi hoặc nhờ tôi thao tác trong các trường hợp sau: xác nhận tài khoản Google ban đầu, đăng nhập tài khoản Google (mật khẩu / Xác minh 2 bước), đồng ý Điều khoản dịch vụ Google Cloud lần đầu, hoặc khi trình duyệt chặn/hiển thị hộp thoại yêu cầu xác nhận tải tệp.
        - Không kết thúc công việc khi Trạng thái xuất bản vẫn đang ở "Thử nghiệm (Testing)", và không gửi ứng dụng đi xác minh.
        - Tuyệt đối không in hoặc dán Client ID và Client secret vào khung chat hay nhật ký (log).
        - Nếu tên màn hình hoặc vị trí menu có thay đổi, không đoán mò — hãy kiểm tra tài liệu chính thức của Google (https://developers.google.com/workspace/guides/create-credentials) trước khi tiếp tục.
        - Khi hoàn tất, hãy báo cáo danh sách kiểm tra xác nhận tất cả các mục 1–7 đã được thiết lập đầy đủ và tệp JSON đã được tải xuống thành công.
        """;
}
