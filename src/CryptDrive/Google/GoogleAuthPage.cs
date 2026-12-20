using System.Net;
using System.Text;

namespace CryptDrive.Google;

/// <summary>
/// The page the browser shows once Google sends the sign-in back to CryptDrive (http://127.0.0.1:&lt;port&gt;, the port
/// <see cref="GoogleAuth.LoopbackPort"/> unless it is taken): CryptDrive's
/// own card (its cloud-and-shield mark, light or dark as the PC is: prefers-color-scheme), saying what really happened,
/// only after it was checked (<see cref="GoogleAuth.SignInAsync(string?, Action{string}?, Action{string}?, CancellationToken)"/>):
/// <list type="bullet">
/// <item>connected (<see cref="Connected"/>): the account, "CryptDrive を開く" (cryptdrive://auth-complete, opened only
/// when the user clicks the button: the browser asks "CryptDrive を開きますか？"), and the next steps;</item>
/// <item>Google Drive not allowed (<see cref="DriveNotGranted"/>): why, "もう一度 Google の画面を開いてやり直す" (Google's page
/// again, answered by the same sign-in while it waits) and "CryptDrive に戻る";</item>
/// <item>called off at Google (<see cref="Cancelled"/>) or failed (<see cref="Failed"/>): nothing changed, "CryptDrive に戻る".</item>
/// </list>
/// The words are the app's (Loc, in the language it shows), and every value from outside (the address, an error's words,
/// Google's link) is HTML-encoded. Nothing is loaded from anywhere (a strict Content-Security-Policy, no referrer), and the
/// page takes the sign-in's code out of the address bar at once.
/// <para>
/// Connected and called off are shown by CryptDrive's own page on its website instead (<see cref="OfficialPage"/>,
/// docs/auth-complete.html, owner 2026-12-05) whenever that page is there: the loopback address answers with a redirect
/// (<see cref="ConnectedAddress"/>, <see cref="CancelledAddress"/>), so the browser's address bar, and the origin it asks
/// "CryptDrive を開きますか？" for (and remembers with "常に開く"), is https://hinatamaxxx.github.io, not a loopback port.
/// What the page shows goes after "#", which the browser sends to no server. Drive not allowed and failed stay here:
/// the first is answered by the same sign-in again, and the second's words (any text) are not put on the public page.
/// </para>
/// </summary>
internal static class GoogleAuthPage
{
    /// <summary>The link that brings PlainDrive's window to the front (<see cref="CryptDrive.Windows.UriProtocol"/>).</summary>
    public const string ReturnLink = AppBrand.AuthReturnLink;

    /// <summary>PlainDrive's own page for the end of the sign-in, on its website (GitHub Pages: docs/auth-complete.html).</summary>
    public const string OfficialPage = "https://hinatamaxxx.github.io/PlainDrive/auth-complete.html";

    /// <summary>
    /// What the official page carries to show it is that page, in the version whose values (status, lang, account) this app sends.
    /// </summary>
    public const string OfficialPageMarker = "plaindrive-auth-complete-1";

    /// <summary>The official page for a completed sign-in: the account and the language after "#" (never sent to a server).</summary>
    public static string ConnectedAddress(string email) => OfficialAddress(("status", "ok"), ("lang", Language), ("account", email));

    /// <summary>The official page for a sign-in called off on Google's page (nothing changed).</summary>
    public static string CancelledAddress() => OfficialAddress(("status", "cancelled"), ("lang", Language));

    /// <summary>
    /// The few words sent with the redirect to <paramref name="address"/>: a browser follows the redirect and never shows
    /// them, anything else gets the link (encoded).
    /// </summary>
    public static string Redirecting(string address) =>
        "<!doctype html><html lang=\"" + Encode(Language) + "\"><head><meta charset=\"utf-8\"><meta name=\"referrer\" content=\"no-referrer\"><title>" + AppBrand.Name + "</title></head>"
        + "<body><p><a href=\"" + Encode(address) + "\">" + AppBrand.Name + "</a></p></body></html>";

    /// <summary>The language the pages are shown in: the app's.</summary>
    private static string Language => Loc.EffectiveLanguage is { Length: > 0 } code ? code : Loc.Source;

    /// <summary><see cref="OfficialPage"/> with <paramref name="values"/> after "#" (each escaped: no line break nor anything a header could take).</summary>
    private static string OfficialAddress(params (string Name, string Value)[] values) =>
        OfficialPage + "#" + string.Join('&', values.Select(value => $"{Uri.EscapeDataString(value.Name)}={Uri.EscapeDataString(value.Value)}"));

    private enum Tone { Success, Warning, Neutral, Error }

    /// <summary>Connected: Google Drive's access and the refresh token are there, and the account is kept.</summary>
    public static string Connected(string email)
    {
        var body = new StringBuilder();
        body.Append(Status(Tone.Success));
        body.Append(Heading(Loc.T("Google アカウントの連携が完了しました")));
        body.Append(Paragraph(Loc.T("PlainDrive と Google ドライブの接続が正常に完了しました。"), "lead"));
        body.Append("<div class=\"account\"><span class=\"label\">").Append(Encode(Loc.T("接続したアカウント"))).Append("</span><span class=\"email\">")
            .Append(Encode(email)).Append("</span></div>");
        body.Append("<div class=\"actions\">").Append(Button(ReturnLink, Loc.T("PlainDrive を開く"), primary: true, id: "open")).Append("</div>");
        body.Append(Paragraph(Loc.T("ブラウザー上部に「PlainDrive を開きますか？」と表示されたら「PlainDrive を開く」を押してください。アプリに戻ったあと、このタブは閉じて構いません。"), "hint"));
        body.Append("<section class=\"steps\"><h2>").Append(Encode(Loc.T("これからの手順"))).Append("</h2><ol>")
            .Append("<li><span class=\"n\">1</span><span>").Append(Encode(Loc.T("PlainDrive アプリの画面に戻り、アカウントが表示されていることを確認します。"))).Append("</span></li>")
            .Append("<li><span class=\"n\">2</span><span>").Append(Encode(Loc.T("「ドライブ」ページで Google アカウント全体のストレージ（マイドライブ）が自動でマウントされます。"))).Append("</span></li>")
            .Append("</ol></section>");
        return Page(body.ToString());
    }

    /// <summary>
    /// Google Drive's checkbox was left off on Google's consent screen: nothing was kept; Google's page again (the same
    /// sign-in still waits for it) or back to CryptDrive.
    /// </summary>
    public static string DriveNotGranted(string retryUrl)
    {
        var body = new StringBuilder();
        body.Append(Status(Tone.Warning));
        body.Append(Heading(Loc.T("Google ドライブへのアクセスが許可されていません")));
        body.Append(Paragraph(Loc.T("Google の同意画面で「Google ドライブのすべてのファイルの表示、編集、作成、削除」にチェックが入っていなかったため、接続を完了できませんでした。"), "lead"));
        body.Append(Paragraph(Loc.T("PlainDrive に戻って「Google にログイン」（または「Google アカウントを追加…」）をもう一度押し、Google の確認画面でドライブへのアクセス権限にチェックを入れてから「次へ」を押してください。"), "hint"));
        body.Append("<div class=\"actions\">");
        if (retryUrl.StartsWith("https://accounts.google.com/", StringComparison.Ordinal)) body.Append(Button(retryUrl, Loc.T("もう一度 Google の画面を開いてやり直す"), primary: true));
        body.Append(Button(ReturnLink, Loc.T("PlainDrive に戻る"), primary: false)).Append("</div>");
        return Page(body.ToString());
    }

    /// <summary>Called off on Google's page: nothing changed.</summary>
    public static string Cancelled()
    {
        var body = new StringBuilder();
        body.Append(Status(Tone.Neutral));
        body.Append(Heading(Loc.T("Google ログインを取りやめました")));
        body.Append(Paragraph(Loc.T("アカウントの変更は行われていません。PlainDrive に戻って操作を続けられます（このタブは閉じて構いません）。"), "lead"));
        body.Append("<div class=\"actions\">").Append(Button(ReturnLink, Loc.T("PlainDrive に戻る"), primary: false)).Append("</div>");
        return Page(body.ToString());
    }

    /// <summary>The sign-in could not be completed (<paramref name="reason"/>): nothing changed.</summary>
    public static string Failed(string reason)
    {
        var body = new StringBuilder();
        body.Append(Status(Tone.Error));
        body.Append(Heading(Loc.T("ログインが完了しませんでした")));
        body.Append(Paragraph(reason, "lead"));
        body.Append(Paragraph(Loc.T("アカウントの変更は行われていません。PlainDrive に戻って操作を続けられます（このタブは閉じて構いません）。"), "hint"));
        body.Append("<div class=\"actions\">").Append(Button(ReturnLink, Loc.T("PlainDrive に戻る"), primary: false)).Append("</div>");
        return Page(body.ToString());
    }

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    private static string Heading(string text) => $"<h1>{Encode(text)}</h1>";

    private static string Paragraph(string text, string css) => $"<p class=\"{css}\">{Encode(text)}</p>";

    private static string Button(string href, string text, bool primary, string? id = null) =>
        $"<a class=\"button{(primary ? " primary" : "")}\"{(id is null ? "" : $" id=\"{id}\"")} href=\"{Encode(href)}\">{Encode(text)}</a>";

    /// <summary>The round mark at the top of the card: a check (connected), "!" (Drive not allowed), "i" (called off) or "×" (failed).</summary>
    private static string Status(Tone tone) => tone switch
    {
        Tone.Success => """<div class="status success" aria-hidden="true"><svg viewBox="0 0 48 48"><circle cx="24" cy="24" r="22"/><path d="M14 24.5l7 7 13-14" fill="none" stroke="#fff" stroke-width="4" stroke-linecap="round" stroke-linejoin="round"/></svg></div>""",
        Tone.Warning => """<div class="status warning" aria-hidden="true"><svg viewBox="0 0 48 48"><circle cx="24" cy="24" r="22"/><path d="M24 12v15" stroke="#fff" stroke-width="4.5" stroke-linecap="round"/><circle cx="24" cy="35" r="2.8" fill="#fff"/></svg></div>""",
        Tone.Neutral => """<div class="status neutral" aria-hidden="true"><svg viewBox="0 0 48 48"><circle cx="24" cy="24" r="22"/><circle cx="24" cy="14" r="2.8" fill="#fff"/><path d="M24 21v15" stroke="#fff" stroke-width="4.5" stroke-linecap="round"/></svg></div>""",
        _ => """<div class="status error" aria-hidden="true"><svg viewBox="0 0 48 48"><circle cx="24" cy="24" r="22"/><path d="M16 16l16 16M32 16L16 32" stroke="#fff" stroke-width="4.5" stroke-linecap="round"/></svg></div>"""
    };

    /// <summary>PlainDrive's mark: Sky-Blue / Cyan Cloud + USB Connector badge.</summary>
    private const string Logo = """
        <svg class="logo" viewBox="0 0 48 48" aria-hidden="true">
          <defs>
            <linearGradient id="cb" x1=".2" y1="0" x2=".8" y2="1"><stop offset="0" stop-color="#38BDF8"/><stop offset="1" stop-color="#0284C7"/></linearGradient>
            <linearGradient id="cf" x1=".1" y1=".1" x2=".9" y2="1"><stop offset="0" stop-color="#7DD3FC"/><stop offset="1" stop-color="#0EA5E9"/></linearGradient>
            <linearGradient id="ub" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#06B6D4"/><stop offset="1" stop-color="#0E7490"/></linearGradient>
          </defs>
          <circle cx="20.6" cy="19.8" r="13" fill="url(#cb)"/>
          <path d="M8 35.5A7.8 7.8 0 0 1 7.8 19.9A13 13 0 1 1 33.4 18.2A8.4 8.4 0 0 1 33.2 35.5Z" fill="url(#cf)"/>
          <circle cx="35.8" cy="33.2" r="10.6" fill="url(#ub)" stroke="#F0F9FF" stroke-width="1.5"/>
          <path d="M35.8 37.9V27.9M35.8 34.9L31.8 33.4V31.9M35.8 33.4L39.8 32.1V30.9" fill="none" stroke="#FFFFFF" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"/>
          <polygon points="35.8,26 33.8,29 37.8,29" fill="#FFFFFF"/>
          <circle cx="35.8" cy="37.9" r="1.7" fill="#FFFFFF"/>
          <circle cx="31.8" cy="31.5" r="1.3" fill="#FFFFFF"/>
          <rect x="38.7" y="29.8" width="2.2" height="2.2" rx=".4" fill="#FFFFFF"/>
        </svg>
        """;

    private const string Style = """
        :root{color-scheme:light dark;--bg:#f3f3f3;--card:#fff;--text:#1b1b1b;--muted:#5d5d5d;--line:#e4e4e7;--accent:#0369a1;--accent-hover:#075985;--on-accent:#fff;
          --soft:#f0f9ff;--success:#059669;--warning:#d97706;--neutral:#6b7280;--error:#dc2626;--shadow:0 8px 32px rgba(0,0,0,.08)}
        @media (prefers-color-scheme:dark){:root{--bg:#1c1c1c;--card:#2b2b2b;--text:#f5f5f5;--muted:#b6b6b6;--line:#3a3a3a;--accent:#38bdf8;--accent-hover:#7dd3fc;
          --on-accent:#0c4a6e;--soft:#0c4a6e;--success:#10b981;--warning:#f59e0b;--neutral:#9ca3af;--error:#f87171;--shadow:0 8px 32px rgba(0,0,0,.45)}}
        *{box-sizing:border-box}
        html,body{height:100%}
        body{margin:0;display:flex;align-items:center;justify-content:center;padding:24px;background:var(--bg);color:var(--text);
          font:15px/1.65 "Segoe UI Variable Text","Segoe UI","Yu Gothic UI","Meiryo","Microsoft YaHei UI","Microsoft JhengHei UI","Malgun Gothic",system-ui,sans-serif}
        main{width:100%;max-width:560px;background:var(--card);border:1px solid var(--line);border-radius:12px;box-shadow:var(--shadow);padding:28px 32px 30px}
        .brand{display:flex;align-items:center;gap:10px;font-weight:600;font-size:16px;margin-bottom:22px}
        .logo{width:34px;height:34px}
        .status{width:52px;height:52px;margin-bottom:14px}
        .status svg{width:52px;height:52px}
        .success circle:first-child{fill:var(--success)} .warning circle:first-child{fill:var(--warning)}
        .neutral circle:first-child{fill:var(--neutral)} .error circle:first-child{fill:var(--error)}
        h1{font-size:22px;line-height:1.4;margin:0 0 8px;font-weight:600}
        h2{font-size:15px;margin:0 0 10px;font-weight:600}
        p{margin:0 0 12px} .lead{font-size:15px} .hint{color:var(--muted);font-size:13.5px}
        .account{display:flex;flex-wrap:wrap;align-items:center;gap:6px 10px;background:var(--soft);border-radius:8px;padding:10px 14px;margin:14px 0 18px}
        .account .label{color:var(--muted);font-size:13px} .account .email{font-weight:600;word-break:break-all}
        .actions{display:flex;flex-wrap:wrap;gap:10px;margin:6px 0 14px}
        .button{display:inline-flex;align-items:center;justify-content:center;min-height:36px;padding:7px 18px;border-radius:6px;border:1px solid var(--line);
          color:var(--text);text-decoration:none;font-weight:600;font-size:14px;background:transparent}
        .button:hover{border-color:var(--accent)} .button:focus-visible{outline:2px solid var(--accent);outline-offset:2px}
        .button.primary{background:var(--accent);border-color:var(--accent);color:var(--on-accent)} .button.primary:hover{background:var(--accent-hover);border-color:var(--accent-hover)}
        .steps{border-top:1px solid var(--line);margin-top:18px;padding-top:16px}
        .steps ol{list-style:none;margin:0;padding:0}
        .steps li{display:flex;gap:12px;align-items:flex-start;margin:0 0 10px}
        .steps .n{flex:none;width:24px;height:24px;border-radius:50%;background:var(--accent);color:var(--on-accent);font-size:13px;font-weight:700;
          display:inline-flex;align-items:center;justify-content:center;margin-top:1px}
        """;

    /// <summary>
    /// The whole page: its card and the address bar cleaned of the sign-in's code. CryptDrive is only opened when the
    /// user explicitly clicks the "CryptDrive を開く" / "CryptDrive に戻る" link.
    /// </summary>
    private static string Page(string body)
    {
        const string script = "try{history.replaceState(null,'','/')}catch(e){}";
        return "<!doctype html><html lang=\"" + Encode(Language) + "\"><head><meta charset=\"utf-8\">"
            + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
            + "<meta name=\"referrer\" content=\"no-referrer\">"
            + "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:; form-action 'none'; base-uri 'none'\">"
            + "<title>" + AppBrand.Name + "</title><style>" + Style + "</style></head><body><main>"
            + "<header class=\"brand\">" + Logo + "<span>" + AppBrand.Name + "</span></header>"
            + body + "</main><script>" + script + "</script></body></html>";
    }
}
