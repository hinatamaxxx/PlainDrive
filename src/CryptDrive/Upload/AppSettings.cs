using System.Text.Json;

namespace CryptDrive.Upload;

/// <summary>
/// CryptDrive's settings on this PC (%APPDATA%\CryptDrive\settings.json): the vaults, the language, the look, updates. The file
/// keeps the name and shape of earlier versions; values they wrote that are gone now (such as the right-click menu's
/// switch) are ignored when it is read.
/// </summary>
public sealed record AppSettings
{
    /// <summary>The shape of settings.json this version writes (a later version that changes it raises the number).</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// The shape of the file as read (final audit T1-13). A file of a later version (a larger number) is read as far as
    /// this version understands it and never written back on its own (<see cref="LoadStrict"/>'s tidying-up is left out);
    /// a change the user makes keeps the number, and the later version's own settings (<see cref="Extra"/>).
    /// </summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>
    /// Settings a later version wrote that this one does not know: kept as they were read, and written back with the file
    /// (a change made here never drops them). Never compared: nothing compares settings by value.
    /// </summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    /// <summary>
    /// The language CryptDrive is shown in (<see cref="Loc.Languages"/>: "ja", "en", "zh-Hans", "zh-Hant", "ko", "es",
    /// "pt-BR", "fr", "de", "id", "th", "vi"); "" follows Windows' display language.
    /// </summary>
    public string Language { get; init; } = "";
    /// <summary>
    /// CryptDrive's look (<see cref="AppTheme"/>): "" follows Windows' light or dark for apps, "Light" or "Dark" keeps
    /// that one. Anything else read from the file (such as "System") is taken as "".
    /// </summary>
    public string Theme { get; init; } = "";
    /// <summary>What a left click on the notification-area icon does ("Flyout", "Explorer" or "Settings"; <see cref="Windows.TrayClickAction"/>).</summary>
    public string TrayLeftClick { get; init; } = nameof(Windows.TrayClickAction.Flyout);
    /// <summary>What a right click on the notification-area icon does ("Flyout" or "Menu").</summary>
    public string TrayRightClick { get; init; } = nameof(Windows.TrayClickAction.Flyout);
    /// <summary>What a left double-click on the notification-area icon does ("None": a single click acts at once; "Explorer" or "Settings").</summary>
    public string TrayDoubleClick { get; init; } = nameof(Windows.TrayClickAction.Explorer);
    /// <summary>The vaults CryptDrive shows; the first one opens by default.</summary>
    public List<VaultProfile> Vaults { get; init; } = [];
    /// <summary>
    /// The cloud accounts whose group on "保管庫" is folded away (their keys: "gdrive" for Google Drive, see
    /// <see cref="CryptDriveWindow.AccountKey"/>); empty at first, so every group is unfolded.
    /// </summary>
    public List<string> CollapsedAccounts { get; init; } = [];
    /// <summary>
    /// How CryptDrive's explorer shows a folder ("表示" of its command bar, as Windows 11's File Explorer): "ExtraLargeIcons",
    /// "LargeIcons", "MediumIcons", "SmallIcons", "List", "Details" or "Tiles". Anything else is taken as "Details".
    /// </summary>
    public string ExplorerViewMode { get; init; } = "Details";
    /// <summary>"表示 &gt; 表示 &gt; 項目チェック ボックス" of CryptDrive's explorer: a check box on each item to select several with the mouse alone.</summary>
    public bool ExplorerItemCheckBoxes { get; init; }
    /// <summary>"表示 &gt; 表示 &gt; ファイル名拡張子" of CryptDrive's explorer: files' names shown with their extensions.</summary>
    public bool ExplorerFileExtensions { get; init; } = true;
    /// <summary>"表示 &gt; 表示 &gt; 隠しファイル" of CryptDrive's explorer: items whose name begins with "." are listed.</summary>
    public bool ExplorerHiddenItems { get; init; }
    /// <summary>"表示 &gt; 表示 &gt; ナビゲーション ウィンドウ" of CryptDrive's explorer: the folders on the left are shown (Windows' default: on).</summary>
    public bool ExplorerNavigationPane { get; init; } = true;
    /// <summary>"表示 &gt; 表示 &gt; コンパクト ビュー" of CryptDrive's explorer: the rows of the details and of the folders are packed closer.</summary>
    public bool ExplorerCompactView { get; init; }
    /// <summary>Whether PlainDrive's explorer asks for confirmation before deleting items (default on; can be skipped from the dialog or toggled in General settings).</summary>
    public bool ConfirmExplorerDelete { get; init; } = true;
    /// <summary>Show Google Docs / Sheets / Slides web-only items as read-only <c>.url</c> shortcuts (default off).</summary>
    public bool ShowGoogleDocsShortcuts { get; init; } = false;
    /// <summary>The OAuth client ID of the sister app whose startup sharing prompt was deferred ("あとで" / "別のキーを設定…").</summary>
    public string DismissedSisterClientId { get; init; } = "";
    /// <summary>UTC ISO-8601 timestamp of the last explicit Microsoft Store update check (empty if never checked).</summary>
    public string LastUpdateCheckedUtc { get; init; } = "";
    /// <summary>Version from which an in-app "更新して再起動" was initiated; consumed once on restart to show the completion banner.</summary>
    public string InAppUpdateFromVersion { get; init; } = "";
    /// <summary>The settings file, with the user's other app settings (%APPDATA%\PlainDrive\settings.json); logs stay in %LOCALAPPDATA%.</summary>
    public static string SettingsPath => PathForTesting.Value
        ?? Path.Combine(SandboxFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppBrand.AppDataFolderName), "settings.json");

    /// <summary>Optional isolated profile folder for non-Store local clean-state testing (<c>CRYPTDRIVE_SANDBOX_DIR</c>).</summary>
    internal static string? SandboxFolder { get; set; }

    /// <summary>For the tests: another settings file, for the test that sets it only (it never touches this PC's settings).</summary>
    internal static readonly AsyncLocal<string?> PathForTesting = new();

    /// <summary>
    /// These settings are not what the file holds: the file is there but could not be read (another process held it
    /// longer than the retries, or reading it was refused), and this is a stand-in made from the last settings read
    /// (or empty ones). Shown, never saved: <see cref="Save"/> refuses it, so a moment's lock on settings.json can no
    /// longer write an empty list of vaults over the real one (neon C-06). Carried over by <c>with</c>, so
    /// <c>(Load() with { … }).Save()</c> is refused too. Not written to the file.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Unread { get; init; }

    /// <summary>
    /// One writer at a time in this process (the window, the tray): every change is read,
    /// made and written under it (<see cref="Update"/>), so no change is lost to another made at the same moment.
    /// </summary>
    private static readonly object FileGate = new();

    /// <summary>The last settings read whole from each settings file (by path): what <see cref="Load"/> shows while the file cannot be read.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AppSettings> LastRead = new(StringComparer.OrdinalIgnoreCase);

    private static volatile int _cachedShowGoogleDocsShortcuts = -1;

    /// <summary>
    /// Thread-safe cached value of <see cref="ShowGoogleDocsShortcuts"/> to avoid reading settings.json from disk on every directory listing.
    /// </summary>
    public static bool CachedShowGoogleDocsShortcuts
    {
        get
        {
            if (PathForTesting.Value is { } testPath)
                return LastRead.TryGetValue(testPath, out var testSettings)
                    ? testSettings.ShowGoogleDocsShortcuts
                    : Load().ShowGoogleDocsShortcuts;
            var cached = _cachedShowGoogleDocsShortcuts;
            if (cached >= 0) return cached != 0;
            var loaded = Load().ShowGoogleDocsShortcuts;
            _cachedShowGoogleDocsShortcuts = loaded ? 1 : 0;
            return loaded;
        }
    }

    private static void UpdateCachedShowGoogleDocsShortcuts(bool value)
    {
        if (PathForTesting.Value is null)
            _cachedShowGoogleDocsShortcuts = value ? 1 : 0;
    }

    /// <summary>
    /// Changes the settings in one step: read from the file as it is now (refused, with an <see cref="IOException"/>,
    /// when it cannot be read: nothing is written then), changed, written. One change at a time, in this process and
    /// across CryptDrive's processes (a command such as add-drive-vault while the tray runs). The settings written.
    /// <paramref name="required"/> (a vault's registration, post-audit P0-1b): the cross-process mutex must be had, or
    /// nothing is written (<see cref="IOException"/>), so two processes never both append the same physical root.
    /// </summary>
    public static AppSettings Update(Func<AppSettings, AppSettings> change, bool required = false)
    {
        lock (FileGate)
        {
            using var across = SettingsMutex.Take(SettingsPath, required);
            var changed = change(LoadStrictCore(holdsCrossProcessMutex: true));
            changed.SaveCore();
            VaultAccounts.Remember(changed.Vaults);
            return changed;
        }
    }

    /// <summary>
    /// Reads the settings. A file another process is writing at that moment is read again after a short wait; one that
    /// still cannot be read gives the last settings read (or empty ones) marked <see cref="Unread"/>, which are never
    /// saved. A file that cannot be understood (damaged on disk, or a list that is null) is kept beside it as
    /// "settings.broken-&lt;time&gt;.json" before CryptDrive goes on with what could be read of it (or empty settings),
    /// so the list of vaults in it can still be recovered by hand.
    /// </summary>
    public static AppSettings Load()
    {
        try { return LoadStrict(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not read settings.json: {Windows.AppLog.Describe(error)}");
            return (LastRead.TryGetValue(SettingsPath, out var last) ? last : new AppSettings()) with { Unread = true };
        }
    }

    /// <summary>
    /// As <see cref="Load"/>, but a file that is there and cannot be read throws (an <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/>) instead of giving a stand-in: for a change, which must start from what
    /// the file holds. Only a file that is not there gives empty settings (the first start).
    /// </summary>
    internal static AppSettings LoadStrict()
    {
        // P1-6b: synchronize LoadStrict under FileGate so a normalizing read never races and rolls back a concurrent Update().
        lock (FileGate) return LoadStrictCore(holdsCrossProcessMutex: false);
    }

    private static AppSettings LoadStrictCore(bool holdsCrossProcessMutex)
    {
        var path = SettingsPath;
        // Direct open without File.Exists (P-02): only FileNotFound/DirectoryNotFound means first start;
        // transient ACL/IO errors throw so Load() returns Unread = true instead of blank settings.
        if (ReadText(path) is not { } text)
        {
            UpdateCachedShowGoogleDocsShortcuts(false);
            return new();
        }
        AppSettings read;
        try { read = JsonSerializer.Deserialize<AppSettings>(text) ?? new(); }
        catch (JsonException error)
        {
            Console.Error.WriteLine($"Could not read settings.json: {Windows.AppLog.Describe(error)}");
            if (text.Trim().Length > 0) KeepBroken(path);
            UpdateCachedShowGoogleDocsShortcuts(false);
            return new();
        }
        var whole = read.Repaired();
        // (a list that is null, or a vault that is null: kept as it was, then read without them)
        if (!ReferenceEquals(whole, read)) KeepBroken(path);
        var normalized = whole.Normalized();
        // (saved at once: a folder chosen now stays the vault's, rather than another being chosen at the next read. Not a
        // later version's file: this version's tidying-up is not written over it, final audit T1-13)
        if (!ReferenceEquals(normalized, read) && read.SchemaVersion <= CurrentSchemaVersion)
        {
            try
            {
                if (holdsCrossProcessMutex)
                {
                    normalized.SaveCore();
                }
                else
                {
                    using var across = SettingsMutex.Take(path);
                    // Re-read under SettingsMutex so another process's concurrent write is never rolled back.
                    if (ReadText(path) is { } latestText)
                    {
                        var latestRead = JsonSerializer.Deserialize<AppSettings>(latestText) ?? new();
                        var latestWhole = latestRead.Repaired();
                        var latestNormalized = latestWhole.Normalized();
                        normalized = latestNormalized;
                        if (!ReferenceEquals(latestNormalized, latestRead) && latestRead.SchemaVersion <= CurrentSchemaVersion)
                            latestNormalized.SaveCore();
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                Console.Error.WriteLine($"Could not save settings.json: {Windows.AppLog.Describe(error)}");
            }
        }
        LastRead[path] = normalized;
        UpdateCachedShowGoogleDocsShortcuts(normalized.ShowGoogleDocsShortcuts);
        // (the vaults' accounts, as storages are opened: VaultAccounts.ForLocation)
        VaultAccounts.Remember(normalized.Vaults);
        return normalized;
    }

    /// <summary>
    /// The settings with every list there (a file saying <c>"Vaults": null</c> made CryptDrive fail at start, astra 19):
    /// a list that is null is empty, an item that is null is left out, a text that is null is "". Itself when all is there.
    /// </summary>
    internal AppSettings Repaired()
    {
        static bool Whole(VaultProfile vault) =>
            vault.Id is not null && vault.Name is not null && vault.EncryptedFolder is not null && vault.DrivePath is not null && vault.AccountEmail is not null
            && vault.AccountSub is not null && vault.SyncFolder is not null;
        if (Vaults is not null && Vaults.All(vault => vault is not null && Whole(vault)) && CollapsedAccounts is not null && CollapsedAccounts.All(key => key is not null)
            && Language is not null && Theme is not null && TrayLeftClick is not null && TrayRightClick is not null
            && TrayDoubleClick is not null && ExplorerViewMode is not null && DismissedSisterClientId is not null
            && LastUpdateCheckedUtc is not null && InAppUpdateFromVersion is not null)
            return this;
        var defaults = new AppSettings();
        return this with
        {
            Vaults = (Vaults ?? []).Where(vault => vault is not null && vault.Id is not null).Select(vault => vault with
            {
                Name = vault.Name ?? "", EncryptedFolder = vault.EncryptedFolder ?? "", DrivePath = vault.DrivePath ?? "", AccountEmail = vault.AccountEmail ?? "",
                AccountSub = vault.AccountSub ?? "", SyncFolder = vault.SyncFolder ?? ""
            }).ToList(),
            CollapsedAccounts = (CollapsedAccounts ?? []).Where(key => key is not null).ToList(),
            Language = Language ?? defaults.Language, Theme = Theme ?? defaults.Theme,
            TrayLeftClick = TrayLeftClick ?? defaults.TrayLeftClick, TrayRightClick = TrayRightClick ?? defaults.TrayRightClick,
            TrayDoubleClick = TrayDoubleClick ?? defaults.TrayDoubleClick, ExplorerViewMode = ExplorerViewMode ?? defaults.ExplorerViewMode,
            DismissedSisterClientId = DismissedSisterClientId ?? defaults.DismissedSisterClientId,
            LastUpdateCheckedUtc = LastUpdateCheckedUtc ?? defaults.LastUpdateCheckedUtc,
            InAppUpdateFromVersion = InAppUpdateFromVersion ?? defaults.InAppUpdateFromVersion
        };
    }

    /// <summary>
    /// The file's text, read again a few times while another process holds it; null ONLY when the file or its directory
    /// is genuinely absent (FileNotFoundException / DirectoryNotFoundException). Other IO/ACL errors throw.
    /// </summary>
    private static string? ReadText(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 4)
            {
                Console.Error.WriteLine($"settings.json is busy, reading it again: {Windows.AppLog.Describe(error)}");
                Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    /// <summary>
    /// A named mutex per settings file, so CryptDrive's processes (the tray and a command) change it one at a time. When
    /// it cannot be had (another user's elevated CryptDrive made it, or it is not freed in time), the change goes on
    /// under this process's own lock only.
    /// </summary>
    private sealed class SettingsMutex : IDisposable
    {
        private readonly Mutex? _mutex;

        private SettingsMutex(Mutex? mutex) => _mutex = mutex;

        public static SettingsMutex Take(string path, bool required = false)
        {
            Mutex? mutex = null;
            try
            {
                var name = AppBrand.SettingsMutexPrefix + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())))[..16];
                mutex = new Mutex(false, name);
                bool taken;
                try { taken = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
                catch (AbandonedMutexException) { taken = true; }
                if (taken) return new SettingsMutex(mutex);
                mutex.Dispose();
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                mutex?.Dispose();
            }
            // (a change that must not race another process's: refused rather than made under this process's lock only)
            if (required) throw new IOException($"settings.json is being changed by another {AppBrand.Name} process; try again.");
            return new SettingsMutex(null);
        }

        public void Dispose()
        {
            if (_mutex is null) return;
            try { _mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            _mutex.Dispose();
        }
    }

    /// <summary>Copies a settings file that could not be understood to "settings.broken-&lt;time&gt;.json" beside it (once per moment).</summary>
    internal static string? KeepBroken(string path)
    {
        try
        {
            var copy = Path.Combine(Path.GetDirectoryName(path)!, $"settings.broken-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            if (!File.Exists(copy)) File.Copy(path, copy);
            Console.Error.WriteLine($"The settings that could not be read were kept as {Path.GetFileName(copy)}.");
            return copy;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not keep the unreadable settings: {Windows.AppLog.Describe(error)}");
            return null;
        }
    }

    /// <summary>
    /// Every vault in Google Drive is shown in Windows Explorer while it is unlocked (there is no switch for it any more):
    /// a vault saved by an earlier version with it off is turned on, and one without its Explorer folder gets one
    /// (<see cref="VaultCatalog.DefaultSyncFolder"/>). A vault not wanted in Explorer is taken off CryptDrive's list.
    /// </summary>
    internal AppSettings Normalized()
    {
        // (a look this version does not know follows Windows)
        var theme = AppTheme.Normalize(Theme);
        if (!string.Equals(theme, Theme, StringComparison.Ordinal)) return (this with { Theme = theme }).Normalized();
        if (Vaults.All(vault => !Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder) || vault.ExplorerSync && vault.SyncFolder.Length > 0)) return this;
        var vaults = new List<VaultProfile>(Vaults);
        for (var index = 0; index < vaults.Count; index++)
        {
            var vault = vaults[index];
            if (!Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder) || vault.ExplorerSync && vault.SyncFolder.Length > 0) continue;
            vaults[index] = vault with
            {
                ExplorerSync = true,
                SyncFolder = vault.SyncFolder.Length > 0 ? vault.SyncFolder : VaultCatalog.DefaultSyncFolder(vault.Name, vaults.Where(other => other.Id != vault.Id))
            };
        }
        return this with { Vaults = vaults };
    }

    /// <summary>
    /// Writes these settings as they are (a change of what was read is better made with <see cref="Update"/>). Refused,
    /// with an <see cref="IOException"/>, for settings that are <see cref="Unread"/>: they are not the file's.
    /// </summary>
    public void Save()
    {
        if (Unread) throw new IOException("settings.json could not be read; it was not written over.");
        lock (FileGate)
        {
            using var across = SettingsMutex.Take(SettingsPath);
            SaveCore();
        }
    }

    /// <summary>Writes the file through a temporary file beside it, moved over it; the temporary file never stays.</summary>
    private void SaveCore()
    {
        if (Unread) throw new IOException("settings.json could not be read; it was not written over.");
        var path = SettingsPath;
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"settings.{Guid.NewGuid():N}.tmp");
        try
        {
            var normalized = Normalized();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(normalized, new JsonSerializerOptions { WriteIndented = true });
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 4) { Thread.Sleep(50 * (attempt + 1)); }
                catch (UnauthorizedAccessException) when (attempt < 4) { Thread.Sleep(50 * (attempt + 1)); }
            }
            LastRead[path] = normalized;
            UpdateCachedShowGoogleDocsShortcuts(normalized.ShowGoogleDocsShortcuts);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not remove {Path.GetFileName(temp)}: {Windows.AppLog.Describe(error)}"); }
        }
    }
}
