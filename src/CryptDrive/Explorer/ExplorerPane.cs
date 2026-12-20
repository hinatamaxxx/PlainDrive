using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CryptDrive.Explorer;

/// <summary>Where a pane is: a vault (by its id) and a folder in it ('/'-separated, "" for the top).</summary>
public readonly record struct ExplorerLocation(string FsId, string Path);

/// <summary>
/// What the explorer did with items, bound when it began: the vault (by id), the items and where they go. Whatever tab
/// is shown when it ends, it acts on these. <see cref="DestinationKey"/> is the directory the user saw at the
/// destination (contract A): each item goes into that directory or nowhere (another one at the path is refused).
/// </summary>
public sealed record VaultItemsRequest(string FsId, IReadOnlyList<string> Paths, string Destination, DirectoryKey? DestinationKey = null);

/// <summary>Items cut in CryptDrive's explorer (Ctrl+X), with the clipboard's sequence number then (a later copy elsewhere makes them stale).</summary>
public sealed record VaultCut(string FsId, IReadOnlyList<string> Paths, uint ClipboardSequence);

/// <summary>
/// Items copied in CryptDrive's explorer (Ctrl+C), with the clipboard's sequence number once they were put on it: pasted
/// back into a vault they are copied on the cloud's side (nothing downloaded); a later copy elsewhere makes them stale.
/// </summary>
public sealed record VaultCopy(string FsId, IReadOnlyList<string> Paths, uint ClipboardSequence);

/// <summary>Whether an item is on this PC, as Windows 11's File Explorer shows it (its "状態").</summary>
public enum LocalState
{
    /// <summary>Not shown in Windows Explorer (the vault has no folder there): no icon.</summary>
    None,
    /// <summary>Still being uploaded (the sync arrows).</summary>
    Uploading,
    /// <summary>Only in the cloud: its data is fetched when it is opened (the blue cloud).</summary>
    OnlineOnly,
    /// <summary>Its data is on this PC (the green tick in a circle).</summary>
    Available,
    /// <summary>Kept on this PC ("このデバイス上に常に保持": the white tick on a green disc).</summary>
    AlwaysAvailable
}

/// <summary>One row of the explorer's list: an item of the vault, or an item still being uploaded (a "ghost").</summary>
public sealed class ExplorerRow : INotifyPropertyChanged
{
    private string _status = "";
    private bool _isCut;
    private bool _isEditing;
    private bool _isDropTarget;
    private string _editName = "";

    private LocalState _localState;

    public ExplorerRow(VaultFsItem item, bool isGhost = false, bool showExtension = true)
    {
        Item = item;
        IsGhost = isGhost;
        ShowExtension = showExtension;
        _localState = isGhost ? LocalState.Uploading : LocalState.None;
    }

    public VaultFsItem Item { get; }
    public string Path => Item.Path;
    public string Name => Item.Name;
    public bool IsDirectory => Item.IsDirectory;
    /// <summary>Still being uploaded: shown faintly, with its progress, until the upload ends.</summary>
    public bool IsGhost { get; }
    /// <summary>"ファイル名拡張子" of the "表示" menu: when off, a file's name is shown without its extension (its real name is kept for renaming).</summary>
    public bool ShowExtension { get; }
    /// <summary>The name shown: the file's name, without its extension when extensions are hidden (folders and names such as ".env" keep theirs).</summary>
    public string DisplayName => DisplayNameOf(Name, IsDirectory, ShowExtension);
    public ImageSource? Icon => ShellIcons.Icon(Name, IsDirectory);
    /// <summary>Windows' 48 px icon (中アイコン, 並べて表示).</summary>
    public ImageSource? LargeIcon => ShellImageList.Icon(Name, IsDirectory, jumbo: false) ?? Icon;
    /// <summary>Windows' 256 px icon, drawn smaller (特大アイコン, 大アイコン): sharp at every size.</summary>
    public ImageSource? JumboIcon => ShellImageList.Icon(Name, IsDirectory, jumbo: true) ?? LargeIcon;
    public string TypeName => ShellIcons.TypeName(Name, IsDirectory);
    public string SizeText => IsDirectory ? "" : Upload.FileSizes.Format(Item.Size);
    /// <summary>The lines under a tile's name (並べて表示): the type, and the size of a file (the progress of an upload).</summary>
    public string TileDetail => IsGhost ? Status : IsDirectory ? TypeName : $"{TypeName}\n{SizeText}";

    /// <summary>
    /// Whether the item is on this PC, as Windows 11's File Explorer shows it in its "状態" column: read from its place in
    /// the vault's Windows Explorer folder (<see cref="ReadLocalState"/>), in the background.
    /// </summary>
    public LocalState LocalState
    {
        get => _localState;
        set { if (Set(ref _localState, value)) OnChanged(nameof(LocalStateTip)); }
    }

    /// <summary>What the state's icon says when pointed at.</summary>
    public string? LocalStateTip => LocalStateText(LocalState);

    /// <summary>The words of a state, as Windows 11's File Explorer says them (none for an item not shown in Windows Explorer).</summary>
    public static string? LocalStateText(LocalState state) => state switch
    {
        LocalState.Uploading => Loc.T("アップロード中"),
        LocalState.AlwaysAvailable => Loc.T("このデバイス上に常に保持"),
        LocalState.Available => Loc.T("このデバイス上で使用可能"),
        LocalState.OnlineOnly => Loc.T("オンライン時に使用可能"),
        _ => null
    };

    /// <summary>A name as shown: without its extension when <paramref name="showExtension"/> is off (a folder's name, and a name that is all extension, stay whole).</summary>
    public static string DisplayNameOf(string name, bool isDirectory, bool showExtension)
    {
        if (showExtension || isDirectory) return name;
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        return stem.Length == 0 ? name : stem;
    }

    private const FileAttributes Pinned = (FileAttributes)0x00080000, Unpinned = (FileAttributes)0x00100000,
        RecallOnOpen = (FileAttributes)0x00040000, RecallOnDataAccess = (FileAttributes)0x00400000;

    /// <summary>
    /// Whether an item is on this PC, from its place <paramref name="localPath"/> in the vault's Windows Explorer folder
    /// (its attributes only: nothing is read or downloaded): pinned ("常に保持") and there; there (a file with its data on
    /// this PC); or online only (no placeholder yet, a placeholder whose data is fetched when read, or a folder not
    /// pinned). <see cref="LocalState.None"/> when the vault has no Windows Explorer folder.
    /// </summary>
    public static LocalState ReadLocalState(string? localPath, bool isDirectory)
    {
        if (string.IsNullOrEmpty(localPath)) return LocalState.None;
        FileAttributes attributes;
        try
        {
            if (isDirectory ? !Directory.Exists(localPath) : !File.Exists(localPath)) return LocalState.OnlineOnly;
            attributes = File.GetAttributes(localPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return LocalState.OnlineOnly; }
        return StateOf(attributes, isDirectory);
    }

    /// <summary><see cref="ReadLocalState"/> for attributes already read.</summary>
    public static LocalState StateOf(FileAttributes attributes, bool isDirectory)
    {
        var remote = (attributes & (FileAttributes.Offline | RecallOnDataAccess | RecallOnOpen)) != 0;
        if ((attributes & Pinned) != 0 && (attributes & Unpinned) == 0 && !remote) return LocalState.AlwaysAvailable;
        if (isDirectory) return LocalState.OnlineOnly;
        return remote ? LocalState.OnlineOnly : LocalState.Available;
    }
    /// <summary>
    /// When it was changed, in this PC's regional short date and time, as File Explorer shows it ("2026/12/03 9:05" in
    /// Japan, "12/3/2026 9:05 AM" in the US, "03.12.2026 09:05" in Germany; before, "yyyy/MM/dd HH:mm" in every region).
    /// </summary>
    public string ModifiedText => IsGhost ? Status : Item.ModifiedUtc > DateTime.MinValue.AddDays(1) ? Item.ModifiedUtc.ToLocalTime().ToString("g") : "";

    /// <summary>Shown instead of the date while it is uploaded ("アップロード中 45%").</summary>
    public string Status { get => _status; set { if (Set(ref _status, value)) { OnChanged(nameof(ModifiedText)); OnChanged(nameof(TileDetail)); } } }

    /// <summary>Cut (Ctrl+X) and not pasted yet: faint, as Explorer shows it.</summary>
    public bool IsCut { get => _isCut; set { if (Set(ref _isCut, value)) OnChanged(nameof(RowOpacity)); } }

    public double RowOpacity => IsGhost ? 0.55 : IsCut ? 0.5 : 1;

    /// <summary>Its name is being changed in place (F2).</summary>
    public bool IsEditing
    {
        get => _isEditing;
        set { if (Set(ref _isEditing, value)) { OnChanged(nameof(NameVisibility)); OnChanged(nameof(EditorVisibility)); } }
    }

    public string EditName { get => _editName; set => Set(ref _editName, value); }
    public Visibility NameVisibility => IsEditing ? Visibility.Collapsed : Visibility.Visible;
    public Visibility EditorVisibility => IsEditing ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Items are being dragged over this folder.</summary>
    public bool IsDropTarget { get => _isDropTarget; set => Set(ref _isDropTarget, value); }

    /// <summary>A search result's folder, as its place is shown (its tooltip); null for an item of the folder shown.</summary>
    public string? FolderTip { get; init; }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnChanged(name);
        return true;
    }
}

/// <summary>
/// One pane of the explorer (one tab now; two side by side later): where it is, where it was (back and forward), what it
/// lists and how it is sorted. The window draws the pane that is shown; each pane keeps its own state, so switching tabs
/// changes nothing that is under way.
/// </summary>
public sealed class ExplorerPane
{
    public ExplorerPane(ExplorerLocation location) => Location = location;

    public ExplorerLocation Location { get; private set; }
    public string FsId => Location.FsId;
    public string Path => Location.Path;

    public Stack<ExplorerLocation> Back { get; } = new();
    public Stack<ExplorerLocation> Forward { get; } = new();

    /// <summary>The listing of the folder (without the ghosts), as last read.</summary>
    public List<VaultFsItem> Items { get; } = [];

    /// <summary>The folder <see cref="Items"/> are the listing of (null before any): a pane gone elsewhere shows the old folder's items no more.</summary>
    public ExplorerLocation? ListedLocation { get; set; }

    /// <summary>The rows shown, replaced all at once when the folder is drawn (one layout pass, not one per row).</summary>
    public ExplorerRows Rows { get; } = new();

    public string SortColumn { get; set; } = "Name";
    public bool SortDescending { get; set; }

    /// <summary>What is typed in the search box: the folder and everything below it is searched by name (all its words).</summary>
    public string Filter { get; set; } = "";

    /// <summary>The words searched for now ("" when the folder is listed as it is).</summary>
    public string Query => Filter.Trim();

    /// <summary>The items found for <see cref="SearchQuery"/> (in the folder and below it), in the order shown; null while none.</summary>
    public IReadOnlyList<VaultFsItem>? SearchResults { get; set; }

    /// <summary>The words <see cref="SearchResults"/> were found for, in <see cref="SearchLocation"/>.</summary>
    public string SearchQuery { get; set; } = "";
    public ExplorerLocation? SearchLocation { get; set; }

    /// <summary>A search of the vault is under way (what is shown so far are the matches among the folders listed before).</summary>
    public bool Searching { get; set; }

    /// <summary>Whether the pane shows search results (words are typed) rather than the folder's listing.</summary>
    public bool ShowsSearch => Query.Length > 0;

    /// <summary>
    /// An item to select and scroll into sight once the folder is drawn with it (the notification area's 📁 "ファイルの場所を開く"); forgotten once selected, or when the pane goes elsewhere.
    /// </summary>
    public string? PendingSelect { get; set; }

    /// <summary>The search is over and forgotten (the box was emptied, or the pane went elsewhere).</summary>
    public void ClearSearch()
    {
        SearchResults = null;
        SearchQuery = "";
        SearchLocation = null;
        Searching = false;
    }

    /// <summary>"隠しファイル" of the "表示" menu: items whose name begins with "." are listed only when it is on.</summary>
    public bool ShowHidden { get; set; } = true;

    /// <summary>A hidden item: its name begins with "." (as vaults used on Linux or macOS hide them).</summary>
    public static bool IsHidden(string name) => name.StartsWith('.');

    /// <summary>Why the folder could not be shown (locked, not signed in, gone); null when it lists.</summary>
    public string? Problem { get; set; }

    /// <summary>
    /// Which directory the pane's folder was when it was first listed there (contract A), and at which location. A later
    /// listing of the location that finds another directory is not the pane's folder: nothing of it is drawn or used as
    /// the target of a change (see VaultExplorerWindow's ListVerifiedAsync).
    /// </summary>
    public DirectoryKey? ExpectedKey { get; set; }
    public ExplorerLocation? KeyLocation { get; set; }

    /// <summary>The directory key the pane holds for <paramref name="location"/>, if it holds one for it.</summary>
    public DirectoryKey? KeyFor(ExplorerLocation location) => KeyLocation == location ? ExpectedKey : null;

    private void ForgetKey()
    {
        ExpectedKey = null;
        KeyLocation = null;
    }

    public bool Loading { get; set; }

    /// <summary>Calls off the listing under way (another folder was chosen meanwhile).</summary>
    public CancellationTokenSource? LoadCancel { get; set; }

    /// <summary>Goes to <paramref name="location"/>, keeping where it was for "戻る".</summary>
    public void Go(ExplorerLocation location, bool remember = true)
    {
        if (location == Location) return;
        if (remember)
        {
            Back.Push(Location);
            Forward.Clear();
        }
        Location = location;
        Filter = "";
        ClearSearch();
        PendingSelect = null;
        ForgetKey();
    }

    /// <summary>
    /// A folder of the pane's vault was renamed or moved (<paramref name="from"/> is <paramref name="to"/> now): where
    /// the pane is, and where it has been ("戻る", "進む"), follow when they are that folder or inside it. What was
    /// listed there named the old paths: it is listed again. True when the pane itself is elsewhere now.
    /// </summary>
    public bool Rebase(string fsId, string from, string to)
    {
        ExplorerLocation Follow(ExplorerLocation location) =>
            location.FsId == fsId && (location.Path == from || location.Path.StartsWith(from + "/", StringComparison.Ordinal))
                ? new ExplorerLocation(fsId, to + location.Path[from.Length..]) : location;
        void FollowAll(Stack<ExplorerLocation> stack)
        {
            var followed = stack.Reverse().Select(Follow).ToArray();
            stack.Clear();
            foreach (var location in followed) stack.Push(location);
        }
        FollowAll(Back);
        FollowAll(Forward);
        var now = Follow(Location);
        if (now == Location) return false;
        Location = now;
        // (the same directory under its new path: its key goes along)
        if (KeyLocation is { } keyed && Follow(keyed) is var followed && followed != keyed) KeyLocation = followed;
        Items.Clear();
        ListedLocation = null;
        Filter = "";
        ClearSearch();
        return true;
    }

    /// <summary>
    /// The pane's vault was locked: nothing of it stays here. The folder it was in, where it has been, what was typed
    /// to search and what was found are forgotten (all of them are names of the vault), and the pane is at the vault's top.
    /// </summary>
    public void Forget()
    {
        Location = new ExplorerLocation(Location.FsId, "");
        Back.Clear();
        Forward.Clear();
        Items.Clear();
        ListedLocation = null;
        Filter = "";
        ClearSearch();
        PendingSelect = null;
        ForgetKey();
        Rows.ReplaceAll([]);
    }

    /// <summary>
    /// A vault was locked: nothing of it stays in this pane (Opus 2), whichever vault the pane shows. Its entries leave
    /// "戻る" and "進む", a search of it is forgotten, and a pane showing it forgets it all (<see cref="Forget"/>).
    /// </summary>
    public void ForgetVault(string fsId)
    {
        if (FsId == fsId)
        {
            LoadCancel?.Cancel();
            Forget();
            return;
        }
        void Drop(Stack<ExplorerLocation> stack)
        {
            var kept = stack.Reverse().Where(location => location.FsId != fsId).ToArray();
            stack.Clear();
            foreach (var location in kept) stack.Push(location);
        }
        Drop(Back);
        Drop(Forward);
        if (SearchLocation?.FsId == fsId) ClearSearch();
        if (KeyLocation?.FsId == fsId) ForgetKey();
    }

    public bool GoBack()
    {
        if (Back.Count == 0) return false;
        Forward.Push(Location);
        Location = Back.Pop();
        Filter = "";
        ClearSearch();
        ForgetKey();
        return true;
    }

    public bool GoForward()
    {
        if (Forward.Count == 0) return false;
        Back.Push(Location);
        Location = Forward.Pop();
        Filter = "";
        ClearSearch();
        ForgetKey();
        return true;
    }

    /// <summary>
    /// A hidden item for the search: its name, or the name of a folder it is in below <paramref name="folder"/>, begins
    /// with "." (a search with hidden items off finds nothing inside a hidden folder either).
    /// </summary>
    public static bool IsHiddenBelow(string folder, string path)
    {
        var relative = folder.Length == 0 ? path : path.Length > folder.Length + 1 ? path[(folder.Length + 1)..] : path;
        foreach (var part in relative.Split('/'))
            if (IsHidden(part)) return true;
        return false;
    }

    /// <summary>
    /// The items in the order shown: folders first, then by the sort column (names as Explorer orders them: "2" before
    /// "10"). Items whose names do not have every word of <see cref="Filter"/> are left out, unless
    /// <paramref name="alreadyFiltered"/> (search results, matched already; hidden items are left out by their folders
    /// below the pane's too). Safe to call off the window's thread (it reads only the pane's settings).
    /// </summary>
    public IEnumerable<VaultFsItem> Sorted(IEnumerable<VaultFsItem> items, bool alreadyFiltered = false)
    {
        var folder = Path;
        var shown = ShowHidden ? items : alreadyFiltered ? items.Where(item => !IsHiddenBelow(folder, item.Path)) : items.Where(item => !IsHidden(item.Name));
        var tokens = Vault.VaultSearch.Tokens(Filter);
        var filtered = alreadyFiltered || tokens.Length == 0 ? shown : shown.Where(item => Vault.VaultSearch.Matches(item.Name, tokens));
        var folders = filtered.OrderByDescending(item => item.IsDirectory);
        var ordered = (SortColumn, SortDescending) switch
        {
            ("Modified", false) => folders.ThenBy(item => item.ModifiedUtc),
            ("Modified", true) => folders.ThenByDescending(item => item.ModifiedUtc),
            ("Type", false) => folders.ThenBy(item => ShellIcons.TypeName(item.Name, item.IsDirectory), StringComparer.CurrentCulture),
            ("Type", true) => folders.ThenByDescending(item => ShellIcons.TypeName(item.Name, item.IsDirectory), StringComparer.CurrentCulture),
            ("Size", false) => folders.ThenBy(item => item.Size),
            ("Size", true) => folders.ThenByDescending(item => item.Size),
            (_, true) => folders.ThenByDescending(item => item.Name, NaturalOrder.Instance),
            _ => folders.ThenBy(item => item.Name, NaturalOrder.Instance)
        };
        return SortColumn == "Name" ? ordered : ordered.ThenBy(item => item.Name, NaturalOrder.Instance);
    }
}

/// <summary>
/// The rows of a pane: an observable list whose rows can be replaced all at once (<see cref="ReplaceAll"/>), telling the
/// list once (a reset) instead of once per row, so a folder of thousands of items is drawn in one layout pass.
/// </summary>
public sealed class ExplorerRows : ObservableCollection<ExplorerRow>
{
    public void ReplaceAll(IEnumerable<ExplorerRow> rows)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>Names as Windows Explorer orders them (StrCmpLogicalW: "file2" before "file10").</summary>
public sealed class NaturalOrder : IComparer<string>
{
    public static readonly NaturalOrder Instance = new();

    public int Compare(string? x, string? y) => StrCmpLogicalW(x ?? "", y ?? "");

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string x, string y);
}

/// <summary>
/// A column of the details list that cannot be made narrower than its <see cref="MinWidth"/> (WPF's GridViewColumn has
/// no minimum: dragged, a column went down to 0 px and out of sight). The width is coerced, so dragging the header's
/// edge stops at the minimum, as in Windows 11's File Explorer.
/// </summary>
public sealed class ExplorerColumn : GridViewColumn
{
    private double _minWidth;

    static ExplorerColumn() =>
        WidthProperty.OverrideMetadata(typeof(ExplorerColumn), new FrameworkPropertyMetadata(double.NaN, null, (column, value) => Clamp((double)value, ((ExplorerColumn)column)._minWidth)));

    /// <summary>The narrowest the column can be made (DIP).</summary>
    public double MinWidth
    {
        get => _minWidth;
        set
        {
            _minWidth = value;
            CoerceValue(WidthProperty);
        }
    }

    /// <summary>A width kept at <paramref name="minWidth"/> at least ("auto", NaN, stays auto).</summary>
    public static double Clamp(double width, double minWidth) => double.IsNaN(width) ? width : Math.Max(width, minWidth);
}

/// <summary>
/// Windows' large icons for a file extension or folder (the system image list's 48 px and 256 px ones, through
/// SHGetImageList), so the explorer's "大アイコン" and "特大アイコン" are as sharp as Windows Explorer's. Looked up by
/// extension only (SHGFI_USEFILEATTRIBUTES: no file is touched), once per extension and size.
/// </summary>
internal static class ShellImageList
{
    private const int MaxCache = 512;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Icon(string name, bool isDirectory, bool jumbo)
    {
        var key = (jumbo ? "J" : "X") + (isDirectory ? "\\folder" : System.IO.Path.GetExtension(name) is { Length: > 0 } extension ? extension : "\\file");
        if (Cache.TryGetValue(key, out var cached)) return cached;
        if (Cache.Count >= MaxCache) Cache.Clear();
        return Cache.GetOrAdd(key, _ => Load(isDirectory ? "folder" : "file" + System.IO.Path.GetExtension(name), isDirectory, jumbo ? SHIL_JUMBO : SHIL_EXTRALARGE));
    }

    private static ImageSource? Load(string path, bool isDirectory, int list)
    {
        try
        {
            var info = new SHFILEINFO();
            if (SHGetFileInfo(path, isDirectory ? 0x10u : 0x80u, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_SYSICONINDEX | SHGFI_USEFILEATTRIBUTES) == IntPtr.Zero) return null;
            var iid = typeof(IImageList).GUID;
            if (SHGetImageList(list, ref iid, out var images) != 0 || images is null) return null;
            var icon = IntPtr.Zero;
            try
            {
                if (images.GetIcon(info.iIcon, ILD_TRANSPARENT, ref icon) != 0 || icon == IntPtr.Zero) return null;
                var image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            finally
            {
                if (icon != IntPtr.Zero) DestroyIcon(icon);
                Marshal.ReleaseComObject(images);
            }
        }
        catch (Exception error) when (error is COMException or InvalidCastException or EntryPointNotFoundException or DllNotFoundException or ArgumentException)
        {
            Console.Error.WriteLine($"Could not read Windows' large icon for {CryptDrive.Windows.AppLog.Redacted(path)}: {CryptDrive.Windows.AppLog.Describe(error)}");
            return null;
        }
    }

    private const int SHIL_EXTRALARGE = 2, SHIL_JUMBO = 4, ILD_TRANSPARENT = 1;
    private const uint SHGFI_SYSICONINDEX = 0x4000, SHGFI_USEFILEATTRIBUTES = 0x10;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    /// <summary>The first methods of IImageList (commctrl.h), up to GetIcon: only those are called.</summary>
    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        [PreserveSig] int Add(IntPtr image, IntPtr mask, ref int index);
        [PreserveSig] int ReplaceIcon(int index, IntPtr icon, ref int result);
        [PreserveSig] int SetOverlayImage(int image, int overlay);
        [PreserveSig] int Replace(int index, IntPtr image, IntPtr mask);
        [PreserveSig] int AddMasked(IntPtr image, int mask, ref int index);
        [PreserveSig] int Draw(IntPtr parameters);
        [PreserveSig] int Remove(int index);
        [PreserveSig] int GetIcon(int index, int flags, ref IntPtr icon);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int list, ref Guid iid, out IImageList? images);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}
