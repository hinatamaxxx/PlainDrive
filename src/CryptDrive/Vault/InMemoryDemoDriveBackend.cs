using System.Text;
using CryptDrive.Explorer;

namespace CryptDrive.Vault;

/// <summary>
/// Built-in read-only demonstration drive (zero Google login/network calls for browsing; opening files in external apps extracts to %TEMP%\PlainDrive-open).
/// Allows instant exploration of PlainDrive's Explorer UI, <c>✓</c>/<c>☁</c> state transitions, forbidden-character
/// round-tripping, duplicate filename disambiguation, hidden files, and optional Google Docs <c>.url</c> shortcuts
/// before connecting a Google account.
/// </summary>
public sealed class InMemoryDemoDriveBackend : IVaultBackend, IVaultFileSystem
{
    public const string DefaultFsId = "demo-drive";
    public const string DefaultDisplayName = "デモドライブ（閲覧専用）";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record DemoNode(
        string Id,
        string Path,
        bool IsDirectory,
        byte[] Content,
        DateTime ModifiedUtc,
        bool IsGoogleDocShortcut = false,
        bool Prefetched = false);

    private static readonly IReadOnlyList<DemoNode> SharedNodes = BuildDefaultNodes();

    /// <summary>Normalized relative paths of demo files that start in the <c>✓</c> (Available) state.</summary>
    public static IReadOnlyList<string> DefaultPrefetchedPaths { get; } = SharedNodes
        .Where(node => !node.IsDirectory && node.Prefetched)
        .Select(node => node.Path)
        .ToArray();

    /// <summary>
    /// Returns the normalized paths of all visible descendant files under <paramref name="directoryPath"/>
    /// (excluding hidden segments relative to <paramref name="directoryPath"/> when <paramref name="showHidden"/> is false,
    /// and excluding Google Docs <c>.url</c> shortcuts when <paramref name="showGoogleDocsShortcuts"/> is false).
    /// </summary>
    public static IReadOnlyList<string> VisibleDescendantFiles(
        string directoryPath,
        bool showGoogleDocsShortcuts,
        bool showHidden)
    {
        var dir = DriveNameCodec.NormalizePath(directoryPath);
        var prefix = dir.Length == 0 ? "" : dir + "/";
        var result = new List<string>();
        foreach (var node in SharedNodes)
        {
            if (node.IsDirectory) continue;
            if (node.IsGoogleDocShortcut && !showGoogleDocsShortcuts) continue;
            if (prefix.Length > 0 && !node.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!showHidden)
            {
                var rel = prefix.Length == 0 ? node.Path : node.Path[prefix.Length..];
                if (HasHiddenSegment(rel)) continue;
            }
            result.Add(node.Path);
        }
        return result;
    }

    private static bool HasHiddenSegment(string relativePath)
    {
        foreach (var segment in relativePath.Split('/'))
        {
            if (segment.StartsWith('.')) return true;
        }
        return false;
    }

    private static byte[] Utf8CrLf(string text) =>
        Utf8NoBom.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));

    private static byte[] Utf8BomCrLf(string text)
    {
        var body = Utf8CrLf(text);
        var result = new byte[3 + body.Length];
        result[0] = 0xEF;
        result[1] = 0xBB;
        result[2] = 0xBF;
        Buffer.BlockCopy(body, 0, result, 3, body.Length);
        return result;
    }

    private readonly Func<bool> _showGoogleDocsShortcuts;
    private readonly IReadOnlyList<DemoNode> _nodes = SharedNodes;

    public InMemoryDemoDriveBackend(
        Func<bool>? showGoogleDocsShortcuts = null,
        string fsId = DefaultFsId,
        string displayName = DefaultDisplayName)
    {
        _showGoogleDocsShortcuts = showGoogleDocsShortcuts ?? (() => false);
        FsId = fsId ?? throw new ArgumentNullException(nameof(fsId));
        DisplayName = displayName ?? throw new ArgumentNullException(nameof(displayName));
        RefreshIndex();
    }

    public string FsId { get; }
    public string DisplayName { get; }
    public VaultIndex Index { get; } = new();

#pragma warning disable CS0067
    public event Action<string>? Changed;
    public event Action? SearchRefreshed;
#pragma warning restore CS0067

    private static UnauthorizedAccessException ReadOnlyError() =>
        new(Loc.T("デモドライブは閲覧専用です。"));

    private bool IsVisible(DemoNode node) =>
        !node.IsGoogleDocShortcut || _showGoogleDocsShortcuts();

    private void RefreshIndex()
    {
        Index.Entries.Clear();
        foreach (var node in _nodes)
        {
            if (!IsVisible(node)) continue;
            Index.Entries[node.Path] = ToVaultEntry(node);
        }
    }

    private DemoNode? FindNode(string path)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (normalized.Length == 0) return null;
        return _nodes.FirstOrDefault(node => IsVisible(node) && node.Path.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static VaultEntry ToVaultEntry(DemoNode node) =>
        new(
            node.Path,
            node.IsDirectory,
            node.IsDirectory ? 0 : node.Content.Length,
            new DateTimeOffset(node.ModifiedUtc, TimeSpan.Zero),
            node.IsDirectory ? null : (node.IsGoogleDocShortcut ? $"doc:{node.Id}:1" : $"demo:{node.Id}:{node.Content.Length}"),
            node.Id);

    private static VaultFsItem ToFsItem(DemoNode node)
    {
        var entry = ToVaultEntry(node);
        return new VaultFsItem(entry.Path, DriveNameCodec.LeafName(entry.Path), entry.IsDirectory, entry.PlaintextSize, entry.ModifiedUtc.UtcDateTime, entry.Revision, entry.ObjectId);
    }

    // ---------------------------------------------------------------- IVaultBackend (Read)

    public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(directory);
        RefreshIndex();
        if (normalized.Length > 0 && FindNode(normalized) is not { IsDirectory: true })
            return Task.FromResult<IReadOnlyList<VaultEntry>>([]);

        var items = _nodes
            .Where(node => IsVisible(node) && DriveNameCodec.ParentPath(node.Path).Equals(normalized, StringComparison.OrdinalIgnoreCase))
            .Select(ToVaultEntry)
            .ToList();
        return Task.FromResult<IReadOnlyList<VaultEntry>>(items);
    }

    public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) =>
        ListChildrenAsync(directory, cancellationToken);

    public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) =>
        OpenReadAsync(vaultPath, expectedSize, expectedVersion: null, cancellationToken);

    public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
    {
        var node = FindNode(vaultPath);
        if (node is null || node.IsDirectory || node.Content.Length != expectedSize)
            throw new StorageFileChangedException(vaultPath);
        var entry = ToVaultEntry(node);
        if (!string.IsNullOrEmpty(expectedVersion) && !string.Equals(entry.Revision, expectedVersion, StringComparison.Ordinal))
            throw new StorageFileChangedException(vaultPath);

        var bytes = node.Content;
        return Task.FromResult(new VaultReadHandle((offset, destination, _) =>
        {
            if (offset < 0 || offset >= bytes.Length || destination.Length == 0)
                return Task.FromResult(0);
            var count = (int)Math.Min(destination.Length, bytes.Length - offset);
            bytes.AsSpan((int)offset, count).CopyTo(destination.Span);
            return Task.FromResult(count);
        }));
    }

    public async Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default)
    {
        var node = FindNode(vaultPath);
        if (node is null || node.IsDirectory)
            throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), vaultPath);
        await destination.WriteAsync(node.Content, cancellationToken).ConfigureAwait(false);
    }

    public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        var node = FindNode(vaultPath);
        if (node is null || node.IsDirectory)
            throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), vaultPath);
        if (offset < 0 || offset >= node.Content.Length || destination.Length == 0)
            return Task.FromResult(0);
        var count = (int)Math.Min(destination.Length, node.Content.Length - offset);
        node.Content.AsSpan((int)offset, count).CopyTo(destination.Span);
        return Task.FromResult(count);
    }

    public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        var node = FindNode(vaultPath);
        return Task.FromResult(node is { IsDirectory: false } ? ToVaultEntry(node) : null);
    }

    public Task<bool> IsReadOnlyAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public Task<IReadOnlyCollection<string>?> ChangedDirectoriesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<string>?>([]);

    // ---------------------------------------------------------------- IVaultFileSystem (Read)

    public Task<DirectoryKey?> DirectoryKeyAsync(string folder, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(folder);
        if (normalized.Length == 0) return Task.FromResult<DirectoryKey?>(new DirectoryKey(FsId, DirectoryKey.Top));
        var node = FindNode(normalized);
        return Task.FromResult<DirectoryKey?>(node is { IsDirectory: true } ? new DirectoryKey(FsId, node.Id) : null);
    }

    public Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(folder);
        if (normalized.Length > 0 && FindNode(normalized) is not { IsDirectory: true })
            throw new DirectoryNotFoundException(Loc.F("フォルダー「{0}」が見つかりません。", normalized));

        var items = _nodes
            .Where(node => IsVisible(node) && DriveNameCodec.ParentPath(node.Path).Equals(normalized, StringComparison.OrdinalIgnoreCase))
            .Select(ToFsItem)
            .ToList();
        return Task.FromResult<IReadOnlyList<VaultFsItem>>(items);
    }

    public async Task<(IReadOnlyList<VaultFsItem>? Items, DirectoryKey? Key)> ListVerifiedAsync(string folder, DirectoryKey? expected, CancellationToken cancellationToken = default)
    {
        var key = await DirectoryKeyAsync(folder, cancellationToken).ConfigureAwait(false);
        if (key is null) return (null, null);
        if (expected is { } wanted && key != wanted) return (null, key);
        var items = await ListAsync(folder, cancellationToken).ConfigureAwait(false);
        return (items, key);
    }

    public Task<VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default)
    {
        var node = FindNode(path);
        return Task.FromResult(node is null ? null : ToFsItem(node));
    }

    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
        OpenReadAsync(path, expectedVersion: null, cancellationToken);

    public Task<Stream> OpenReadAsync(string path, string? expectedVersion, CancellationToken cancellationToken)
    {
        var node = FindNode(path);
        if (node is null || node.IsDirectory)
            throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), path);
        if (!string.IsNullOrEmpty(expectedVersion) && !string.Equals(ToVaultEntry(node).Revision, expectedVersion, StringComparison.Ordinal))
            throw new StorageFileChangedException(path);
        return Task.FromResult<Stream>(new MemoryStream(node.Content, writable: false));
    }

    public Task<IReadOnlyList<VaultFsItem>> SearchAsync(string rootFolder, string query, CancellationToken cancellationToken = default)
    {
        var tokens = VaultSearch.Tokens(query);
        if (tokens.Length == 0) return Task.FromResult<IReadOnlyList<VaultFsItem>>([]);
        var normalizedRoot = DriveNameCodec.NormalizePath(rootFolder);
        var matches = _nodes
            .Where(node => IsVisible(node)
                && (normalizedRoot.Length == 0 || DriveNameCodec.IsInside(node.Path, normalizedRoot))
                && VaultSearch.Matches(DriveNameCodec.LeafName(node.Path), tokens))
            .Select(ToFsItem)
            .ToList();
        return Task.FromResult<IReadOnlyList<VaultFsItem>>(matches);
    }

    public void InvalidateSearch(string folder) => RefreshIndex();

    public Task WarmTreeAsync(CancellationToken cancellationToken = default)
    {
        RefreshIndex();
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- Mutating Operations (All Read-Only)

    public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => throw ReadOnlyError();
    public Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task<bool> DeleteEmptyDirectoryAsync(string path, DirectoryKey? expectedKey, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => throw ReadOnlyError();
    public Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => throw ReadOnlyError();

    Task IVaultFileSystem.CreateFolderAsync(string path, CancellationToken cancellationToken) => throw ReadOnlyError();
    Task<DirectoryKey?> IVaultFileSystem.CreateFolderInAsync(string path, DirectoryKey? parent, CancellationToken cancellationToken) => throw ReadOnlyError();
    Task IVaultFileSystem.MoveAsync(string from, string to, CancellationToken cancellationToken) => throw ReadOnlyError();
    Task IVaultFileSystem.MoveAsync(string from, string to, DirectoryKey? into, CancellationToken cancellationToken) => throw ReadOnlyError();
    Task IVaultFileSystem.CopyAsync(string from, string to, CancellationToken cancellationToken) => throw ReadOnlyError();
    Task IVaultFileSystem.CopyAsync(string from, string to, DirectoryKey? into, CancellationToken cancellationToken) => throw ReadOnlyError();
    Task IVaultFileSystem.WriteAsync(string path, ITransferSource source, CancellationToken cancellationToken, Action<long>? progress) => throw ReadOnlyError();
    Task<VaultFsItem?> IVaultFileSystem.WriteConfirmedAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken, Action<long>? progress) => throw ReadOnlyError();
    Task<VaultFsItem?> IVaultFileSystem.WriteConfirmedCreateOnlyAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken, Action<long>? progress) => throw ReadOnlyError();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---------------------------------------------------------------- Built-in Demo Content (ja)

    private static IReadOnlyList<DemoNode> BuildDefaultNodes()
    {
        var baseTime = new DateTime(2026, 12, 18, 3, 0, 0, DateTimeKind.Utc);
        var rawMinutesName = "会議:議事録_2026/12(確定版?).txt";
        var mappedMinutesName = DriveNameCodec.ToWindowsName(rawMinutesName);
        var docShortcutBytes = DriveNameCodec.BuildInternetShortcutBytes(
            "demo-gdoc-1",
            "https://www.google.com/docs/about/");
        var sheetShortcutBytes = DriveNameCodec.BuildInternetShortcutBytes(
            "demo-gsheet-1",
            "https://www.google.com/sheets/about/");

        return
        [
            // 1. ルート直下
            new DemoNode("demo-readme", "README.txt", false,
                Utf8CrLf("""
                ======================================================================
                【ソフト名】PlainDrive デモドライブ（体験版・閲覧専用）
                【制作・開発】ひなたMAX@hinatamaxxx
                【マウント方式】仮想 USB ドライブ（Dokan・SSD 消費 0 バイト）＆
                              Windows 11 標準 Cloud Files API
                【動作形態】設定・ログイン・外部通信不要のアプリ内蔵体験サンプル
                ======================================================================

                ■ 令和の時代に『README.txt』を開いてくれましたか！？

                おっと、令和も 2026 年だというのに、つい『README.txt』なんてものを
                フォルダーの一番上に置いてしまいました。どうも、開発者のひなたMAX@hinatamaxxxです。

                かつての Vector や窓の杜でフリーソフトを落としてきた時代、ZIP を
                解凍したら真っ先にメモ帳で『README.txt』を開くのがお作法だったと
                聞きます。（※なお私自身はまったくその世代ではないのですが、あの
                文化の空気が好きすぎて勝手に憧れています笑）

                いまどきテキストファイルなんて誰も開かないかな……と一瞬よぎった
                んですが、いや待てよ、と。PlainDrive を起動してデモドライブを開き、
                わざわざ一番上の『README.txt』までダブルクリックしてくれる好奇心旺盛な
                あなたなら、きっと読んでくれるはず！！ と勝手に賭けをしていたんです。
                開いてくれたあなた、私の賭けの勝ちです。本当にありがとうございます！！

                ----------------------------------------------------------------------
                ■ お試しフォルダーのつもりが、またしても脱線しました
                ----------------------------------------------------------------------

                普通、ソフトのお試し用デモドライブって「sample1.txt」や「dummy.csv」
                みたいな無味乾燥なダミーファイルを 2〜3 個放り込んで終わりじゃない
                ですか。私も最初は真面目にそのつもりだったんですよ。

                ……だったはずなんですが、兄貴分にあたる暗号化専用姉妹アプリの
                体験版で盛大に読み物を詰め込んで遊び倒したノリが抜けきらず、
                「どうせデモドライブを開くなら、PlainDrive ならではの便利さや
                開発裏話まで読んでニヤニヤできる空間にした方が絶対面白くないか？」と
                書き始めたら、またしても止まらなくなりました（笑）。

                少しだけ自己紹介しておくと、PlainDrive は「暗号化しない・生の
                Google ドライブ直接マウント専用」として生まれた姉妹アプリです。

                  ・兄貴分（暗号化特化の姉妹アプリ）：
                    ファイル名も中身も AES-256（Cryptomator 互換）で厳重に暗号化する
                    「秘密の金庫」専用アプリ。

                  ・姉妹アプリ『PlainDrive』（いま開いているこれ！）：
                    暗号化せず、いつもの Google ドライブをそのままの形式で Windows 11 に
                    直結するアプリ！ Web 版や iPhone / Android の Google ドライブアプリ、
                    共有相手からもそのままファイルを開ける快適さはそのままに、
                    Dokan 連携の仮想 USB ドライブ（D:〜Z:）でローカル SSD 消費 0 バイト、
                    あるいは追加ドライバー不要の Windows 11 標準モードでスッキリ使えます。

                「普段の仕事ファイルやスマホと共有したい写真・動画も、パソコン版
                Google ドライブのキャッシュ肥大化なしで Z: ドライブ直結したい！」――
                そんなワガママから生まれたのが、この PlainDrive です。

                ----------------------------------------------------------------------
                ■ 騙されたと思って「✓」「☁」と「.url ショートカット」で遊んでみてください！
                ----------------------------------------------------------------------

                このデモドライブは設定も Google ログインもインターネット接続も不要の
                アプリ内蔵サンプルですが、使い勝手は本番さながらに作り込んであります！
                （※起動時の Microsoft Store ライセンス確認や、サンプル内の `.url` を
                  ブラウザーで開く場合を除く。メモ帳等で開いた際の一時展開ファイルは
                  ウィンドウ終了時・ライセンス有効化時・次回起動時に自動整理します）

                  1. 「✓」と「☁」の状態遷移で遊んでみる
                     ・最初から「✓」が付いているファイル（この README.txt など）
                       → すでに手元に取得済みの想定なので、ダブルクリックした瞬間に
                         そのままパッと開きます。
                     ・まだ「☁」が付いているファイル（オンラインファイル）
                       → ダブルクリックして開くと、アイコンが「☁ → ✓」にパッと
                         切り替わります！ フォルダーの中身を全部開いてコンプリート
                         すると、親フォルダーのアイコンまでまとめて「☁ → ✓」に変わる
                         んですよ。これ、地味にめちゃくちゃ気持ちいいです（笑）。

                  2. Google ドキュメント等の「.url ショートカット」を出してみる
                     PlainDrive の設定画面から
                       「全般」→「Google ドキュメント等のショートカットを表示」
                     を ON にしてみてください。すると『サンプル書類\』の中に、
                     Google ドキュメントやスプレッドシートの `.url` ショートカットが
                     ひょっこり出現します！（既定ではバイナリファイルだけをスッキリ
                     見せるため OFF になっています）

                ----------------------------------------------------------------------
                ■ このデモドライブのお品書き（フォルダー構成）
                ----------------------------------------------------------------------

                  README.txt
                    … いま開いている私のひとり語り案内文（初期: ✓）
                  デモドライブへようこそ！.txt
                    … Google OAuth 接続キー（JSON）自作のドタバタ秘話＆無料 AI 配膳ロボット作戦（初期: ✓）
                  サンプル書類\
                    … 禁止文字の全角変換・同名重複ファイルの自動区別・.url 例（✓ と ☁ 混在）
                  PlainDriveよもやま話\
                    … 姉妹アプリ誕生の理由・SSD 0 バイトの仕組み・買い切りの本音・
                      AI マルチエージェント開発戦記まで全 7 本

                どれから開いても OK なので、コーヒー片手に遠慮なくあちこちクリックして
                遊んでいってくださいね！

                ----------------------------------------------------------------------
                ■ 気に入ったら、製品版（買い切り）でご自身の Google ドライブを直結！
                ----------------------------------------------------------------------

                このデモドライブは、OAuth 接続キーの登録前・Google ログインなしのまま
                自由に閲覧してお試しいただけます。

                気に入っていただけたら、ぜひ月額なしの買い切り製品版ライセンスへどうぞ！
                購入前にはご自身の無料 OAuth 接続キー（JSON）の簡易確認を行え、
                Google ログインは購入後に行います。製品版を有効にすると、複数の Google
                アカウントのストレージ（マイドライブ全体）を同時にマウントできるようになり、
                このデモ用の一時展開ファイルもウィンドウ終了時・ライセンス有効化時・
                次回起動時に自動整理（削除を実行）されます。

                ----------------------------------------------------------------------
                ■ 開発の歩み（抜粋）
                ----------------------------------------------------------------------

                  2026/12 [v1.1.5 共通デュアルマウント基盤同期]
                    兄貴分の暗号化姉妹アプリで実戦投入・徹底検証を重ねたデュアルマウント基盤
                    （仮想 USB ドライブ D:〜Z: ＆ Windows 11 標準 Cloud Files API）と
                    Windows 11 ネイティブ専用エクスプローラーをそのまま継承しつつ、
                    暗号層を綺麗に外して非暗号化・生 Google ドライブ直結専用の
                    PlainDrive として分離・完成。禁止文字の可逆全角変換、同名重複
                    ファイルの fileId 自動区別、Google ドキュメント .url トグルを搭載。

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================

                【追伸】このエクスプローラーの上部メニュー「表示 → 表示項目 → 隠しファイル」だけは、絶対にONにしないでくださいね。昔の個人ホームページの隠しリンクじゃあるまいし、裏部屋なんてありませんからね。
                """),
                baseTime, Prefetched: true),

            new DemoNode("demo-welcome", "デモドライブへようこそ！.txt", false,
                Utf8CrLf("""
                ======================================================================
                  ★ デモドライブへようこそ！ ★
                  【制作・開発】ひなたMAX@hinatamaxxx
                ======================================================================

                PlainDrive の閲覧専用デモドライブへようこそ！！

                初回起動から、OAuth 接続キーの登録も Google ログインもインターネット接続もなしで、
                そのまま PlainDrive エクスプローラーの操作感を試せるようにしてあります。

                『サンプル書類\』で Windows 禁止文字の全角変換や同名重複ファイルの
                自動区別、「☁」から「✓」へ切り替わるアイコン変化、設定「全般」の
                「Google ドキュメント等のショートカットを表示」トグルなどを、まずは
                気軽にポチポチ触ってみてくださいね！

                ……と、デモドライブを楽しんでいただいたうえで、もし気に入って
                製品版（買い切り）を購入しようと思ったときのために、開発者の裏話を
                ひとつ正直に書いておきますね。

                製品版の購入前には、ご自身の Google OAuth 接続キー
                （`client_secret_*.json`）の簡易確認を行えます。
                （※ Google アカウントへのログイン自体は購入後に行います）

                「えっ、なんでそんな仕組みになってるの？」と思ったあなたへ。
                ここからは、その裏側にある開発者のドタバタ秘話を全部ぶっちゃけます！

                ----------------------------------------------------------------------
                ■ リリースする上で一番頭を抱えていたのがここでした
                ----------------------------------------------------------------------

                私がアプリを開発して公開準備を進める中で、一番の頭痛のタネだったのは、
                仮想 USB ドライブ（Dokan）のストリーミング制御でもなければ、
                Windows 11 の Cloud Files API との格闘でもありませんでした。

                リリース最大の懸念点は、ただひとつ。

                  「Google Cloud Console のあの迷宮みたいな API 登録画面を、
                   どうやって一般のユーザーさんに説明すればいいんだ……！？
                   普通に手順書を書いただけじゃ、9割の人が途中でブラウザを閉じて
                   そっとアンインストールするんじゃないか！？」

                いや、あれ本当に初見殺しすぎません！？ そもそも開発者の私自身が
                Google Cloud なんて普段まったく触っていないしよく知らないので、自分で
                画面を開いてもカタカナと英語と謎の専門用語だらけで「何これ、意味
                わからん！！」状態だったんですよ。
                私自身のセットアップも最初から AI に全部やってもらっています（笑）。
                「OAuth 同意画面？ テストユーザー？ デスクトップアプリ？ JSON？」
                作った本人ですらこの有様なのに、初見でこれを見せられたら普通の人なら
                5 分で心が折れて当然です。

                ----------------------------------------------------------------------
                ■ 自作スクショガイドで自分で挫折 →「無料AI（Muse）に丸投げ」へ
                ----------------------------------------------------------------------

                最初に考えたのは、王道の「操作を全部録画して、1 ステップずつスクショを
                切り出して紙芝居ガイドを作る」作戦でした。
                実際、開発の途中で AI にやらせた登録作業の録画からスクショを 1 枚ずつ
                切り出し、アプリ内に手順ガイドを埋め込んで表示する機能まで一通り実装
                したんです。

                「よし、完璧な手順ガイドができたぞ！ これで初心者さんも安心だ！」と
                ホクホクしながら、テストで私自身がそのガイドを見ながらポチポチ設定
                してみたんですが……

                  「……いや、これ面倒くさすぎるわ！！
                   誰がスクショ何十枚も見ながらボタン探すんだよ！！」

                まさかの作った本人があまりの面倒くささに挫折しまして、潔く廃止しました。
                せっかくアプリに組み込んだのにボツです（笑）。いや、自分で耐えられない
                作業をユーザーさんにお願いするわけにはいきませんからね……。

                そこで頭を切り替えたんです。

                  「待てよ、いまって空前の AI ブームじゃないか。
                   人間が Google Cloud の画面と睨めっこしてボタンを探すんじゃなくて、
                   ユーザーさんのブラウザに入っている無料 AI 拡張機能（Muse）に
                   こっちで磨き上げた専用プロンプトを 1 発渡して、
                   Google Cloud を AI に自動操作してもらえばいいのでは！？」

                さっそく無料版の Muse を使ってテストで Google OAuth 接続キー（JSON）を取得させてみた
                ところ、ちゃんと `client_secret_*.json` をダウンロードできたんです！
                ちなみに「何分かかったか」は、自分で計るのすら面倒だったので録画した
                動画ファイルのパスを AI に渡して調べさせました（笑）。ズボラを極めて
                います。

                その結果がこちらです（無料版 Muse でのテスト記録）：

                  ・プロンプトを貼り付けて送信 → Chrome に `client_secret_*.json` が
                    ダウンロードされるまで：  【 8分44秒 】！！
                  ・さらに Muse が最後の完了チェックリストを出力し終えるまで：
                                              【 10分29秒 】！！

                ざっくり 9〜10 分ほどコーヒーでも飲みながらボーッと画面を眺めて（たまに
                確認ボタンを押すだけ）、人間が Google Cloud Console の迷宮を自力で歩き
                回らなくても JSON ファイルが手元に落ちてくる――という、ちょっと頭のおかしい
                荒業が完成しました。どうですかこれ、なかなか愉快な力技だと思いませんか？

                ----------------------------------------------------------------------
                ■ 「普通に Google でログインさせてくれよ！」と最初は私も思っていました（2つの現実の壁）
                ----------------------------------------------------------------------

                「いや、そもそも普通に『Google でログイン』ボタン一発で繋げるように
                してくれよ！」って思いますよね。私も最初は 100% そのつもりでした。
                ところが、個人開発の前にはどうしても越えられない 2 つの現実的な壁が
                立ちはだかったんです。

                1. 維持費の壁（毎年の高額な外部セキュリティ審査）
                   Google ドライブのファイルを読み書きする権限（`drive` スコープ）は
                   Google の「制限付きスコープ」にあたります。開発者側で公式認証（審査）
                   を通して維持するには、毎年高額な外部セキュリティ審査（CASA 監査など）
                   を受け続ける必要があって……個人開発の買い切りソフトでは、この維持費を
                   毎年払い続けるのが資金的にどう考えても無理でした。

                2. 転送・API 上限（クォータ共有）の壁
                   さらに仮に審査を通過して「Google でログイン」で簡単に接続できたと
                   しても、アプリ全体で「開発者の 1 つの Google API プロジェクト枠」を
                   全ユーザーで共有する構造になってしまいます。多くのユーザーが一斉に
                   動画や大容量ファイルをやり取りした瞬間、アプリ全体の通信・リクエスト
                   上限に引っかかり、他のユーザーまで巻き添えで制限がかかって使い物に
                   ならなくなる課題がありました。

                そこでユーザーが各自で無料の Google OAuth 接続キー（JSON）を登録する方式にすれば、
                API の割り当て枠が「自分ひとり専用」になるため、他人の利用に巻き込まれる
                アプリ全体の転送・API 上限をまるっと回避でき、月額なしの買い切りモデルを
                健全に維持できるわけです。

                ※ ただし、これを回避しても Google ドライブ自体のアカウント制限
                （1 日あたり 750 GB までのアップロード・複製上限や契約ストレージ容量など、
                Google ドライブをブラウザや公式アプリで普通に使ったときと共通の枠）は
                通常どおり適用されます。そこだけは誤解のないように書いておきますね！

                ----------------------------------------------------------------------
                ■ 例えるなら「ファミレスの配膳ロボット」です
                ----------------------------------------------------------------------

                この「自分のブラウザ AI に Google Cloud を操作させて JSON だけ拾う」方式、
                ちょっと想像してみてくださいよ。例えるならまさに――

                  ★ ファミレスの配膳ロボット ★

                なんです！！

                ネコの顔をした配膳ロボットが、トコトコ音楽を鳴らしながら料理をテーブルの
                すぐ横まで運んできて、ピタッと止まったあと満面の笑みでこう言い放つじゃ
                ないですか。

                  「お待たせしましたニャ！
                   お皿をトレーからテーブルに下ろすのは、お客様ご自身でお願いします♪」

                いや、ちょっと図々しいですよね（笑）。力技だし、開発側の実装コストも
                最小限で横着なやり方です。でも、「まあテーブルのすぐ横まで運んでくれた
                なら、お皿くらい自分で下ろすか〜！」ってなぜか許せちゃう、我ながら強引
                だけど悪くない落とし所だなと気に入っています。

                もっとも、いま開いているこのデモドライブでは、まだその準備も
                Google ログインも一切いりません！ まずは気楽に『サンプル書類』や
                『PlainDriveよもやま話』（全 7 本）をコーヒー片手にゆっくり楽しんで
                いってくださいね！

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(1), Prefetched: true),

            new DemoNode("demo-hidden-note", ".ここを見つけたあなたへ（隠しメモ）.txt", false,
                Utf8CrLf("""
                ======================================================================
                  ★☆★  祝・隠しファイル発見！！（開発者より愛を込めて）  ★☆★
                ======================================================================

                ……やっぱり押しましたね！？（笑）

                『README.txt』の追伸で「表示 → 表示項目 → 隠しファイルだけは絶対にONにしないで
                くださいね」ってあんなに念押ししたのに、ちゃんと見つけてクリックして
                くれる好奇心旺盛なあなた、本当に最高です！！

                お約束の「押すなよ、絶対に押すなよ」を令和の Windows ドライブマウント
                ソフトの中で見事に回収していただき、開発者として画面の向こうで
                ガッツポーズしています。
                （※わざわざここまで仕込んでおいて誰にも気づかれなかったら普通に寂しい
                ですからね……見つけてくれてめちゃくちゃ嬉しいです！）

                ----------------------------------------------------------------------
                ■ PlainDrive エクスプローラーの「隠しファイル」表示仕様
                ----------------------------------------------------------------------

                いまあなたが「表示 → 表示項目 → 隠しファイル」を ON にした瞬間、このルート
                フォルダーに 2 つの新しい項目がひょっこり現れたはずです：

                  1. .ここを見つけたあなたへ（隠しメモ）.txt   ← いま開いているこれ！
                  2. .いにしえの隠し部屋\                      ← 本命の隠しフォルダー！

                PlainDrive エクスプローラーでは、名前の先頭に「.」（ドット）が付いた
                ファイルやフォルダーを「隠しファイル／隠しフォルダー」として扱い、
                「表示 → 表示項目 → 隠しファイル」を ON にしたときだけ一覧と左側のフォルダー
                ツリーの両方へ即座に表示します。

                しかも両方とも、最初はちゃんと「☁（クラウド上のみ）」のアイコンが
                付いていて、隠しメモは開くと「☁ → ✓」に、隠しフォルダーは中の
                3 ファイルをすべて開くと「☁ → ✓」に切り替わります！
                イースターエッグにまで手抜きゼロの仕様です（笑）。

                ----------------------------------------------------------------------
                ■ さあ、隣の「.いにしえの隠し部屋」を覗いてみてください！
                ----------------------------------------------------------------------

                すぐ隣に出現しているフォルダー `.いにしえの隠し部屋` の中には、
                ここまで辿り着いてくださった探検家さん限定の 3 本の特別ファイルを
                こっそり隠してあります。

                  01_キリ番10000人目記念カキコ（踏み逃げ禁止）.txt
                    → あの頃の個人ホームページ文化を全力で詰め込んだ記念ページ！

                  02_「.」から始まる隠しファイルとクラウド整理の小話.txt
                    → ドット始まりファイルの由来と、非暗号化 PlainDrive ならではの小話。

                  03_ひなたMAX@hinatamaxxxの開発後記.txt
                    → PlainDrive を作りながら考えていた、ちょっと素直な開発後記。

                しかも `.いにしえの隠し部屋` の中にある 3 本のファイルをすべて開くと、
                普通のフォルダーと同じように、隠しフォルダーのアイコンもまとめて
                「☁ → ✓」に切り替わります！ ぜひコンプリートしてみてくださいね！

                それでは、どうぞ奥の「裏部屋」へお進みください！
                （※ 見終わったら「隠しファイル」はまた OFF に戻しても、そのままでも
                   お好みでどうぞ！）

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(2), Prefetched: false),

            // 2. サンプル書類 フォルダー
            new DemoNode("demo-dir-samples", "サンプル書類", true, [], baseTime.AddMinutes(3)),

            new DemoNode("demo-sample-00", "サンプル書類/00_このフォルダーの見どころ（禁止文字＆同名ファイル＆Googleドキュメント）.txt", false,
                Utf8CrLf($"""
                ======================================================================
                【サンプル書類の見どころ】
                 PlainDrive が自動で防ぐ「Google ドライブ × Windows の 3 大落とし穴」
                ======================================================================

                どうも、開発者のひなたMAX@hinatamaxxxです。
                この『サンプル書類』フォルダーには、PlainDrive が普段の裏側で
                静かに仕事をしてくれる「3 つの実用ガード」をそのまま体験できる
                見本ファイルを並べてあります！

                ----------------------------------------------------------------------
                ■ 見どころ 1：Windows 禁止文字の可逆・全角変換
                ----------------------------------------------------------------------

                隣の『{mappedMinutesName}』を見てください！
                Mac や Web 版 Google ドライブでは、`:` や `/` や `?` を含むファイル名
                （たとえば `会議:議事録_2026/12(確定版?).txt`）を普通に作れてしまい
                ますが、Windows では禁止文字のため、そのままでは保存エラーや同期壊れの
                原因になります。

                PlainDrive は `rclone` の定石に準拠した可逆エンコードで
                  `:` ⇄ `：`　　`/` ⇄ `／`　　`?` ⇄ `？`
                のように決定論的に全角変換します。Google ドライブ側の元のファイル名を
                壊さず、Windows 側でもエラーや無限再同期ループを起こしません。

                ----------------------------------------------------------------------
                ■ 見どころ 2：Google ドライブ特有の「同名重複ファイル」の自動区別
                ----------------------------------------------------------------------

                『進行表.csv』と『進行表 (~7f3a9c12).csv』が並んで並んでいますよね。
                実は Google ドライブは Windows と違って、「同じフォルダーの中に
                まったく同じ名前のファイル（進行表.csv と 進行表.csv）」を 2 個以上
                同時に置けてしまうんです！

                普通のマウントツールだと片方が隠れたり、うっかり別ファイルを上書き・
                削除したりする大事故になりがちですが、PlainDrive は作成日時が古い
                正本側をそのまま残し、2 件目以降には不変の Google Drive ファイル ID
                先頭 8 文字を付けた `(~7f3a9c12)` を自動で補って安全に区別します。
                （※どちらも初期は「☁」なので、開くと「☁ → ✓」に変わります！）

                ----------------------------------------------------------------------
                ■ 見どころ 3：Google ドキュメント等の「.url ショートカット」トグル
                ----------------------------------------------------------------------

                もし今このフォルダーに `.url` ファイルが見えていなければ、ぜひ
                PlainDrive の設定画面から
                  「全般」→「Google ドキュメント等のショートカットを表示」
                を ON にしてみてください！

                すると次の 2 本の読み取り専用ショートカットが出現します：
                  ・プロジェクト企画書（Googleドキュメント例）.url    （初期: ✓）
                  ・月次収支シート（スプレッドシート例）.url           （初期: ☁）

                ダブルクリックすると安全な `https://` URL だけを検証したうえで、
                既定のブラウザーから開けます（それ以外の危険なスキームは自動ブロック）。
                普段はバイナリファイルだけをスッキリ見せたい人向けに、既定では OFF に
                してあるので、好みに合わせて切り替えてみてくださいね！

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(4), Prefetched: true),

            new DemoNode("demo-sample-minutes", $"サンプル書類/{mappedMinutesName}", false,
                Utf8CrLf($"""
                ======================================================================
                  定例ミーティング議事録（Windows 禁止文字の可逆全角変換サンプル）
                ======================================================================

                Google ドライブ上の元のファイル名：
                  {rawMinutesName}

                Windows（PlainDrive）上の表示ファイル名：
                  {mappedMinutesName}

                ----------------------------------------------------------------------
                ■ 変換ポイント
                ----------------------------------------------------------------------

                ・半角コロン `:`       → 全角 `：`
                ・半角スラッシュ `/`   → 全角 `／`
                ・半角クエスチョン `?` → 全角 `？`

                Mac やスマートフォン、Google ドライブ Web 版からアップロードされた
                ファイルに Windows の禁止文字が含まれていても、PlainDrive が自動で
                可逆変換して表示するため、名前エラーや無限再同期が起きません。

                ----------------------------------------------------------------------
                ■ 議題メモ
                ----------------------------------------------------------------------

                1. 2026年12月度 制作素材の受け渡し方法について
                   - 大容量の動画・RAW 画像は Google ドライブの共有フォルダーへ集約。
                   - Windows 側は PlainDrive の仮想 USB ドライブ（Z:\）から直接再生し、
                     ノート PC の C ドライブ（SSD）の空き容量を消費せずに確認する。

                2. 禁止文字・同名ファイル対策
                   - Mac メンバーが `/` や `:` 入りの名前で上げても、PlainDrive 側で
                     安全に閲覧・保存できることを確認済み。
                """),
                baseTime.AddMinutes(5), Prefetched: true),

            new DemoNode("demo-sample-csv-1", "サンプル書類/進行表.csv", false,
                Utf8BomCrLf("""
                番号,タスク名,担当,状態,備考
                1,仮想USBモードの4K動画シーク検証,ひなたMAX@hinatamaxxx,完了,ローカルSSD消費0バイト（RAM先読み）
                2,禁止文字の双方向全角変換テスト,ひなたMAX@hinatamaxxx,完了,rclone定石準拠で可逆変換
                3,同名重複ファイルのfileId区別テスト,ひなたMAX@hinatamaxxx,完了,こちらは作成日時が早い正本側の進行表.csv
                4,Googleドキュメント.urlトグル確認,ひなたMAX@hinatamaxxx,完了,設定の「全般」からON/OFF切替可能
                """),
                baseTime.AddMinutes(6), Prefetched: false),

            new DemoNode("demo-sample-csv-2", "サンプル書類/進行表 (~7f3a9c12).csv", false,
                Utf8BomCrLf("""
                番号,タスク名,担当,状態,備考
                1,同名ファイル重複デモ（2件目の進行表.csv）,別メンバー,確認中,Googleドライブ上では同じく「進行表.csv」という名前
                2,PlainDriveによる自動区別表示,PlainDrive,保護済み,ファイルID先頭8文字 (~7f3a9c12) で上書き事故を防止
                3,CSVの文字化け防止チェック,PlainDrive,完了,UTF-8 BOM付きでExcelでも文字化けせず閲覧可能
                """),
                baseTime.AddMinutes(7), Prefetched: false),

            new DemoNode("demo-gdoc-1", "サンプル書類/プロジェクト企画書（Googleドキュメント例）.url", false,
                docShortcutBytes, baseTime.AddMinutes(8), IsGoogleDocShortcut: true, Prefetched: true),

            new DemoNode("demo-gsheet-1", "サンプル書類/月次収支シート（スプレッドシート例）.url", false,
                sheetShortcutBytes, baseTime.AddMinutes(9), IsGoogleDocShortcut: true, Prefetched: false),

            // 3. PlainDriveよもやま話 フォルダー
            new DemoNode("demo-dir-trivia", "PlainDriveよもやま話", true, [], baseTime.AddMinutes(10)),

            new DemoNode("demo-trivia-00", "PlainDriveよもやま話/00_そもそも「PlainDriveよもやま話」って何だよ.txt", false,
                Utf8CrLf("""
                ======================================================================
                【PlainDriveよもやま話 00】
                 そもそも「PlainDriveよもやま話」って何だよ
                ======================================================================

                  「そもそも『PlainDriveよもやま話』って何だよ！！
                   どう見ても『鬼滅の刃』の次回予告のおまけコーナー
                   （大正コソコソ噂話）だろ！！」

                いま画面の前でそうツッコみましたよね！？
                はい、大正解！ 100% それが元ネタです（笑）。
                兄貴分の姉妹アプリで「暗号化よもやま話」を書いたときの勢いそのままに、
                こちらでもインスパイアされて名付けました。

                ----------------------------------------------------------------------
                ■ 体験版ダミーフォルダー作りで、またしても脱線した結果です
                ----------------------------------------------------------------------

                普通、ソフトのお試し用デモドライブなんてものは、
                「sample1.txt」「dummy.csv」みたいな無味乾燥なダミーファイルを
                適当に 2〜3 個放り込んで終わりにするのがセオリーじゃないですか。

                私も最初は真面目にそのつもりだったんです。
                ところが、「せっかく PlainDrive をダウンロードしてデモドライブを
                開いてくれたんだから、ただのダミーファイルより『読んでてちょっと
                面白い読み物』が詰まってた方が絶対に楽しいよな！？」と思い直した
                が最後、気づけば PlainDrive 誕生秘話から SSD 消費 0 バイトの仕組み、
                買い切りにした本音、AI マルチエージェント開発戦記まで全 7 本を
                ノリノリで書き上げてしまいました（笑）。

                あ、ちなみにこのデモドライブのあちこちで 1990 年代後半〜2000 年代
                前半の個人ホームページみたいなノスタルジックなネタを擦っていますが、
                私自身はまったくその世代ではありません。昔のテキストサイトが持つ、
                あの肩の力が抜けた「個人制作ならではの楽しい読み物感」が純粋に
                大好きなだけです（笑）。

                ----------------------------------------------------------------------
                ■ このフォルダーのお品書き（01 〜 06）
                ----------------------------------------------------------------------

                  01 … なぜ暗号化しない姉妹アプリ「PlainDrive」を作ったのか（初期: ✓）
                  02 … ノートPCのCドライブがパンクする問題と「SSD消費0バイト」の仕組み（初期: ☁）
                  03 … Googleドライブ特有の「禁止文字」と「同名ファイル重複」の罠（初期: ☁）
                  04 … なぜサブスクではなく「買い切り」にしたのか（初期: ☁）
                  05 … 古のインターネット文化と「自分の道具は自分で選ぶ」話（初期: ☁）
                  06 … このソフトの制作環境と AI マルチエージェント開発戦記（初期: ✓）

                どれも 2〜3 分でサクッと読める軽めの読み物です。
                最初は「☁」マークが付いている記事も多いので、ダブルクリックで
                「☁ → ✓」に切り替わり、全部読み終えるとフォルダーごと「✓」になる
                気持ちよさも一緒に味わっていってくださいね！

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(11), Prefetched: true),

            new DemoNode("demo-trivia-01", "PlainDriveよもやま話/01_なぜ暗号化しない姉妹アプリ「PlainDrive」を作ったのか.txt", false,
                Utf8CrLf("""
                ======================================================================
                【PlainDriveよもやま話 01】
                 なぜ暗号化しない姉妹アプリ「PlainDrive」を作ったのか
                ======================================================================

                どうも、開発者のひなたMAX@hinatamaxxxです。
                実はこの PlainDrive を作る少し前、私は Google ドライブ上のファイル名も
                中身も AES-256（Cryptomator 互換）で丸ごと暗号化する Windows 11 向けの
                兄貴分アプリをリリースしました。

                で、そちらに「ローカル SSD 消費 0 バイトの仮想 USB ドライブ（D:〜Z:）」
                を搭載して自分で毎日ゴリゴリ使い始めた直後、ある欲求がムクムクと湧いて
                しまったんです。

                  「……あれ？ この軽快な Z: ドライブ直結体験、暗号化なしの
                   『普通の Google ドライブ』でもそのまま使いたくない！？」

                ----------------------------------------------------------------------
                ■ 暗号化しない「生のまま」だからこその圧倒的な便利さ
                ----------------------------------------------------------------------

                暗号化はプライバシーを守る最強の盾ですが、すべてのファイルに暗号化が
                向いているわけではありませんよね。

                たとえば――
                  ・iPhone や Android の公式 Google ドライブアプリからもサッと見たい写真・動画
                  ・ブラウザの Google ドライブ Web 版でそのままプレビュー・共有リンク発行したい資料
                  ・家族や仕事仲間と共有しているフォルダーの素材ファイル
                  ・動画編集や配信用に溜め込んでいる巨大なフリー素材やアーカイブ

                こういう普段使いのファイルを暗号化すると、スマホの公式アプリや
                共有相手からは開けなくなってしまいます。

                かといって、パソコン版 Google ドライブ（公式アプリ）を使うと
                「気づいたら C ドライブのキャッシュが何十 GB も膨らんでいる」
                「アカウント数の上限や同期の重さが気になる」といった別の悩みが
                出てきがちです。

                ----------------------------------------------------------------------
                ■ だから、あえて 2 つのアプリに綺麗に分けました！
                ----------------------------------------------------------------------

                一瞬「暗号化アプリの中に『暗号化しないドライブ』を混ぜてしまえばいいのでは？」
                とも考えたのですが、これはきっぱり不採用にしました。理由はシンプルです。

                  1. 誤爆防止：
                     暗号化したい大切な秘密のファイルを、うっかり非暗号化ドライブへ
                     放り込んでしまう事故を構造レベルでゼロにしたかったから。
                  2. OS 境界の安定性：
                     まったく性質の違うドライブを同じ画面に混在させず、それぞれが
                     一番シンプルで壊れない設計を貫きたかったから。

                というわけで、用途に応じて気持ちよく使い分けられる姉妹アプリ体制に
                なりました！

                  ・『PlainDrive』（このアプリ）：
                    非暗号化・生の Google ドライブ直接マウント専用！
                    Web・スマホ・共有相手からもそのまま開けて、PC 側は Z: ドライブや
                    エクスプローラーでローカル容量を圧迫せずにサクサク扱えます。

                  ・兄貴分（暗号化特化の姉妹アプリ）：
                    人に見られたくない秘蔵データや個人記録を AES-256 で厳重に守る
                    秘密の金庫専用！（※本家 Cryptomator 互換）

                「日常の広い作業場」は PlainDrive、「誰にも見せない秘密の金庫」は
                暗号化姉妹アプリ――そんなふうに正直に使い分けてもらえたら嬉しいです！

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(12), Prefetched: true),

            new DemoNode("demo-trivia-02", "PlainDriveよもやま話/02_ノートPCのCドライブがパンクする問題と「SSD消費0バイト」の仕組み.txt", false,
                Utf8CrLf("""
                ======================================================================
                【PlainDriveよもやま話 02】
                 ノートPCのCドライブがパンクする問題と「SSD消費0バイト」の仕組み
                ======================================================================

                256 GB や 512 GB のノート PC を使っていると、いつの間にか C ドライブの
                空き容量バーが真っ赤になって冷や汗をかくこと、ありませんか？

                原因を調べてみると、ブラウザのキャッシュや動画ファイルに加えて、
                クラウド同期ソフトが裏で溜め込んだキャッシュフォルダーが数十 GB も
                居座っていた……というのは Windows ユーザーあるあるですよね。

                PlainDrive はこの悩みに対して、「用途で選べる 2 つのマウント方式」を
                用意しています。

                ----------------------------------------------------------------------
                ■ 1. 仮想 USB ドライブ モード（Dokan・ファイル本体 SSD 消費 0 バイト）
                ----------------------------------------------------------------------

                オープンソースの仮想ドライブ ライブラリ『Dokan Library v2』（別途導入・
                本体非同梱）を入れておくと、Google ドライブを `D:`〜`Z:` の外付け USB
                メモリのようにそのままマウントできます。

                中身の動きはこんな感じです：
                  ・読み込み（動画再生・画像閲覧など）：
                    Google Drive API へ HTTP Range リクエストを送りつつ、メモリ（RAM）
                    上で 1 MiB のスライディング先読みバッファを回して直接ストリーミング！
                    数 GB の動画の途中へシークしても、C ドライブには 1 バイトもキャッシュ
                    ファイルを作りません。
                  ・16 MiB（約 16.8 MB）以下のファイル編集：
                    メモ帳や Excel・画像ファイル等の日常編集は RAM 上で直接読み書きして、
                    アプリの上書き保存（FlushFileBuffers）やファイルを閉じたタイミングで
                    Google ドライブへそのまま保存します。
                  ・16 MiB を超える大容量ファイルの新規アップロード：
                    エクスプローラーから Z:\ へドラッグ＆ドロップすると、ローカルに
                    一時コピーを作らずパイプ経由でそのままストリーミング送信します！
                    （先頭からのファイル全体の一括上書きもサイズを問わず対応しています）

                ※ ただし誠実に例外も書いておきます！
                  「SSD 消費 0 バイト」は仮想 USB ドライブ上のファイル本体キャッシュの
                  話であり、以下の場合はローカル領域を使用します：
                    (1) アプリ自身の設定・診断ログ等の小さな管理データ
                    (2) 内蔵デモドライブやオフライン閲覧時の一時展開ファイル（%TEMP%\PlainDrive-open）
                    (3) 「PCへ保存…」でローカルへ書き出したファイル
                  また、ローカル一時ファイルを作らないストリーミング方式の性質上、
                  「16 MiB を超える既存ファイルの部分上書き・追記」や「動画編集ソフト
                  からの直接書き出し（書き込み位置の巻き戻し）」には非対応です。
                  そういう重い書き出しだけは一度ローカル PC へ保存してから Z:\ へ
                  コピーしてあげてくださいね！

                ----------------------------------------------------------------------
                ■ 2. 標準モード（Windows 11 Cloud Files API・Dokan 未導入時の既定）
                ----------------------------------------------------------------------

                「会社の PC でドライバーは入れられない」「オフラインでも持ち歩きたい
                書類がある」というときは、Windows 11 標準の Cloud Files API（`cldapi.dll`）
                を使う標準モードが活躍します！（Dokan 未導入時の既定。Dokan 導入済み
                環境では仮想 USB モードが初期選択になります）

                  ・追加ドライバーも管理者権限も一切不要で、すぐ使える。
                  ・エクスプローラー左ペインに自然に表示され、「☁（クラウドのみ）」と
                    「✓（この PC に保存済み）」が一目で分かる。
                  ・開いたファイル（接続中の PlainDrive エクスプローラーから開いたもの
                    を含む）や新規保存ファイル、常時保持ファイルが `%USERPROFILE%\PlainDrive`
                    配下にローカル保存され、容量を空けたいときは同期済みかつ未使用の
                    ファイルを右クリック「空き領域を増やす」でクラウド専用へ戻せる！

                1 Google アカウント＝マイドライブ全体の登録単位で、「大容量メディア用の
                アカウント A は仮想 USB（Z:）、オフライン作業用のアカウント B は標準モード」
                と自由に使い分けられるのが PlainDrive のいちばんの強みです。

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(13), Prefetched: false),

            new DemoNode("demo-trivia-03", "PlainDriveよもやま話/03_Googleドライブ特有の「禁止文字」と「同名ファイル重複」の罠.txt", false,
                Utf8CrLf("""
                ======================================================================
                【PlainDriveよもやま話 03】
                 Googleドライブ特有の「禁止文字」と「同名ファイル重複」の罠
                ======================================================================

                「Google ドライブを Windows のドライブとしてマウントするだけなら、
                ファイル一覧を取ってそのまま表示すればいいんでしょ？」

                ……と、作る前の私も軽く考えていました。ところが実際に Google Drive API
                の仕様と Windows ファイルシステムの仕様を突き合わせてみると、知らないと
                データ事故に直結する「2 つの有名な罠」が待っていたんです。

                ----------------------------------------------------------------------
                ■ 罠 1：Mac や Web から上がる「Windows 禁止文字」
                ----------------------------------------------------------------------

                Windows のファイル名には `\` `/` `:` `*` `?` `"` `<` `>` `|` を使えず、
                末尾の `.` やスペース、`CON` / `NUL` などの予約名も扱えません。
                ところが Google ドライブ上では `会議:議事録_2026/12(確定版?).txt` の
                ような名前が普通に存在できます！

                これを適当に `_`（アンダースコア）へ潰してしまうと、元の名前と区別が
                つかなくなり、再保存時に別ファイルが増殖したり、同期ツールが無限ループ
                を起こしたりします。

                そこで PlainDrive は、クラウドマウント界の老舗 OSS である `rclone` の
                定石設計に準拠し、禁止文字を対応する全角記号（`：` `／` `？` など）へ
                「決定論的かつ完全に可逆（1 対 1）」に変換しています。
                元から全角記号を含んでいた名前や Windows 予約デバイス名（`CON`・`NUL` 等）は
                エスケープ接頭辞 `‛`（U+201B）で区別し、末尾スペースは `␠`、末尾ピリオドは
                `．` に変換（表示名は Unicode NFC 正規化）するため、Windows 側と
                Google ドライブ側の往復で名前が壊れることはありません。

                ----------------------------------------------------------------------
                ■ 罠 2：同じフォルダーに「同じ名前のファイル」が複数存在する世界
                ----------------------------------------------------------------------

                これが Google ドライブ最大の魔境です。
                Windows のフォルダーでは `進行表.csv` は 1 つしか置けませんが、
                Google ドライブはファイルを「名前」ではなく固有の「ファイル ID」で
                管理しているため、同じフォルダーの中に `進行表.csv` が 2 個も 3 個も
                平気で同居できます。

                もし単純なマウントツールでこれを扱うと――
                  ・片方のファイルが一覧から消えて見えなくなる
                  ・古い方を消したつもりが新しい方まで巻き添えで消える
                  ・上書き保存したら意図しない別ファイルに書き込まれる

                という、背筋が凍るような事故が起きます。

                PlainDrive では、同一フォルダー内に同名ファイルが見つかった場合、
                作成日時（`CreatedTime`）が一番古いファイル（同時刻時は `fileId` の
                辞書順）を正本（`進行表.csv`）とし、2 件目以降には不変のファイル ID
                先頭 8 文字を添えた `進行表 (~7f3a9c12).csv`（接頭辞衝突時は拡張／
                連番付与）として自動で分離表示します。正本側が削除・移動・改名されると、
                残った重複ファイルが次回の一覧更新で元の名前に戻ります。内部の読み書きも
                すべてファイル ID に紐づけるため、別ファイルを取り違える心配がありません！

                ----------------------------------------------------------------------
                ■ おまけの安全設計：永久削除（files.delete）は一切しない！
                ----------------------------------------------------------------------

                もうひとつ徹底しているのが削除の安全境界です。
                PlainDrive からファイルを削除しても、永久削除 API（`files.delete`）は
                使用せず Google ドライブのごみ箱移動（`trashed=true`）のみを行います
                （通常 30 日間、ごみ箱から完全削除されておらず復元権限がある場合に
                Google ドライブ側から復元可能）！

                『サンプル書類\』に実際の見本を置いてあるので、ぜひ見比べてみてくださいね。

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(14), Prefetched: false),

            new DemoNode("demo-trivia-04", "PlainDriveよもやま話/04_なぜサブスクではなく「買い切り」にしたのか.txt", false,
                Utf8CrLf("""
                ======================================================================
                【PlainDriveよもやま話 04】
                 なぜサブスクではなく「買い切り」にしたのか
                ======================================================================

                最近のソフトやアプリって、本当に右を見ても左を見ても月額サブスク
                ばかりになりましたよね。「毎月500円」「年間6,000円」……。
                開発者のビジネス目線だけで言えば、たしかにサブスクの方が継続収益が
                立って儲かりやすいのは事実です。（※ええ、お財布事情的にはちょっと
                羨ましい気持ちもゼロではありません笑）

                それでも PlainDrive は、兄貴分の姉妹アプリと同じく、迷わず
                「買い切り（一度購入すればずっと使える）」を選びました。
                理由は大きく分けて 2 つあります。

                ----------------------------------------------------------------------
                ■ 理由 1：サブスクの実装が単純に面倒だったのと、毎月払うのは微妙だと思ったから
                ----------------------------------------------------------------------

                まず、サブスクの課金や有効期限管理の仕組みを作ったり維持したりするのが
                単純に面倒くさかったんです（笑）。

                それに加えて、Google AI Plus や AI Pro、Ultra や Google One を契約して
                いて、余っている Google ドライブ枠を活用したい人からすると、すでに
                Google 側へ月額料金を払っているのに「それを便利にマウントする道具にまで
                毎月サブスク代を重ねて払うか？」と考えると、さすがに微妙すぎるなと
                思いました。

                「マイクラ（Minecraft）だって買い切りだし、一度買ったらそのまま使える
                買い切りでいいじゃん」と決めたのが一番の理由です（※なぜ例えにマイクラが
                出てきたのかは、私自身でも謎ですが笑）。

                ----------------------------------------------------------------------
                ■ 理由 2：買い切りでも破綻しないコスト構造と API 設計
                ----------------------------------------------------------------------

                「とはいえ買い切りだと、サーバー代や維持費が赤字になってすぐ終了する
                んじゃないの？」というツッコミは、めちゃくちゃごもっともです！
                実際、開発者が巨大な中継サーバーを抱えていたり、毎年高額な外部審査
                費用を払い続けたりする構造では、個人開発の買い切りモデルを維持するのは
                現実的ではありません。

                とくに Google ドライブの読み書き権限（`drive` スコープ）は Google の
                「制限付きスコープ」にあたり、開発者側で公式認証を維持しようとすると
                毎年高額な外部セキュリティ審査（CASA 監査など）を受け続ける必要が
                あります。さらに全ユーザーで開発者の 1 つの API プロジェクト枠を共有する
                構造だと、大容量ファイル転送が重なった瞬間にアプリ全体の通信・API
                上限に引っかかり、他のユーザーまで巻き添えで制限がかかってしまいます。

                そこで PlainDrive は、中継サーバーを持たず、ユーザー各自で無料の
                Google OAuth 接続キー（JSON）を登録して直接通信する設計にしました。

                  ・データの保存先：あなたご自身の Google ドライブ
                  ・ファイル処理の実行：100% あなたの Windows PC の中だけ
                  ・Google との通信：あなたご自身の無料 Google OAuth 接続キー（JSON）で直接通信
                  ・開発者の中継サーバー・毎年の審査維持費：どちらもゼロ（0 円！）

                この構造には大きなメリットがあります。

                  1. 開発者の中継サーバーがないため、開発者側のサーバー障害で止まりません。
                  2. あなたのファイルも通信内容も、ひなたMAX@hinatamaxxx の手元を
                     1 ミリも通過しないため、原理的に覗き見が不可能です。
                  3. API の割り当て枠が「自分ひとり専用」になるため、他人の利用に
                     巻き込まれるアプリ全体の転送・API 上限を回避できます
                     （※ただし Google ドライブ自体のアカウント制限――1 日あたり 750 GB
                     までのアップロード上限や契約ストレージ容量など――は通常利用時と同じ
                     枠がそのまま適用されます）。
                  4. 開発者側に「ユーザーが増えるほど赤字になる継続コスト」が発生しない
                     ため、買い切りモデルを健全かつ長期的に続けられます。

                セットアップ時にご自身の Google OAuth 接続キー（JSON）を作るひと手間をお願いしている
                のは、こうしたコスト面・上限面の現実的な壁を乗り越え、買い切りモデルを
                無理なく維持するためなんです。ご理解いただけたら嬉しいです！

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(15), Prefetched: false),

            new DemoNode("demo-trivia-05", "PlainDriveよもやま話/05_古のインターネット文化と「自分の道具は自分で選ぶ」話.txt", false,
                Utf8CrLf("""
                ======================================================================
                【PlainDriveよもやま話 05】
                 古のインターネット文化と「自分の道具は自分で選ぶ」話
                ======================================================================

                このデモドライブのルートに『README.txt』を置いたとき、ひとりで
                ちょっとニヤッとしてしまいました。

                1990 年代後半〜2000 年代前半の日本のパソコン・インターネット文化を
                知っている方なら、きっと懐かしくなる光景がありますよね。
                （※と、あたかも当事者みたいに語っていますが、私自身はまったくその
                世代ではありません。ネットの語り草を読んで「うわ、当時の空気楽しそう〜！」
                と勝手に憧れているだけです笑）

                  ・夜 23 時の「テレホタイム」を待ってダイヤルアップ接続したあの高揚感
                  ・窓の杜や Vector を巡回して、個人作者の珠玉のフリーソフトを探す週末
                  ・解凍したらまずメモ帳で Readme.txt を隅々まで読む律儀な儀式
                  ・個人ホームページのアクセスカウンター、BBS（掲示板）、テキストサイト
                  ・余計な広告もアカウント強制もなく、職人気質に 1 つの仕事をする道具たち

                あの頃のパソコンソフトって、今の巨大なクラウドアプリに比べると機能は
                シンプルだったかもしれませんが、「自分の手元で軽快に動いて、余計なことを
                しない」「やりたい仕事だけをきっちりこなす」という心地よい道具感があった
                んじゃないかなと思うんです。

                ----------------------------------------------------------------------
                ■ 現代の Windows 11 で、気持ちよく使える「素直な道具」を
                ----------------------------------------------------------------------

                いまの時代は、ブラウザのタブだらけになったり、常駐アプリが裏で勝手に
                巨大なキャッシュを膨らませたり、いつの間にか広告バナーやアップセル通知が
                飛んできたりと、自分のパソコンなのにちょっと落ち着かない瞬間が増えました。

                PlainDrive で私が目指したのは、その逆です。

                  ・余計な常駐広告も、開発者サーバーへのテレメトリ送信も、サブスクの
                    更新催促もゼロ。
                  ・見た目は Windows 11 に自然に溶け込むネイティブデザイン。
                  ・普段はエクスプローラーの Z: ドライブや左ペインに静かに居座って、
                    欲しいときだけサクッと Google ドライブへ直結してくれる。
                  ・コードも GitHub で公開して、何をしているのかブラックボックスにしない。

                「自分のパソコンの道具くらい、余計なノイズがなく気持ちよく動くものを
                自分で選びたい」――そんな感覚に共感していただけるあなたにとって、
                PlainDrive が長く頼れる相棒になれたら本望です！

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(16), Prefetched: false),

            new DemoNode("demo-trivia-06", "PlainDriveよもやま話/06_このソフトの制作環境とAIマルチエージェント開発戦記.txt", false,
                Utf8CrLf("""
                ======================================================================
                【PlainDriveよもやま話 06】
                 このソフトの制作環境と AI マルチエージェント開発戦記
                ======================================================================

                ここまで仕組みや設計の話を続けてきたので、ラストの 06 はガラッと
                趣向を変えて「この PlainDrive というソフト、実際にどうやって作ったのか？」
                という制作環境と開発プロセスの裏話を全部しゃべっちゃいます！
                どうも、開発者のひなたMAX@hinatamaxxxです。

                実はこのアプリ、兄貴分の姉妹アプリから数えて、複数の最新 AI モデルを
                チーム編成して開発を回す「AI マルチエージェント開発」で作り上げました。
                リアルなツール編成と、開発現場で起きたドタバタ事件簿をありのまま
                振り返ってみます！

                ----------------------------------------------------------------------
                ■ 1. マルチエージェント開発拠点「T3 Code」と AI 布陣
                ----------------------------------------------------------------------

                メインの開発拠点として使ったのは「T3 Code」というアプリです。
                1 つの画面から複数社の AI モデルを自在に呼び出し、「設計はこの AI、
                実装は別の AI、検品はさらに別の AI」と役割を分けて並列稼働させる
                マルチエージェント作業がサクッと回せます。

                （※ ただし魔法の無料ツールというわけではなく、各社 AI サービスの有料
                サブスク契約がそれぞれ必須です！ 毎月のサブスク請求額の合計は、精神衛生上
                なるべく直視しないようにしています笑）

                現在のスターティングメンバー（AI 布陣）はこんな感じです：

                  ・メイン司令塔：Gemini 4 Carbon
                    → 全体設計・方針決定・タスク分割・損切り判断を担当。
                       私が変な方向に脱線しかけると冷静に軌道修正してくれる頼れる参謀！

                  ・実装エース：Gemini 4 Neon
                    → 最小構成で綺麗な C# コードを書くコーディング担当。余計な独自実装を
                       増やさず、Windows 標準 API ベースでスパッと「削って直す」仕事人！

                  ・鬼の読み取り専用検品官たち：
                    Claude Opus 5.5 / Claude Fable 5.2 / Grok / Codex
                    → あえて本番コードを直接書かせず、「読み取り専用」でバグや仕様との
                       食い違い・エッジケースを意地悪く突きまくる異種 3 社クロス監査隊！
                       自分で書いたコードは甘く採点しがちなので、実装役と検品役を完全に
                       分けるのがめちゃくちゃ効きました。

                ----------------------------------------------------------------------
                ■ 2. Win7 風 UI 事件からの復活 ＆ 伝説の「独自コンボボックス 900 行」大掃除
                ----------------------------------------------------------------------

                最初から順風満帆だったわけじゃありません。むしろ土台となった兄貴分の
                開発初期には、1 回完全に挫折して数か月まるごと放置しています（笑）。

                最初のプロトタイプは裏側の Cloud Files API をちゃんと動かしてくれたの
                ですが、そのまま GUI まで作らせた瞬間――

                  「……いや、これ令和の Windows 11 アプリだよね！？
                   なんで見事なまでに『Windows 7 時代の古臭い画面』になってるの！？」

                と膝から崩れ落ちる事件が発生（笑）。その後、機能を増やしすぎて管理が
                面倒になりお蔵入り寸前だったプロジェクトを叩き起こしてくれたのが
                「Gemini 4（Neon と Carbon）」の登場でした。

                さらにリリース直前の実機テスト中、外付け SSD からファイルを落としたら
                謎エラーで弾かれる不具合を追っていたところ、コードベースの中からプルダウン
                1 個を表示するためだけに過去の AI が勝手に書いていた――

                  ★ 約 900 行の独自コンボボックス（`Win11ComboBox.cs`） ★

                が発掘されまして、「プルダウン 1 個に 900 行もいるんか！？」と画面の前で
                大爆笑＆総ツッコミですよ（笑）。

                そこから「パッチの上塗り禁止・削って直す」の鉄則を掲げ、不要な独自 UI や
                過剰コードを【2,700 行以上バッサリ削ぎ落とす】大手術を敢行！
                Windows 標準 API ベースの最小構成へ見事に生まれ変わりました。

                ----------------------------------------------------------------------
                ■ 3. そして v1.1.5 デュアルマウント基盤から姉妹アプリ「PlainDrive」誕生！
                ----------------------------------------------------------------------

                そうして兄貴分アプリを Microsoft Store へ公開し、さらにローカル SSD 消費
                0 バイトの仮想 USB ドライブ モード（Dokan 連携）まで搭載して鍛え上げた
                v1.1.5 基盤が完成したとき、こう思ったんです。

                  「この頑丈なデュアルマウント基盤から暗号層だけを綺麗に剥がせば、
                   最高の『非暗号化・生 Google ドライブ直結アプリ』ができるじゃん！！」

                こうして誕生したのが、いまあなたが触っている『PlainDrive』です！
                暗号層を削ぎ落とした代わりに、Google ドライブ特有の禁止文字の全角可逆変換、
                同名重複ファイルの `fileId` 分離、Google ドキュメント等の `.url` ショート
                カット表示、複数アカウント同時マウントを徹底的に磨き込み、決定論ステート
                マシン総当たりテストと異種 3 社クロス監査を通して仕上げました。

                ----------------------------------------------------------------------
                ■ おわりに：道具が進化しても、最後に試すのは人間の手
                ----------------------------------------------------------------------

                AI マルチエージェントがどれだけ賢くなっても、「この手順は面倒すぎて自分が
                耐えられない！」とボツにしたり、「普段使い用の生マウントも欲しい！」と
                姉妹アプリを立ち上げたり、「お試しドライブに読み物を詰め込んだら絶対楽しい
                だろ！」と脱線して遊び始めたりするのは、やっぱり人間の仕事だなと実感した
                開発でした。

                ドタバタの末に生まれた PlainDrive、もし気に入っていただけたら、ぜひ
                あなたの Windows 11 の頼れる相棒にしてやってくださいね！

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(17), Prefetched: true),

            // 4. .いにしえの隠し部屋 フォルダー（隠しディレクトリ）
            new DemoNode("demo-dir-secret", ".いにしえの隠し部屋", true, [], baseTime.AddMinutes(18)),

            new DemoNode("demo-secret-01", ".いにしえの隠し部屋/01_キリ番10000人目記念カキコ（踏み逃げ禁止）.txt", false,
                Utf8CrLf("""
                ======================================================================
                  *+..｡o○☆ﾟ･:,｡*:..｡o○☆  ようこそ裏部屋へ！！  ☆○o｡..:*･ﾟ☆○o｡..+*
                ======================================================================

                          +------------------------------------------------+
                          |   ★ あなたは [ 0 1 0 0 0 0 ] 人目の訪問者です ★  |
                          +------------------------------------------------+

                        ★☆★  祝・キリ番 10000 HIT おめでとうございます！！  ★☆★

                                　　　　　　　 ∧＿∧
                                　　　　　　　（　´∀｀） ＜ よく見つけたな！
                                　　　　　　　（　　　　）    ゆっくりしていってね！
                                　　　　　　　｜ ｜　|
                                　　　　　　　（_＿）＿）

                ----------------------------------------------------------------------
                ■ 伝説の「Ctrl+A」で隠しリンクを探したあの文化！
                ----------------------------------------------------------------------

                1990 年代後半〜2000 年代前半の日本のパソコン・インターネット文化を
                知っている方なら、きっと「うわ、懐かしい！！」って笑っちゃう光景
                ですよね。（※私自身はまったくその世代ではないので、ネットで見聞き
                した話や知識だけで当時の空気感を勝手に楽しんでいるだけですが笑）

                当時の個人ホームページって、トップページの隅っこに背景色と同じ白い
                文字で書かれた「裏ページへの入り口」がよく隠されていたって本当ですか！？
                初めてその文化を知ったとき、「なにそのダンジョンの隠し扉みたいな
                お洒落ギミック！！」って感動しまして。

                マウスで画面をズルズルッとドラッグ反転したり、`Ctrl+A` を押したりして
                「うわっ、ここに隠しリンクあった！！」と見つけたときの、あの小さな
                冒険心とワクワク感。

                現代のツルツルに洗練された巨大 SNS には、もうああいう遊び心がほとんど
                なくなってしまった気がします。だからこそ、PlainDrive のデモドライブの
                一番奥にも、ひっそりと「.いにしえの隠し部屋」を仕込んでみました。

                わざわざ「表示 → 表示項目 → 隠しファイル」を ON にしてここまで来てくださった
                あなたと、ほんの数秒でも同じノスタルジーを共有できたなら、私はもう
                それだけで大満足です！

                ----------------------------------------------------------------------
                ■ 当サイト（？）のお約束（古のネットマナー準拠）
                ----------------------------------------------------------------------

                  ★ キリ番 10000 を踏んだ方は【踏み逃げ厳禁】です！
                     （※ 本当は BBS もないので、心の掲示板に「10000ゲット！」と
                        記念カキコして、ついでに X などで感想を呟いてくれたら泣いて
                        喜びます）

                  ★ 当ドライブはリンクフリーです（報告不要・相互リンク歓迎！）
                     ※ ただしバナー（200×40px / GIFアニメ）の直リンはサーバーに
                        負荷がかかるので禁止です。お持ち帰りでお願いします（笑）

                  ★ 推奨環境：
                     Internet Explorer 5.0 以上 / 解像度 800×600 / 文字サイズ「中」
                     （……なんて嘘です。本当は Windows 11 + PlainDrive 最新版推奨！）

                  ★ Web 拍手パチパチ、お絵かき掲示板、同盟バナー、100 の質問……
                     どれか 1 つでも「懐かしい！」と思ったあなたとは、きっと何時間でも
                     お茶を飲みながら昔のネットの話で盛り上がれそうです。

                ----------------------------------------------------------------------
                ■ 記念のひとこと
                ----------------------------------------------------------------------

                  [お名前] ひなたMAX@hinatamaxxx
                  [題　名] キリ番 10000 番目の方へ！
                  [本　文] テスト用のデモドライブの奥の奥まで探検してくれて本当に
                           ありがとうございます！ こんな細かい遊び心まで見つけてくれる
                           方なら、PlainDrive 本体の細部へのこだわりもきっと楽しんで
                           いただけるはずです。ぜひ残りの隠しファイルもどうぞ！

                ======================================================================
                   Copyright (C) 1999-2026 PlainDrive / ひなたMAX@hinatamaxxx All Rights Reserved.
                   [ 管理人室へ戻る（嘘） ]  [ BBSへ（嘘） ]  [ メール（テレパシー） ]
                ======================================================================
                """),
                baseTime.AddMinutes(19), Prefetched: false),

            new DemoNode("demo-secret-02", ".いにしえの隠し部屋/02_「.」から始まる隠しファイルとクラウド整理の小話.txt", false,
                Utf8CrLf("""
                ======================================================================
                【隠し部屋 02】
                 「.」から始まる隠しファイルとクラウド整理の小話
                ======================================================================

                さて、一番奥の開発後記へ行く前に、この隠しファイルにまつわる
                「ちょっとした小話」を 1 つだけ紹介します。

                ----------------------------------------------------------------------
                ■ そもそも、なぜ最初に「.」が付くと隠しファイルになるの？
                ----------------------------------------------------------------------

                「そもそも、なんで `.いにしえの隠し部屋` や `.ここを見つけたあなたへ
                （隠しメモ）.txt` みたいに、名前の最初に「.」（ドット）が付いている
                だけで隠しファイルや隠しフォルダーになるの？」と疑問に思った方も
                いるかもしれません。

                実はこれ、パソコンの世界で古くから使われている定番のお約束なんです。
                もともとは Linux や macOS などの仕様で、Windows でも開発ツールや
                設定ファイル（`.gitignore` や `.env` 等）でお馴染みのルールとして、
                ファイル名やフォルダー名の先頭に「.」を付けると「隠し項目」として
                扱う文化が広く定着しています。

                PlainDrive エクスプローラーでも、クラウド上の整理がしやすいように、
                先頭が「.」のファイル・フォルダーは「表示 → 表示項目 → 隠しファイル」を ON に
                したときだけ表示される仕様にしています！

                ----------------------------------------------------------------------
                ■ ここで大事な正直ポイント：PlainDrive は「非暗号化」です！
                ----------------------------------------------------------------------

                ただし 1 つだけ、誤解のないように正直に書いておきますね！
                PlainDrive は Google ドライブのファイルを暗号化せず、そのままの名前と
                中身のまま直結するアプリです。

                そのため、Google ドライブの Web 版やスマホアプリから見れば、先頭に
                「.」が付いたファイル名もそのまま見えます。

                実はこれ、普段の作業や開発ファイルの管理ではめちゃくちゃ便利なんです！
                  ・プロジェクトフォルダー内の `.git` や `.vscode`、`.env` を普段の
                    閲覧画面からスッキリ隠しつつ、そのまま Google ドライブとやり取りできる。
                  ・Web 版やスマホ・Mac から開いたときも名前が変わらずそのまま読める。

                逆に、「人に見られたくない秘密の日記や秘蔵コレクションを、ファイル名ごと
                誰にも見られないように隠したい！」という場合は、ファイル名も中身も
                AES-256（Cryptomator 互換）で丸ごと暗号化する兄貴分の姉妹アプリを
                使ってくださいね！

                「普段の整理と共有の快適さ」は PlainDrive、「本当の秘匿」は暗号化姉妹アプリ。
                目的と仕組みがはっきり分かれているからこそ、どちらも安心して使えます。

                それでは最後に、すぐ隣の『03_ひなたMAX@hinatamaxxxの開発後記.txt』も
                覗いていってくださいね！

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(20), Prefetched: false),

            new DemoNode("demo-secret-03", ".いにしえの隠し部屋/03_ひなたMAX@hinatamaxxxの開発後記.txt", false,
                Utf8CrLf("""
                ======================================================================
                【隠し部屋 03】
                 ひなたMAX@hinatamaxxxの開発後記
                ======================================================================

                ……ふぅ。ここまであちこちで全力でふざけ倒してきたので、一番奥の
                このファイルくらいは肩の力を抜いて、「開発後記」を置いておきますね。

                ----------------------------------------------------------------------
                ■ 原体験：「Cドライブの空き容量と戦わずに大容量データを放り込みたい！」
                ----------------------------------------------------------------------

                そもそもの出発点はすごく単純でした。
                外付け SSD に入っている大きな動画ファイルやアーカイブを Google ドライブへ
                直接放り込みたいだけなのに、一般的な同期アプリだと一度 C ドライブ上の
                同期フォルダーを経由させたり、ローカルキャッシュがモリモリ膨らんだりして、
                毎回 C ドライブの空き容量と戦わなきゃいけないのが本当に嫌だったんです。

                「なんでクラウドに置きたいだけなのに、手元の SSD を食いつぶして詰まなきゃ
                いけないんだ！！」――大容量ファイルを扱う人なら、一度は同じ気持ちになった
                ことがあるんじゃないでしょうか。

                ----------------------------------------------------------------------
                ■ 「Windows 11 そっくりの GUI」×「壊れない標準 API 最小構成」へのこだわり
                ----------------------------------------------------------------------

                パソコンは普段からガッツリ使うけれど、毎回黒い画面（CLI）でオプションを
                組み立てるのは正直しんどい！！ しかも、見た目が浮いた独自 UI じゃなくて、
                Windows 11 標準のエクスプローラーとそっくりな見た目・操作感じゃないと
                毎日使う気にならない！！

                そんな個人的なこだわりを全部詰め込んで、OS やフレームワークの標準 API を
                優先した「壊れない最小構成」で作ったのが、この PlainDrive です。
                仮想 USB ドライブ（D:〜Z:）でローカル SSD 消費 0 バイトの軽快さを実現しつつ、
                ドライバーを入れられない環境でも Windows 11 標準 Cloud Files API でそのまま
                動く――どちらの環境でも気持ちよく使える道具を目指しました。

                ……とはいえ、こうして形になってリリースまで漕ぎ着けた今でも、
                「あそこをもうちょっとこうしたい」「この挙動、もっと気持ちよくできるはず」
                と、まだまだ自分で磨きたい細部がたくさんあります。そういう部分は、今後の
                アップデートでコツコツ育てていきたいですね。

                ----------------------------------------------------------------------
                ■ 体験版の隠し部屋まで来てくれたあなたへ
                ----------------------------------------------------------------------

                ソフトを触る人のうち、説明書（README.txt）を開いてくれる人は少数派で、
                さらにその追伸を読んで「表示 → 表示項目 → 隠しファイル」を ON にして、この奥の
                部屋まで辿り着いてくれる人は、ほんの一握りの特別な方です。

                そんな好奇心と丁寧さを持ったあなたに、この開発後記を読んでもらえて
                本当に嬉しいです。

                もし PlainDrive を気に入っていただけたら、ぜひ製品版であなたの
                Google ドライブを軽快な Z: ドライブやエクスプローラーへ直結させて
                みてください。もし今はまだ購入を見送るとしても、「こんな個人開発の
                Windows アプリもあるんだな」と少しでも楽しんでいただけたなら、それだけで
                このデモドライブを作った甲斐がありました。

                これにて「.いにしえの隠し部屋」も最後までコンプリートです！
                隅々まで遊び尽くしていただき、本当にありがとうございました。

                今日も、あなたのデジタルな日常が軽快で快適でありますように。

                ======================================================================
                                                              ひなたMAX@hinatamaxxx より
                ======================================================================
                """),
                baseTime.AddMinutes(21), Prefetched: false)
        ];
    }
}
