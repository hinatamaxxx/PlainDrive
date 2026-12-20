using System.Net;
using System.Text;
using System.Text.Json;
using CryptDrive.Google;
using CryptDrive.Localization;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>The prompt the window copies for an AI assistant is the one in docs\google-api-setup-guide.md.</summary>
[Collection(LanguageCollection.Name)]
public sealed class GoogleApiSetupGuideTests
{
    private static string Normalize(string text) => text.Replace("\r\n", "\n").Trim();

    [Fact]
    public void The_copied_prompt_is_the_guides()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", GoogleApiSetupGuide.FileName))) folder = folder.Parent;
        Assert.NotNull(folder);
        var guide = Normalize(File.ReadAllText(Path.Combine(folder!.FullName, "docs", GoogleApiSetupGuide.FileName)));
        var prompt = Normalize(GoogleApiSetupGuide.AiPrompt);
        Assert.StartsWith("Google Cloud で、PlainDrive", prompt);
        Assert.Contains("```text\n" + prompt + "\n```", guide);
        Assert.Equal("https://hinatamaxxx.github.io/PlainDrive/" + GoogleApiSetupGuide.HtmlFileName, GoogleApiSetupGuide.OnlineUrl);

        var htmlPath = Path.Combine(folder.FullName, "docs", GoogleApiSetupGuide.HtmlFileName);
        Assert.True(File.Exists(htmlPath), "Browser HTML setup guide is missing");
        var html = Normalize(File.ReadAllText(htmlPath));
        Assert.Contains("https://console.cloud.google.com/projectcreate", html);
        Assert.Contains("https://console.cloud.google.com/apis/library/drive.googleapis.com", html);
        Assert.Contains("https://console.cloud.google.com/auth/clients", html);
        Assert.False(string.IsNullOrWhiteSpace(GoogleApiSetupGuide.PromptPreview));
    }

    /// <summary>
    /// Offline, the guide opens only from docs\ next to CryptDrive.exe or from the repository a source build runs in (the
    /// folder that holds CryptDrive.slnx): a docs\ higher up (C:\docs, which any user of the PC can make) falls back to the web.
    /// </summary>
    [Fact]
    public void The_offline_guide_is_never_taken_from_an_untrusted_ancestor()
    {
        var root = Path.Combine(Path.GetTempPath(), "CryptDriveGuideTests", Guid.NewGuid().ToString("N"));
        try
        {
            // A planted docs\ above an install without its own docs\, and no repository marker: the web URL (null).
            var planted = Path.Combine(root, "docs", GoogleApiSetupGuide.HtmlFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(planted)!);
            File.WriteAllText(planted, "<html>planted</html>");
            var install = Directory.CreateDirectory(Path.Combine(root, "Users", "owner", "Tools", "CryptDrive")).FullName;
            Assert.Null(GoogleApiSetupGuide.ResolveLocalHtml(install));

            // The copy shipped next to CryptDrive.exe is used as it is.
            var shipped = Path.Combine(install, "docs", GoogleApiSetupGuide.HtmlFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(shipped)!);
            File.WriteAllText(shipped, "<html>shipped</html>");
            Assert.Equal(shipped, GoogleApiSetupGuide.ResolveLocalHtml(install));

            // A source build inside a repository (src\Directory.Build.props next to docs\) uses the repository's guide.
            var repository = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            Directory.CreateDirectory(Path.Combine(repository, "src"));
            File.WriteAllText(Path.Combine(repository, "src", "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(repository, "CryptDrive.slnx"), "<Solution />");
            var repositoryGuide = Path.Combine(repository, "docs", GoogleApiSetupGuide.HtmlFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(repositoryGuide)!);
            File.WriteAllText(repositoryGuide, "<html>repository</html>");
            var build = Directory.CreateDirectory(Path.Combine(repository, "src", "CryptDrive", "bin", "Release")).FullName;
            Assert.Equal(repositoryGuide, GoogleApiSetupGuide.ResolveLocalHtml(build));

            // A repository marker without its guide stops the search there: nothing above it is trusted.
            File.Delete(repositoryGuide);
            Assert.Null(GoogleApiSetupGuide.ResolveLocalHtml(build));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    /// <summary>The web guide's copyable Japanese prompt matches the app's prompt word for word (Japanese-first).</summary>
    [Theory]
    [InlineData("prompt-ja", "ask-ja", "ja", "AI質問用の説明文をコピー")]
    public void The_web_guides_prompts_are_the_apps(string promptId, string askId, string lang, string askButtonLabel)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", GoogleApiSetupGuide.HtmlFileName))) folder = folder.Parent;
        Assert.NotNull(folder);
        var html = File.ReadAllText(Path.Combine(folder!.FullName, "docs", GoogleApiSetupGuide.HtmlFileName));
        var match = System.Text.RegularExpressions.Regex.Match(html, "<pre id=\"" + promptId + "\">(.*?)</pre>", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(match.Success, $"<pre id=\"{promptId}\"> is missing");
        var expected = GoogleApiSetupGuide.PromptFor(lang);
        Assert.Equal(Normalize(expected), Normalize(System.Net.WebUtility.HtmlDecode(match.Groups[1].Value)));
        // The public guide never points at the private development repository (or the old CryptDrive name).
        Assert.DoesNotContain("PlainDrive-dev", html);
        Assert.DoesNotContain("CryptDrive", html, StringComparison.OrdinalIgnoreCase);

        // Muse runs inside Chrome's sandbox and cannot see local disk paths, so prompts never ask for a full file path.
        Assert.DoesNotContain("フルパス", expected);
        Assert.DoesNotContain("full path", expected, StringComparison.OrdinalIgnoreCase);

        // PlainDrive is not in an AI's training data: the prompt and the text for asking an AI about a screenshot both
        // carry where to read about it and the spec of the client to make.
        var ask = System.Text.RegularExpressions.Regex.Match(html, "<pre class=\"ask\" id=\"" + askId + "\">(.*?)</pre>", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(ask.Success, $"<pre class=\"ask\" id=\"{askId}\"> is missing");
        foreach (var text in new[] { expected, System.Net.WebUtility.HtmlDecode(ask.Groups[1].Value) })
        {
            Assert.Contains("https://github.com/hinatamaxxx/PlainDrive", text);
            Assert.Contains("https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md", text);
            Assert.Contains(GoogleApiSetupGuide.OnlineUrl, text);
            Assert.Contains("https://www.googleapis.com/auth/drive", text);
        }
        Assert.Contains("https://hinatamaxxx.github.io/PlainDrive/", expected);
        Assert.Contains("https://hinatamaxxx.github.io/PlainDrive/privacy.html", expected);
        Assert.Contains("hinatamaxxx.github.io", expected);
        Assert.Contains("https://developers.google.com/workspace/guides/create-credentials", expected);
        Assert.Contains(askButtonLabel, html);

        try
        {
            Loc.SetForTesting(lang);
            Assert.Equal(expected, GoogleApiSetupGuide.Prompt);
        }
        finally
        {
            Loc.SetForTesting(Loc.Source);
        }
    }

    [Fact]
    public void The_published_ai_prompts_json_matches_every_built_in_language()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", GoogleApiSetupGuide.PromptsFileName))) folder = folder.Parent;
        Assert.NotNull(folder);

        var path = Path.Combine(folder!.FullName, "docs", GoogleApiSetupGuide.PromptsFileName);
        var bytes = File.ReadAllBytes(path);
        // UTF-8 without BOM and well below the app's 256 KB response cap.
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "docs/ai-prompts.json must be UTF-8 without BOM");
        Assert.True(bytes.Length <= GoogleApiSetupGuide.MaxPromptsBytes);

        using var doc = JsonDocument.Parse(bytes);
        Assert.Equal(GoogleApiSetupGuide.PromptsSchemaMarker, doc.RootElement.GetProperty("schema").GetString());
        var prompts = doc.RootElement.GetProperty("prompts");

        foreach (var code in new[] { "ja", "en", "de", "ko", "zh-Hans", "zh-Hant", "es", "pt-BR", "fr", "id", "th", "vi" })
        {
            Assert.True(prompts.TryGetProperty(code, out var value), $"docs/ai-prompts.json is missing language '{code}'");
            Assert.Equal(Normalize(GoogleApiSetupGuide.PromptFor(code)), Normalize(value.GetString()!));
        }
    }

    [Fact]
    public async Task FetchLatestPromptAsync_returns_remote_update_when_schema_and_language_are_valid()
    {
        const string updatedJa = "更新された最新 Muse プロンプト（Store 再提出なし）";
        Uri? seenUri = null;
        HttpMethod? seenMethod = null;
        var payload = JsonSerializer.Serialize(new
        {
            schema = GoogleApiSetupGuide.PromptsSchemaMarker,
            prompts = new Dictionary<string, string> { ["ja"] = updatedJa, ["en"] = "Updated EN" }
        });
        using var client = new HttpClient(new StubHandler((req, _) =>
        {
            seenUri = req.RequestUri;
            seenMethod = req.Method;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }));

        var actual = await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client);
        Assert.Equal(HttpMethod.Get, seenMethod);
        Assert.Equal(new Uri(GoogleApiSetupGuide.PromptsOnlineUrl), seenUri);
        Assert.Equal(updatedJa, actual);
    }

    [Fact]
    public async Task FetchLatestPromptAsync_falls_back_cleanly_on_errors_timeouts_and_invalid_payloads()
    {
        var expectedJa = GoogleApiSetupGuide.PromptFor("ja");

        // 404 Not Found and 500 Internal Server Error
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.InternalServerError })
        {
            using var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(status))));
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }

        // Offline / DNS failure (HttpRequestException)
        using (var client = new HttpClient(new StubHandler((_, _) => throw new HttpRequestException("offline"))))
        {
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }

        // Slow / hanging server exceeding timeout
        using (var client = new HttpClient(new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        })) { Timeout = TimeSpan.FromMilliseconds(80) })
        {
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }

        // Captive portal HTML, JSON missing schema, wrong schema, missing "ja" (with "en" present), blank string, NUL char, oversized prompt
        var invalidBodies = new[]
        {
            "<html><body>Wi-Fi Login</body></html>",
            """{"prompts":{"ja":"no schema"}}""",
            """{"schema":"wrong-schema","prompts":{"ja":"wrong schema"}}""",
            JsonSerializer.Serialize(new { schema = GoogleApiSetupGuide.PromptsSchemaMarker, prompts = new Dictionary<string, string> { ["en"] = "Remote EN only" } }),
            JsonSerializer.Serialize(new { schema = GoogleApiSetupGuide.PromptsSchemaMarker, prompts = new Dictionary<string, string> { ["ja"] = "   " } }),
            JsonSerializer.Serialize(new { schema = GoogleApiSetupGuide.PromptsSchemaMarker, prompts = new Dictionary<string, string> { ["ja"] = "has\0nul" } }),
            JsonSerializer.Serialize(new { schema = GoogleApiSetupGuide.PromptsSchemaMarker, prompts = new Dictionary<string, string> { ["ja"] = new('a', GoogleApiSetupGuide.MaxSinglePromptChars + 1) } })
        };
        foreach (var body in invalidBodies)
        {
            using var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            })));
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }

        // Oversized response (> 256 KB) both with Content-Length and chunked stream without Content-Length
        var huge = new string('x', GoogleApiSetupGuide.MaxPromptsBytes + 1024);
        using (var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(huge, Encoding.UTF8, "application/json")
        }))))
        {
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }
        using (var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(huge)))
        }))))
        {
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
