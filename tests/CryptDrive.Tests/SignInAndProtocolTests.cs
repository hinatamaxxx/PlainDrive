using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Windows;
using Microsoft.Win32;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The Google sign-in's page in the browser and its loopback answer (owner, 2026-12-05), and the "cryptdrive:" links:
/// <list type="bullet">
/// <item>the browser's page says what really happened, only once the code was exchanged and everything checked (the
/// account's address, Google Drive's access, a refresh token): connected (with the account and "CryptDrive を開く",
/// cryptdrive://auth-complete), Drive's checkbox left off (with Google's page again, answered by the same sign-in), called
/// off, or failed; every value from outside HTML-encoded, nothing loaded from anywhere;</item>
/// <item>switching accounts never leaves the PC signed out: the account held stays until another is complete, and is
/// let go at Google only then;</item>
/// <item>Google answers on one fixed loopback port (any free one while it is taken), and connected or called off sends
/// the browser on to CryptDrive's own page on its website (docs/auth-complete.html) when it is there, its values after
/// "#" only; that page shows them as text only, in the app's own words in every language, and runs only its hashed script;</item>
/// <item>a "cryptdrive:" link only ever brings the window forward, and its registration under HKCU is CryptDrive's own
/// (another program's is left alone); the Store's manifest declares the scheme.</item>
/// </list>
/// Nothing here talks to Google or this PC's own sign-in: the token endpoint is the test's, and the files are the test's.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class SignInAndProtocolTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "sign-in-" + Guid.NewGuid().ToString("N"));

    public SignInAndProtocolTests()
    {
        Directory.CreateDirectory(_root);
        Loc.SetForTesting(Loc.Source);
        GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "google-client.json");
        GoogleAuth.TokenFileForTesting.Value = Path.Combine(_root, "google-token.bin");
        File.WriteAllText(GoogleAuth.ClientFileForTesting.Value, """{"installed":{"client_id":"test-client","client_secret":"test-secret","project_id":"test"}}""");
    }

    public void Dispose()
    {
        GoogleAuth.ClientFileForTesting.Value = null;
        GoogleAuth.TokenFileForTesting.Value = null;
        Loc.SetForTesting(Loc.Source);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    // ---------------------------------------------------------------- the page in the browser

    [Fact]
    public void The_connected_page_names_the_account_encoded_and_opens_cryptdrive()
    {
        var html = GoogleAuthPage.Connected("a<b>\"&'@example.com");
        Assert.Contains("Google アカウントの連携が完了しました", html);
        Assert.Contains("a&lt;b&gt;&quot;&amp;&#39;@example.com", html);
        Assert.DoesNotContain("a<b>", html);
        Assert.Contains($"href=\"{AppBrand.AuthReturnLink}\"", html);
        Assert.DoesNotContain("setTimeout", html);
        Assert.DoesNotContain("location.href", html);
        Assert.Contains("PlainDrive を開く", html);
        Assert.Contains("これからの手順", html);
        Assert.Contains("prefers-color-scheme:dark", html);
        // (nothing loaded from anywhere, nothing sent on, the code taken out of the address bar)
        Assert.Contains("Content-Security-Policy", html);
        Assert.Contains("default-src 'none'", html);
        Assert.Contains("name=\"referrer\" content=\"no-referrer\"", html);
        Assert.Contains("history.replaceState", html);
        Assert.DoesNotContain("http://", html.Replace("http://www.w3.org", ""));
        Assert.Contains("<html lang=\"ja\">", html);
    }

    [Fact]
    public void The_other_pages_say_what_happened_and_lead_back()
    {
        var retry = "https://accounts.google.com/o/oauth2/v2/auth?client_id=x&state=a&b=\"c\"";
        var denied = GoogleAuthPage.DriveNotGranted(retry);
        Assert.Contains("Google ドライブへのアクセスが許可されていません", denied);
        Assert.Contains("もう一度 Google の画面を開いてやり直す", denied);
        Assert.Contains("href=\"https://accounts.google.com/o/oauth2/v2/auth?client_id=x&amp;state=a&amp;b=&quot;c&quot;\"", denied);
        Assert.Contains("PlainDrive に戻る", denied);
        Assert.DoesNotContain("location.href", denied);
        // (only Google's own page is offered again)
        Assert.DoesNotContain("evil.example", GoogleAuthPage.DriveNotGranted("https://evil.example/x"));
        var cancelled = GoogleAuthPage.Cancelled();
        Assert.Contains("Google ログインを取りやめました", cancelled);
        Assert.Contains("アカウントの変更は行われていません。", cancelled);
        var failed = GoogleAuthPage.Failed("<script>alert(1)</script>");
        Assert.Contains("ログインが完了しませんでした", failed);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", failed);
        Assert.DoesNotContain("<script>alert", failed);
    }

    [Fact]
    public void The_pages_are_in_every_language_of_the_app()
    {
        try
        {
            foreach (var (code, _) in Loc.Languages.Where(language => language.Code.Length > 0))
            {
                Loc.SetForTesting(code);
                var html = GoogleAuthPage.Connected("me@example.com");
                Assert.Contains(System.Net.WebUtility.HtmlEncode(Loc.T("Google アカウントの連携が完了しました")), html);
                Assert.Contains($"<html lang=\"{code}\">", html);
                if (code != Loc.Source) Assert.DoesNotContain("Google アカウントの連携が完了しました", html);
            }
        }
        finally { Loc.SetForTesting(Loc.Source); }
    }

    // ---------------------------------------------------------------- the loopback answer

    /// <summary>A token reply as Google's endpoint gives it (the scopes granted, an ID token with the address).</summary>
    private static JsonNode Reply(string email, bool drive, string? refresh = "refresh-new")
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"email":"{{email}}"}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var reply = new JsonObject
        {
            ["access_token"] = "access-new", ["expires_in"] = 3600,
            ["scope"] = "openid https://www.googleapis.com/auth/userinfo.email" + (drive ? " " + GoogleAuth.DriveScope : ""),
            ["id_token"] = $"header.{payload}.signature"
        };
        if (refresh is not null) reply["refresh_token"] = refresh;
        return reply;
    }

    /// <summary>
    /// The browser, as the sign-in sees it: each request a connection of its own, handed to the sign-in in memory
    /// (<see cref="GoogleAuth.AcceptForTesting"/>), and the page it answers read back once it closes the connection.
    /// (No loopback socket: a filter of localhost traffic on the test's PC cannot cut it; the browser's own connection
    /// is a socket as before.)
    /// </summary>
    private sealed class FakeBrowser
    {
        private readonly System.Threading.Channels.Channel<Connection> _pending = System.Threading.Channels.Channel.CreateUnbounded<Connection>();

        /// <summary>
        /// (CryptDrive's own page on its website is taken as not there unless a test says otherwise: nothing here asks the
        /// website, and the pages come from the loopback address as before.)
        /// </summary>
        public FakeBrowser(GoogleAuth auth)
        {
            auth.AcceptForTesting = async token => await _pending.Reader.ReadAsync(token);
            auth.OfficialPageCheckForTesting ??= _ => Task.FromResult(false);
        }

        /// <summary>What the browser gets for a request to the sign-in's loopback address (status and page).</summary>
        public async Task<(int Status, string Html)> GetAsync(string url)
        {
            var (status, _, body) = await AnswerAsync(url);
            return (status, body);
        }

        /// <summary>The whole answer: its status, its headers (by name) and its page.</summary>
        public async Task<(int Status, Dictionary<string, string> Headers, string Html)> AnswerAsync(string url)
        {
            var uri = new Uri(url);
            var connection = new Connection(Encoding.ASCII.GetBytes($"GET {uri.PathAndQuery} HTTP/1.1\r\nHost: {uri.Authority}\r\nConnection: close\r\n\r\n"));
            await _pending.Writer.WriteAsync(connection);
            var all = Encoding.UTF8.GetString(await connection.Answered.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            var end = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var lines = all[..end].Split("\r\n");
            var status = int.Parse(lines[0].Split(' ')[1]);
            var headers = lines.Skip(1).Select(line => line.Split(": ", 2)).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase);
            return (status, headers, all[(end + 4)..]);
        }

        private sealed class Connection(byte[] request) : Stream
        {
            private readonly MemoryStream _in = new(request), _out = new();
            public TaskCompletionSource<byte[]> Answered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _in.Read(buffer, offset, count);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(_in.Read(buffer.Span));
            public override void Write(byte[] buffer, int offset, int count) => _out.Write(buffer, offset, count);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _out.Write(buffer.Span);
                return ValueTask.CompletedTask;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                Answered.TrySetResult(_out.ToArray());
                base.Dispose(disposing);
            }
            public override ValueTask DisposeAsync()
            {
                Answered.TrySetResult(_out.ToArray());
                return base.DisposeAsync();
            }
        }
    }

    /// <summary>The address Google would send the browser back to, from the sign-in's own address.</summary>
    private static string Back(string signInUrl, string query)
    {
        var parameters = new Uri(signInUrl).Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));
        return $"{parameters["redirect_uri"]}/?state={Uri.EscapeDataString(parameters["state"])}&{query}";
    }

    [Fact]
    public async Task The_browser_is_answered_only_after_everything_was_checked_and_the_account_kept()
    {
        var auth = GoogleAuth.Load(GoogleAuth.TokenFile);
        var browser = new FakeBrowser(auth);
        var steps = new List<string>();
        auth.PostTokenForTesting = (form, _) =>
        {
            steps.Add("exchange");
            Assert.Equal("the-code", form["code"]);
            Assert.False(string.IsNullOrEmpty(form["code_verifier"]));
            return Task.FromResult(Reply("someone@example.com", drive: true));
        };
        Task<(int Status, string Html)>? page = null;
        var email = await auth.SignInAsync(null, url =>
        {
            Assert.StartsWith("https://accounts.google.com/o/oauth2/v2/auth?", url);
            page = Task.Run(async () =>
            {
                // (a favicon or anything without this sign-in's state is not found, and the sign-in goes on waiting)
                var other = await browser.GetAsync(Back(url, "x=1").Replace("state=", "state=wrong"));
                Assert.Equal(404, other.Status);
                var answer = await browser.GetAsync(Back(url, "code=the-code&scope=x"));
                steps.Add("page");
                return answer;
            });
        }, null, CancellationToken.None);
        var (status, html) = await page!;
        Assert.Equal("someone@example.com", email);
        Assert.Equal(["exchange", "page"], steps);
        Assert.Equal(200, status);
        Assert.Contains("Google アカウントの連携が完了しました", html);
        Assert.Contains("someone@example.com", html);
        Assert.True(auth.IsSignedIn);
        Assert.Equal("someone@example.com", auth.Email);
        // (kept on disk too: read again, the same account)
        Assert.Equal("someone@example.com", GoogleAuth.Load(GoogleAuth.TokenFile).Email);
    }

    [Fact]
    public async Task Drives_checkbox_left_off_keeps_nothing_and_the_same_sign_in_takes_googles_page_again()
    {
        var auth = GoogleAuth.Load(GoogleAuth.TokenFile);
        var browser = new FakeBrowser(auth);
        var exchanges = 0;
        auth.PostTokenForTesting = (_, _) => Task.FromResult(Reply("someone@example.com", drive: ++exchanges > 1));
        var failures = new List<string>();
        var pages = new List<(int Status, string Html)>();
        Task? browsing = null;
        var email = await auth.SignInAsync(null, url => browsing = Task.Run(async () =>
        {
            pages.Add(await browser.GetAsync(Back(url, "code=first")));
            // Nothing was kept meanwhile: the PC is signed in as before (here: not at all).
            Assert.False(auth.IsSignedIn);
            pages.Add(await browser.GetAsync(Back(url, "code=second")));
        }), failures.Add, CancellationToken.None);
        await browsing!;
        Assert.Equal("someone@example.com", email);
        Assert.Equal(2, exchanges);
        Assert.Contains("Google ドライブへのアクセスが許可されていません", pages[0].Html);
        Assert.Contains("もう一度 Google の画面を開いてやり直す", pages[0].Html);
        Assert.Contains("href=\"https://accounts.google.com/o/oauth2/v2/auth?", pages[0].Html);
        Assert.Contains("Google アカウントの連携が完了しました", pages[1].Html);
        Assert.Equal([Loc.T("Google ドライブへのアクセスが許可されませんでした。ログイン画面で Google ドライブへのアクセスにチェックを入れてください。")], failures);
        Assert.True(auth.IsSignedIn);
    }

    [Fact]
    public async Task Switching_accounts_keeps_the_account_held_until_another_is_complete()
    {
        var auth = GoogleAuth.Load(GoogleAuth.TokenFile);
        var browser = new FakeBrowser(auth);
        auth.SignInForTesting("old@example.com", "refresh-old", "test-client");
        var revoked = new List<string>();
        auth.RevokeForTesting = token => { revoked.Add(token); return Task.CompletedTask; };

        // Called off on Google's page: the old account stays, nothing is revoked.
        auth.PostTokenForTesting = (_, _) => throw new InvalidOperationException("no exchange when called off");
        Task<(int Status, string Html)>? page = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => auth.SignInAsync(null, url => page = Task.Run(() => browser.GetAsync(Back(url, "error=access_denied"))), null, CancellationToken.None));
        Assert.Contains("Google ログインを取りやめました", (await page!).Html);
        Assert.Equal(("old@example.com", true), (auth.Email, auth.IsSignedIn));

        // Refused (no refresh token): said on the page, the old account stays.
        auth.PostTokenForTesting = (_, _) => Task.FromResult(Reply("new@example.com", drive: true, refresh: null));
        await Assert.ThrowsAsync<IOException>(() => auth.SignInAsync(null, url => page = Task.Run(() => browser.GetAsync(Back(url, "code=c"))), null, CancellationToken.None));
        Assert.Contains("ログインが完了しませんでした", (await page!).Html);
        Assert.Equal(("old@example.com", true), (auth.Email, auth.IsSignedIn));
        Assert.Empty(revoked);

        // Complete with another account: it is kept at once, and only then the old one is let go at Google.
        auth.PostTokenForTesting = (_, _) => Task.FromResult(Reply("new@example.com", drive: true));
        var email = await auth.SignInAsync(null, url => page = Task.Run(() => browser.GetAsync(Back(url, "code=c"))), null, CancellationToken.None);
        await page!;
        Assert.Equal("new@example.com", email);
        Assert.Equal(("new@example.com", true), (auth.Email, auth.IsSignedIn));
        for (var wait = 0; wait < 50 && revoked.Count == 0; wait++) await Task.Delay(20);
        Assert.Equal(["refresh-old"], revoked);
    }

    // ---------------------------------------------------------------- the loopback port and the official page (owner, 2026-12-05)

    /// <summary>The loopback address Google is told to answer on (the sign-in's redirect_uri).</summary>
    private static string RedirectOf(string signInUrl) =>
        Uri.UnescapeDataString(new Uri(signInUrl).Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2)).Single(part => part[0] == "redirect_uri")[1]);

    [Fact]
    public async Task The_sign_in_answers_on_its_own_port_and_on_any_free_one_while_that_is_taken()
    {
        var auth = GoogleAuth.Load(GoogleAuth.TokenFile);
        var browser = new FakeBrowser(auth);
        auth.PostTokenForTesting = (_, _) => Task.FromResult(Reply("someone@example.com", drive: true));
        async Task<string> SignInAsync()
        {
            string? redirect = null;
            Task? page = null;
            await auth.SignInAsync(null, url =>
            {
                redirect = RedirectOf(url);
                page = Task.Run(() => browser.GetAsync(Back(url, "code=c")));
            }, null, CancellationToken.None);
            await page!;
            return redirect!;
        }

        // Always the same address (outside Windows' dynamic ports), not a new port at every sign-in.
        Assert.InRange(GoogleAuth.LoopbackPort, 1024, 49151);
        var targetPort = GoogleAuth.LoopbackPort;
        try
        {
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, targetPort) { ExclusiveAddressUse = true };
            probe.Start();
        }
        catch (System.Net.Sockets.SocketException)
        {
            // Another unrelated process on this host occupies 47821; verify the exact same fixed-port/fallback contract on a free port.
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
            probe.Start();
            targetPort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            GoogleAuth.LoopbackPortForTesting.Value = targetPort;
        }
        try
        {
            Assert.Equal($"http://127.0.0.1:{targetPort}", await SignInAsync());
            Assert.Equal($"http://127.0.0.1:{targetPort}", await SignInAsync());

            // Taken (by another sign-in, another program): any free port, and the sign-in goes on.
            using (var taken = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, targetPort))
            {
                taken.Start();
                var other = new Uri(await SignInAsync());
                Assert.Equal("127.0.0.1", other.Host);
                Assert.NotEqual(targetPort, other.Port);
                Assert.True(other.Port > 0);
            }

            // Free again: its own port again.
            Assert.Equal($"http://127.0.0.1:{targetPort}", await SignInAsync());
            Assert.Equal("someone@example.com", auth.Email);
        }
        finally
        {
            GoogleAuth.LoopbackPortForTesting.Value = null;
        }
    }

    [Fact]
    public async Task A_completed_sign_in_sends_the_browser_on_to_the_official_page_with_the_account_after_the_hash()
    {
        var auth = GoogleAuth.Load(GoogleAuth.TokenFile);
        var browser = new FakeBrowser(auth);
        var checks = 0;
        auth.OfficialPageCheckForTesting = _ => { checks++; return Task.FromResult(true); };
        auth.PostTokenForTesting = (_, _) => Task.FromResult(Reply("a+b@example.com", drive: true));
        try
        {
            Loc.SetForTesting("en", new Dictionary<string, string>());
            Task<(int Status, Dictionary<string, string> Headers, string Html)>? page = null;
            var email = await auth.SignInAsync(null, url => page = Task.Run(() => browser.AnswerAsync(Back(url, "code=c"))), null, CancellationToken.None);
            var (status, headers, html) = await page!;
            Assert.Equal("a+b@example.com", email);
            Assert.Equal(("a+b@example.com", true), (auth.Email, auth.IsSignedIn));
            Assert.Equal(1, checks);

            // 302 Found to https://hinatamaxxx.github.io/PlainDrive/auth-complete.html, the values after "#" only (the
            // browser sends them to no server: GitHub Pages' logs never see the account), each escaped.
            Assert.Equal(302, status);
            var location = headers["Location"];
            Assert.Equal("https://hinatamaxxx.github.io/PlainDrive/auth-complete.html#status=ok&lang=en&account=a%2Bb%40example.com", location);
            Assert.Equal(GoogleAuthPage.OfficialPage, location[..location.IndexOf('#')]);
            Assert.Equal("a+b@example.com", Fragment(location)["account"]);
            // (no referrer goes on with the redirect, nothing is kept, and a client that does not follow gets the link)
            Assert.Equal("no-referrer", headers["Referrer-Policy"]);
            Assert.Equal("no-store", headers["Cache-Control"]);
            Assert.Contains("href=\"https://hinatamaxxx.github.io/PlainDrive/auth-complete.html#status=ok&amp;lang=en&amp;account=a%2Bb%40example.com\"", html);
            Assert.DoesNotContain("<script", html);
        }
        finally { Loc.SetForTesting(Loc.Source); }
    }

    /// <summary>The values after "#" as the official page reads them (URLSearchParams: "+" is a space, "%2B" a plus).</summary>
    private static Dictionary<string, string> Fragment(string address) =>
        address[(address.IndexOf('#') + 1)..].Split('&').Select(part => part.Split('=', 2))
            .ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1].Replace('+', ' ')));

    [Fact]
    public async Task Called_off_goes_to_the_official_page_and_what_needs_the_sign_in_or_its_words_stays_on_the_loopback()
    {
        var auth = GoogleAuth.Load(GoogleAuth.TokenFile);
        var browser = new FakeBrowser(auth);
        auth.OfficialPageCheckForTesting = _ => Task.FromResult(true);
        auth.SignInForTesting("old@example.com", "refresh-old", "test-client");
        var revoked = new List<string>();
        auth.RevokeForTesting = token => { revoked.Add(token); return Task.CompletedTask; };

        // Called off on Google's page: on to the official page (no values but the language), nothing changed.
        auth.PostTokenForTesting = (_, _) => throw new InvalidOperationException("no exchange when called off");
        Task<(int Status, Dictionary<string, string> Headers, string Html)>? page = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => auth.SignInAsync(null, url => page = Task.Run(() => browser.AnswerAsync(Back(url, "error=access_denied"))), null, CancellationToken.None));
        var cancelled = await page!;
        Assert.Equal(302, cancelled.Status);
        Assert.Equal(GoogleAuthPage.OfficialPage + "#status=cancelled&lang=ja", cancelled.Headers["Location"]);
        Assert.Equal(("old@example.com", true), (auth.Email, auth.IsSignedIn));

        // Failed: its words (any text, such as two addresses) are not put on the public page; the loopback page says them.
        auth.PostTokenForTesting = (_, _) => Task.FromResult(Reply("new@example.com", drive: true, refresh: null));
        await Assert.ThrowsAsync<IOException>(() => auth.SignInAsync(null, url => page = Task.Run(() => browser.AnswerAsync(Back(url, "code=c"))), null, CancellationToken.None));
        var failed = await page!;
        Assert.Equal(200, failed.Status);
        Assert.False(failed.Headers.ContainsKey("Location"));
        Assert.Contains("ログインが完了しませんでした", failed.Html);

        // Google Drive not allowed: Google's page again, answered by this same sign-in, so it stays here too.
        var exchanges = 0;
        auth.PostTokenForTesting = (_, _) => Task.FromResult(Reply("new@example.com", drive: ++exchanges > 1));
        var pages = new List<(int Status, Dictionary<string, string> Headers, string Html)>();
        Task? browsing = null;
        await auth.SignInAsync(null, url => browsing = Task.Run(async () =>
        {
            pages.Add(await browser.AnswerAsync(Back(url, "code=first")));
            pages.Add(await browser.AnswerAsync(Back(url, "code=second")));
        }), null, CancellationToken.None);
        await browsing!;
        Assert.Equal(200, pages[0].Status);
        Assert.Contains("Google ドライブへのアクセスが許可されていません", pages[0].Html);
        Assert.Equal(302, pages[1].Status);
        Assert.Equal(GoogleAuthPage.ConnectedAddress("new@example.com"), pages[1].Headers["Location"]);
        Assert.Equal("new@example.com", auth.Email);
        for (var wait = 0; wait < 50 && revoked.Count == 0; wait++) await Task.Delay(20);
        Assert.Equal(["refresh-old"], revoked);
    }

    [Fact]
    public async Task A_check_of_the_official_page_that_does_not_answer_in_time_leaves_the_loopback_page()
    {
        var auth = GoogleAuth.Load(GoogleAuth.TokenFile);
        var browser = new FakeBrowser(auth);
        // (offline, not published yet, or too slow: the check's own time is up; that is "not there", never the sign-in called off)
        auth.OfficialPageCheckForTesting = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return true;
        };
        auth.PostTokenForTesting = (_, _) => Task.FromResult(Reply("someone@example.com", drive: true));
        Task<(int Status, string Html)>? page = null;
        var email = await auth.SignInAsync(null, url => page = Task.Run(() => browser.GetAsync(Back(url, "code=c"))), null, CancellationToken.None);
        var (status, html) = await page!;
        Assert.Equal("someone@example.com", email);
        Assert.Equal(200, status);
        Assert.Contains("Google アカウントの連携が完了しました", html);
        Assert.Contains($"href=\"{AppBrand.AuthReturnLink}\"", html);
        Assert.DoesNotContain("setTimeout", html);
        Assert.DoesNotContain("location.href", html);
    }

    // ---------------------------------------------------------------- docs/auth-complete.html (the official page)

    /// <summary>The official page's text ids and the app's words they show (as <see cref="GoogleAuthPage"/> shows them).</summary>
    private static readonly Dictionary<string, string> OfficialPageWords = new()
    {
        ["okTitle"] = "Google アカウントの連携が完了しました",
        ["okLead"] = "PlainDrive と Google ドライブの接続が正常に完了しました。",
        ["account"] = "接続したアカウント",
        ["open"] = "PlainDrive を開く",
        ["okHint"] = "ブラウザー上部に「PlainDrive を開きますか？」と表示されたら「PlainDrive を開く」を押してください。アプリに戻ったあと、このタブは閉じて構いません。",
        ["steps"] = "これからの手順",
        ["step1"] = "PlainDrive アプリの画面に戻り、アカウントが表示されていることを確認します。",
        ["step2"] = "「ドライブ」ページで Google アカウント全体のストレージ（マイドライブ）が自動でマウントされます。",
        ["cancelledTitle"] = "Google ログインを取りやめました",
        ["cancelledLead"] = "アカウントの変更は行われていません。PlainDrive に戻って操作を続けられます（このタブは閉じて構いません）。",
        ["back"] = "PlainDrive に戻る",
    };

    private static string Repository()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "CryptDrive.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);
        return folder!.FullName;
    }

    /// <summary>docs/auth-complete.html as the browser parses it (line breaks as "\n", whatever the checkout's).</summary>
    private static string OfficialPageSource() =>
        File.ReadAllText(Path.Combine(Repository(), "docs", "auth-complete.html")).Replace("\r\n", "\n");

    [Fact]
    public void The_official_page_is_on_the_website_where_the_app_sends_the_browser_and_marked_as_itself()
    {
        Assert.Equal("https://hinatamaxxx.github.io/PlainDrive/auth-complete.html", GoogleAuthPage.OfficialPage);
        var html = OfficialPageSource();
        var marker = $"<meta name=\"plaindrive-page\" content=\"{GoogleAuthPage.OfficialPageMarker}\">";
        Assert.InRange(Encoding.UTF8.GetByteCount(html[..html.IndexOf(marker, StringComparison.Ordinal)]), 0, 16 * 1024 - 200);
        // Never in a search engine, nor in the site map.
        Assert.Contains("<meta name=\"robots\" content=\"noindex, nofollow\">", html);
        Assert.DoesNotContain("auth-complete", File.ReadAllText(Path.Combine(Repository(), "docs", "sitemap.xml")));
        // It reads the values after "#" (never sent to a server) and offers a manual link to open CryptDrive (no auto-redirect).
        Assert.Contains("new URLSearchParams(location.hash.slice(1))", html);
        Assert.Contains($"href=\"{GoogleAuthPage.ReturnLink}\"", html);
        Assert.DoesNotContain("setTimeout", html);
        Assert.DoesNotContain("location.href", html);
        // ...and takes them out of the address bar at once.
        Assert.Contains("history.replaceState(", html);
    }

    [Fact]
    public void The_official_page_shows_what_it_is_given_as_text_only_and_loads_nothing()
    {
        var html = OfficialPageSource();
        // Only as text: nothing given after "#" is ever taken as HTML or code.
        foreach (var unsafeUse in new[] { "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "eval(", "new Function", "setAttribute(\"href\"", ".href = account", "srcdoc" })
            Assert.DoesNotContain(unsafeUse, html);
        Assert.Contains("textContent = account", html);
        // Nothing loaded from anywhere, nothing sent on.
        Assert.Contains("name=\"referrer\" content=\"no-referrer\"", html);
        Assert.DoesNotMatch(@"\ssrc\s*=", html);
        Assert.DoesNotMatch(@"href=""(https?:)?//", html);
        Assert.DoesNotContain("fetch(", html);
        Assert.DoesNotContain("XMLHttpRequest", html);
        // The one script that runs is the one the Content-Security-Policy names by its hash (no inline script else).
        var policy = Regex.Match(html, "<meta http-equiv=\"Content-Security-Policy\" content=\"(?<policy>[^\"]+)\">").Groups["policy"].Value;
        Assert.Contains("default-src 'none'", policy);
        Assert.Contains("base-uri 'none'", policy);
        Assert.Contains("form-action 'none'", policy);
        Assert.DoesNotContain("'unsafe-inline'", Regex.Match(policy, "script-src[^;]*").Value);
        var script = Assert.Single(Regex.Matches(html, "<script>(?<code>.*?)</script>", RegexOptions.Singleline)).Groups["code"].Value;
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        Assert.True(policy.Contains($"script-src 'sha256-{hash}'", StringComparison.Ordinal),
            $"The script of docs/auth-complete.html changed: put its new hash in the page's Content-Security-Policy: script-src 'sha256-{hash}'");
        Assert.DoesNotMatch(@"\son[a-z]+\s*=", html);
    }

    [Fact]
    public void The_official_page_says_the_apps_own_words_in_every_language_of_the_app()
    {
        var html = OfficialPageSource();
        var json = Regex.Match(html, "<script type=\"application/json\" id=\"texts\">(?<json>.*?)</script>", RegexOptions.Singleline).Groups["json"].Value;
        var texts = JsonNode.Parse(json)!.AsObject();
        var codes = Loc.Languages.Select(language => language.Code).Where(code => code.Length > 0).ToList();
        Assert.All(codes, code => Assert.True(texts.ContainsKey(code), $"docs/auth-complete.html is missing language '{code}'"));
        // (every place on the page has its words)
        var places = Regex.Matches(html, "data-text=\"(?<id>\\w+)\"").Select(match => match.Groups["id"].Value).ToHashSet();
        Assert.Equal(OfficialPageWords.Keys.Order(), places.Order());
        try
        {
            foreach (var code in codes)
            {
                var words = texts[code]!.AsObject();
                Assert.Equal(OfficialPageWords.Keys.Order(), words.Select(pair => pair.Key).Order());
                if (code == Loc.Source)
                {
                    Loc.SetForTesting(code);
                    foreach (var (id, japanese) in OfficialPageWords)
                        Assert.True(Loc.T(japanese) == (string?)words[id], $"{code} {id}: the page says \"{(string?)words[id]}\", the app \"{Loc.T(japanese)}\"");
                }
            }
            // (and the app's page says the same words)
            Loc.SetForTesting(Loc.Source);
            var connected = GoogleAuthPage.Connected("me@example.com");
            foreach (var id in new[] { "okTitle", "okLead", "account", "open", "okHint", "steps", "step1", "step2" })
                Assert.Contains(System.Net.WebUtility.HtmlEncode(OfficialPageWords[id]), connected);
            var cancelled = GoogleAuthPage.Cancelled();
            foreach (var id in new[] { "cancelledTitle", "cancelledLead", "back" })
                Assert.Contains(System.Net.WebUtility.HtmlEncode(OfficialPageWords[id]), cancelled);
        }
        finally { Loc.SetForTesting(Loc.Source); }
    }

    [Fact]
    public void The_official_pages_addresses_carry_their_values_escaped_after_the_hash_only()
    {
        try
        {
            Loc.SetForTesting("zh-Hant", new Dictionary<string, string>());
            var address = GoogleAuthPage.ConnectedAddress("名前 x&y=z#@example.com");
            Assert.StartsWith(GoogleAuthPage.OfficialPage + "#status=ok&lang=zh-Hant&account=", address);
            Assert.Equal(1, address.Count(c => c == '#'));
            Assert.All(address, c => Assert.InRange(c, '!', '~'));
            Assert.Equal("名前 x&y=z#@example.com", Fragment(address)["account"]);
            Assert.Equal(GoogleAuthPage.OfficialPage + "#status=cancelled&lang=zh-Hant", GoogleAuthPage.CancelledAddress());
            // (what a client that does not follow the redirect gets: the link, encoded)
            Assert.Contains("href=\"" + System.Net.WebUtility.HtmlEncode(address) + "\"", GoogleAuthPage.Redirecting(address));
        }
        finally { Loc.SetForTesting(Loc.Source); }
    }

    // ---------------------------------------------------------------- cryptdrive: links

    [Theory]
    [InlineData("plaindrive://auth-complete", true, "auth-complete")]
    [InlineData("\"plaindrive://auth-complete/\"", true, "auth-complete")]
    [InlineData("PLAINDRIVE:auth-complete?x=1", true, "auth-complete")]
    [InlineData("plaindrive://C:/Users/x/vault/../../evil", true, "")]
    [InlineData("plaindrive:", true, "")]
    [InlineData("settings", false, null)]
    [InlineData("https://plaindrive.example", false, null)]
    public void A_link_only_ever_brings_the_window_forward(string argument, bool link, string? what)
    {
        Assert.Equal(link, UriProtocol.IsLink(argument));
        if (!link) return;
        Assert.Equal([UriProtocol.ActivateRequest, what!], UriProtocol.RequestFor(argument));
    }

    [Fact]
    public void The_scheme_is_registered_for_this_user_only_and_another_programs_is_left_alone()
    {
        var name = @"Software\PlainDrive.Tests\" + Guid.NewGuid().ToString("N");
        var executable = Path.Combine(_root, AppBrand.ExeName);
        File.WriteAllBytes(executable, []);
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(name);
            UriProtocol.Register(executable, root);
            using (var key = root.OpenSubKey($@"Software\Classes\{AppBrand.UriScheme}"))
            {
                Assert.NotNull(key);
                Assert.Equal($"URL:{AppBrand.Name}", key!.GetValue(null));
                Assert.Equal("", key.GetValue("URL Protocol"));
                Assert.Equal($"\"{executable}\" \"%1\"", key.OpenSubKey(@"shell\open\command")!.GetValue(null));
                Assert.Equal($"\"{executable}\",0", key.OpenSubKey("DefaultIcon")!.GetValue(null));
            }
            using (var command = root.CreateSubKey($@"Software\Classes\{AppBrand.UriScheme}\shell\open\command")) command.SetValue(null, "\"C:\\Other\\Other.exe\" \"%1\"");
            UriProtocol.Register(executable, root);
            Assert.Equal("\"C:\\Other\\Other.exe\" \"%1\"", root.OpenSubKey($@"Software\Classes\{AppBrand.UriScheme}\shell\open\command")!.GetValue(null));
            UriProtocol.Unregister(root);
            Assert.NotNull(root.OpenSubKey($@"Software\Classes\{AppBrand.UriScheme}"));
            using (var command = root.CreateSubKey($@"Software\Classes\{AppBrand.UriScheme}\shell\open\command")) command.SetValue(null, UriProtocol.CommandFor(executable));
            UriProtocol.Unregister(root);
            Assert.Null(root.OpenSubKey($@"Software\Classes\{AppBrand.UriScheme}"));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(name, throwOnMissingSubKey: false); }
    }

    [Fact]
    public void The_stores_manifest_declares_the_scheme_with_the_link_as_its_argument()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "CryptDrive.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var document = System.Xml.Linq.XDocument.Load(Path.Combine(folder!.FullName, "src", "CryptDrive", "StorePackage", "AppxManifest.xml"));
        var protocol = Assert.Single(document.Descendants(), element => element.Name.LocalName == "Protocol");
        Assert.Equal(UriProtocol.Scheme, (string?)protocol.Attribute("Name"));
        Assert.Equal("\"%1\"", (string?)protocol.Attribute("Parameters"));
        Assert.Equal("windows.protocol", (string?)protocol.Parent!.Attribute("Category"));
    }

    [Fact]
    public void Activation_requests_route_to_session_kernel_events_without_request_folder()
    {
        Assert.Equal(@"Local\PlainDrive.ActivateAuthComplete", TrayApplication.ActivationEventNameFor([UriProtocol.ActivateRequest, "auth-complete"]));
        Assert.Equal(@"Local\PlainDrive.ActivateAuthComplete", TrayApplication.ActivationEventNameFor(UriProtocol.RequestFor("plaindrive://auth-complete")));
        Assert.Equal(@"Local\PlainDrive.Activate", TrayApplication.ActivationEventNameFor([UriProtocol.ActivateRequest, ""]));
        Assert.Equal(@"Local\PlainDrive.Activate", TrayApplication.ActivationEventNameFor([UriProtocol.ActivateRequest]));
        Assert.Equal(@"Local\PlainDrive.Activate", TrayApplication.ActivationEventNameFor(UriProtocol.RequestFor("plaindrive:")));
        Assert.Null(TrayApplication.ActivationEventNameFor(["explore"]));
        Assert.Null(TrayApplication.ActivationEventNameFor(["settings"]));
        Assert.Null(TrayApplication.ActivationEventNameFor(["reload"]));
        Assert.Null(TrayApplication.ActivationEventNameFor([]));
        Assert.Null(TrayApplication.ActivationEventNameFor(null));
    }

    [Fact]
    public void Startup_registers_signal_waits_before_modal_open_and_dispatches_inside_nested_dispatcher_frame()
    {
        WindowPagesTests.OnSta(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset);
            using var foregroundAck = new EventWaitHandle(false, EventResetMode.AutoReset);
            RegisteredWaitHandle? wait = null;
            var steps = new List<string>();
            var waitsRegistered = false;
            var modalActive = false;
            var activatedInsideModal = false;
            var modalFrame = new DispatcherFrame();
            var outerFrame = new DispatcherFrame();
            var guard = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Normal, (_, _) =>
            {
                modalFrame.Continue = false;
                outerFrame.Continue = false;
            }, dispatcher);

            try
            {
                TrayApplication.CompleteStartupAfterVaults(
                    TrayStartMode.Open,
                    request: null,
                    isExiting: () => false,
                    registerSignalWaits: () =>
                    {
                        steps.Add("register-waits");
                        waitsRegistered = true;
                        wait = TrayApplication.RegisterDispatcherWait(
                            activateSignal,
                            dispatcher,
                            shouldSkip: () => false,
                            onSignal: () =>
                            {
                                steps.Add("activate-signal");
                                activatedInsideModal = modalActive;
                                foregroundAck.Set();
                                modalFrame.Continue = false;
                            });
                    },
                    takeRequests: () =>
                    {
                        steps.Add("take-requests");
                        return [];
                    },
                    handle: _ => steps.Add("unexpected-handle"),
                    open: () =>
                    {
                        Assert.True(waitsRegistered, "Kernel signal waits must be registered before modal Open().");
                        steps.Add("open-modal");
                        modalActive = true;
                        // Simulate Chrome launching cryptdrive://auth-complete once the modal setup wizard is open.
                        dispatcher.BeginInvoke(DispatcherPriority.Background, () => activateSignal.Set());
                        Dispatcher.PushFrame(modalFrame);
                        modalActive = false;
                        outerFrame.Continue = false;
                    },
                    postToUi: action => dispatcher.BeginInvoke(action));

                Dispatcher.PushFrame(outerFrame);

                Assert.True(foregroundAck.WaitOne(0), "Foreground ack should have been signaled during the modal frame.");
                Assert.True(activatedInsideModal, "Browser activation signal must be dispatched while the modal ShowDialog() frame is active.");
                Assert.Equal(["register-waits", "take-requests", "open-modal", "activate-signal"], steps);
            }
            finally
            {
                guard.Stop();
                wait?.Unregister(null);
            }
        });
    }

    [Fact]
    public void Startup_registers_signal_waits_before_requests_and_delivers_pre_signaled_event_during_modal()
    {
        WindowPagesTests.OnSta(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset);
            using var foregroundAck = new EventWaitHandle(false, EventResetMode.AutoReset);
            RegisteredWaitHandle? wait = null;
            var steps = new List<string>();
            var waitsRegistered = false;
            var modalActive = false;
            var activatedInsideModal = false;
            var modalFrame = new DispatcherFrame();
            var outerFrame = new DispatcherFrame();
            var guard = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Normal, (_, _) =>
            {
                modalFrame.Continue = false;
                outerFrame.Continue = false;
            }, dispatcher);

            try
            {
                // Signal arrives during startup (before RegisterSignalWaits); kernel AutoResetEvent preserves it.
                activateSignal.Set();

                TrayApplication.CompleteStartupAfterVaults(
                    TrayStartMode.Hidden,
                    request: [UriProtocol.ActivateRequest, "auth-complete"],
                    isExiting: () => false,
                    registerSignalWaits: () =>
                    {
                        steps.Add("register-waits");
                        waitsRegistered = true;
                        wait = TrayApplication.RegisterDispatcherWait(
                            activateSignal,
                            dispatcher,
                            shouldSkip: () => false,
                            onSignal: () =>
                            {
                                steps.Add("pre-signaled-activate");
                                activatedInsideModal = modalActive;
                                foregroundAck.Set();
                                modalFrame.Continue = false;
                            });
                    },
                    takeRequests: () =>
                    {
                        Assert.True(waitsRegistered);
                        steps.Add("take-requests");
                        return [["settings"]];
                    },
                    handle: req =>
                    {
                        Assert.True(waitsRegistered);
                        if (req is ["settings"])
                        {
                            steps.Add("handle-pending-modal");
                            modalActive = true;
                            Dispatcher.PushFrame(modalFrame);
                            modalActive = false;
                        }
                        else
                        {
                            steps.Add("handle-startup-" + string.Join(':', req));
                            outerFrame.Continue = false;
                        }
                    },
                    open: () => steps.Add("unexpected-open"),
                    postToUi: action => dispatcher.BeginInvoke(action));

                Dispatcher.PushFrame(outerFrame);

                Assert.True(foregroundAck.WaitOne(0));
                Assert.True(activatedInsideModal);
                Assert.Equal(
                    ["register-waits", "take-requests", "handle-pending-modal", "pre-signaled-activate", "handle-startup-activate:auth-complete"],
                    steps);
            }
            finally
            {
                guard.Stop();
                wait?.Unregister(null);
            }
        });
    }

    [Fact]
    public void Sandbox_mode_isolates_kernel_IPC_namespace_and_routes_protocol_links_via_SandboxOAuthActive()
    {
        var prevSandbox = CryptDrive.Upload.AppSettings.SandboxFolder;
        var prevKind = MsixPackage.KindForTesting.Value;
        try
        {
            // Normal mode uses Local\PlainDrive.*
            CryptDrive.Upload.AppSettings.SandboxFolder = null;
            MsixPackage.KindForTesting.Value = PackageKind.None;
            Assert.False(TrayApplication.IsSandboxMode);
            Assert.Equal(@"Local\PlainDrive.Tray", TrayApplication.TrayMutexName);
            Assert.Equal(@"Local\PlainDrive.ShowWindow", TrayApplication.ShowEventName);
            Assert.Equal(@"Local\PlainDrive.Request", TrayApplication.RequestEventName);
            Assert.Equal(@"Local\PlainDrive.Quit", TrayApplication.QuitEventName);
            Assert.Equal(@"Local\PlainDrive.Activate", TrayApplication.ActivateEventName);
            Assert.Equal(@"Local\PlainDrive.ActivateAuthComplete", TrayApplication.ActivateAuthCompleteEventName);
            Assert.Equal(@"Local\PlainDrive.ForegroundAck", TrayApplication.ForegroundAckEventName);

            // Sandbox mode (--dev-clean prefix) uses Local\PlainDrive.Sandbox.*
            CryptDrive.Upload.AppSettings.SandboxFolder = Path.Combine(_root, "plaindrive-clean-test-sandbox");
            Assert.True(TrayApplication.IsSandboxMode);
            Assert.Equal(@"Local\PlainDrive.Sandbox.Tray", TrayApplication.TrayMutexName);
            Assert.Equal(@"Local\PlainDrive.Sandbox.ShowWindow", TrayApplication.ShowEventName);
            Assert.Equal(@"Local\PlainDrive.Sandbox.Request", TrayApplication.RequestEventName);
            Assert.Equal(@"Local\PlainDrive.Sandbox.Quit", TrayApplication.QuitEventName);
            Assert.Equal(@"Local\PlainDrive.Sandbox.Activate", TrayApplication.ActivateEventName);
            Assert.Equal(@"Local\PlainDrive.Sandbox.ActivateAuthComplete", TrayApplication.ActivateAuthCompleteEventName);
            Assert.Equal(@"Local\PlainDrive.Sandbox.ForegroundAck", TrayApplication.ForegroundAckEventName);
            Assert.Equal(@"Local\PlainDrive.Sandbox.OAuthActive", TrayApplication.SandboxOAuthActiveEventName);
            // Custom sandbox folder gets deterministic per-folder 8-hex isolation prefix
            CryptDrive.Upload.AppSettings.SandboxFolder = Path.Combine(_root, "sandbox");
            Assert.Matches(@"^Local\\PlainDrive\.Sandbox\.[0-9A-F]{8}\.Tray$", TrayApplication.TrayMutexName);
            CryptDrive.Upload.AppSettings.SandboxFolder = Path.Combine(_root, "plaindrive-clean-test-sandbox");

            // Store identity ignores SandboxFolder and stays on Local\PlainDrive.*
            MsixPackage.KindForTesting.Value = PackageKind.Store;
            Assert.False(TrayApplication.IsSandboxMode);
            Assert.Equal(@"Local\PlainDrive.Tray", TrayApplication.TrayMutexName);
            MsixPackage.KindForTesting.Value = PackageKind.None;

            // Pure target-selection truth table
            Assert.Equal(TrayApplication.SandboxKernelPrefix, TrayApplication.SelectLinkTargetPrefix(normalRunning: true, sandboxRunning: true, sandboxOAuth: true));
            Assert.Equal(TrayApplication.NormalKernelPrefix, TrayApplication.SelectLinkTargetPrefix(normalRunning: true, sandboxRunning: true, sandboxOAuth: false));
            Assert.Equal(TrayApplication.SandboxKernelPrefix, TrayApplication.SelectLinkTargetPrefix(normalRunning: false, sandboxRunning: true, sandboxOAuth: false));
            Assert.Equal(TrayApplication.NormalKernelPrefix, TrayApplication.SelectLinkTargetPrefix(normalRunning: true, sandboxRunning: false, sandboxOAuth: false));
            Assert.Null(TrayApplication.SelectLinkTargetPrefix(normalRunning: false, sandboxRunning: false, sandboxOAuth: false));

            // Real kernel-object routing with test-unique prefixes
            var testTag = Guid.NewGuid().ToString("N")[..10];
            var normalPrefix = $@"Local\PlainDriveTest.{testTag}.Normal.";
            var sandboxPrefix = $@"Local\PlainDriveTest.{testTag}.Sandbox.";
            var linkReq = UriProtocol.RequestFor("plaindrive://auth-complete");

            // Neither running -> returns false
            Assert.False(TrayApplication.TryActivateRunningForLink(linkReq, normalPrefix, sandboxPrefix));

            using var normalMutex = new Mutex(true, normalPrefix + "Tray", out _);
            using var normalActivate = new EventWaitHandle(false, EventResetMode.AutoReset, normalPrefix + "ActivateAuthComplete");
            using var normalAck = new EventWaitHandle(true, EventResetMode.ManualReset, normalPrefix + "ForegroundAck");
            using var sandboxMutex = new Mutex(true, sandboxPrefix + "Tray", out _);
            using var sandboxActivate = new EventWaitHandle(false, EventResetMode.AutoReset, sandboxPrefix + "ActivateAuthComplete");
            using var sandboxAck = new EventWaitHandle(true, EventResetMode.ManualReset, sandboxPrefix + "ForegroundAck");
            using var sandboxOAuth = new EventWaitHandle(false, EventResetMode.ManualReset, sandboxPrefix + "OAuthActive");

            // Both running, sandbox OAuth NOT active -> routes to normal
            Assert.True(TrayApplication.TryActivateRunningForLink(linkReq, normalPrefix, sandboxPrefix));
            Assert.True(normalActivate.WaitOne(0));
            Assert.False(sandboxActivate.WaitOne(0));

            // Both running, sandbox OAuth IS active -> routes to sandbox
            sandboxOAuth.Set();
            Assert.True(TrayApplication.TryActivateRunningForLink(linkReq, normalPrefix, sandboxPrefix));
            Assert.True(sandboxActivate.WaitOne(0));
            Assert.False(normalActivate.WaitOne(0));

            // Reset sandbox OAuth -> routes back to normal
            sandboxOAuth.Reset();
            Assert.True(TrayApplication.TryActivateRunningForLink(linkReq, normalPrefix, sandboxPrefix));
            Assert.True(normalActivate.WaitOne(0));
            Assert.False(sandboxActivate.WaitOne(0));
        }
        finally
        {
            CryptDrive.Upload.AppSettings.SandboxFolder = prevSandbox;
            MsixPackage.KindForTesting.Value = prevKind;
        }
    }

    [Fact]
    public void IsDevMode_switches_between_official_and_dev_icons_and_is_always_false_for_Store()
    {
        var prevDevEnv = Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar);
        var prevSandbox = CryptDrive.Upload.AppSettings.SandboxFolder;
        var prevKind = MsixPackage.KindForTesting.Value;
        var prevExp = CryptDrive.Upload.VaultCatalog.ExperimentalFeaturesForTesting.Value;
        var prevDev = CryptDrive.Upload.VaultCatalog.IsDevModeForTesting.Value;
        try
        {
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, null);
            CryptDrive.Upload.AppSettings.SandboxFolder = null;
            MsixPackage.KindForTesting.Value = PackageKind.None;
            CryptDrive.Upload.VaultCatalog.ExperimentalFeaturesForTesting.Value = false;
            CryptDrive.Upload.VaultCatalog.IsDevModeForTesting.Value = null;

            Assert.False(CryptDrive.Upload.VaultCatalog.IsDevMode);
            Assert.Equal("PlainDrive.ico", Path.GetFileName(AppIcon.IconFile));
            Assert.Equal("PlainDrive-explorer.ico", Path.GetFileName(AppIcon.ExplorerIconFile));

            // PLAINDRIVE_DEV_MODE=1 activates dev mode and dev icons.
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, "1");
            Assert.True(CryptDrive.Upload.VaultCatalog.IsDevMode);
            Assert.Equal("PlainDrive-dev.ico", Path.GetFileName(AppIcon.IconFile));
            Assert.Equal("PlainDrive-explorer-dev.ico", Path.GetFileName(AppIcon.ExplorerIconFile));

            // Store package identity always forces IsDevMode = false even if PLAINDRIVE_DEV_MODE=1.
            MsixPackage.KindForTesting.Value = PackageKind.Store;
            Assert.False(CryptDrive.Upload.VaultCatalog.IsDevMode);

            // SandboxFolder activates dev mode for non-Store runs.
            MsixPackage.KindForTesting.Value = PackageKind.None;
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, null);
            CryptDrive.Upload.AppSettings.SandboxFolder = Path.Combine(_root, "dev-sandbox");
            Assert.True(CryptDrive.Upload.VaultCatalog.IsDevMode);

            // Distinct pixel content between official blue/emerald icons and yellow dev icons.
            WindowPagesTests.OnSta(() =>
            {
                CryptDrive.Upload.VaultCatalog.IsDevModeForTesting.Value = false;
                var prodApp = CryptDrive.Upload.CryptDriveWindow.AppIconImage;
                var prodExp = CryptDrive.Upload.CryptDriveWindow.ExplorerIconImage;
                CryptDrive.Upload.VaultCatalog.IsDevModeForTesting.Value = true;
                var devApp = CryptDrive.Upload.CryptDriveWindow.AppIconImage;
                var devExp = CryptDrive.Upload.CryptDriveWindow.ExplorerIconImage;
                Assert.NotNull(prodApp);
                Assert.NotNull(devApp);
                Assert.NotNull(prodExp);
                Assert.NotNull(devExp);
                Assert.NotSame(prodApp, devApp);
                Assert.NotSame(prodExp, devExp);
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, prevDevEnv);
            CryptDrive.Upload.AppSettings.SandboxFolder = prevSandbox;
            MsixPackage.KindForTesting.Value = prevKind;
            CryptDrive.Upload.VaultCatalog.ExperimentalFeaturesForTesting.Value = prevExp;
            CryptDrive.Upload.VaultCatalog.IsDevModeForTesting.Value = prevDev;
        }
    }

    [Fact]
    public void DevOwnerMutexPrefix_isolates_sandbox_and_normal_dev_modes_and_excludes_Store()
    {
        Assert.Equal(@"Local\PlainDrive.Sandbox.OwnerPid.", TrayApplication.DevOwnerMutexPrefix(sandbox: true));
        Assert.Equal(@"Local\PlainDrive.DevOwnerPid.", TrayApplication.DevOwnerMutexPrefix(sandbox: false));

        var fakePid = 900_000 + (Math.Abs(Guid.NewGuid().GetHashCode()) % 90_000);
        var devPrefix = TrayApplication.DevOwnerMutexPrefix(sandbox: false);
        var sandboxPrefix = TrayApplication.DevOwnerMutexPrefix(sandbox: true);

        // Neither mutex exists (as for a Store process, which never creates either) -> both return false.
        Assert.False(Program.HoldsModeOwnerMutex(devPrefix, fakePid));
        Assert.False(Program.HoldsModeOwnerMutex(sandboxPrefix, fakePid));

        // Sandbox process holds only Sandbox.OwnerPid.<pid> -> DevOwnerPid.<pid> returns false.
        using (var sandboxOwner = new Mutex(true, sandboxPrefix + fakePid, out _))
        {
            Assert.True(Program.HoldsModeOwnerMutex(sandboxPrefix, fakePid));
            Assert.False(Program.HoldsModeOwnerMutex(devPrefix, fakePid));
        }

        // Normal dev process holds only DevOwnerPid.<pid> -> Sandbox.OwnerPid.<pid> returns false.
        using (var devOwner = new Mutex(true, devPrefix + fakePid, out _))
        {
            Assert.True(Program.HoldsModeOwnerMutex(devPrefix, fakePid));
            Assert.False(Program.HoldsModeOwnerMutex(sandboxPrefix, fakePid));
        }
    }

    [Fact]
    public async Task SandboxOAuthActive_auto_expires_and_monotonic_ticket_protects_newer_sign_in()
    {
        var prevSandbox = CryptDrive.Upload.AppSettings.SandboxFolder;
        var prevKind = MsixPackage.KindForTesting.Value;
        try
        {
            MsixPackage.KindForTesting.Value = PackageKind.None;
            CryptDrive.Upload.AppSettings.SandboxFolder = Path.Combine(_root, "plaindrive-clean-test-oauth");

            static bool IsSignaled()
            {
                if (!EventWaitHandle.TryOpenExisting(TrayApplication.SandboxOAuthActiveEventName, out var h)) return false;
                using (h) return h.WaitOne(0);
            }

            // 1. Auto-expires after scheduled window when browser is closed without clicking "CryptDrive を開く".
            TrayApplication.SetSandboxOAuthActive(true);
            Assert.True(IsSignaled());
            TrayApplication.ScheduleSandboxOAuthExpiry(TimeSpan.FromMilliseconds(80));
            await Task.Delay(250);
            Assert.False(IsSignaled());

            // 2. A newer sign-in supersedes an earlier pending expiry timer via monotonic ticket counter.
            TrayApplication.SetSandboxOAuthActive(true);
            TrayApplication.ScheduleSandboxOAuthExpiry(TimeSpan.FromMilliseconds(120));
            await Task.Delay(30);
            TrayApplication.SetSandboxOAuthActive(true);
            await Task.Delay(180);
            Assert.True(IsSignaled());

            // 3. ReleaseSandboxOAuthActive resets and disposes immediately (e.g. on sign-in failure/cancel).
            TrayApplication.ReleaseSandboxOAuthActive();
            Assert.False(IsSignaled());
        }
        finally
        {
            TrayApplication.ReleaseSandboxOAuthActive();
            CryptDrive.Upload.AppSettings.SandboxFolder = prevSandbox;
            MsixPackage.KindForTesting.Value = prevKind;
        }
    }

    [Fact]
    public void ApplyDevLaunchFlags_treats_whitespace_only_sandbox_env_consistently_with_ApplySandboxDirectory()
    {
        var prevEnv = Environment.GetEnvironmentVariable(Program.SandboxDirVariable);
        var prevDev = Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar);
        var prevSandbox = CryptDrive.Upload.AppSettings.SandboxFolder;
        var prevKind = MsixPackage.KindForTesting.Value;
        try
        {
            MsixPackage.KindForTesting.Value = PackageKind.None;
            CryptDrive.Upload.AppSettings.SandboxFolder = null;
            Environment.SetEnvironmentVariable(Program.SandboxDirVariable, "   \t  ");

            Assert.Null(Program.ApplySandboxDirectory("   \t  ", hasStoreIdentity: false, storeBuild: false));
            Assert.Null(CryptDrive.Upload.AppSettings.SandboxFolder);

            var remaining = Program.ApplyDevLaunchFlags(["--dev-relaunch", "gui"], hasStoreIdentity: false, storeBuild: false);
            Assert.Equal(["gui"], remaining);
            Assert.Null(CryptDrive.Upload.AppSettings.SandboxFolder);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Program.SandboxDirVariable, prevEnv);
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, prevDev);
            CryptDrive.Upload.AppSettings.SandboxFolder = prevSandbox;
            MsixPackage.KindForTesting.Value = prevKind;
        }
    }

    [Fact]
    public void EvaluateDevRelaunchTargets_handles_cross_mode_single_binary_and_isolates_Store_and_other_paths()
    {
        const int selfPid = 1000;
        const int session = 1;
        const string selfPath = @"C:\Dev\CloudUsbDrive-dev\bin\PlainDrive.exe";

        // 1. Prior --dev-clean (Sandbox) running while relaunching normal dev -> signals ONLY Sandbox quit.
        var sandboxOnly = Program.EvaluateDevRelaunchTargets(
        [
            new Program.DevInstanceCandidate(2001, session, selfPath, HoldsNormalOwner: false, HoldsSandboxOwner: true),
            new Program.DevInstanceCandidate(selfPid, session, selfPath, HoldsNormalOwner: true, HoldsSandboxOwner: false),
            new Program.DevInstanceCandidate(2002, session, selfPath, HoldsNormalOwner: false, HoldsSandboxOwner: false), // Store process
            new Program.DevInstanceCandidate(2003, session, @"C:\Other\PlainDrive.exe", HoldsNormalOwner: true, HoldsSandboxOwner: true), // Different executable path
            new Program.DevInstanceCandidate(2004, session + 1, selfPath, HoldsNormalOwner: true, HoldsSandboxOwner: true) // Different Windows session
        ], selfPid, session, selfPath);

        Assert.False(sandboxOnly.SignalNormalQuit);
        Assert.True(sandboxOnly.SignalSandboxQuit);
        Assert.Equal([2001], sandboxOnly.TargetPids);

        // 2. Prior normal dev running while relaunching --dev-clean -> signals ONLY Normal quit.
        var normalOnly = Program.EvaluateDevRelaunchTargets(
        [
            new Program.DevInstanceCandidate(3001, session, selfPath.ToLowerInvariant(), HoldsNormalOwner: true, HoldsSandboxOwner: false),
            new Program.DevInstanceCandidate(3002, session, selfPath, HoldsNormalOwner: false, HoldsSandboxOwner: false),
            new Program.DevInstanceCandidate(3003, session, @"C:\Other\PlainDrive.exe", HoldsNormalOwner: false, HoldsSandboxOwner: true)
        ], selfPid, session, selfPath);

        Assert.True(normalOnly.SignalNormalQuit);
        Assert.False(normalOnly.SignalSandboxQuit);
        Assert.Equal([3001], normalOnly.TargetPids);

        // 3. Both normal dev and sandbox dev from same binary -> signals both and returns both PIDs.
        var bothModes = Program.EvaluateDevRelaunchTargets(
        [
            new Program.DevInstanceCandidate(4001, session, selfPath, HoldsNormalOwner: true, HoldsSandboxOwner: false),
            new Program.DevInstanceCandidate(4002, session, selfPath, HoldsNormalOwner: false, HoldsSandboxOwner: true)
        ], selfPid, session, selfPath);

        Assert.True(bothModes.SignalNormalQuit);
        Assert.True(bothModes.SignalSandboxQuit);
        Assert.Equal([4001, 4002], bothModes.TargetPids);

        // 4. Only Store / other-folder processes -> zero targets and zero signals.
        var none = Program.EvaluateDevRelaunchTargets(
        [
            new Program.DevInstanceCandidate(5001, session, selfPath, HoldsNormalOwner: false, HoldsSandboxOwner: false),
            new Program.DevInstanceCandidate(5002, session, @"C:\Other\PlainDrive.exe", HoldsNormalOwner: true, HoldsSandboxOwner: false),
            new Program.DevInstanceCandidate(5003, session, null, HoldsNormalOwner: true, HoldsSandboxOwner: true)
        ], selfPid, session, selfPath);

        Assert.False(none.SignalNormalQuit);
        Assert.False(none.SignalSandboxQuit);
        Assert.Empty(none.TargetPids);
    }
}
