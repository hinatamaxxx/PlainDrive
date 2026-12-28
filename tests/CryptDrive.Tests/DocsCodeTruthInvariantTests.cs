using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using CryptDrive.Explorer;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Deterministic Code-to-Documentation Truth Verifier for PlainDrive (Poteto Pyramid Layer 2).
/// Mechanically cross-checks real C# constants, runtime network hosts, local disk paths,
/// WPF UI control strings, Store certification state, JSON-LD FAQ parity, and relative asset paths
/// against all public docs and built-in Demo Drive texts so prose cannot drift from actual C# behavior.
/// </summary>
[MeaningfulVerification(VerificationTier.Gate, zone: "Z5_StaticArchPackagingAndLegal")]
public sealed class DocsCodeTruthInvariantTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CryptDrive.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Repository root (CryptDrive.slnx) not found.");
    }

    private static string Rel(string fullPath) => Path.GetRelativePath(RepoRoot, fullPath).Replace('\\', '/');

    private static IReadOnlyList<string> AllDocsHtmlFiles() =>
        Directory.EnumerateFiles(Path.Combine(RepoRoot, "docs"), "*.html", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Deterministically strips non-Japanese <c>data-pane="..."</c> subtrees (with exact nested HTML tag depth
    /// balancing) and non-JSON-LD <c>&lt;script&gt;</c> blocks, preserving all Japanese prose, shared markup,
    /// <c>&lt;meta&gt;</c> tags, and <c>application/ld+json</c> structured data.
    /// </summary>
    private static string ExtractJapaneseAndSharedHtml(string html)
    {
        var nonJaSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "en", "zh-Hans", "zh-Hant", "ko", "es", "pt-BR", "fr", "de", "id", "th", "vi"
        };

        var withoutJs = Regex.Replace(
            html,
            @"<script\b(?![^>]*\btype\s*=\s*[""']application/ld\+json[""'])[^>]*>.*?</script>",
            "",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        var tagRegex = new Regex(@"<(?<close>/)?(?<tag>[a-zA-Z][a-zA-Z0-9:-]*)\b(?<attrs>[^>]*)>", RegexOptions.Singleline);
        var voidTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
        };

        var sb = new System.Text.StringBuilder(withoutJs.Length);
        int cursor = 0;
        string? skipTag = null;
        int skipDepth = 0;

        foreach (Match m in tagRegex.Matches(withoutJs))
        {
            bool isClose = m.Groups["close"].Success;
            string tag = m.Groups["tag"].Value;
            string attrs = m.Groups["attrs"].Value;
            bool selfClosing = attrs.TrimEnd().EndsWith("/", StringComparison.Ordinal) || voidTags.Contains(tag);

            if (skipTag is null)
            {
                if (!isClose)
                {
                    var paneMatch = Regex.Match(attrs, @"\bdata-pane\s*=\s*[""'](?<lang>[^""']+)[""']", RegexOptions.IgnoreCase);
                    if (paneMatch.Success && nonJaSet.Contains(paneMatch.Groups["lang"].Value))
                    {
                        sb.Append(withoutJs, cursor, m.Index - cursor);
                        if (selfClosing)
                        {
                            cursor = m.Index + m.Length;
                        }
                        else
                        {
                            skipTag = tag;
                            skipDepth = 1;
                            cursor = m.Index + m.Length;
                        }
                        continue;
                    }
                }
            }
            else if (tag.Equals(skipTag, StringComparison.OrdinalIgnoreCase))
            {
                if (isClose)
                {
                    skipDepth--;
                    if (skipDepth == 0)
                    {
                        skipTag = null;
                        cursor = m.Index + m.Length;
                    }
                }
                else if (!selfClosing)
                {
                    skipDepth++;
                }
            }
        }

        if (skipTag is null && cursor < withoutJs.Length)
            sb.Append(withoutJs, cursor, withoutJs.Length - cursor);

        return sb.ToString();
    }

    private static IEnumerable<(string Path, string Text)> AllJapanesePublicProseTargets(bool excludeAuthComplete = false)
    {
        foreach (var p in AllDocsHtmlFiles())
        {
            if (excludeAuthComplete && Path.GetFileName(p).Equals("auth-complete.html", StringComparison.OrdinalIgnoreCase))
                continue;
            yield return (Rel(p), ExtractJapaneseAndSharedHtml(File.ReadAllText(p)));
        }

        yield return ("README.md", File.ReadAllText(Path.Combine(RepoRoot, "README.md")));
        yield return ("docs/llms.txt", File.ReadAllText(Path.Combine(RepoRoot, "docs", "llms.txt")));
        yield return ("docs/google-api-setup-guide.md", File.ReadAllText(Path.Combine(RepoRoot, "docs", "google-api-setup-guide.md")));
        yield return ("src/CryptDrive/Vault/InMemoryDemoDriveBackend.cs",
            File.ReadAllText(Path.Combine(RepoRoot, "src", "CryptDrive", "Vault", "InMemoryDemoDriveBackend.cs")));

        // Support both private dev tree (docs/agent-setup-guide.md) and exported public tree (root AGENTS.md)
        var devSetupGuide = Path.Combine(RepoRoot, "docs", "agent-setup-guide.md");
        var pubAgentsGuide = Path.Combine(RepoRoot, "AGENTS.md");
        if (File.Exists(devSetupGuide))
            yield return ("docs/agent-setup-guide.md", File.ReadAllText(devSetupGuide));
        else if (File.Exists(pubAgentsGuide))
            yield return ("AGENTS.md", File.ReadAllText(pubAgentsGuide));

        // Private dev tree Store listing master (excluded from exported public tree by Sync-PublicRepository.ps1)
        var storeListingJa = Path.Combine(RepoRoot, "specs", "store-listings", "ja-jp.json");
        if (File.Exists(storeListingJa))
            yield return ("specs/store-listings/ja-jp.json", ExtractAllJsonStrings(File.ReadAllText(storeListingJa)));
    }

    private static string ExtractAllJsonStrings(string json)
    {
        var sb = new System.Text.StringBuilder(json.Length);
        using var doc = JsonDocument.Parse(json);
        AppendJsonStrings(doc.RootElement, sb);
        return sb.ToString();
    }

    private static void AppendJsonStrings(JsonElement element, System.Text.StringBuilder sb)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                sb.AppendLine(element.GetString());
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    AppendJsonStrings(item, sb);
                break;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                    AppendJsonStrings(prop.Value, sb);
                break;
        }
    }

    // ---------------------------------------------------------------- 1. Outbound Network Hosts (src/ ⊆ privacy.html)

    [Fact]
    public void Every_runtime_network_host_in_CSharp_source_is_disclosed_in_privacy_policy_and_zero_false_no_outbound_claims()
    {
        var privacyHtml = File.ReadAllText(Path.Combine(RepoRoot, "docs", "privacy.html"));
        var jaPrivacy = ExtractJapaneseAndSharedHtml(privacyHtml);

        // Browser-only navigation, .url shortcut targets, and OSS attribution hosts that PlainDrive never sends background API tokens to.
        var browserOrNoticeAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "schemas.microsoft.com",
            "github.com",
            "apps.microsoft.com",
            "console.cloud.google.com",
            "developers.google.com",
            "chromewebstore.google.com",
            "chromium.googlesource.com",
            "drive.google.com",
            "www.google.com",
            "forms.gle",
            "docs.google.com",
            "myaccount.google.com",
            "localhost",
            "example.com"
        };

        var srcDir = Path.Combine(RepoRoot, "src", "CryptDrive");
        var csFiles = Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

        var urlRegex = new Regex(@"https?://(?<host>[a-zA-Z0-9][a-zA-Z0-9.\-]*\.[a-zA-Z0-9]+|127\.0\.0\.1)", RegexOptions.IgnoreCase);
        var undisclosed = new List<string>();

        foreach (var csPath in csFiles)
        {
            var code = ArchitectureInvariantTests.WithoutComments(File.ReadAllText(csPath));
            foreach (Match m in urlRegex.Matches(code))
            {
                var host = m.Groups["host"].Value;
                if (browserOrNoticeAllowlist.Contains(host)) continue;

                var disclosed = privacyHtml.Contains(host, StringComparison.OrdinalIgnoreCase)
                    || (host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase)
                        && privacyHtml.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase));
                if (!disclosed)
                    undisclosed.Add($"{Rel(csPath)}: runtime network host '{host}' is not disclosed in docs/privacy.html");
            }
        }

        Assert.True(undisclosed.Count == 0, string.Join(Environment.NewLine, undisclosed.Distinct()));

        var falseClaims = new[]
        {
            "外へ送信されず",
            "外部へ送信されず",
            "外部に送信されず",
            "オンメモリ",
            "オフライン・メモリ内",
            "メモリ内の閲覧専用",
            "ネットワーク通信も一切なし",
            "メモリ（RAM）上で完結",
            "SSD 書き込みを一切"
        };

        var claimViolations = new List<string>();
        foreach (var (path, text) in AllJapanesePublicProseTargets())
        {
            foreach (var claim in falseClaims)
            {
                if (text.Contains(claim, StringComparison.Ordinal))
                    claimViolations.Add($"{path}: contains false absolute storage/network claim '{claim}'");
            }
        }

        // Also inspect DemoVaultCard UI copy in CryptDriveWindow.Vaults.cs for false offline/in-memory claims.
        var vaultsUiPath = Path.Combine(RepoRoot, "src", "CryptDrive", "Upload", "CryptDriveWindow.Vaults.cs");
        var vaultsUiCode = File.ReadAllText(vaultsUiPath);
        foreach (var claim in new[] { "オフライン・メモリ内", "メモリ内の閲覧専用", "ネットワーク通信も一切なし" })
        {
            if (vaultsUiCode.Contains(claim, StringComparison.Ordinal))
                claimViolations.Add($"{Rel(vaultsUiPath)}: UI code contains false absolute demo claim '{claim}'");
        }

        Assert.True(claimViolations.Count == 0, string.Join(Environment.NewLine, claimViolations));
        Assert.Contains("oauth2.googleapis.com", jaPrivacy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("サードパーティ製のアプリとサービス", jaPrivacy, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 2. Local Disk Paths vs C# Symbols

    [Fact]
    public void All_local_disk_storage_paths_in_CSharp_are_disclosed_in_privacy_policy()
    {
        var jaPrivacy = ExtractJapaneseAndSharedHtml(File.ReadAllText(Path.Combine(RepoRoot, "docs", "privacy.html")));

        var tempExtractLeaf = Path.GetFileName(OpenedFiles.Folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        Assert.Equal("PlainDrive-open", tempExtractLeaf);
        Assert.Contains(tempExtractLeaf, jaPrivacy, StringComparison.Ordinal);

        foreach (var requiredStorageDisclosure in new[]
        {
            @"%APPDATA%\PlainDrive",
            @"%LOCALAPPDATA%\PlainDrive",
            @"%USERPROFILE%\PlainDrive",
            "google-client.json",
            "settings.json",
            "changes",
            "explorer-locked",
            "LocalCache"
        })
        {
            Assert.Contains(requiredStorageDisclosure, jaPrivacy, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---------------------------------------------------------------- 3. C# Byte/Store Constants vs Docs

    [Fact]
    public void Byte_thresholds_and_Store_certification_state_in_docs_match_real_CSharp_constants()
    {
        Assert.Equal(16 * 1024 * 1024, VaultDokanOperations.RamBufferThreshold);

        var readAheadField = typeof(PassthroughDriveBackend)
            .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(f => f.IsLiteral && f.Name == "ReadAheadBufferSize");
        Assert.Equal(1 * 1024 * 1024, Convert.ToInt32(readAheadField.GetRawConstantValue()));

        Assert.Equal("9NVXQS885BFS", AppBrand.StoreProductId);
        var indexHtml = ExtractJapaneseAndSharedHtml(File.ReadAllText(Path.Combine(RepoRoot, "docs", "index.html")));
        Assert.Contains(AppBrand.StoreProductId, indexHtml, StringComparison.Ordinal);

        if (string.IsNullOrEmpty(MsixPackage.FullLicenseAddOnProductId))
        {
            Assert.Contains("id=\"store-pending-dialog\"", indexHtml, StringComparison.Ordinal);
            foreach (var (path, text) in AllJapanesePublicProseTargets())
            {
                Assert.DoesNotContain("審査通過した正規のパッケージ", text, StringComparison.Ordinal);
                Assert.DoesNotContain("審査を通過した正規パッケージ", text, StringComparison.Ordinal);
            }
        }

        var stale16MbRegex = new Regex(@"(?<![0-9A-Za-z])16\s*MB(?![A-Za-z])");
        var violations = new List<string>();
        foreach (var (path, text) in AllJapanesePublicProseTargets(excludeAuthComplete: true))
        {
            if (stale16MbRegex.IsMatch(text))
                violations.Add($"{path}: uses '16 MB' instead of exact C# RamBufferThreshold '16 MiB' (16,777,216 bytes)");
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // ---------------------------------------------------------------- 4. Real WPF UI Labels & Zero Hallucinated Guarantees

    [Fact]
    public void Quoted_UI_controls_and_behavioral_claims_match_real_WPF_code_without_hallucinations()
    {
        var srcDir = Path.Combine(RepoRoot, "src", "CryptDrive");
        var allCsText = string.Join("\n", Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(File.ReadAllText));

        foreach (var realUiLabel in new[]
        {
            "PlainDriveで開く",
            "エクスプローラーで開く",
            "PCへ保存…",
            "仮想 USB ドライブとしてマウント",
            "割り当てるドライブ文字",
            "名前を変更する…",
            "Google アカウントを追加…",
            "接続設定ウィザードを開く…",
            "製品版を購入…",
            "購入を復元",
            "表示項目"
        })
        {
            Assert.Contains(realUiLabel, allCsText, StringComparison.Ordinal);
        }

        var bannedHallucinations = new[]
        {
            "「PC へ保存」",
            "「PCへ保存」",
            "「アカウントを追加」",
            "「表示 → 隠しファイル",
            "約 2 秒以内に自動検知",
            "約2秒以内に自動検知",
            "2 秒以内に自動検出",
            "購入ボタンをロック",
            "すべてのドライブを切断",
            "インストール直後から利用できます"
        };

        var violations = new List<string>();
        foreach (var (path, text) in AllJapanesePublicProseTargets())
        {
            foreach (var bad in bannedHallucinations)
            {
                if (text.Contains(bad, StringComparison.Ordinal))
                    violations.Add($"{path}: contains hallucinated UI label or false guarantee '{bad}'");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // ---------------------------------------------------------------- 5. JSON-LD Syntax, FAQ Parity & Full Relative Link/Asset Resolution

    [Fact]
    public void Every_JsonLd_block_parses_and_every_relative_link_or_media_exists_on_disk()
    {
        var jsonLdRegex = new Regex(@"<script\s+type=[""']application/ld\+json[""'][^>]*>(?<json>.*?)</script>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var scriptBlockRegex = new Regex(@"<script\b[^>]*>.*?</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var relRefRegex = new Regex(@"<(?:a|link|img|video|source|use)\b[^>]*\b(?:href|src)\s*=\s*[""'](?<target>\.\.?/[^""'#?]+)", RegexOptions.IgnoreCase);
        var clipBaseRegex = new Regex(@"\bdata-clip-base\s*=\s*[""'](?<base>\.\.?/[^""']+)[""']", RegexOptions.IgnoreCase);

        var violations = new List<string>();
        foreach (var htmlPath in AllDocsHtmlFiles())
        {
            var relDoc = Rel(htmlPath);
            var baseDir = Path.GetDirectoryName(htmlPath)!;
            var html = File.ReadAllText(htmlPath);
            var markupWithoutScripts = scriptBlockRegex.Replace(html, "");

            foreach (Match jm in jsonLdRegex.Matches(html))
            {
                try
                {
                    using var doc = JsonDocument.Parse(jm.Groups["json"].Value);
                    VerifyFaqJsonLdMatchesVisibleJapaneseHeadings(doc.RootElement, html, relDoc, violations);
                }
                catch (JsonException ex)
                {
                    violations.Add($"{relDoc}: invalid JSON-LD: {ex.Message}");
                }
            }

            foreach (Match m in relRefRegex.Matches(markupWithoutScripts))
            {
                var target = m.Groups["target"].Value;
                var resolved = Path.GetFullPath(Path.Combine(baseDir, target.Replace('/', Path.DirectorySeparatorChar)));
                if (target.EndsWith("/", StringComparison.Ordinal))
                    resolved = Path.Combine(resolved, "index.html");
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                    violations.Add($"{relDoc}: missing relative target '{target}' -> '{Rel(resolved)}'");
            }

            foreach (Match cm in clipBaseRegex.Matches(html))
            {
                var clipBase = cm.Groups["base"].Value;
                foreach (var suffix in new[] { "-ja-light.mp4", "-ja-dark.mp4" })
                {
                    var resolved = Path.GetFullPath(Path.Combine(baseDir, (clipBase + suffix).Replace('/', Path.DirectorySeparatorChar)));
                    if (!File.Exists(resolved))
                        violations.Add($"{relDoc}: missing video clip '{clipBase + suffix}'");
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // ---------------------------------------------------------------- 6. Store Listing JSON Integrity (Private Dev Tree)

    [Fact]
    public void Store_listing_jsons_have_no_CryptDrive_leak_and_obey_Partner_Center_UTF16_limits()
    {
        var listingsDir = Path.Combine(RepoRoot, "specs", "store-listings");
        if (!Directory.Exists(listingsDir)) return;

        var jsonFiles = Directory.EnumerateFiles(listingsDir, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.Equal(12, jsonFiles.Count);

        var violations = new List<string>();
        foreach (var path in jsonFiles)
        {
            var rel = Rel(path);
            var raw = File.ReadAllText(path);
            if (raw.Contains("CryptDrive", StringComparison.OrdinalIgnoreCase))
                violations.Add($"{rel}: contains stale 'CryptDrive' reference");

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            void CheckLimit(string field, string? value, int maxUtf16, bool allowEmpty = false)
            {
                if (value is null || (!allowEmpty && string.IsNullOrWhiteSpace(value)))
                {
                    violations.Add($"{rel}: '{field}' is missing or empty");
                    return;
                }
                if (value.Length > maxUtf16)
                    violations.Add($"{rel}: '{field}' exceeds UTF-16 limit ({value.Length}/{maxUtf16})");
            }

            CheckLimit("name", root.GetProperty("name").GetString(), 100);
            if (!string.Equals(root.GetProperty("name").GetString(), "PlainDrive", StringComparison.Ordinal))
                violations.Add($"{rel}: 'name' must be 'PlainDrive'");
            CheckLimit("short", root.GetProperty("short").GetString(), 270);
            CheckLimit("description", root.GetProperty("description").GetString(), 10000);
            CheckLimit("whatsNew", root.GetProperty("whatsNew").GetString(), 1500, allowEmpty: true);
            var dev = root.GetProperty("developer").GetString();
            CheckLimit("developer", dev, 255);
            var expectedDev = Path.GetFileName(path).Equals("ja-jp.json", StringComparison.OrdinalIgnoreCase)
                ? "ひなたMAX@hinatamaxxx"
                : "hinatamaxxx";
            if (!string.Equals(dev, expectedDev, StringComparison.Ordinal))
                violations.Add($"{rel}: 'developer' must be '{expectedDev}' (actual: '{dev}')");
            CheckLimit("copyright", root.GetProperty("copyright").GetString(), 200);
            CheckLimit("addonTitle", root.GetProperty("addonTitle").GetString(), 100);
            CheckLimit("addonDescription", root.GetProperty("addonDescription").GetString(), 200);

            var features = root.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
            if (features.Count is < 1 or > 20)
                violations.Add($"{rel}: features count {features.Count} out of range 1..20");
            for (var i = 0; i < features.Count; i++)
                CheckLimit($"features[{i}]", features[i], 200);

            var keywords = root.GetProperty("keywords").EnumerateArray().Select(e => e.GetString()).ToList();
            if (keywords.Count != 7)
                violations.Add($"{rel}: keywords count {keywords.Count} != 7");
            var totalWords = 0;
            for (var i = 0; i < keywords.Count; i++)
            {
                CheckLimit($"keywords[{i}]", keywords[i], 40);
                if (keywords[i] is { } kw)
                    totalWords += Regex.Split(kw.Trim(), @"[\s-]+").Count(w => w.Length > 0);
            }
            if (totalWords > 21)
                violations.Add($"{rel}: total keyword words {totalWords} > 21");

            var screenshots = root.GetProperty("screenshots").EnumerateArray().ToList();
            if (screenshots.Count is < 1 or > 10)
                violations.Add($"{rel}: screenshots count {screenshots.Count} out of range 1..10");
            for (var i = 0; i < screenshots.Count; i++)
            {
                CheckLimit($"screenshots[{i}].caption", screenshots[i].GetProperty("caption").GetString(), 200);
                CheckLimit($"screenshots[{i}].alt", screenshots[i].GetProperty("alt").GetString(), 200);
            }

            var trailers = root.GetProperty("trailers").EnumerateArray().Select(e => e.GetString()).ToList();
            if (trailers.Count > 15)
                violations.Add($"{rel}: trailers count {trailers.Count} > 15");
            for (var i = 0; i < trailers.Count; i++)
                CheckLimit($"trailers[{i}]", trailers[i], 255);
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    private static void VerifyFaqJsonLdMatchesVisibleJapaneseHeadings(
        JsonElement root,
        string fullHtml,
        string relDoc,
        List<string> violations)
    {
        var faqNodes = new List<JsonElement>();
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("@type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "FAQPage")
                faqNodes.Add(root);
            if (root.TryGetProperty("@graph", out var g) && g.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in g.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("@type", out var it)
                        && it.ValueKind == JsonValueKind.String
                        && it.GetString() == "FAQPage")
                    {
                        faqNodes.Add(item);
                    }
                }
            }
        }

        if (faqNodes.Count == 0) return;

        var jaHtml = ExtractJapaneseAndSharedHtml(fullHtml);
        var questionHeadings = Regex.Matches(jaHtml, @"<(?:summary|h3|h4|dt)\b[^>]*>(.*?)</(?:summary|h3|h4|dt)>", RegexOptions.IgnoreCase | RegexOptions.Singleline)
            .Select(m => NormalizeHtmlText(m.Groups[1].Value))
            .Where(s => s.Length > 0)
            .ToList();

        foreach (var faq in faqNodes)
        {
            if (!faq.TryGetProperty("mainEntity", out var entities) || entities.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var q in entities.EnumerateArray())
            {
                if (!q.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) continue;
                var qName = NormalizeHtmlText(n.GetString() ?? "");
                if (qName.Length == 0 || !Regex.IsMatch(qName, @"[\u3040-\u30FF\u4E00-\u9FFF]")) continue;
                if (!questionHeadings.Any(s => s.Contains(qName, StringComparison.Ordinal) || qName.Contains(s, StringComparison.Ordinal)))
                    violations.Add($"{relDoc}: Japanese JSON-LD FAQ question '{qName}' does not match any visible <summary>/<h3>/<h4>/<dt> in Japanese HTML");
            }
        }
    }

    // ---------------------------------------------------------------- 7. WORKFLOW.md Hygiene & Public Export Exclusion

    [Fact]
    public void Workflow_map_exists_stays_compact_and_is_excluded_from_public_export()
    {
        var specsDir = Path.Combine(RepoRoot, "specs");
        if (!Directory.Exists(specsDir)) return; // Public snapshot tree omits WORKFLOW.md and specs/

        var workflowPath = Path.Combine(RepoRoot, "WORKFLOW.md");
        Assert.True(File.Exists(workflowPath), "Dev repository root must contain WORKFLOW.md.");
        var lines = File.ReadAllLines(workflowPath);
        Assert.True(lines.Length <= 85, $"WORKFLOW.md must stay <= 85 lines (actual: {lines.Length}).");

        var syncScriptPath = Path.Combine(specsDir, "tools", "Sync-PublicRepository.ps1");
        Assert.True(File.Exists(syncScriptPath), "specs/tools/Sync-PublicRepository.ps1 must exist in dev repository.");
        var syncScript = File.ReadAllText(syncScriptPath);
        Assert.Contains("WORKFLOW\\.md", syncScript, StringComparison.Ordinal);
        Assert.Contains("WORKFLOW.md", syncScript, StringComparison.Ordinal);
    }

    private static string NormalizeHtmlText(string raw)
    {
        var stripped = Regex.Replace(raw, @"<[^>]+>", " ");
        stripped = System.Net.WebUtility.HtmlDecode(stripped);
        return Regex.Replace(stripped, @"\s+", " ").Trim();
    }
}
