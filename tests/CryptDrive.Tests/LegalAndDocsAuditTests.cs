using System.Text.RegularExpressions;
using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// 14-Point Legal, Security, and Documentation Factual Consistency Audit for PlainDrive:
/// - GDPR / external transmission (zero Google Fonts, zero iframes, zero external scripts/CSS, zero preload="auto" video)
/// - CIPA / analytics &amp; session-replay ban
/// - XSS &amp; reverse-tabnabbing checks (noopener noreferrer, no location.search/hash into innerHTML)
/// - Secret &amp; developer local path leak audit across src/, docs/, LICENSE.txt, THIRD-PARTY-NOTICES.txt, README.md, *.ps1
/// - Japanese Law 3-Point (Consumer Contract Act Art. 8 cap, Act Against Unjustifiable Premiums 16 MiB caveat)
/// - Zero stale CryptDrive / Cryptomator branding or broken relative links across docs
/// </summary>
[MeaningfulVerification(VerificationTier.Gate, zone: "Z5_StaticArchPackagingAndLegal")]
public sealed class LegalAndDocsAuditTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CryptDrive.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Repository root (CryptDrive.slnx) not found.");
    }

    private static IReadOnlyList<string> DocsHtmlFiles() =>
        Directory.EnumerateFiles(Path.Combine(RepoRoot, "docs"), "*.html", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string Rel(string fullPath) => Path.GetRelativePath(RepoRoot, fullPath).Replace('\\', '/');

    // ---------------------------------------------------------------- 1. GDPR / External Transmission

    [Fact]
    public void Docs_html_have_zero_external_fonts_iframes_external_scripts_stylesheets_or_autoplay_video()
    {
        var htmlFiles = DocsHtmlFiles();
        Assert.NotEmpty(htmlFiles);

        var violations = new List<string>();
        foreach (var path in htmlFiles)
        {
            var rel = Rel(path);
            var html = File.ReadAllText(path);

            if (html.Contains("fonts.googleapis.com", StringComparison.OrdinalIgnoreCase))
                violations.Add($"{rel}: references fonts.googleapis.com (GDPR violation)");
            if (html.Contains("fonts.gstatic.com", StringComparison.OrdinalIgnoreCase))
                violations.Add($"{rel}: references fonts.gstatic.com (GDPR violation)");
            if (Regex.IsMatch(html, @"<\s*iframe\b", RegexOptions.IgnoreCase))
                violations.Add($"{rel}: contains <iframe> (forbidden external auto-load)");
            if (Regex.IsMatch(html, @"<\s*script\b[^>]*\bsrc\s*=\s*[""'](?:https?:)?//", RegexOptions.IgnoreCase))
                violations.Add($"{rel}: loads external <script src=...>");
            if (Regex.IsMatch(html, @"<\s*link\b(?=[^>]*\brel\s*=\s*[""']stylesheet[""'])(?=[^>]*\bhref\s*=\s*[""'](?:https?:)?//)", RegexOptions.IgnoreCase))
                violations.Add($"{rel}: loads external stylesheet <link>");
            if (Regex.IsMatch(html, @"<\s*video\b[^>]*\bpreload\s*=\s*[""']auto[""']", RegexOptions.IgnoreCase))
                violations.Add($"{rel}: contains <video preload=\"auto\"> (bandwidth hazard)");
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // ---------------------------------------------------------------- 2. CIPA / Analytics & Session Replay

    [Fact]
    public void Docs_and_source_contain_zero_session_replay_or_analytics_sdks()
    {
        var forbidden = new[]
        {
            "posthog", "hotjar", "fullstory", "logrocket",
            "clarity.ms", "googletagmanager", "google-analytics"
        };

        var files = DocsHtmlFiles()
            .Concat(Directory.EnumerateFiles(Path.Combine(RepoRoot, "src", "CryptDrive"), "*.cs", SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                         && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")));

        var violations = new List<string>();
        foreach (var path in files)
        {
            var text = File.ReadAllText(path);
            foreach (var token in forbidden)
            {
                if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{Rel(path)}: contains forbidden analytics/replay token '{token}'");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // ---------------------------------------------------------------- 3. XSS & Tabnabbing

    [Fact]
    public void Docs_html_enforce_noopener_noreferrer_on_target_blank_and_avoid_innerHTML_xss()
    {
        var htmlFiles = DocsHtmlFiles();
        Assert.NotEmpty(htmlFiles);

        var violations = new List<string>();
        var anchorRegex = new Regex(@"<a\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var scriptRegex = new Regex(@"<script\b(?![^>]*type\s*=\s*[""']application/(?:json|ld\+json)[""'])[^>]*>(?<code>.*?)</script>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        foreach (var path in htmlFiles)
        {
            var rel = Rel(path);
            var html = File.ReadAllText(path);

            foreach (Match anchor in anchorRegex.Matches(html))
            {
                var attrs = anchor.Groups["attrs"].Value;
                if (!Regex.IsMatch(attrs, @"\btarget\s*=\s*[""']_blank[""']", RegexOptions.IgnoreCase)) continue;

                var relMatch = Regex.Match(attrs, @"\brel\s*=\s*[""'](?<val>[^""']*)[""']", RegexOptions.IgnoreCase);
                var relValue = relMatch.Success ? relMatch.Groups["val"].Value : "";
                var tokens = relValue.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!tokens.Contains("noopener") || !tokens.Contains("noreferrer"))
                    violations.Add($"{rel}: <a target=\"_blank\"> missing rel=\"noopener noreferrer\": {anchor.Value}");
            }

            foreach (Match script in scriptRegex.Matches(html))
            {
                var code = script.Groups["code"].Value;
                if (code.Contains("innerHTML", StringComparison.Ordinal))
                    violations.Add($"{rel}: script uses innerHTML (use textContent only)");
                if (code.Contains("outerHTML", StringComparison.Ordinal) || code.Contains("document.write", StringComparison.Ordinal))
                    violations.Add($"{rel}: script uses unsafe HTML sink");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // ---------------------------------------------------------------- 4. Secret & Local Path Leak Check

    [Fact]
    public void Repo_has_zero_secret_or_developer_local_path_leaks()
    {
        var files = new List<string>();

        // src/ C# and XML/manifest files (excluding bin/obj)
        var srcDir = Path.Combine(RepoRoot, "src", "CryptDrive");
        foreach (var ext in new[] { "*.cs", "*.xml", "*.csproj", "*.json" })
        {
            files.AddRange(Directory.EnumerateFiles(srcDir, ext, SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                         && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")));
        }

        // docs/ text files
        var docsDir = Path.Combine(RepoRoot, "docs");
        foreach (var ext in new[] { "*.html", "*.md", "*.txt", "*.xml", "*.json", "*.svg" })
            files.AddRange(Directory.EnumerateFiles(docsDir, ext, SearchOption.AllDirectories));

        // Root legal/readme/security docs and PowerShell scripts
        foreach (var rootFile in new[] { "LICENSE.txt", "THIRD-PARTY-NOTICES.txt", "README.md", "SECURITY.md" })
        {
            var full = Path.Combine(RepoRoot, rootFile);
            if (File.Exists(full)) files.Add(full);
        }
        files.AddRange(Directory.EnumerateFiles(RepoRoot, "*.ps1", SearchOption.TopDirectoryOnly));

        var forbiddenTokens = new[]
        {
            @"C:\Users\",
            "C:/Users/",
            @"C:\\Users\\",
            "AIzaSy",
            "GOCSPX-",
            "sk_live_",
            "service_role"
        };

        var violations = new List<string>();
        foreach (var path in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var rel = Rel(path);
            var text = File.ReadAllText(path);

            // For C# source files, strip comments (placeholder doc-comments like "/// e.g. C:\Users\me\...")
            // and allow the explicit redaction regex definition in CryptDriveWindow.Documents.cs that strips GOCSPX- secrets from logs.
            var scan = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                ? ArchitectureInvariantTests.WithoutComments(text)
                : text;
            if (rel.Equals("src/CryptDrive/Upload/CryptDriveWindow.Documents.cs", StringComparison.OrdinalIgnoreCase))
                scan = scan.Replace(@"GOCSPX-[A-Za-z0-9_\-]+", "REDACTED_PATTERN", StringComparison.Ordinal);

            foreach (var token in forbiddenTokens)
            {
                if (scan.Contains(token, StringComparison.Ordinal))
                    violations.Add($"{rel}: leaked forbidden path or secret pattern '{token}'");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // ---------------------------------------------------------------- 5. Japanese Law 3-Point & Factual Consistency

    [Fact]
    public void Legal_docs_satisfy_Japanese_law_3_points_and_brand_consistency()
    {
        var license = File.ReadAllText(Path.Combine(RepoRoot, "LICENSE.txt"));
        var notices = File.ReadAllText(Path.Combine(RepoRoot, "THIRD-PARTY-NOTICES.txt"));
        var readme = File.ReadAllText(Path.Combine(RepoRoot, "README.md"));
        var securityPath = Path.Combine(RepoRoot, "SECURITY.md");
        Assert.True(File.Exists(securityPath), "SECURITY.md must exist at repository root.");
        var securityMd = File.ReadAllText(securityPath);
        var indexHtml = File.ReadAllText(Path.Combine(RepoRoot, "docs", "index.html"));
        var privacyHtml = File.ReadAllText(Path.Combine(RepoRoot, "docs", "privacy.html"));
        var contactHtml = File.ReadAllText(Path.Combine(RepoRoot, "docs", "contact.html"));
        var supportHtml = File.ReadAllText(Path.Combine(RepoRoot, "docs", "support.html"));
        var authCompleteHtml = File.ReadAllText(Path.Combine(RepoRoot, "docs", "auth-complete.html"));
        var apiGuideHtml = File.ReadAllText(Path.Combine(RepoRoot, "docs", "google-api-setup-guide.html"));

        // Consumer Contract Act Art. 8 (2023 amendment) slight-negligence cap
        Assert.Contains("支払った対価", license);
        Assert.Contains("軽過失に基づく損害賠償責任", license);
        Assert.Contains("SLIGHT NEGLIGENCE", license);
        Assert.Contains("支払った対価", indexHtml);
        Assert.Contains("支払った対価", privacyHtml);

        // LICENSE.txt parses cleanly for in-app "このアプリについて" dialog
        var (header, languages) = CryptDriveWindow.ParseLicense(license);
        Assert.NotEmpty(header);
        Assert.True(languages.ContainsKey("日本語"));
        Assert.True(languages.ContainsKey("English"));
        Assert.Equal(7, languages["日本語"].Clauses.Count);
        Assert.Equal(7, languages["English"].Clauses.Count);
        Assert.DoesNotContain("暗号化された保管庫", license);
        Assert.DoesNotContain("パスワードおよび回復キー", license);

        // Developer Name Rule: ひなたMAX@hinatamaxxx in Japanese, hinatamaxxx in English
        Assert.Contains("ひなたMAX@hinatamaxxx", license);
        Assert.Contains("hinatamaxxx", notices);
        Assert.Contains("ひなたMAX@hinatamaxxx", readme);
        Assert.Contains("ひなたMAX@hinatamaxxx", securityMd);
        Assert.Contains("hinatamaxxx", securityMd);
        Assert.Contains("https://github.com/hinatamaxxx/PlainDrive/security/advisories/new", securityMd);
        Assert.Contains("SECURITY.md", indexHtml);
        Assert.Contains("SECURITY.md", readme);
        Assert.Contains("ひなたMAX@hinatamaxxx", indexHtml);
        Assert.Contains("ひなたMAX@hinatamaxxx", privacyHtml);
        Assert.Contains("ひなたMAX@hinatamaxxx", contactHtml);
        Assert.Contains("ひなたMAX@hinatamaxxx", supportHtml);

        // THIRD-PARTY-NOTICES.txt accuracy (no Cryptomator format claims; DokanNet upstream & rclone present)
        Assert.Contains("Adrien J.", notices);
        Assert.Contains("Maxime C.", notices);
        Assert.Contains("Hiroki Asakawa", notices);
        Assert.Contains("Copyright (C) 2025 Dokan-dev", notices);
        Assert.Contains("LGPL / MIT", notices);
        Assert.DoesNotContain("LGPL-2.1 / MIT", notices);
        Assert.Contains("rclone", notices);
        Assert.DoesNotContain("Cryptomator Vault Format 8", notices);
        Assert.DoesNotContain("AES-SIV", notices);
        Assert.DoesNotContain("RecoveryKey", notices);

        // Act Against Unjustifiable Premiums: 16 MiB caveat alongside 0-byte local SSD Virtual USB Drive claim
        Assert.Contains("0 バイト", indexHtml);
        Assert.Contains("16 MiB", indexHtml);
        Assert.Contains("部分上書き", indexHtml);

        // Contact page: zero iframe, explicit external Google LLC notice & new-tab button
        Assert.DoesNotContain("<iframe", contactHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Google LLC", contactHtml);
        Assert.Contains("別タブでお問い合わせフォーム（Google フォーム）を開く", contactHtml);

        // Zero stale CryptDrive / Cryptomator strings across non-index docs (HTML, Markdown, JSON, llms.txt)
        var strictFiles = new List<(string Name, string Content)>
        {
            ("LICENSE.txt", license),
            ("THIRD-PARTY-NOTICES.txt", notices),
            ("README.md", readme)
        };
        var docsDir = Path.Combine(RepoRoot, "docs");
        foreach (var ext in new[] { "*.html", "*.md", "*.json", "*.txt" })
        {
            foreach (var docPath in Directory.EnumerateFiles(docsDir, ext, SearchOption.AllDirectories))
            {
                var relDoc = Rel(docPath);
                if (relDoc.Equals("docs/index.html", StringComparison.OrdinalIgnoreCase)) continue;
                strictFiles.Add((relDoc, File.ReadAllText(docPath)));
            }
        }
        // Shared OAuth setup guides, AI prompts, and technical architecture/changelog/verification docs intentionally
        // reference sister app "CryptDrive" (unified OAuth naming / shared formal core) or actual C# source filenames
        // (`CryptDriveWindow.cs`, `CryptDrive.slnx`); user-facing legal/support docs and specs/store-listings/*.json
        // must remain 100% free of "CryptDrive".
        var sharedOAuthAndTechDocs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "docs/google-api-setup-guide.html",
            "docs/google-api-setup-guide.md",
            "docs/agent-setup-guide.md",
            "docs/ai-prompts.json",
            "docs/changelog.html",
            "docs/verification.html",
            "docs/architecture.md"
        };
        var staleTokens = new[] { "CryptDrive", "cryptdrive://", "vault.cryptomator", "masterkey.cryptomator", ".c9r" };
        var staleViolations = new List<string>();
        foreach (var (name, content) in strictFiles)
        {
            foreach (var token in staleTokens)
            {
                if (token == "CryptDrive" && sharedOAuthAndTechDocs.Contains(name))
                    continue;
                if (content.Contains(token, StringComparison.OrdinalIgnoreCase))
                    staleViolations.Add($"{name}: contains stale token '{token}'");
            }
        }
        Assert.True(staleViolations.Count == 0, string.Join(Environment.NewLine, staleViolations));

        // In docs/index.html and SECURITY.md, zero cryptdrive://, vault.cryptomator, masterkey.cryptomator, .c9r, or retired codename
        var retiredCodename = "Cloud" + "UsbDrive";
        foreach (var forbiddenInIndex in new[] { "cryptdrive://", "vault.cryptomator", "masterkey.cryptomator", ".c9r", "RAM 0B" })
            Assert.DoesNotContain(forbiddenInIndex, indexHtml, StringComparison.OrdinalIgnoreCase);
        foreach (var forbiddenInSecurity in new[] { "cryptdrive://", "vault.cryptomator", "masterkey.cryptomator", ".c9r", retiredCodename })
            Assert.DoesNotContain(forbiddenInSecurity, securityMd, StringComparison.OrdinalIgnoreCase);

        // R2-C-03 & R2-C-10: architecture/agent guide accuracy (16 MiB chunks, NotImplemented partial overwrite) & zero 規定ブラウザー typos
        var archDoc = File.ReadAllText(Path.Combine(RepoRoot, "docs", "architecture.md"));
        var devAgentGuidePath = Path.Combine(RepoRoot, "docs", "agent-setup-guide.md");
        var agentGuidePath = File.Exists(devAgentGuidePath) ? devAgentGuidePath : Path.Combine(RepoRoot, "AGENTS.md");
        var agentGuide = File.ReadAllText(agentGuidePath);
        Assert.Contains("16 MiB チャンク", archDoc);
        Assert.Contains("NotImplemented", archDoc);
        Assert.DoesNotContain("一時退避を使用", archDoc);
        Assert.DoesNotContain("16 MB 超過の部分上書き時を除く", agentGuide);
        foreach (var (docName, text) in new[] { ("README.md", readme), ("docs/index.html", indexHtml), (Rel(agentGuidePath), agentGuide) })
        {
            Assert.DoesNotContain("規定のブラウザー", text);
            Assert.DoesNotContain("規定ブラウザー", text);
        }

        // Legal Rule 14 & Astra A13/A14 & Fable C-02/C-31 & Opus M-1/M-2 4-document consistency & fail-closed packaging invariants
        var packScript = File.ReadAllText(Path.Combine(RepoRoot, "Pack-StoreMsix.ps1"));
        Assert.Contains("DOTNET-RUNTIME-THIRD-PARTY-NOTICES.TXT", packScript);
        Assert.Contains("Microsoft.NETCore.App.Runtime.win-x64", packScript);
        Assert.Contains("PlainDrive.deps.json", packScript);
        Assert.Contains("dotnet nuget locals global-packages --list", packScript);
        Assert.DoesNotContain("10.*", packScript);

        var documentsCs = File.ReadAllText(Path.Combine(RepoRoot, "src", "CryptDrive", "Upload", "CryptDriveWindow.Documents.cs"));
        Assert.Contains("dotnet_library_license", notices);
        Assert.Contains("内部で利用している外部コンポーネント・同梱ランタイム", documentsCs);
        Assert.DoesNotContain("内部で利用している外部コンポーネント（MIT License）", documentsCs);
        foreach (var dotnetUrl in new[]
        {
            "https://github.com/dotnet/winforms",
            "https://github.com/dotnet/maintenance-packages",
            "https://github.com/dotnet/core/blob/main/license-information-windows.md"
        })
        {
            Assert.Contains(dotnetUrl, notices);
            Assert.Contains(dotnetUrl, documentsCs);
        }

        var nativeRuntimeDlls = new[]
        {
            "coreclr.dll",
            "Microsoft.DiaSymReader.Native.amd64.dll",
            "PresentationNative_cor3.dll",
            "vcruntime140_cor3.dll",
            "wpfgfx_cor3.dll",
            "D3DCompiler_47_cor3.dll"
        };
        foreach (var (_, docText) in new[]
        {
            ("THIRD-PARTY-NOTICES.txt", notices),
            ("LICENSE.txt", license),
            ("README.md", readme),
            ("src/CryptDrive/Upload/CryptDriveWindow.Documents.cs", documentsCs)
        })
        {
            Assert.Contains("DOTNET-RUNTIME-THIRD-PARTY-NOTICES.TXT", docText);
            Assert.Contains("Windows Forms", docText);
            Assert.Contains("Microsoft .NET Library License", docText);
            Assert.Contains("Microsoft Windows SDK License", docText);
            foreach (var nativeDll in nativeRuntimeDlls)
            {
                Assert.Contains(nativeDll, docText);
            }
        }
        foreach (var vanaraPkg in new[]
        {
            "Vanara.Core",
            "Vanara.PInvoke.CldApi",
            "Vanara.PInvoke.Cryptography",
            "Vanara.PInvoke.Kernel32",
            "Vanara.PInvoke.Ole",
            "Vanara.PInvoke.Rpc",
            "Vanara.PInvoke.Security"
        })
        {
            Assert.Contains(vanaraPkg, notices);
            Assert.Contains(vanaraPkg, documentsCs);
        }

        Assert.Contains(@"Explorer.exe\Drives", archDoc);
        Assert.Contains("PlainDriveManaged", archDoc);
        Assert.Contains("FlushFileBuffers", archDoc);

        var googleAccountLines = agentGuide.Split('\n')
            .Where(line => line.Contains("- google-account:", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(googleAccountLines);
        Assert.Contains(googleAccountLines, line => line.Contains(": Active", StringComparison.Ordinal));
        Assert.All(googleAccountLines, line => Assert.DoesNotContain("SignedIn", line, StringComparison.Ordinal));
        Assert.Contains("アカウントカード右上の <code>⋯</code> メニュー", supportHtml);
    }

    // ---------------------------------------------------------------- 5b. Store ID Isolation & Zero Legacy Encryption UI Wording

    [Fact]
    public void Source_and_docs_never_contain_CryptDrive_Store_IDs()
    {
        var forbiddenIds = new[] { "9PDQ866BBNL0", "9MX7KCVV53L5" };
        var files = new List<string>();

        var srcDir = Path.Combine(RepoRoot, "src", "CryptDrive");
        foreach (var ext in new[] { "*.cs", "*.xml", "*.csproj", "*.json" })
        {
            files.AddRange(Directory.EnumerateFiles(srcDir, ext, SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                         && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")));
        }

        var docsDir = Path.Combine(RepoRoot, "docs");
        foreach (var ext in new[] { "*.html", "*.md", "*.txt", "*.xml", "*.json" })
            files.AddRange(Directory.EnumerateFiles(docsDir, ext, SearchOption.AllDirectories));

        foreach (var rootFile in new[] { "LICENSE.txt", "THIRD-PARTY-NOTICES.txt", "README.md", "SECURITY.md" })
        {
            var full = Path.Combine(RepoRoot, rootFile);
            if (File.Exists(full)) files.Add(full);
        }

        var violations = new List<string>();
        foreach (var path in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var text = File.ReadAllText(path);
            foreach (var id in forbiddenIds)
            {
                if (text.Contains(id, StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{Rel(path)}: contains CryptDrive Store ID '{id}'");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Source_contains_zero_leftover_encryption_vault_or_lock_UI_strings()
    {
        var forbiddenUiTerms = new[]
        {
            "暗号化して", "暗号化された", "暗号化保管庫",
            "保管庫", "解錠", "施錠", "回復キー", "復号",
            "ロック中", "ロックされて", "ロックされました", "ロックできません"
        };

        var srcDir = Path.Combine(RepoRoot, "src", "CryptDrive");
        var csFiles = Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

        var violations = new List<string>();
        foreach (var path in csFiles)
        {
            var code = ArchitectureInvariantTests.WithoutComments(File.ReadAllText(path));
            foreach (var term in forbiddenUiTerms)
            {
                if (code.Contains(term, StringComparison.Ordinal))
                    violations.Add($"{Rel(path)}: contains leftover legacy UI term '{term}'");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // ---------------------------------------------------------------- 6. Zero Broken Local Relative Links

    [Fact]
    public void Every_relative_link_and_asset_in_docs_html_exists_on_disk()
    {
        var htmlFiles = DocsHtmlFiles();
        Assert.NotEmpty(htmlFiles);

        var relRefRegex = new Regex(@"\b(?:href|src)\s*=\s*[""'](?<target>\./[^""'#?]*)", RegexOptions.IgnoreCase);
        var missing = new List<string>();

        foreach (var htmlPath in htmlFiles)
        {
            var baseDir = Path.GetDirectoryName(htmlPath)!;
            var html = File.ReadAllText(htmlPath);
            foreach (Match m in relRefRegex.Matches(html))
            {
                var target = m.Groups["target"].Value;
                if (target == "./")
                {
                    if (!File.Exists(Path.Combine(baseDir, "index.html")))
                        missing.Add($"{Rel(htmlPath)}: broken relative link './' (index.html missing)");
                    continue;
                }
                var resolved = Path.GetFullPath(Path.Combine(baseDir, target.Replace('/', Path.DirectorySeparatorChar)));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                    missing.Add($"{Rel(htmlPath)}: broken relative reference '{target}' -> '{Rel(resolved)}'");
            }
        }

        Assert.True(missing.Count == 0, string.Join(Environment.NewLine, missing));
    }

    // ---------------------------------------------------------------- 7. Responsive Hero Above-the-Fold & Typography

    [Fact]
    public void Index_html_enforces_responsive_hero_above_the_fold_and_fluid_typography()
    {
        var indexHtml = File.ReadAllText(Path.Combine(RepoRoot, "docs", "index.html"));

        // Split-screen & mobile <=960px hides decorative .vault-art while preserving full-width .hero-stage
        Assert.Matches(
            new Regex(@"@media\s*\(\s*max-width\s*:\s*960px\s*\)\s*\{[^@]*\.vault-art\s*\{\s*display\s*:\s*none", RegexOptions.Singleline),
            indexHtml);
        Assert.Contains("<figure class=\"hero-stage\"", indexHtml);
        Assert.Contains("class=\"vault-art\"", indexHtml);

        // Short-height 16:9 / 150% DPI viewport rule (<=700px height) compacts Hero copy & Store CTA badge
        Assert.Matches(
            new Regex(@"@media\s*\(\s*max-height\s*:\s*700px\s*\)\s*\{[^@]*\.store-badge-link\s*>\s*span\s*\{", RegexOptions.Singleline),
            indexHtml);
        Assert.Matches(
            new Regex(@"@media\s*\(\s*min-width\s*:\s*961px\s*\)\s*and\s*\(\s*max-height\s*:\s*700px\s*\)\s*\{[^@]*\.hero-copy\s*\{", RegexOptions.Singleline),
            indexHtml);

        // Japanese orphan-phrase protection (.nw) with WCAG 1.4.10 <=440px reflow reset
        Assert.Matches(new Regex(@"\.nw\s*\{\s*white-space\s*:\s*nowrap\s*;?\s*\}"), indexHtml);
        Assert.Matches(
            new Regex(@"@media\s*\(\s*max-width\s*:\s*440px\s*\)\s*\{\s*\.nw\s*\{\s*white-space\s*:\s*normal\s*;?\s*\}\s*\}"),
            indexHtml);
        Assert.Contains("<span class=\"nw\">", indexHtml);

        // WCAG 1.4.4 fluid heading clamp() combining rem + vw, plus targeted text-wrap balance/pretty
        Assert.Matches(
            new Regex(@"\.section-head\s+h2\s*\{[^}]*font-size\s*:\s*clamp\([^)]*rem[^)]*\+[^)]*vw[^)]*\)[^}]*text-wrap\s*:\s*balance", RegexOptions.Singleline),
            indexHtml);
        Assert.Matches(
            new Regex(@"\.hero\s+h1\s*\{[^}]*font-size\s*:\s*clamp\([^)]*rem[^)]*\+[^)]*vw[^)]*\)[^}]*text-wrap\s*:\s*balance", RegexOptions.Singleline),
            indexHtml);
        Assert.Matches(
            new Regex(@"\.hero-lead\s*\{[^}]*text-wrap\s*:\s*pretty", RegexOptions.Singleline),
            indexHtml);
    }

    // ---------------------------------------------------------------- 8. Zero Stale Provisional Codename Invariant

    [Fact]
    public void Zero_stale_provisional_codename_remains_across_source_docs_legal_and_root_scripts()
    {
        var files = new List<string>();

        // src/ text files (excluding bin/obj)
        var srcDir = Path.Combine(RepoRoot, "src");
        foreach (var ext in new[] { "*.cs", "*.xml", "*.csproj", "*.props", "*.json" })
        {
            files.AddRange(Directory.EnumerateFiles(srcDir, ext, SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                         && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")));
        }

        // docs/ text files
        var docsDir = Path.Combine(RepoRoot, "docs");
        foreach (var ext in new[] { "*.html", "*.md", "*.txt", "*.xml", "*.json", "*.svg" })
            files.AddRange(Directory.EnumerateFiles(docsDir, ext, SearchOption.AllDirectories));

        // Root legal/readme/security docs and PowerShell scripts
        foreach (var rootFile in new[] { "LICENSE.txt", "THIRD-PARTY-NOTICES.txt", "README.md", "SECURITY.md" })
        {
            var full = Path.Combine(RepoRoot, rootFile);
            if (File.Exists(full)) files.Add(full);
        }
        files.AddRange(Directory.EnumerateFiles(RepoRoot, "*.ps1", SearchOption.TopDirectoryOnly));

        // Construct the retired codename dynamically so this test file itself stays clean.
        var retiredCodename = "Cloud" + "UsbDrive";
        var violations = new List<string>();
        foreach (var path in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var text = File.ReadAllText(path);
            if (text.Contains(retiredCodename, StringComparison.OrdinalIgnoreCase))
                violations.Add($"{Rel(path)}: contains stale codename '{retiredCodename}'");
        }

        // Also ensure no old icon files remain under src/CryptDrive/Assets.
        var assetsDir = Path.Combine(RepoRoot, "src", "CryptDrive", "Assets");
        foreach (var ico in Directory.EnumerateFiles(assetsDir, "*.ico", SearchOption.TopDirectoryOnly))
        {
            if (Path.GetFileName(ico).Contains(retiredCodename, StringComparison.OrdinalIgnoreCase))
                violations.Add($"{Rel(ico)}: stale codename icon file");
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // ---------------------------------------------------------------- 9. Zero False In-Memory / Zero-Disk Demo Claims

    [Fact]
    public void Zero_false_in_memory_or_zero_disk_write_claims_on_demo_drive()
    {
        var targets = new List<string>
        {
            Path.Combine(RepoRoot, "README.md"),
            Path.Combine(RepoRoot, "src", "CryptDrive", "Vault", "InMemoryDemoDriveBackend.cs")
        };
        var docsDir = Path.Combine(RepoRoot, "docs");
        foreach (var ext in new[] { "*.html", "*.md", "*.txt", "*.json" })
            targets.AddRange(Directory.EnumerateFiles(docsDir, ext, SearchOption.AllDirectories));

        var forbiddenDemoClaims = new[]
        {
            "オンメモリ",
            "メモリ（RAM）上で完結",
            "メモリ（RAM）上だけ",
            "SSD 書き込みを一切",
            "in-memory demo",
            "in-memory Demo"
        };

        var violations = new List<string>();
        foreach (var path in targets.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var text = File.ReadAllText(path);
            foreach (var claim in forbiddenDemoClaims)
            {
                if (text.Contains(claim, StringComparison.Ordinal))
                    violations.Add($"{Rel(path)}: contains inaccurate demo storage claim '{claim}' (opening demo files extracts to %TEMP%\\PlainDrive-open)");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }
}
