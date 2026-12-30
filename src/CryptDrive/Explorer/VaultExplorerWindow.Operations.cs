using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CryptDrive.Upload;
using ActivityKind = CryptDrive.Upload.ActivityKind;
using CryptDrive.Windows;
using VaultPaths = CryptDrive.Vault.VaultStorage;

namespace CryptDrive.Explorer;

/// <summary>
/// What the explorer does with items. Every operation takes the vault (its id) and the paths it began with, and acts
/// on those whatever tab is shown when it ends: a tab switched meanwhile never makes it act on another vault. Nothing is
/// replaced or deleted before the user said so, and a replacement keeps the old item aside until the new one is there.
/// </summary>
public sealed partial class VaultExplorerWindow
{
    private ExplorerRow? _renaming;

    // ---------------------------------------------------------------- new folder, rename, delete

    private async Task NewFolderAsync()
    {
        if (IsDemoVault(_pane.FsId)) { RequestDemoUpgrade(); return; }
        if (_pane.ShowsSearch) return;
        var pane = _pane;
        var location = pane.Location;
        var lockCount = LockCount(location.FsId);
        if (await FileSystemAsync(location.FsId) is not { } fileSystem) return;
        var (go, parentKey) = await StillTheFolderAsync(pane, location, Loc.T("フォルダーを作成できませんでした"));
        if (!go || !StillUnlocked(location.FsId, lockCount)) return;
        try
        {
            var existing = (await fileSystem.ListAsync(location.Path)).Select(item => NormalizeNfc(item.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!StillUnlocked(location.FsId, lockCount)) return;
            var name = NormalizeNfc(Loc.T("新しいフォルダー"));
            for (var index = 2; existing.Contains(name); index++) name = NormalizeNfc(Loc.F("新しいフォルダー ({0})", index));
            var path = VaultPaths.Combine(location.Path, name);
            await fileSystem.CreateFolderInAsync(path, parentKey, CancellationToken.None);
            _listings.Remove(location);
            if (_pane.Location != location || !StillUnlocked(location.FsId, lockCount)) return;
            await LoadAsync(_pane);
            // As in Explorer: the new folder's name is ready to be typed over.
            if (_pane.Rows.FirstOrDefault(row => row.Path == path) is { } created)
            {
                _list.SelectedItems.Clear();
                _list.SelectedItem = created;
                BeginRename(created);
            }
        }
        catch (Exception error) when (IsExpected(error)) { ShowExpectedError(location.FsId, lockCount, Loc.T("フォルダーを作成できませんでした"), error); }
    }

    /// <summary>Starts changing a name in place: the name without its extension is selected, as Explorer does.</summary>
    private void BeginRename(ExplorerRow? row = null)
    {
        if (IsDemoVault(_pane.FsId)) { RequestDemoUpgrade(); return; }
        row ??= SelectedRows is [var only] ? only : null;
        if (row is null || row.IsGhost || !_fileSystems.ContainsKey(_pane.FsId) || IsDeleting(_pane.FsId, row.Path) || IsRenaming(_pane.FsId, row.Path)) return;
        CommitRename();
        row.EditName = row.Name;
        row.IsEditing = true;
        _renaming = row;
        _list.ScrollIntoView(row);
        _list.UpdateLayout();
        if (_list.ItemContainerGenerator.ContainerFromItem(row) is not ListViewItem container || FindChild<TextBox>(container, "Editor") is not { } editor) return;
        editor.Focus();
        var stem = row.IsDirectory ? row.Name.Length : Path.GetFileNameWithoutExtension(row.Name).Length;
        editor.Select(0, stem > 0 ? stem : row.Name.Length);
        var location = _pane.Location;
        void Done(bool commit)
        {
            editor.KeyDown -= Keys;
            editor.LostKeyboardFocus -= Lost;
            if (!row.IsEditing) return;
            var hadFocus = editor.IsKeyboardFocusWithin;
            row.IsEditing = false;
            if (ReferenceEquals(_renaming, row)) _renaming = null;
            var name = NormalizeNfc(row.EditName.Trim());
            if (commit && name.Length > 0 && name != row.Name) _ = RenameAsync(new VaultItemsRequest(location.FsId, [row.Path], location.Path), name);
            if (hadFocus) _list.Focus();
        }
        void Keys(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { e.Handled = true; Done(commit: true); }
            else if (e.Key == Key.Escape) { e.Handled = true; Done(commit: false); }
        }
        void Lost(object sender, KeyboardFocusChangedEventArgs e) => Done(commit: true);
        editor.KeyDown += Keys;
        editor.LostKeyboardFocus += Lost;
    }

    /// <summary>Ends a rename in place, keeping what was typed (another folder or tab is about to be shown).</summary>
    private void CommitRename()
    {
        if (_renaming is not { IsEditing: true } row) return;
        if (_list.ItemContainerGenerator.ContainerFromItem(row) is ListViewItem container && FindChild<TextBox>(container, "Editor") is { IsKeyboardFocusWithin: true })
            _list.Focus();
        else row.IsEditing = false;
        _renaming = null;
    }

    private async Task RenameAsync(VaultItemsRequest request, string name)
    {
        if (IsDemoVault(request.FsId)) { RequestDemoUpgrade(); return; }
        name = NormalizeNfc(name);
        try { Vault.VaultFileNames.Validate(name); }
        catch (ArgumentException error) { Dialogs.Message(this, Loc.T("名前を変更できませんでした"), error.Message); return; }
        if (await FileSystemAsync(request.FsId) is not { } fileSystem) return;
        var from = request.Paths[0];
        var parent = VaultPaths.Parent(from);
        var to = VaultPaths.Combine(parent, name);
        if (to == from || IsDeleting(request.FsId, from) || IsRenaming(request.FsId, from)) return;
        var lockCount = LockCount(request.FsId);
        var parentLocation = new ExplorerLocation(request.FsId, parent);

        var knownSiblings = _listings.TryGetValue(parentLocation, out var listedSiblings)
            ? listedSiblings
            : _pane.Location == parentLocation ? _pane.Items : null;
        if (knownSiblings is not null && knownSiblings.Any(item => item.Path != from && SameName(item.Name, name)))
        {
            Dialogs.Message(this, Loc.T("名前を変更できませんでした"), Loc.F("「{0}」はすでにあります。", name));
            return;
        }
        if (await FindTargetFilesInUseAsync(request.FsId, [from]) is { } open)
        {
            Dialogs.Message(this, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(open));
            return;
        }
        if (!StillUnlocked(request.FsId, lockCount)) return;
        DirectoryKey? parentKey = null;
        if (_pane.Location == parentLocation)
        {
            var (go, verifiedKey) = await StillTheFolderAsync(_pane, parentLocation, Loc.T("名前を変更できませんでした"));
            if (!go) return;
            parentKey = verifiedKey;
        }
        else if (_listingKeys.TryGetValue(parentLocation, out var expectedParentKey))
        {
            DirectoryKey? currentParentKey = null;
            try { currentParentKey = await fileSystem.DirectoryKeyAsync(parent); }
            catch (Exception error) when (IsExpected(error)) { }
            if (currentParentKey != expectedParentKey)
            {
                Dialogs.Message(this, Loc.T("名前を変更できませんでした"),
                    Loc.F("フォルダー「{0}」は別のフォルダーに置き換わりました。最新の情報に更新してからもう一度お試しください。",
                        parent.Length == 0 ? RootName(request.FsId) : VaultPaths.Name(parent)));
                return;
            }
            parentKey = expectedParentKey;
        }
        if (!StillUnlocked(request.FsId, lockCount)) return;

        // Optimistic 0 ms UI update: commit the new name on screen immediately before awaiting network I/O.
        var oldItem = _pane.Items.FirstOrDefault(item => item.Path == from)
            ?? knownSiblings?.FirstOrDefault(item => item.Path == from)
            ?? _pane.SearchResults?.FirstOrDefault(item => item.Path == from)
            ?? _tabs.Where(tab => tab.FsId == request.FsId)
                .SelectMany(tab => tab.Items.Concat(tab.SearchResults ?? []))
                .FirstOrDefault(item => item.Path == from);
        _renamingPaths[(request.FsId, from)] = to;
        if (oldItem is not null)
        {
            var renamedItem = oldItem with { Path = to, Name = name };
            var wasSelected = _pane.FsId == request.FsId && _list.SelectedItems.Cast<ExplorerRow>().Any(row => row.Path == from);
            if (_listings.TryGetValue(parentLocation, out var currentParentList))
                _listings[parentLocation] = currentParentList.Select(item => item.Path == from ? renamedItem : item).ToList();
            foreach (var tab in _tabs.Where(tab => tab.FsId == request.FsId))
            {
                var idx = tab.Items.FindIndex(item => item.Path == from);
                if (idx >= 0) tab.Items[idx] = renamedItem;
                if (tab.SearchResults is { } results && results.Any(item => item.Path == from))
                    tab.SearchResults = results.Select(item => item.Path == from ? renamedItem : item).ToList();
            }
            if (wasSelected) _pane.PendingSelect = to;
            if (_pane.FsId == request.FsId) Render(_pane);
        }

        async Task RollbackAsync(string message)
        {
            _renamingPaths.Remove((request.FsId, from));
            if (!StillUnlocked(request.FsId, lockCount)) return;
            _listings.Remove(parentLocation);
            _listingKeys.Remove(parentLocation);
            foreach (var tab in _tabs.Where(tab => tab.FsId == request.FsId && tab.Path == parent && !ReferenceEquals(tab, _pane)))
            {
                tab.Items.Clear();
                tab.ListedLocation = null;
            }
            if (_pane.FsId == request.FsId && (_pane.Path == parent || _pane.ShowsSearch))
            {
                if (_list.SelectedItems.Cast<ExplorerRow>().Any(row => row.Path == to)) _pane.PendingSelect = from;
                await LoadAsync(_pane, fresh: true);
            }
            Dialogs.Message(this, Loc.T("名前を変更できませんでした"), message);
        }

        try
        {
            // The names there, as Windows compares them (case aside): "Report.pdf" is taken while "report.pdf" is there.
            // (the item's own name in another case is no other item: that is a rename of it)
            var siblings = await fileSystem.ListAsync(parent);
            if (!StillUnlocked(request.FsId, lockCount)) return;
            var caseOnly = SameName(VaultPaths.Name(from), name);
            if (siblings.Any(item => item.Path != from && SameName(item.Name, name))
                || (!caseOnly && await fileSystem.FindAsync(to) is { } found && !string.Equals(found.Path, from, StringComparison.Ordinal)))
            {
                await RollbackAsync(Loc.F("「{0}」はすでにあります。", name));
                return;
            }
            var isDirectory = siblings.FirstOrDefault(item => item.Path == from)?.IsDirectory ?? oldItem?.IsDirectory ?? false;
            await fileSystem.MoveAsync(from, to, parentKey, CancellationToken.None);
            _renamingPaths.Remove((request.FsId, from));
            if (!StillUnlocked(request.FsId, lockCount)) return;
            if (isDirectory) FolderMoved?.Invoke(request.FsId, from, to);
            _host.Queue.Activities.Add(new ActivityRecord(request.FsId, ActivityKind.Renamed, name, to, isDirectory, parent,
                _host.Queue.Activities.Now, OldName: VaultPaths.Name(from)));
        }
        catch (Exception error) when (IsExpected(error)) { await RollbackAsync(error.Message); }
        finally { _renamingPaths.Remove((request.FsId, from)); }
    }

    private LockToken LockCount(string fsId) =>
        new(_lockCounts.GetValueOrDefault(fsId), NativeUnlock.Epoch(VaultOf(fsId)?.Id ?? fsId));

    private bool StillUnlocked(string fsId, LockToken lockCount) =>
        !_closed && LockCount(fsId) == lockCount && _fileSystems.ContainsKey(fsId)
        && (VaultOf(fsId) is not { } vault || NativeUnlock.HasKeyInMemory(vault.Id));

    /// <summary>
    /// Shows an operation failure dialog unless the explorer window was already closed or the vault was intentionally
    /// locked while the operation was awaiting, and strips raw .NET <see cref="ObjectDisposedException"/> suffixes.
    /// </summary>
    private void ShowExpectedError(string fsId, LockToken lockCount, string title, Exception error)
    {
        if (_closed || !StillUnlocked(fsId, lockCount)) return;
        var message = error is ObjectDisposedException ? Loc.T("ドライブは切断されました。") : error.Message;
        Dialogs.Message(this, title, message);
    }

    private static bool IsProtectedGoogleDocShortcutRow(ExplorerRow row) =>
        !row.IsDirectory
        && Vault.DriveNameCodec.IsInternetShortcutPath(row.Path)
        && row.Item.Version is { Length: > 4 } version
        && version.StartsWith("doc:", StringComparison.Ordinal);

    private async Task DeleteSelectionAsync()
    {
        if (IsDemoVault(_pane.FsId)) { RequestDemoUpgrade(); return; }
        var rows = SelectedRows.Where(row => !IsDeleting(_pane.FsId, row.Path) && !IsRenaming(_pane.FsId, row.Path)).ToList();
        var topPaths = PruneNestedPaths(rows.Select(row => row.Path)).ToHashSet(StringComparer.Ordinal);
        rows = rows.Where(row => topPaths.Contains(row.Path)).ToList();
        if (rows.Count == 0 || await FileSystemAsync(_pane.FsId) is not { } fileSystem) return;
        if (rows.Any(IsProtectedGoogleDocShortcutRow))
        {
            Dialogs.Message(this, Loc.T("削除できません"), Vault.PassthroughDriveBackend.ReadOnlyDocShortcutDeleteMessage);
            return;
        }
        var request = new VaultItemsRequest(_pane.FsId, rows.Select(row => row.Path).ToList(), _pane.Path);
        var lockCount = LockCount(request.FsId);
        // (Google Drive by its name in the language shown, "Google ドライブ", as everywhere else; another cloud by its own)
        var cloud = VaultOf(request.FsId) is not { } vault ? ""
            : Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder) ? Loc.T("Google ドライブ") : Vault.VaultStorage.ProviderName(vault.EncryptedFolder);
        if (AppSettings.Load().ConfirmExplorerDelete)
        {
            var (confirmed, skipNextTime) = Dialogs.ConfirmSkippable(this,
                rows.Count == 1 ? Loc.T("削除しますか？") : Loc.T("まとめて削除しますか？"),
                rows.Count == 1
                    ? Loc.F("「{0}」を削除しますか？\n\n・このPCのエクスプローラー上でオフラインに保存されているデータもこのPCから削除されます（編集中・未送信のファイルは保護のため残されます）。\n・{1}上ではごみ箱へ移動されます（通常 30 日以内であれば Google ドライブのごみ箱から復元できます）。", rows[0].Name, cloud)
                    : Loc.F("{0} 個の項目を削除しますか？\n\n・このPCのエクスプローラー上でオフラインに保存されているデータもこのPCから削除されます（編集中・未送信のファイルは保護のため残されます）。\n・{1}上ではごみ箱へ移動されます（通常 30 日以内であれば Google ドライブのごみ箱から復元できます）。", rows.Count, cloud),
                Loc.T("次回から表示しない（PlainDrive の「全般」設定から変更できます）"),
                Loc.T("削除する"),
                cancelFirst: true);
            if (!confirmed) return;
            if (skipNextTime)
            {
                try
                {
                    AppSettings.Update(s => s with { ConfirmExplorerDelete = false });
                    _host.RaiseSettingsChanged();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        if (!StillUnlocked(request.FsId, lockCount)) return;

        var paths = PruneNestedPaths(request.Paths.Where(path => !IsDeleting(request.FsId, path)));
        if (paths.Count == 0) return;
        if (await FindTargetFilesInUseAsync(request.FsId, paths) is { } open)
        {
            Dialogs.Message(this, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(open));
            return;
        }
        if (!StillUnlocked(request.FsId, lockCount)) return;
        if (rows.Any(row => row.IsDirectory))
        {
            var paneLocation = new ExplorerLocation(request.FsId, request.Destination);
            if (_pane.Location == paneLocation)
            {
                var (go, _) = await StillTheFolderAsync(_pane, paneLocation, Loc.T("削除できませんでした"));
                if (!go) return;
            }
            foreach (var dirParent in rows.Where(row => row.IsDirectory)
                .Select(row => new ExplorerLocation(request.FsId, VaultPaths.Parent(row.Path)))
                .Where(loc => loc != paneLocation)
                .Distinct())
            {
                if (_listingKeys.TryGetValue(dirParent, out var expectedParentKey))
                {
                    DirectoryKey? currentParentKey = null;
                    try { currentParentKey = await fileSystem.DirectoryKeyAsync(dirParent.Path); }
                    catch (Exception error) when (IsExpected(error)) { }
                    if (currentParentKey != expectedParentKey)
                    {
                        Dialogs.Message(this, Loc.T("削除できませんでした"),
                            Loc.F("フォルダー「{0}」は別のフォルダーに置き換わりました。最新の情報に更新してからもう一度お試しください。",
                                dirParent.Path.Length == 0 ? RootName(request.FsId) : VaultPaths.Name(dirParent.Path)));
                        return;
                    }
                }
            }
        }
        if (!StillUnlocked(request.FsId, lockCount)) return;
        var shown = rows.ToDictionary(row => row.Path, row => row.Item, StringComparer.Ordinal);

        // In-flight guard only (non-optimistic): rows stay visible until each item is actually deleted on the cloud.
        foreach (var path in paths) _deleting.Add((request.FsId, path));

        var failures = new List<string>();
        var deleted = new List<(string Path, bool IsDirectory)>();
        var stateGate = new object();
        var title = paths.Count == 1 ? Loc.F("{0} を削除", VaultPaths.Name(paths[0])) : Loc.F("{0} 個の項目を削除", paths.Count);
        var job = new TransferJob(title, request.Destination, async (deleteJob, token) =>
        {
            var estimate = new TransferEstimate();
            var clock = Stopwatch.StartNew();
            var pausedAtStart = deleteJob.PausedTime;
            var seenResumes = deleteJob.ResumeCount;
            var done = 0;
            var totalItems = paths.Count;
            var doing = Loc.T("削除中");
            void ReportDeleteProgress(string? current)
            {
                lock (stateGate)
                {
                    var activeElapsed = clock.Elapsed - (deleteJob.PausedTime - pausedAtStart);
                    if (deleteJob.ResumeCount != seenResumes)
                    {
                        seenResumes = deleteJob.ResumeCount;
                        estimate.ResetWindow(activeElapsed, done);
                    }
                    else
                    {
                        estimate.Sample(activeElapsed, done);
                    }
                    var progress = new TransferProgress(current, 0, 0, 0, done == 0 ? null : estimate.Remaining(Math.Max(0, totalItems - done)), done, totalItems);
                    var percent = totalItems == 0 ? 0 : done * 95.0 / totalItems;
                    var detail = current is null ? doing : $"{current}  ·  {doing}  ·  {done} / {totalItems}";
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        deleteJob.Progress = progress;
                        deleteJob.Percent = percent;
                        deleteJob.Detail = detail;
                    });
                }
            }
            void MarkDeleted(string deletedPath, bool isDir)
            {
                lock (stateGate)
                {
                    deleted.Add((deletedPath, isDir));
                    done++;
                }
                deleteJob.Made(deletedPath, isDir);
                if (!Dispatcher.HasShutdownStarted)
                    _ = Dispatcher.BeginInvoke(() => RemoveDeletedItemFromUi(request.FsId, deletedPath, isDir));
            }

            // Pre-enumerate selected folders (cancellable while TransferStatusWindow shows "削除の準備中…") so folder
            // deletions report file-by-file progress (1/N -> ... -> N/N) instead of jumping 0% -> 100%.
            var folderPlans = new Dictionary<string, (List<VaultFsItem> Files, List<string> SubfoldersPostOrder)>(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (!shown[path].IsDirectory) continue;
                var plan = await CollectFolderDeletePlanAsync(fileSystem, path, token).ConfigureAwait(false);
                folderPlans[path] = plan;
                totalItems += plan.Files.Count + plan.SubfoldersPostOrder.Count;
            }

            ReportDeleteProgress(VaultPaths.Name(paths[0]));
            using var gate = new SemaphoreSlim(4, 4);

            async Task<bool> DeleteFileItemAsync(VaultFsItem fileItem)
            {
                var acquired = false;
                try
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                    acquired = true;
                    await deleteJob.WaitIfPausedAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    ReportDeleteProgress(fileItem.Name);
                    if (!await DeleteShownFileAsync(fileSystem, fileItem, CancellationToken.None).ConfigureAwait(false))
                        throw new Vault.StorageConflictException(fileItem.Path);
                    MarkDeleted(fileItem.Path, isDir: false);
                    ReportDeleteProgress(fileItem.Name);
                    return true;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
                catch (Exception error) when (IsExpected(error))
                {
                    lock (stateGate)
                    {
                        failures.Add($"{VaultPaths.Name(fileItem.Path)}: {error.Message}");
                        done++;
                    }
                    ReportDeleteProgress(fileItem.Name);
                    return false;
                }
                finally { if (acquired) gate.Release(); }
            }

            async Task DeleteFolderPlanAsync(string rootPath)
            {
                var item = shown[rootPath];
                var (childFiles, subfolders) = folderPlans[rootPath];
                var ok = true;
                if (childFiles.Count > 0)
                {
                    var results = await Task.WhenAll(childFiles.Select(DeleteFileItemAsync)).ConfigureAwait(false);
                    if (results.Any(r => !r) || token.IsCancellationRequested) ok = false;
                }
                var subfoldersProcessed = 0;
                if (ok)
                {
                    foreach (var sub in subfolders)
                    {
                        var acquired = false;
                        try
                        {
                            await gate.WaitAsync(token).ConfigureAwait(false);
                            acquired = true;
                            await deleteJob.WaitIfPausedAsync(token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            var subName = VaultPaths.Name(sub);
                            ReportDeleteProgress(subName);
                            if (!await fileSystem.DeleteEmptyDirectoryAsync(sub, null, token).ConfigureAwait(false))
                                throw new Vault.StorageConflictException(sub);
                            MarkDeleted(sub, isDir: true);
                            subfoldersProcessed++;
                            ReportDeleteProgress(subName);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { ok = false; break; }
                        catch (Exception error) when (IsExpected(error))
                        {
                            ok = false;
                            lock (stateGate)
                            {
                                failures.Add($"{VaultPaths.Name(sub)}: {error.Message}");
                                done++;
                            }
                            subfoldersProcessed++;
                            ReportDeleteProgress(VaultPaths.Name(sub));
                            break;
                        }
                        finally { if (acquired) gate.Release(); }
                    }
                }
                if (!ok)
                {
                    if (!token.IsCancellationRequested)
                    {
                        var skipped = (subfolders.Count - subfoldersProcessed) + 1;
                        lock (stateGate) done += skipped;
                        ReportDeleteProgress(item.Name);
                    }
                    return;
                }
                {
                    var acquired = false;
                    try
                    {
                        await gate.WaitAsync(token).ConfigureAwait(false);
                        acquired = true;
                        await deleteJob.WaitIfPausedAsync(token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        ReportDeleteProgress(item.Name);
                        if (!await fileSystem.DeleteEmptyDirectoryAsync(rootPath, null, token).ConfigureAwait(false))
                            throw new Vault.StorageConflictException(rootPath);
                        MarkDeleted(rootPath, isDir: true);
                        ReportDeleteProgress(item.Name);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception error) when (IsExpected(error))
                    {
                        lock (stateGate)
                        {
                            failures.Add($"{VaultPaths.Name(rootPath)}: {error.Message}");
                            done++;
                        }
                        ReportDeleteProgress(item.Name);
                    }
                    finally { if (acquired) gate.Release(); }
                }
            }

            async Task DeleteTopLevelAsync(string path)
            {
                try
                {
                    if (shown[path].IsDirectory) await DeleteFolderPlanAsync(path).ConfigureAwait(false);
                    else await DeleteFileItemAsync(shown[path]).ConfigureAwait(false);
                }
                finally
                {
                    if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.BeginInvoke(() => _deleting.Remove((request.FsId, path)));
                }
            }

            await Task.WhenAll(paths.Select(DeleteTopLevelAsync)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            ReportDeleteProgress(null);
            int deletedCount, failureCount;
            string? firstFailure;
            lock (stateGate)
            {
                deletedCount = deleted.Count;
                failureCount = failures.Count;
                firstFailure = failures.Count > 0 ? failures[0] : null;
            }
            deleteJob.FailedItems = failureCount;
            if (deletedCount == 0 && failureCount > 0) throw new IOException(firstFailure ?? Loc.T("削除できなかった項目があります"));
            _host.Queue.Report(deleteJob, 100, Loc.T("削除しました"));
        }, request.FsId)
        {
            Kind = TransferKind.Delete,
            Queued = false,
            NotifiedTitle = Loc.F("{0} を削除", TransferQueue.ItemCount(paths.Count)),
            IconName = paths.Count == 1 ? VaultPaths.Name(paths[0]) : "",
            IconIsDirectory = paths.Count != 1 || shown[paths[0]].IsDirectory
        };
        _host.Queue.Enqueue(job);
        _ownJobs.Add(job);
        _host.ShowTransfer(job, new TransferPlaces(VaultOf(request.FsId) is { } placeVault ? VaultPlace(placeVault, request.Destination) : RootName(request.FsId), ""));
        await job.Finished;
        _ownJobs.Remove(job);
        foreach (var path in paths) _deleting.Remove((request.FsId, path));

        // (the notification area's "最近のアクティビティ": never record plaintext names after the vault was locked, P-08)
        if (!StillUnlocked(request.FsId, lockCount)) return;
        List<(string Path, bool IsDirectory)> deletedSnapshot;
        List<string> failureSnapshot;
        lock (stateGate)
        {
            deletedSnapshot = [.. deleted];
            failureSnapshot = [.. failures];
        }
        if (deletedSnapshot.Count > 0)
        {
            if (ExplorerFolderFor(request.FsId) is var (_, provider))
            {
                foreach (var parent in deletedSnapshot.Select(entry => VaultPaths.Parent(entry.Path)).Distinct(StringComparer.Ordinal))
                {
                    try { _ = provider.RefreshDirectoryAsync(parent); }
                    catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or ArgumentException) { }
                }
            }
        }
        if (failureSnapshot.Count > 0)
            Dialogs.Message(this, Loc.T("削除できなかった項目があります"), string.Join("\n", failureSnapshot));
    }

    /// <summary>
    /// Recursively collects descendant files and subfolders (post-order, deepest first) inside <paramref name="folder"/>
    /// so folder deletion can report file-by-file progress. Only descends into genuine child paths of <paramref name="folder"/>.
    /// </summary>
    private static async Task<(List<VaultFsItem> Files, List<string> SubfoldersPostOrder)> CollectFolderDeletePlanAsync(
        IVaultFileSystem fileSystem, string folder, CancellationToken token, int depth = 0)
    {
        var files = new List<VaultFsItem>();
        var subfolders = new List<string>();
        if (depth >= Vault.DriveNameCodec.MaxDepth) throw new PathTooLongException();
        var children = await fileSystem.ListAsync(folder, token).ConfigureAwait(false);
        var prefix = folder.Length == 0 ? "" : folder + "/";
        foreach (var child in children)
        {
            token.ThrowIfCancellationRequested();
            if (prefix.Length > 0 && !child.Path.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (child.IsDirectory)
            {
                var nested = await CollectFolderDeletePlanAsync(fileSystem, child.Path, token, depth + 1).ConfigureAwait(false);
                files.AddRange(nested.Files);
                subfolders.AddRange(nested.SubfoldersPostOrder);
                subfolders.Add(child.Path);
            }
            else
            {
                files.Add(child);
            }
        }
        return (files, subfolders);
    }

    /// <summary>Removes an item that finished deleting on the cloud from listings, tabs, selection, cut clipboard, and folder tree.</summary>
    private void RemoveDeletedItemFromUi(string fsId, string path, bool isDirectory)
    {
        if (_closed) return;
        bool Matches(string candidate) => isDirectory ? IsSameOrInside(candidate, path) : candidate == path;
        foreach (var selected in _list.SelectedItems.Cast<ExplorerRow>().Where(row => _pane.FsId == fsId && Matches(row.Path)).ToArray())
            _list.SelectedItems.Remove(selected);
        if (_cut is { } cut && cut.FsId == fsId)
        {
            var remainingCut = cut.Paths.Where(cutPath => !Matches(cutPath)).ToList();
            if (remainingCut.Count == 0)
            {
                _cut = null;
                TakeCutOffClipboard(cut.ClipboardSequence, ours: true);
            }
            else if (remainingCut.Count != cut.Paths.Count)
            {
                _cut = cut with { Paths = remainingCut };
            }
        }
        foreach (var location in _listings.Keys.Where(loc => loc.FsId == fsId).ToArray())
        {
            if (isDirectory && location.Path.Length > 0 && Matches(location.Path))
            {
                _listings.Remove(location);
                _listingKeys.Remove(location);
            }
            else
            {
                var currentList = _listings[location];
                var pruned = currentList.Where(item => !Matches(item.Path)).ToList();
                if (pruned.Count != currentList.Count) _listings[location] = pruned;
            }
        }
        var affectedPane = false;
        foreach (var tab in _tabs.Where(tab => tab.FsId == fsId))
        {
            var removedItems = tab.Items.RemoveAll(item => Matches(item.Path));
            var removedSearch = false;
            if (tab.SearchResults is { } results)
            {
                var pruned = results.Where(item => !Matches(item.Path)).ToList();
                if (pruned.Count != results.Count) { tab.SearchResults = pruned; removedSearch = true; }
            }
            if (ReferenceEquals(tab, _pane) && (removedItems > 0 || removedSearch)) affectedPane = true;
        }
        if (isDirectory) RemoveDeletedFoldersFromTree(fsId, [path]);
        if (affectedPane) Render(_pane);
    }

    /// <summary>Checks off-thread whether any local hydrated copy of <paramref name="vaultPaths"/> is held open by another app.</summary>
    private async Task<FileInUseInfo?> FindTargetFilesInUseAsync(string fsId, IEnumerable<string> vaultPaths)
    {
        if (VaultOf(fsId) is not { } vault) return null;
        var targets = vaultPaths.Distinct(StringComparer.Ordinal).ToList();
        if (targets.Count == 0) return null;
        return await Task.Run(() =>
        {
            foreach (var target in targets)
                if (VaultFilesInUse.FindInVaultTarget(vault, target) is { } open)
                    return open;
            return (FileInUseInfo?)null;
        });
    }

    /// <summary>
    /// Deletes a file the user chose in the list, only while it is the version they saw (contract B): the listing's.
    /// A row without one (a search result) is looked up again first, and deleted at its version now only while its size
    /// and time are still those shown. False when it changed since: nothing is deleted, and the user is told. (Only the
    /// version is passed, never the listing's object id: the storage finds the object at the path itself, final audit,
    /// interference 7.) A vault that gives its files no version deletes by the path, as before.
    /// </summary>
    internal static async Task<bool> DeleteShownFileAsync(IVaultFileSystem fileSystem, VaultFsItem shown, CancellationToken token = default)
    {
        var version = shown.Version;
        if (version is null)
        {
            if (await fileSystem.FindAsync(shown.Path, token) is not { IsDirectory: false } now) throw new FileNotFoundException(Loc.T("ドライブにありません。"), shown.Path);
            if (now.Size != shown.Size || now.ModifiedUtc != shown.ModifiedUtc) return false;
            version = now.Version;
        }
        if (version is null) await fileSystem.DeleteAsync(shown.Path, token);
        else await fileSystem.DeleteAsync(shown.Path, version, token);
        return true;
    }

    // ---------------------------------------------------------------- cut and paste, moving inside a vault

    /// <summary>The shell's clipboard formats File Explorer puts with the items it copies, cuts or drags.</summary>
    internal const string ShellIdListFormat = "Shell IDList Array", PreferredDropEffectFormat = "Preferred DropEffect";

    /// <summary>DROPEFFECT_COPY and DROPEFFECT_MOVE, as "Preferred DropEffect" says them (Ctrl+C and Ctrl+X).</summary>
    internal const int CopyEffect = 1, MoveEffect = 2;

    /// <summary>Counts the cuts and copies started here: one that finishes after a later one leaves the clipboard to it.</summary>
    private int _clipboardActions;

    /// <summary>
    /// "切り取り" (Ctrl+X): the items go on the clipboard as cut, in place of what was there (before, the clipboard was left
    /// as it was, and a paste in another window pasted that older content), in the vault's own format only, marked cut
    /// ("Preferred DropEffect" = move): pasted in any explorer window, they move on the cloud's side
    /// (<see cref="PasteAsync"/>). No CF_HDROP and no "Shell IDList Array" go with them: Windows is never handed a MOVE of
    /// the vault's items (its move out of the vault's folder makes the provider retire the vault's item before Windows has
    /// finished, Sol #1 / Fable B1), so File Explorer has nothing to paste ("貼り付け" stays grey there). To take items out
    /// of the vault, they are copied (Ctrl+C) or saved to this PC. Published at once, on the window's thread: the cut's
    /// sequence is the clipboard's once it is there, so letting it go (Esc, a lock) never empties anything else (F-2). When
    /// the clipboard could not be written, the cut stays this window's (pasted here, as before) with the sequence of what
    /// is there, and <see cref="TakeCutOffClipboard"/> leaves that content alone (it is not the explorer's format).
    /// </summary>
    private void CutSelection()
    {
        if (IsDemoVault(_pane.FsId)) { RequestDemoUpgrade(); return; }
        var rows = SelectedRows;
        var location = _pane.Location;
        if (rows.Count == 0 || !_fileSystems.ContainsKey(location.FsId)) return;
        if (rows.Any(IsProtectedGoogleDocShortcutRow))
        {
            Dialogs.Message(this, Loc.T("切り取りできません"), Vault.PassthroughDriveBackend.ReadOnlyDocShortcutDeleteMessage);
            return;
        }
        // (a copy still preparing leaves the clipboard to this cut)
        ++_clipboardActions;
        _copy = null;
        var paths = rows.Select(row => row.Path).ToList();
        try { Clipboard.SetDataObject(ItemsData(location.FsId, paths, MoveEffect), copy: true); }
        catch (System.Runtime.InteropServices.ExternalException error)
        {
            Console.Error.WriteLine($"Could not put the cut on the clipboard: {error.GetType().Name}");
        }
        var cut = new VaultCut(location.FsId, paths, GetClipboardSequenceNumber());
        _cut = cut;
        foreach (var row in _pane.Rows) row.IsCut = cut.Paths.Contains(row.Path);
    }

    /// <summary>
    /// "コピー" (Ctrl+C): nothing of the files is downloaded. The items are remembered (<see cref="VaultCopy"/>), so pasting
    /// them into a vault folder here copies them on the cloud's side (<see cref="CopyItemsAsync"/>: 0 bytes down or up);
    /// and when the vault is shown in Windows Explorer, the clipboard also gets their places there as File Explorer
    /// gives them (<see cref="AddExplorerPlaces"/>: CF_HDROP and the "Shell IDList Array" of the vault's Explorer folder,
    /// "Preferred DropEffect" = copy), their 0-byte placeholders made first when missing (names only,
    /// <see cref="PrepareExplorerFolderAsync"/>). Pasted in Windows Explorer, Windows copies them with its own copy
    /// window, each file's data fetched once from the vault as it is read (the Cloud Files FETCH_DATA callback): no
    /// temporary copy, no second download; pasted into the folder they are in, Windows names the copy as it names one
    /// of its own ("名前 - コピー.txt": without the IDList, Windows said "送り側と受け側のファイル名が同じです" instead).
    /// </summary>
    private async Task CopySelectionAsync()
    {
        if (IsDemoVault(_pane.FsId)) { RequestDemoUpgrade(); return; }
        var rows = SelectedRows;
        var location = _pane.Location;
        if (rows.Count == 0 || !_fileSystems.ContainsKey(location.FsId)) return;
        var lockCount = LockCount(location.FsId);
        var action = ++_clipboardActions;
        var initialSequence = GetClipboardSequenceNumber();
        var paths = rows.Select(row => row.Path).ToList();
        if (_cut is not null)
        {
            _cut = null;
            foreach (var row in _pane.Rows) row.IsCut = false;
        }
        var data = ItemsData(location.FsId, paths, CopyEffect);
        if (ExplorerFolderFor(location.FsId) is var (vault, provider))
        {
            var files = await ExplorerPlacesAsync(vault.SyncFolder, location.Path, paths, provider.RefreshDirectoryAsync);
            if (action != _clipboardActions || _closed || !StillUnlocked(location.FsId, lockCount) || GetClipboardSequenceNumber() != initialSequence) return;
            if (files.Count == paths.Count)
            {
                // (the shell parses each place: off the window's thread, which a large selection would stall, F-7)
                var ids = await Task.Run(() => ShellIdList(files));
                if (action != _clipboardActions || _closed || !StillUnlocked(location.FsId, lockCount) || GetClipboardSequenceNumber() != initialSequence) return;
                AddExplorerPlaces(data, files, ids, CopyEffect);
            }
        }
        else if (VaultOf(location.FsId) is { } usbVault && TryResolveMountedUsbPlaces(usbVault, paths) is { } usbFiles)
        {
            var verified = await Task.Run(() =>
            {
                foreach (var usbPath in usbFiles)
                    if (!File.Exists(usbPath) && !Directory.Exists(usbPath)) return false;
                return true;
            });
            if (action != _clipboardActions || _closed || !StillUnlocked(location.FsId, lockCount) || GetClipboardSequenceNumber() != initialSequence) return;
            if (verified)
            {
                var ids = await Task.Run(() => ShellIdList(usbFiles));
                if (action != _clipboardActions || _closed || !StillUnlocked(location.FsId, lockCount) || GetClipboardSequenceNumber() != initialSequence) return;
                AddExplorerPlaces(data, usbFiles, ids, CopyEffect);
            }
        }
        // (a cut or copy started since, or another window/app writing the clipboard while waiting, supersedes this copy)
        if (action != _clipboardActions || _closed || !StillUnlocked(location.FsId, lockCount) || GetClipboardSequenceNumber() != initialSequence) return;
        try { Clipboard.SetDataObject(data, copy: true); }
        catch (System.Runtime.InteropServices.ExternalException error)
        {
            Dialogs.Message(this, Loc.T("コピーできませんでした"), error.Message);
            return;
        }
        _copy = new VaultCopy(location.FsId, paths, GetClipboardSequenceNumber());
        _status.Text = paths.Count == 1 ? Loc.F("「{0}」をコピーしました。", VaultPaths.Name(paths[0])) : Loc.F("{0} 個の項目をコピーしました。", paths.Count);
    }

    /// <summary>The vault's Windows Explorer folder and its provider, while the vault is shown there and connected; null otherwise.</summary>
    private (VaultProfile Vault, CloudFilesProvider Provider)? ExplorerFolderFor(string fsId) =>
        VaultOf(fsId) is { ExplorerSync: true, SyncFolder.Length: > 0 } vault && _host.ProviderFor(vault.Id) is { } provider && Directory.Exists(vault.SyncFolder)
            ? (vault, provider) : null;

    /// <summary>
    /// What the explorer puts on the clipboard or a drag for items of a vault: the vault and their paths in it (its own
    /// format, read by every explorer window), and with <paramref name="preferredEffect"/> whether they were copied or
    /// cut ("Preferred DropEffect", as File Explorer says it).
    /// </summary>
    internal static DataObject ItemsData(string fsId, IReadOnlyList<string> paths, int? preferredEffect)
    {
        var data = new DataObject();
        data.SetData(ItemsFormat, string.Join('\n', new[] { fsId }.Concat(paths)));
        if (preferredEffect is { } effect) data.SetData(PreferredDropEffectFormat, new MemoryStream(BitConverter.GetBytes(effect)));
        return data;
    }

    /// <summary>
    /// Adds the items' places in the vault's Windows Explorer folder (<paramref name="places"/>, all there) as File Explorer
    /// gives the items it copies, cuts or drags: CF_HDROP and the shell's "Shell IDList Array" (<see cref="ShellIdList"/>),
    /// and with <paramref name="preferredEffect"/>, copied or cut. Windows then does with them exactly what it does with
    /// items of another File Explorer window (measured on Windows 11, 2026-12-05, in File Explorer's own view: into the
    /// folder they are in, a copy is "名前 - コピー.txt", "名前 - コピー (2).txt", and a move is refused with Windows' own
    /// "送り側と受け側のファイル名が同じです", nothing changed; with CF_HDROP alone the copy was refused that way too).
    /// </summary>
    internal static void AddExplorerPlaces(DataObject data, IReadOnlyList<string> places, int? preferredEffect) =>
        AddExplorerPlaces(data, places, ShellIdList(places), preferredEffect);

    /// <summary>
    /// <see cref="AddExplorerPlaces(DataObject, IReadOnlyList{string}, int?)"/> with the places' "Shell IDList Array"
    /// worked out beforehand (<paramref name="ids"/>, null for none: off the window's thread for a copy).
    /// </summary>
    internal static void AddExplorerPlaces(DataObject data, IReadOnlyList<string> places, byte[]? ids, int? preferredEffect)
    {
        var drop = new System.Collections.Specialized.StringCollection();
        drop.AddRange([.. places]);
        data.SetFileDropList(drop);
        if (ids is not null) data.SetData(ShellIdListFormat, new MemoryStream(ids));
        if (preferredEffect is { } effect) data.SetData(PreferredDropEffectFormat, new MemoryStream(BitConverter.GetBytes(effect)));
    }

    /// <summary>
    /// The "Shell IDList Array" (CIDA) of <paramref name="places"/>, as File Explorer gives it: the folder they are in and
    /// each item's own ID in it (items of several folders: the desktop, and each item's whole ID list). The folder's form is
    /// used only when the shell says each item is an immediate child of that folder (<c>ILIsParent</c>); otherwise (a
    /// junction, a namespace that parses otherwise) the desktop's form, which needs no common parent. Null when one of
    /// them is not there (Windows gives no ID list for a place that is not).
    /// </summary>
    internal static byte[]? ShellIdList(IReadOnlyList<string> places)
    {
        if (places.Count == 0) return null;
        var full = places.Select(place => Path.TrimEndingDirectorySeparator(Path.GetFullPath(place))).ToList();
        var parents = full.Select(place => Path.GetDirectoryName(place) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var common = parents is [{ Length: > 0 } only] ? only : null;
        var made = new List<IntPtr>();
        try
        {
            var folder = IntPtr.Zero;
            if (common is not null)
            {
                folder = ILCreateFromPathW(common);
                if (folder == IntPtr.Zero) return null;
                made.Add(folder);
            }
            var items = new List<IntPtr>(full.Count);
            foreach (var place in full)
            {
                var item = ILCreateFromPathW(place);
                if (item == IntPtr.Zero) return null;
                made.Add(item);
                items.Add(item);
            }
            // (each item an immediate child of the folder, as the shell sees them: else the desktop and whole lists)
            if (folder != IntPtr.Zero && items.Any(item => !ILIsParent(folder, item, immediate: true))) folder = IntPtr.Zero;
            byte[] parent = folder == IntPtr.Zero ? [0, 0] : IdListBytes(folder);
            var children = items.Select(item => IdListBytes(folder == IntPtr.Zero ? item : ILFindLastID(item))).ToList();
            using var output = new MemoryStream();
            using (var writer = new BinaryWriter(output, System.Text.Encoding.Unicode, leaveOpen: true))
            {
                // (CIDA: the count, the offset of the folder's list and of each item's, then the lists)
                checked
                {
                    writer.Write((uint)children.Count);
                    var offset = 4 * (children.Count + 2);
                    writer.Write((uint)offset);
                    offset += parent.Length;
                    foreach (var child in children) { writer.Write((uint)offset); offset += child.Length; }
                }
                writer.Write(parent);
                foreach (var child in children) writer.Write(child);
            }
            return output.ToArray();
        }
        finally { foreach (var pidl in made) ILFree(pidl); }
    }

    private static byte[] IdListBytes(IntPtr pidl)
    {
        var bytes = new byte[ILGetSize(pidl)];
        System.Runtime.InteropServices.Marshal.Copy(pidl, bytes, 0, bytes.Length);
        return bytes;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPathW(string path);
    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern IntPtr ILFindLastID(IntPtr pidl);
    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern uint ILGetSize(IntPtr pidl);
    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);
    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern bool ILIsParent(IntPtr parent, IntPtr child, bool immediate);

    /// <summary>
    /// A cut that was pasted (moved), or let go, is taken off the clipboard while it is still the one there, as File
    /// Explorer's is: it is not pasted a second time, in this window or another explorer window. Only what is surely that
    /// cut is emptied: the clipboard of <paramref name="sequence"/>, and with <paramref name="ours"/> (an explorer's own cut)
    /// holding the explorer's format: a cut that never reached the clipboard (its publication failed) carries the sequence
    /// of what was there before, which is left alone (F-2). <paramref name="ours"/> false: File Explorer's cut (CF_HDROP),
    /// read under that very sequence.
    /// </summary>
    private static void TakeCutOffClipboard(uint sequence, bool ours)
    {
        if (GetClipboardSequenceNumber() != sequence) return;
        if (ours && !Listed(ItemsFormat)) return;
        try { Clipboard.Clear(); }
        catch (System.Runtime.InteropServices.ExternalException error) { Console.Error.WriteLine($"Could not empty the clipboard: {error.GetType().Name}"); }
    }

    /// <summary>
    /// The places in the vault's Windows Explorer folder <paramref name="root"/> of <paramref name="paths"/> (items of the
    /// folder <paramref name="folder"/>), their placeholders made first when they are not on this PC yet (the provider
    /// lists the folder: names and sizes only, no file's data). Only those that are there.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ExplorerPlacesAsync(string root, string folder, IReadOnlyList<string> paths, Func<string, Task>? refresh)
    {
        string Place(string path) => Path.Combine(root, path.Replace('/', '\\'));
        var reached = await PrepareExplorerFolderAsync(root, folder, refresh);
        if (paths.Any(path => !File.Exists(Place(path)) && !Directory.Exists(Place(path))) && refresh is not null && SamePath(reached, Place(folder)))
        {
            try { await refresh(folder).WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or HttpRequestException or OperationCanceledException or ObjectDisposedException or TimeoutException)
            {
                Console.Error.WriteLine($"Could not make the placeholders of {AppLog.Redacted(folder)} for the clipboard: {AppLog.Describe(error)}");
            }
        }
        return paths.Select(Place).Where(place => File.Exists(place) || Directory.Exists(place)).ToList();
    }

    /// <summary>
    /// The sequence of the clipboard whose cut is being moved by a paste of an explorer window, until its move is queued
    /// (the listing and the question about same-named items lie before): a second Ctrl+V meanwhile, in this window or
    /// another, does not move the same items again (F-3). All explorer windows share one UI thread: no lock is needed.
    /// </summary>
    private static uint? s_cutInFlight;

    /// <summary>
    /// Ctrl+V: what was cut here moves into this folder (on the cloud's side); what was copied here is copied into it on
    /// the cloud's side; otherwise files and folders copied (or cut) in Windows Explorer are uploaded into it. What was
    /// cut or copied here is stale once something else was copied since. The clipboard is read once, under one sequence
    /// (read before and checked after: changed meanwhile, it is read again once, and changed again, nothing is pasted),
    /// and everything done with what was read is bound to that sequence (F-4, F-6). The move or copy started (shown in
    /// the transfer window) is returned; null for none, or an upload.
    /// </summary>
    /// <param name="expectedSequence">For the tests: the clipboard they wrote; another one there now (another program wrote it) is never pasted.</param>
    private async Task<TransferJob?> PasteAsync(uint? expectedSequence = null)
    {
        if (IsDemoVault(_pane.FsId)) { RequestDemoUpgrade(); return null; }
        // Search results are no folder: nothing is pasted "into" them (it would go into the folder searched, where
        // nothing of what is shown is). As in Windows Explorer's search results.
        if (_pane.ShowsSearch) return null;
        var destination = _pane.Location;
        var initialSequence = GetClipboardSequenceNumber();
        if (expectedSequence is { } expectedBefore && expectedBefore != initialSequence)
            throw new InvalidOperationException("The clipboard was written by another program before the paste.");
        // (the folder shown is still the directory listed there: never pasted into another one that took its path, and
        // what is pasted is bound to that directory until it lands, contract A)
        var (go, key) = await StillTheFolderAsync(_pane, destination);
        if (!go) return null;
        var sequence = GetClipboardSequenceNumber();
        if (expectedSequence is { } expected && expected != sequence)
            throw new InvalidOperationException("The clipboard was written by another program before the paste.");
        if (sequence != initialSequence) return null;
        // (a cut whose move is being prepared by another paste: not moved twice)
        if (s_cutInFlight == sequence) return null;
        // What was cut or copied here and is still the clipboard's needs no reading; otherwise the explorer's own
        // format (cut or copied in any explorer window), then File Explorer's files: each read once.
        var ownCut = _cut is { } own && own.ClipboardSequence == sequence ? own : null;
        var ownCopy = ownCut is null && _copy is { } mine && mine.ClipboardSequence == sequence ? mine : null;
        var onClipboard = ownCut is null && ownCopy is null ? await ClipboardVaultItemsAsync(patient: true) : null;
        IReadOnlyList<string> paths = [];
        var move = false;
        if (ownCut is null && ownCopy is null && onClipboard is null) (paths, move) = await ClipboardFilesAsync(patient: true);
        if (GetClipboardSequenceNumber() != sequence) return null;
        // What was cut here, or in another explorer window (on the clipboard as cut, "Preferred DropEffect" = move): moved.
        var cut = ownCut ?? (onClipboard is { Move: true } other ? new VaultCut(other.Items.FsId, other.Items.Paths, sequence) : null);
        if (cut is not null)
        {
            if (cut.FsId != destination.FsId)
            {
                Dialogs.Message(this, Loc.T("別のドライブへは移動できません"), Loc.T("異なるドライブの間では移動できません。別のドライブへ移す場合は、一度PCに保存してからアップロードしてください。"));
                return null;
            }
            // (taken at once: a second Ctrl+V meanwhile, here or in another window, does not move the same items again)
            var mineCut = ReferenceEquals(_cut, cut);
            if (mineCut) _cut = null;
            s_cutInFlight = sequence;
            TransferJob? moved;
            try { moved = await MoveAsync(new VaultItemsRequest(cut.FsId, cut.Paths, destination.Path, key)); }
            finally
            {
                if (s_cutInFlight == sequence) s_cutInFlight = null;
            }
            if (moved is null)
            {
                // Nothing moved (into the folder they are in, or called off): still cut, as File Explorer leaves a cut that
                // was pasted where it is ("送り側と受け側のファイル名が同じです" → スキップ): it can be pasted elsewhere.
                // (its rows faint again: the pane may have been drawn meanwhile, F-8)
                if (mineCut && _cut is null && GetClipboardSequenceNumber() == cut.ClipboardSequence)
                {
                    _cut = cut;
                    foreach (var row in _pane.Rows) row.IsCut = cut.Paths.Contains(row.Path);
                }
                return null;
            }
            TakeCutOffClipboard(cut.ClipboardSequence, ours: true);
            return moved;
        }
        var copied = ownCopy ?? onClipboard?.Items;
        if (copied is not null)
        {
            if (copied.FsId != destination.FsId)
            {
                Dialogs.Message(this, Loc.T("別のドライブへはコピーできません"), Loc.T("異なるドライブの間ではコピーできません。別のドライブへ移す場合は、一度PCに保存してからアップロードしてください。"));
                return null;
            }
            return await CopyItemsAsync(new VaultItemsRequest(copied.FsId, copied.Paths, destination.Path, key));
        }
        if (paths.Count == 0)
        {
            Dialogs.Message(this, Loc.T("貼り付けるものがありません"), Loc.T("Windows エクスプローラーでファイルやフォルダーをコピーしてから、ここで貼り付けてください。ドライブ内で移動するときは、切り取ってから貼り付けます。"));
            return null;
        }
        return await ReceiveAsync(paths, destination, move, key, pastedSequence: sequence);
    }

    /// <summary>
    /// Moves items inside a vault (renames on the cloud's side: no byte is read or sent, a folder of any size moves at
    /// once). Same-named items in the destination are asked about first; a replaced file is moved aside, and deleted
    /// only once the new one is in its place (put back otherwise). The move runs in the transfer window, as Windows
    /// Explorer's ("n 個の項目を移動中: 元 から 先", the item being moved, ⏸ and ✕), one item after the other
    /// (<see cref="StartItemsJob"/>); the job is returned (null when there is nothing to move or it was not asked for).
    /// </summary>
    private static bool IsSameOrDescendantPath(string candidate, string ancestor)
    {
        var c = NormalizeNfc(candidate);
        var a = NormalizeNfc(ancestor);
        if (a.Length == 0) return true;
        return string.Equals(c, a, StringComparison.OrdinalIgnoreCase)
            || c.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Removes paths whose ancestor folder is also in <paramref name="paths"/> (e.g. selecting both a folder and a child
    /// in search results), preserving original order and deduplicating identical paths.
    /// </summary>
    private static List<string> PruneNestedPaths(IEnumerable<string> paths)
    {
        var unique = paths.Distinct(StringComparer.Ordinal).ToList();
        if (unique.Count <= 1) return unique;
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var ancestors = new List<string>(unique.Count);
        foreach (var path in unique.OrderBy(p => NormalizeNfc(p).Length))
        {
            var normalized = NormalizeNfc(path);
            var covered = false;
            foreach (var ancestor in ancestors)
            {
                if (string.Equals(normalized, ancestor, StringComparison.Ordinal)
                    || normalized.StartsWith(ancestor + "/", StringComparison.Ordinal))
                {
                    covered = true;
                    break;
                }
            }
            if (!covered)
            {
                ancestors.Add(normalized);
                kept.Add(path);
            }
        }
        return unique.Where(kept.Contains).ToList();
    }

    private async Task<TransferJob?> MoveAsync(VaultItemsRequest request)
    {
        if (IsDemoVault(request.FsId)) { RequestDemoUpgrade(); return null; }
        if (await FileSystemAsync(request.FsId) is not { } fileSystem) return null;
        request = request with { Destination = NormalizeNfc(request.Destination), Paths = PruneNestedPaths(request.Paths) };
        var moves = request.Paths
            .Where(path => NormalizeNfc(VaultPaths.Parent(path)) != request.Destination)
            .Select(path => (From: path, To: VaultPaths.Combine(request.Destination, NormalizeNfc(VaultPaths.Name(path)))))
            .ToList();
        if (moves.FirstOrDefault(move => IsSameOrDescendantPath(request.Destination, move.From)) is { From.Length: > 0 } inside)
        {
            Dialogs.Message(this, Loc.T("移動できません"), Loc.F("「{0}」をそのフォルダー自身の中へ移動できません。", VaultPaths.Name(inside.From)));
            return null;
        }
        if (moves.Count == 0) return null;
        if (await FindTargetFilesInUseAsync(request.FsId, moves.Select(m => m.From)) is { } sourceInUse)
        {
            Dialogs.Message(this, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(sourceInUse));
            return null;
        }
        var lockCount = LockCount(request.FsId);
        List<VaultFsItem> existing;
        try { existing = (await fileSystem.ListAsync(request.Destination)).ToList(); }
        catch (Exception error) when (IsExpected(error)) { ShowExpectedError(request.FsId, lockCount, Loc.T("移動できませんでした"), error); return null; }
        // (whether each item is a folder: from the listing shown when it is there, else asked once)
        var shownFolders = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var item in _pane.Items) shownFolders.TryAdd(item.Path, item.IsDirectory);
        if (_pane.SearchResults is { } found)
            foreach (var item in found) shownFolders.TryAdd(item.Path, item.IsDirectory);
        // (names compared as Windows does: "Report.pdf" and "report.pdf" are the same name; matching folders auto-merge)
        var taken = ByName(existing);
        List<string> conflicts;
        try
        {
            var probe = new List<(string From, bool IsDirectory)>(moves.Count);
            foreach (var move in moves)
            {
                var isDir = shownFolders.TryGetValue(move.From, out var known) ? known : (await fileSystem.FindAsync(move.From))?.IsDirectory ?? false;
                shownFolders[move.From] = isDir;
                probe.Add((move.From, isDir));
            }
            conflicts = await FindVaultItemConflictsAsync(fileSystem, probe, taken);
        }
        catch (Exception error) when (IsExpected(error)) { ShowExpectedError(request.FsId, lockCount, Loc.T("移動できませんでした"), error); return null; }
        if (!StillUnlocked(request.FsId, lockCount)) return null;
        var policy = ExistingFilePolicy.Skip;
        if (conflicts.Count > 0)
        {
            var destinationName = request.Destination.Length == 0 ? RootName(request.FsId) : VaultPaths.Name(request.Destination);
            if (Dialogs.AskConflict(this, conflicts, destinationName, upload: false) is not { } chosen) return null;
            if (!StillUnlocked(request.FsId, lockCount)) return null;
            policy = chosen;
            if (policy == ExistingFilePolicy.Overwrite &&
                await FindTargetFilesInUseAsync(request.FsId, conflicts.Select(rel => VaultPaths.Combine(request.Destination, rel))) is { } targetInUse)
            {
                Dialogs.Message(this, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(targetInUse));
                return null;
            }
        }
        // The names this move has given out itself: two items of one name (search results from different folders) are
        // two items there too, the second under a number, never one left behind or one written over the other.
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = moves.Select(move =>
        {
            // (where the item went: null while skipped)
            string? made = null;
            VaultItemStep? self = null;
            self = new VaultItemStep(VaultPaths.Name(move.From), async token =>
            {
                var (from, target) = move;
                var name = VaultPaths.Name(target);
                var to = target;
                var isDirectory = shownFolders.TryGetValue(from, out var known) ? known : (await fileSystem.FindAsync(from, token))?.IsDirectory ?? false;
                self!.IsDirectory = isDirectory;
                if (taken.TryGetValue(name, out var there))
                {
                    if (!given.Contains(name) && there.IsDirectory && isDirectory)
                    {
                        var mergedIntoKey = await ResolveVerifiedMergeTargetAsync(fileSystem, request.Destination, request.DestinationKey, there.Path, token);
                        await MergeVaultFolderAsync(fileSystem, request.FsId, from, there.Path, mergedIntoKey, move: true, policy,
                            (id, oldPath, newPath) => FolderMoved?.Invoke(id, oldPath, newPath), token);
                        given.Add(there.Name);
                        made = there.Path;
                        return;
                    }
                    if (given.Contains(name) || policy == ExistingFilePolicy.KeepBoth || there.IsDirectory || isDirectory)
                    {
                        // (taken by an item of this very move, or kept beside it, or file<->folder mismatch)
                        if (!given.Contains(name) && policy == ExistingFilePolicy.Skip) return;
                        to = VaultPaths.Combine(request.Destination, FreeName(taken.Keys, name, isDirectory, useDriveCodec: fileSystem is PassthroughVaultFileSystem));
                    }
                    else if (policy == ExistingFilePolicy.Skip) return;
                    else
                    {
                        made = await ReplaceItemAsync(fileSystem, move: true, from, there, there.Path, request.DestinationKey, token);
                        taken[VaultPaths.Name(made)] = new VaultFsItem(made, VaultPaths.Name(made), false, 0, DateTime.UtcNow);
                        given.Add(VaultPaths.Name(made));
                        return;
                    }
                }
                await fileSystem.MoveAsync(from, to, request.DestinationKey, token);
                taken[VaultPaths.Name(to)] = new VaultFsItem(to, VaultPaths.Name(to), isDirectory, 0, DateTime.UtcNow);
                given.Add(VaultPaths.Name(to));
                made = to;
                if (isDirectory) FolderMoved?.Invoke(request.FsId, from, to);
            }) { IsDirectory = shownFolders.GetValueOrDefault(move.From), MadePath = () => made };
            return self;
        }).ToList();
        return StartItemsJob(TransferKind.Move, request, steps, Loc.T("移動できなかった項目があります"));
    }

    /// <summary>
    /// Runs a move or copy inside a vault in the transfer window (<see cref="TransferQueue.VaultItems"/>), from the
    /// folder the items are in to the destination, through this window's vault (its listings stay current). The window's
    /// rows follow as each folder changes; the items that failed are said once it is over. Closing this window lets it go
    /// on (its vaults are closed once it is over).
    /// </summary>
    private TransferJob StartItemsJob(TransferKind kind, VaultItemsRequest request, IReadOnlyList<VaultItemStep> steps, string failedTitle)
    {
        // (the folders it changes are forgotten at once: never drawn again from memory while it runs)
        _listings.Remove(new ExplorerLocation(request.FsId, request.Destination));
        foreach (var parent in request.Paths.Select(VaultPaths.Parent).Distinct()) _listings.Remove(new ExplorerLocation(request.FsId, parent));
        // (what failed is said by the window when it is still there; a window that was closed is not held on to for it)
        var window = new WeakReference<VaultExplorerWindow>(this);
        var job = _host.Queue.VaultItems(kind, request.FsId, request.Destination, steps,
            failures => Dialogs.Message(window.TryGetTarget(out var owner) && !owner._closed ? owner : null, failedTitle, string.Join("\n", failures)));
        _ownJobs.Add(job);
        _ = job.Finished.ContinueWith(_ => Dispatcher.BeginInvoke(() =>
        {
            _ownJobs.Remove(job);
            if (!_closed) UpdateStatus();
        }), TaskScheduler.Default);
        var source = request.Paths.Count > 0 ? VaultPaths.Parent(request.Paths[0]) : "";
        _host.ShowTransfer(job, VaultOf(request.FsId) is { } vault
            ? new TransferPlaces(VaultPlace(vault, source), VaultPlace(vault, request.Destination))
            : new TransferPlaces(RootName(request.FsId), RootName(request.FsId)));
        return job;
    }

    /// <summary>
    /// The items an explorer window copied or cut (its marker on the clipboard), and whether they were cut ("Preferred
    /// DropEffect" = move, as <see cref="CutSelection"/> puts it); null for none, and for a marker naming an empty path
    /// (the vault's root is never an item of it, F-9).
    /// </summary>
    /// <summary>Non-blocking single-attempt clipboard read for menu enablement (never sleeps on the UI thread).</summary>
    private static (VaultCopy Items, bool Move)? ClipboardVaultItems()
    {
        try
        {
            var data = Clipboard.GetDataObject();
            if (data?.GetData(ItemsFormat) is string items && ItemsOf(items) is var (fsId, paths))
                return (new VaultCopy(fsId, paths, GetClipboardSequenceNumber()), TryClipboardSaysMoveOnce(data));
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"Could not read the clipboard: {error.GetType().Name}");
        }
        return null;
    }

    private static async Task<(VaultCopy Items, bool Move)?> ClipboardVaultItemsAsync(bool patient = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var data = Clipboard.GetDataObject();
                if (data?.GetData(ItemsFormat) is string items)
                {
                    if (ItemsOf(items) is not var (fsId, paths)) return null;
                    return (new VaultCopy(fsId, paths, GetClipboardSequenceNumber()), await ClipboardSaysMoveAsync(data, patient));
                }
                if (!patient || !Listed(ItemsFormat)) return null;
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                Console.Error.WriteLine($"Could not read the clipboard: {error.GetType().Name}");
                if (!patient) return null;
            }
            if (attempt >= ClipboardRetries) return null;
            await Task.Delay(ClipboardRetryDelay);
        }
    }

    /// <summary>
    /// The vault and the item paths of the explorer's own format (the vault's id, then one path a line); null when it names
    /// no item, or an empty path (the vault's root: never an item to move or copy, F-9).
    /// </summary>
    internal static (string FsId, string[] Paths)? ItemsOf(string items)
    {
        var lines = items.Split('\n');
        if (lines.Length < 2 || lines[0].Length == 0 || lines.Skip(1).Any(line => line.Length == 0)) return null;
        return (lines[0], lines[1..]);
    }

    /// <summary>
    /// Takes the items a CryptDrive explorer put on the clipboard off it (their paths in the vault, and their places in
    /// its Windows Explorer folder): of <paramref name="vaultId"/>, or of any vault when null. A vault's names do not
    /// stay on the clipboard once it is locked, whichever window copied them and whether it is still open. On the
    /// window's thread (the clipboard is its).
    /// </summary>
    internal static void ClearClipboardItems(string? vaultId)
    {
        try
        {
            if (Clipboard.GetDataObject() is not { } data || !data.GetDataPresent(ItemsFormat) || data.GetData(ItemsFormat) is not string items) return;
            if (vaultId is not null && items.Split('\n')[0] != vaultId) return;
            Clipboard.Clear();
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"Could not empty the clipboard: {error.GetType().Name}");
        }
    }

    /// <summary>
    /// Copies items inside a vault on the cloud's side (<see cref="IVaultFileSystem.CopyAsync"/>): the cloud copies the
    /// encrypted contents, nothing is decrypted, downloaded or uploaded, so it is free in every edition (as moving is).
    /// Into the folder they are in, as Windows Explorer does, each copy gets a name of its own ("名前 - コピー.txt",
    /// "名前 - コピー (2).txt"); elsewhere, same-named items are asked about first (置き換える / スキップ / 両方残す), and a
    /// replaced file is set aside and deleted only once the copy is in its place (put back otherwise). The copy runs in
    /// the transfer window, as Windows Explorer's (<see cref="StartItemsJob"/>); the job is returned (null for none).
    /// </summary>
    private async Task<TransferJob?> CopyItemsAsync(VaultItemsRequest request)
    {
        if (IsDemoVault(request.FsId)) { RequestDemoUpgrade(); return null; }
        if (await FileSystemAsync(request.FsId) is not { } fileSystem) return null;
        request = request with { Destination = NormalizeNfc(request.Destination), Paths = PruneNestedPaths(request.Paths) };
        if (request.Paths.FirstOrDefault(path => IsSameOrDescendantPath(request.Destination, path)) is { } inside)
        {
            Dialogs.Message(this, Loc.T("コピーできません"), Loc.F("「{0}」をそのフォルダー自身の中へコピーできません。", VaultPaths.Name(inside)));
            return null;
        }
        if (request.Paths.Count == 0) return null;
        var lockCount = LockCount(request.FsId);
        List<VaultFsItem> existing;
        try { existing = (await fileSystem.ListAsync(request.Destination)).ToList(); }
        catch (Exception error) when (IsExpected(error)) { ShowExpectedError(request.FsId, lockCount, Loc.T("コピーできませんでした"), error); return null; }
        // (whether each item is a folder is known from the listing shown when it is there; else asked once)
        var shown = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var item in _pane.Items) shown.TryAdd(item.Path, item.IsDirectory);
        if (_pane.SearchResults is { } found)
            foreach (var item in found) shown.TryAdd(item.Path, item.IsDirectory);
        var taken = ByName(existing);
        List<string> conflicts;
        try
        {
            var crossFolder = new List<(string From, bool IsDirectory)>();
            foreach (var path in request.Paths)
            {
                var isDir = shown.TryGetValue(path, out var known) ? known : (await fileSystem.FindAsync(path))?.IsDirectory ?? false;
                shown[path] = isDir;
                if (VaultPaths.Parent(path) != request.Destination) crossFolder.Add((path, isDir));
            }
            conflicts = await FindVaultItemConflictsAsync(fileSystem, crossFolder, taken);
        }
        catch (Exception error) when (IsExpected(error)) { ShowExpectedError(request.FsId, lockCount, Loc.T("コピーできませんでした"), error); return null; }
        if (!StillUnlocked(request.FsId, lockCount)) return null;
        var policy = ExistingFilePolicy.Skip;
        if (conflicts.Count > 0)
        {
            var destinationName = request.Destination.Length == 0 ? RootName(request.FsId) : VaultPaths.Name(request.Destination);
            if (Dialogs.AskConflict(this, conflicts, destinationName, upload: false, copy: true) is not { } chosen) return null;
            if (!StillUnlocked(request.FsId, lockCount)) return null;
            policy = chosen;
            if (policy == ExistingFilePolicy.Overwrite &&
                await FindTargetFilesInUseAsync(request.FsId, conflicts.Select(rel => VaultPaths.Combine(request.Destination, rel))) is { } copyTargetInUse)
            {
                Dialogs.Message(this, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(copyTargetInUse));
                return null;
            }
        }
        // (the names this copy has given out itself: two items of one name are two copies, the second under a number)
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = request.Paths.Select(from =>
        {
            // (where the copy went: null while skipped)
            string? made = null;
            VaultItemStep? self = null;
            self = new VaultItemStep(VaultPaths.Name(from), async token =>
            {
                var name = NormalizeNfc(VaultPaths.Name(from));
                var isDirectory = shown.TryGetValue(from, out var known) ? known : (await fileSystem.FindAsync(from, token))?.IsDirectory ?? false;
                self!.IsDirectory = isDirectory;
                var to = VaultPaths.Combine(request.Destination, name);
                if (NormalizeNfc(VaultPaths.Parent(from)) == request.Destination)
                    to = VaultPaths.Combine(request.Destination, CopyName(taken.Keys, name, isDirectory, useDriveCodec: fileSystem is PassthroughVaultFileSystem));
                else if (taken.TryGetValue(name, out var there))
                {
                    if (!given.Contains(name) && there.IsDirectory && isDirectory)
                    {
                        var mergedIntoKey = await ResolveVerifiedMergeTargetAsync(fileSystem, request.Destination, request.DestinationKey, there.Path, token);
                        await MergeVaultFolderAsync(fileSystem, request.FsId, from, there.Path, mergedIntoKey, move: false, policy,
                            (id, oldPath, newPath) => FolderMoved?.Invoke(id, oldPath, newPath), token);
                        given.Add(there.Name);
                        made = there.Path;
                        return;
                    }
                    if (given.Contains(name) || policy == ExistingFilePolicy.KeepBoth || there.IsDirectory || isDirectory)
                    {
                        // (file<->folder mismatch, or kept beside it, or item of this very copy)
                        if (!given.Contains(name) && policy == ExistingFilePolicy.Skip) return;
                        to = VaultPaths.Combine(request.Destination, FreeName(taken.Keys, name, isDirectory, useDriveCodec: fileSystem is PassthroughVaultFileSystem));
                    }
                    else if (policy == ExistingFilePolicy.Skip) return;
                    else
                    {
                        made = await ReplaceItemAsync(fileSystem, move: false, from, there, there.Path, request.DestinationKey, token);
                        taken[VaultPaths.Name(made)] = new VaultFsItem(made, VaultPaths.Name(made), false, 0, DateTime.UtcNow);
                        given.Add(VaultPaths.Name(made));
                        return;
                    }
                }
                await fileSystem.CopyAsync(from, to, request.DestinationKey, token);
                taken[VaultPaths.Name(to)] = new VaultFsItem(to, VaultPaths.Name(to), isDirectory, 0, DateTime.UtcNow);
                given.Add(VaultPaths.Name(to));
                made = to;
            }) { IsDirectory = shown.GetValueOrDefault(from), MadePath = () => made };
            return self;
        }).ToList();
        return StartItemsJob(TransferKind.Copy, request, steps, Loc.T("コピーできなかった項目があります"));
    }

    /// <summary>
    /// Explorer-identical conflict scan for moving/copying vault items into a destination folder: matching folders
    /// merge automatically unless leaf files or file&lt;-&gt;folder types collide.
    /// </summary>
    internal static async Task<List<string>> FindVaultItemConflictsAsync(
        IVaultFileSystem fileSystem, IReadOnlyList<(string From, bool IsDirectory)> items,
        Dictionary<string, VaultFsItem> destinationEntries, CancellationToken token = default)
    {
        var conflicts = new List<string>();
        async Task InspectAsync(string from, bool isDir, string relative, Dictionary<string, VaultFsItem> targetEntries, int depth)
        {
            token.ThrowIfCancellationRequested();
            var name = NormalizeNfc(VaultPaths.Name(from));
            if (!targetEntries.TryGetValue(name, out var there)) return;
            if (!isDir || !there.IsDirectory)
            {
                conflicts.Add(relative);
                return;
            }
            if (depth >= Vault.DriveNameCodec.MaxDepth) return;
            var dstChildren = await fileSystem.ListAsync(there.Path, token);
            if (dstChildren.Count == 0) return;
            var dstByName = ByName(dstChildren);
            foreach (var child in await fileSystem.ListAsync(from, token))
                await InspectAsync(child.Path, child.IsDirectory, relative + "/" + NormalizeNfc(child.Name), dstByName, depth + 1);
        }
        foreach (var (from, isDir) in items)
            await InspectAsync(from, isDir, NormalizeNfc(VaultPaths.Name(from)), destinationEntries, 0);
        return conflicts;
    }

    /// <summary>
    /// Verifies Contract A parent binding (<paramref name="expectedDestinationKey"/>) before and after resolving the
    /// merge target subfolder's directory key (<paramref name="mergeTargetPath"/>) (Neon P1-3 / Sol P1-06).
    /// </summary>
    internal static async Task<DirectoryKey?> ResolveVerifiedMergeTargetAsync(
        IVaultFileSystem fileSystem, string destination, DirectoryKey? expectedDestinationKey, string mergeTargetPath, CancellationToken token)
    {
        if (expectedDestinationKey is { } expectedParent &&
            await fileSystem.DirectoryKeyAsync(destination, token) != expectedParent)
            throw new Vault.DirectoryReplacedException(destination);
        var intoKey = await fileSystem.DirectoryKeyAsync(mergeTargetPath, token);
        if (expectedDestinationKey is { } expectedAfter &&
            await fileSystem.DirectoryKeyAsync(destination, token) != expectedAfter)
            throw new Vault.DirectoryReplacedException(destination);
        if (expectedDestinationKey is not null && intoKey is null)
            throw new Vault.DirectoryReplacedException(mergeTargetPath);
        return intoKey;
    }

    /// <summary>
    /// Recursively merges folder <paramref name="fromFolder"/> into existing folder <paramref name="intoFolder"/>
    /// (Explorer-identical move/copy folder merge). Preserves Contract A directory binding, protects sibling names
    /// claimed within the same merge via <c>given</c> (Neon P1-1 / Sol P1-01), and removes emptied source folders ONLY
    /// via <see cref="IVaultFileSystem.DeleteEmptyDirectoryAsync"/> (never recursive delete: Sol P1-02).
    /// Returns true when all children were moved cleanly.
    /// </summary>
    internal static async Task<bool> MergeVaultFolderAsync(IVaultFileSystem fileSystem, string fsId, string fromFolder, string intoFolder,
        DirectoryKey? expectedIntoKey, bool move, ExistingFilePolicy policy, Action<string, string, string>? onFolderMoved, CancellationToken token, int depth = 0)
    {
        if (depth >= Vault.DriveNameCodec.MaxDepth) return false;
        // Prevent merging a folder into itself or any of its own descendants by normalized path or directory ID (P1-10a).
        if (IsSameOrDescendantPath(intoFolder, fromFolder))
            throw new InvalidOperationException(move
                ? Loc.F("「{0}」をそのフォルダー自身の中へ移動できません。", VaultPaths.Name(fromFolder))
                : Loc.F("「{0}」をそのフォルダー自身の中へコピーできません。", VaultPaths.Name(fromFolder)));
        var (srcChildren, fromKey) = await fileSystem.ListVerifiedAsync(fromFolder, null, token);
        if (srcChildren is null) throw new Vault.DirectoryReplacedException(fromFolder);
        var (dstItems, intoKey) = await fileSystem.ListVerifiedAsync(intoFolder, expectedIntoKey, token);
        if (dstItems is null) throw new Vault.DirectoryReplacedException(intoFolder);
        if (fromKey is { } srcKey)
        {
            if (intoKey == srcKey)
                throw new InvalidOperationException(move
                    ? Loc.F("「{0}」をそのフォルダー自身の中へ移動できません。", VaultPaths.Name(fromFolder))
                    : Loc.F("「{0}」をそのフォルダー自身の中へコピーできません。", VaultPaths.Name(fromFolder)));
            if (depth == 0)
            {
                for (var ancestor = VaultPaths.Parent(intoFolder); ancestor.Length > 0; ancestor = VaultPaths.Parent(ancestor))
                {
                    if (await fileSystem.DirectoryKeyAsync(ancestor, token) == srcKey)
                        throw new InvalidOperationException(move
                            ? Loc.F("「{0}」をそのフォルダー自身の中へ移動できません。", VaultPaths.Name(fromFolder))
                            : Loc.F("「{0}」をそのフォルダー自身の中へコピーできません。", VaultPaths.Name(fromFolder)));
                }
            }
        }
        var dstEntries = ByName(dstItems);
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allMoved = true;
        foreach (var child in srcChildren)
        {
            token.ThrowIfCancellationRequested();
            if (child.IsDirectory && IsSameOrDescendantPath(intoFolder, child.Path))
                throw new InvalidOperationException(move
                    ? Loc.F("「{0}」をそのフォルダー自身の中へ移動できません。", VaultPaths.Name(child.Path))
                    : Loc.F("「{0}」をそのフォルダー自身の中へコピーできません。", VaultPaths.Name(child.Path)));
            var target = VaultPaths.Combine(intoFolder, child.Name);
            if (!dstEntries.TryGetValue(child.Name, out var there))
            {
                if (move) await fileSystem.MoveAsync(child.Path, target, intoKey, token);
                else await fileSystem.CopyAsync(child.Path, target, intoKey, token);
                dstEntries[child.Name] = new VaultFsItem(target, child.Name, child.IsDirectory, child.Size, DateTime.UtcNow);
                given.Add(child.Name);
                if (move && child.IsDirectory) onFolderMoved?.Invoke(fsId, child.Path, target);
                continue;
            }
            if (given.Contains(child.Name))
            {
                // Already written/merged by an earlier sibling in this same merge: assign a unique name instead of overwriting, re-merging, or skipping.
                var free = FreeName(dstEntries.Keys, child.Name, child.IsDirectory, useDriveCodec: fileSystem is PassthroughVaultFileSystem);
                var freePath = VaultPaths.Combine(intoFolder, free);
                if (move) await fileSystem.MoveAsync(child.Path, freePath, intoKey, token);
                else await fileSystem.CopyAsync(child.Path, freePath, intoKey, token);
                dstEntries[free] = new VaultFsItem(freePath, free, child.IsDirectory, child.Size, DateTime.UtcNow);
                given.Add(free);
                if (move && child.IsDirectory) onFolderMoved?.Invoke(fsId, child.Path, freePath);
                continue;
            }
            if (child.IsDirectory && there.IsDirectory)
            {
                var childIntoKey = await ResolveVerifiedMergeTargetAsync(fileSystem, intoFolder, intoKey, there.Path, token);
                if (!await MergeVaultFolderAsync(fileSystem, fsId, child.Path, there.Path, childIntoKey, move, policy, onFolderMoved, token, depth + 1))
                    allMoved = false;
                given.Add(there.Name);
                continue;
            }
            if (!child.IsDirectory && !there.IsDirectory)
            {
                if (policy == ExistingFilePolicy.Skip)
                {
                    allMoved = false;
                    continue;
                }
                if (policy == ExistingFilePolicy.KeepBoth)
                {
                    var free = FreeName(dstEntries.Keys, child.Name, isDirectory: false, useDriveCodec: fileSystem is PassthroughVaultFileSystem);
                    var freePath = VaultPaths.Combine(intoFolder, free);
                    if (move) await fileSystem.MoveAsync(child.Path, freePath, intoKey, token);
                    else await fileSystem.CopyAsync(child.Path, freePath, intoKey, token);
                    dstEntries[free] = new VaultFsItem(freePath, free, false, child.Size, DateTime.UtcNow);
                    given.Add(free);
                    continue;
                }
                var replaced = await ReplaceItemAsync(fileSystem, move, child.Path, there, there.Path, intoKey, token);
                var replacedName = VaultPaths.Name(replaced);
                dstEntries[replacedName] = new VaultFsItem(replaced, replacedName, false, child.Size, DateTime.UtcNow);
                given.Add(replacedName);
                continue;
            }
            // File<->folder mismatch: never destroy a folder for a file or vice versa.
            if (policy == ExistingFilePolicy.Skip)
            {
                allMoved = false;
                continue;
            }
            var unique = FreeName(dstEntries.Keys, child.Name, child.IsDirectory, useDriveCodec: fileSystem is PassthroughVaultFileSystem);
            var uniquePath = VaultPaths.Combine(intoFolder, unique);
            if (move) await fileSystem.MoveAsync(child.Path, uniquePath, intoKey, token);
            else await fileSystem.CopyAsync(child.Path, uniquePath, intoKey, token);
            dstEntries[unique] = new VaultFsItem(uniquePath, unique, child.IsDirectory, child.Size, DateTime.UtcNow);
            given.Add(unique);
            if (move && child.IsDirectory) onFolderMoved?.Invoke(fsId, child.Path, uniquePath);
        }
        if (move && allMoved)
        {
            if (await fileSystem.DeleteEmptyDirectoryAsync(fromFolder, fromKey, token))
                onFolderMoved?.Invoke(fsId, fromFolder, intoFolder);
            else
                allMoved = false;
        }
        return allMoved;
    }

    /// <summary>
    /// The items of a folder by name, as Windows compares names (case aside); of two names that differ only in case (a
    /// vault made elsewhere may hold both), the first.
    /// </summary>
    internal static Dictionary<string, VaultFsItem> ByName(IEnumerable<VaultFsItem> items) =>
        items.GroupBy(item => NormalizeNfc(item.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Two names of one folder are the same name as Windows compares them (case aside): what "is this name taken" asks everywhere here.</summary>
    internal static bool SameName(string one, string other) => string.Equals(NormalizeNfc(one), NormalizeNfc(other), StringComparison.OrdinalIgnoreCase);

    private const string AsideMark = Vault.DriveNameCodec.AsideMark;

    /// <summary>The name a file takes while another takes its place.</summary>
    internal static string AsideName(string name, DateTime utcNow, bool useDriveCodec = true)
    {
        if (useDriveCodec) return Vault.DriveNameCodec.MakeAsideName(name, utcNow);
        var raw = $"{NormalizeNfc(name)}{AsideMark}{utcNow:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid().ToString("N")[..8]}";
        return raw.Length <= 255 ? raw : $"{AsideMark}{Guid.NewGuid():N}";
    }

    /// <summary>The name a file set aside had, and when it was set aside; null for any other name.</summary>
    internal static (string Name, DateTime SetAsideUtc)? ParseAside(string name)
    {
        var at = name.LastIndexOf(AsideMark, StringComparison.Ordinal);
        if (at <= 0) return null;
        var rest = name[(at + AsideMark.Length)..];
        return rest.Length == 25 && rest[16] == '-' && DateTime.TryParseExact(rest[..16], "yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var when) ? (name[..at], when) : null;
    }

    /// <summary>
    /// Overwrites <paramref name="existing"/> by moving or copying <paramref name="from"/> to <paramref name="target"/>
    /// without destroying <paramref name="existing"/> before the replacement copy is safely staged.
    /// </summary>
    internal static async Task<string> ReplaceItemAsync(IVaultFileSystem fileSystem, bool move, string from, VaultFsItem existing, string target,
        DirectoryKey? into, CancellationToken token)
    {
        if (move)
        {
            if (existing.Version is { Length: > 0 } expectedVersion)
            {
                if (!await fileSystem.ReplaceAsync(from, target, expectedVersion, into, token))
                    throw new Vault.StorageConflictException(target, "version mismatch");
            }
            else
            {
                if (await fileSystem.FindAsync(from, token) is null)
                    throw new FileNotFoundException(Loc.T("ドライブにありません。"), from);
                await fileSystem.DeleteAsync(existing.Path, existing.Version, token);
                await fileSystem.MoveAsync(from, target, into, token);
            }
            return target;
        }

        // Reject virtual Google Docs shortcuts before staging an aside copy.
        var sourceItem = await fileSystem.FindAsync(from, token);
        if (sourceItem?.Version?.StartsWith("doc:", StringComparison.Ordinal) == true)
            throw new UnauthorizedAccessException(Loc.T("Google ドキュメント等のショートカットは置き換えに使用できません。"));

        // Copy-with-replace: stage the copy to a sibling aside name first so a failed CopyAsync never destroys the existing target.
        var aside = VaultPaths.Combine(VaultPaths.Parent(target), AsideName(VaultPaths.Name(target), DateTime.UtcNow, useDriveCodec: fileSystem is PassthroughVaultFileSystem));
        await fileSystem.CopyAsync(from, aside, into, token);
        if (existing.Version is { Length: > 0 } targetVersion)
        {
            bool replaced;
            try
            {
                replaced = await fileSystem.ReplaceAsync(aside, target, targetVersion, into, token);
            }
            catch
            {
                await TryDeleteAsideIfTargetIntactAsync(fileSystem, aside, target);
                throw;
            }
            if (!replaced)
            {
                await TryDeleteAsideIfTargetIntactAsync(fileSystem, aside, target);
                throw new Vault.StorageConflictException(target, "version mismatch");
            }
        }
        else
        {
            await fileSystem.DeleteAsync(existing.Path, existing.Version, token);
            await fileSystem.MoveAsync(aside, target, into, token);
        }
        return target;
    }

    private static async Task TryDeleteAsideIfTargetIntactAsync(IVaultFileSystem fileSystem, string aside, string target)
    {
        try
        {
            if (await fileSystem.FindAsync(target, CancellationToken.None) is not null
                && await fileSystem.FindAsync(aside, CancellationToken.None) is not null)
            {
                await fileSystem.DeleteAsync(aside, CancellationToken.None);
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup of staged aside file; never mask the primary failure.
        }
    }

    private static string AppendSuffix(string name, string suffix, bool isDirectory, bool useDriveCodec)
    {
        if (useDriveCodec)
            return Vault.DriveNameCodec.AppendSuffixBeforeExtension(name, suffix, isDirectory);
        if (!isDirectory && name.LastIndexOf('.') is var dot and > 0)
            return name[..dot] + suffix + name[dot..];
        return name + suffix;
    }

    /// <summary>
    /// The name of a copy made in the folder its original is in, as Windows Explorer names it: "名前 - コピー.txt", then
    /// "名前 - コピー (2).txt"… (in English "name - Copy.txt"), never one taken there.
    /// </summary>
    internal static string CopyName(IEnumerable<string> taken, string name, bool isDirectory, bool useDriveCodec = true)
    {
        name = NormalizeNfc(name);
        var names = taken.Select(NormalizeNfc).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copySuffix = Loc.F("{0} - コピー{1}", "", "");
        var first = AppendSuffix(name, copySuffix, isDirectory, useDriveCodec);
        if (!names.Contains(first)) return first;
        for (var index = 2; ; index++)
        {
            var numberedSuffix = Loc.F("{0} - コピー ({1}){2}", "", index, "");
            var candidate = AppendSuffix(name, numberedSuffix, isDirectory, useDriveCodec);
            if (!names.Contains(candidate)) return candidate;
        }
    }

    private static string FreeName(IEnumerable<string> taken, string name, bool isDirectory, bool useDriveCodec = true)
    {
        name = NormalizeNfc(name);
        var names = taken.Select(NormalizeNfc).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = 2; ; index++)
        {
            var candidate = AppendSuffix(name, $" ({index})", isDirectory, useDriveCodec);
            if (!names.Contains(candidate)) return candidate;
        }
    }

    /// <summary>
    /// The files and folders on the clipboard (copied or cut in Windows Explorer), and whether they were cut (Explorer's
    /// "Preferred DropEffect" says move and not copy).
    /// </summary>
    /// <param name="patient">
    /// A paste (true): files listed on the clipboard but not readable at that instant are asked for again (see
    /// <see cref="ClipboardSaysMove"/>) before "nothing to paste" is said. A look for the menus (false): at once.
    /// </param>
    internal static (IReadOnlyList<string> Paths, bool Move) ClipboardFiles()
    {
        try
        {
            var data = Clipboard.GetDataObject();
            if (data?.GetData(DataFormats.FileDrop) is string[] dropped)
            {
                var paths = dropped.Where(path => path.Length > 0).Select(path => Path.GetFullPath(path).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return (paths, TryClipboardSaysMoveOnce(data));
            }
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"Could not read the clipboard: {error.GetType().Name}");
        }
        return ([], false);
    }

    internal static async Task<(IReadOnlyList<string> Paths, bool Move)> ClipboardFilesAsync(bool patient = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var data = Clipboard.GetDataObject();
                if (data?.GetData(DataFormats.FileDrop) is string[] dropped)
                {
                    var paths = dropped.Where(path => path.Length > 0).Select(path => Path.GetFullPath(path).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    return (paths, await ClipboardSaysMoveAsync(data, patient));
                }
                if (!patient || !Listed(CF_HDROP)) return ([], false);
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                Console.Error.WriteLine($"Could not read the clipboard: {error.GetType().Name}");
                if (!patient) return ([], false);
            }
            if (attempt >= ClipboardRetries) return ([], false);
            await Task.Delay(ClipboardRetryDelay);
        }
    }

    /// <summary>How often, and how far apart, a clipboard format that is listed but not readable at that instant is asked for again (half a second at most).</summary>
    private const int ClipboardRetries = 16, ClipboardRetryDelay = 30;

    /// <summary>CF_HDROP: files (Windows Explorer's copy or cut).</summary>
    private const uint CF_HDROP = 15;

    /// <summary>
    /// Whether the clipboard holds <paramref name="format"/>, asked without opening it (IsClipboardFormatAvailable): true
    /// even at an instant another program holds it open, when reading it fails and WPF says it is not there.
    /// </summary>
    private static bool Listed(uint format) => IsClipboardFormatAvailable(format);

    private static bool Listed(string format) => RegisterClipboardFormat(format) is var id and not 0 && IsClipboardFormatAvailable(id);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);

    /// <summary>
    /// Whether what is on the clipboard was cut ("Preferred DropEffect" says move and not copy). The clipboard is the whole
    /// PC's: another program reading it at that very moment (a clipboard history, a tool watching it) makes a format that
    /// is there (<see cref="Listed(string)"/>) not readable for an instant, which WPF answers with nothing, or with an
    /// effect of 0 (measured in the tests, 2026-12-05: the same clipboard, its sequence unchanged, read 0 and then 2).
    /// Neither is "copied": 0 is no effect a copy or a cut ever has. Each is asked again, for half a second at most; still
    /// not readable, it is taken as copied, the way that deletes nothing anywhere (a cut pasted as a copy leaves its
    /// source where it was; a copy is never taken for a cut).
    /// </summary>
    private static bool TryClipboardSaysMoveOnce(System.Windows.IDataObject data)
    {
        try
        {
            if (data.GetData(PreferredDropEffectFormat) is MemoryStream stream && DropEffectOf(stream) is { } effect and not 0)
                return IsMove(effect);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException or OutOfMemoryException)
        {
            Console.Error.WriteLine($"Could not read the clipboard's effect yet: {error.GetType().Name}");
        }
        return false;
    }

    private static async Task<bool> ClipboardSaysMoveAsync(System.Windows.IDataObject data, bool patient)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (data.GetData(PreferredDropEffectFormat) is MemoryStream stream && DropEffectOf(stream) is { } effect and not 0) return IsMove(effect);
                if (!patient || !Listed(PreferredDropEffectFormat)) return false;
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException or OutOfMemoryException)
            {
                Console.Error.WriteLine($"Could not read the clipboard's effect yet: {error.GetType().Name}");
                if (!patient) return false;
            }
            if (attempt >= ClipboardRetries) return false;
            await Task.Delay(ClipboardRetryDelay);
        }
    }

    /// <summary>The DROPEFFECT a "Preferred DropEffect" holds (null: too short to hold one).</summary>
    private static int? DropEffectOf(MemoryStream effect)
    {
        if (effect.Length < 4) return null;
        var bytes = new byte[4];
        effect.Position = 0;
        effect.ReadExactly(bytes);
        return BitConverter.ToInt32(bytes);
    }

    /// <summary>Move and not copy (Explorer's Ctrl+X says 2; its Ctrl+C says 5, copy and link).</summary>
    private static bool IsMove(int dropEffect) => (dropEffect & MoveEffect) != 0 && (dropEffect & CopyEffect) == 0;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    /// <summary>Items of this vault dropped on a folder: bound to the directory they were dropped on (contract A), then moved or copied.</summary>
    private async Task DropItemsAsync(VaultItemsRequest request, bool copy, ExplorerPane? targetTab = null)
    {
        if (IsDemoVault(request.FsId)) { RequestDemoUpgrade(); return; }
        var (go, key) = await DropTargetAsync(new ExplorerLocation(request.FsId, request.Destination), targetTab);
        if (!go) return;
        request = request with { DestinationKey = key };
        await (copy ? CopyItemsAsync(request) : MoveAsync(request));
    }

    /// <summary>Files of this PC dropped on a folder: bound to the directory they were dropped on (contract A), then received.</summary>
    private async Task<TransferJob?> DropFilesAsync(IReadOnlyList<string> files, ExplorerLocation where, bool move, ExplorerPane? targetTab = null)
    {
        if (IsDemoVault(where.FsId)) { RequestDemoUpgrade(); return null; }
        var (go, key) = await DropTargetAsync(where, targetTab);
        return go ? await ReceiveAsync(files, where, move, key, pastedSequence: null) : null;
    }

    /// <summary>
    /// What a drop of files (CF_HDROP: from Windows Explorer, the desktop or another program) onto <paramref name="where"/>
    /// does, as File Explorer decides it. Items of this very vault's Windows Explorer folder are the vault's own items: as
    /// between two folders of one drive, they move (Ctrl: copied, on the cloud's side), and moved into the folder they are
    /// in, or a folder onto itself or into one inside it, nothing happens (none). Before, they were copied by default, and
    /// a plain drag from a File Explorer window onto the same folder here made "名前 - コピー.txt" where Windows changes
    /// nothing. Files of anywhere else are copied (uploaded; Shift: moved), as from another drive. Folder names compare as
    /// Windows compares them (case aside).
    /// </summary>
    internal static DragDropEffects FileDropEffect(IReadOnlyList<string> files, ExplorerLocation where, IEnumerable<VaultProfile> vaults, DragDropKeyStates keys) =>
        FileDropEffect(ClassifyFiles(files, vaults), where, keys);

    /// <summary>
    /// Each dropped file's vault (its id, null when it is in no vault's Windows Explorer folder) and its path in it: worked
    /// out once a drag (<see cref="_draggedFiles"/>), so each DragOver only compares strings (F-7).
    /// </summary>
    internal static IReadOnlyList<(string? VaultId, string Path)> ClassifyFiles(IReadOnlyList<string> files, IEnumerable<VaultProfile> vaults, Func<string, bool>? hasActiveExplorerProvider = null)
    {
        var vaultList = vaults as IReadOnlyCollection<VaultProfile> ?? vaults.ToList();
        return files.Select(file => VaultCatalog.ExplorerFolderOf(vaultList, file, hasActiveExplorerProvider) is { } found ? ((string?)found.Vault.Id, found.Destination) : (null, "")).ToList();
    }

    /// <summary><see cref="FileDropEffect(IReadOnlyList{string}, ExplorerLocation, IEnumerable{VaultProfile}, DragDropKeyStates)"/> of files already classified.</summary>
    internal static DragDropEffects FileDropEffect(IReadOnlyList<(string? VaultId, string Path)> files, ExplorerLocation where, DragDropKeyStates keys)
    {
        if (files.Count == 0 || where.FsId.Length == 0) return DragDropEffects.None;
        var ctrl = (keys & DragDropKeyStates.ControlKey) != 0;
        var shift = (keys & DragDropKeyStates.ShiftKey) != 0;
        if (files.Any(file => file.VaultId != where.FsId)) return shift ? DragDropEffects.Move : DragDropEffects.Copy;
        var own = files.Select(file => file.Path).ToList();
        // (the vault's folder itself, or a folder onto itself or into one inside it: nowhere to go)
        if (own.Any(path => path.Length == 0 || SameName(where.Path, path) || where.Path.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))) return DragDropEffects.None;
        if (ctrl) return DragDropEffects.Copy;
        return own.All(path => SameName(VaultPaths.Parent(path), where.Path)) ? DragDropEffects.None : DragDropEffects.Move;
    }

    // ---------------------------------------------------------------- uploading

    private async Task AddFilesAsync(bool folders)
    {
        if (IsDemoVault(_pane.FsId)) { RequestDemoUpgrade(); return; }
        var destination = _pane.Location;
        if (!_fileSystems.ContainsKey(destination.FsId)) return;
        // (into the directory listed there, bound until the files land: contract A)
        var (go, key) = await StillTheFolderAsync(_pane, destination);
        if (!go) return;
        IReadOnlyList<string> picked;
        if (folders)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("アップロードするフォルダーを選択"), Multiselect = true };
            if (dialog.ShowDialog(this) != true) return;
            picked = dialog.FolderNames;
        }
        else
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = Loc.T("アップロードするファイルを選択"), Multiselect = true };
            if (dialog.ShowDialog(this) != true) return;
            picked = dialog.FileNames;
        }
        await ReceiveAsync(picked, destination, move: false, key, pastedSequence: null);
    }

    /// <summary>
    /// Files and folders of this PC arrive in a folder of a vault (dropped, pasted, added). Those inside a vault's Windows
    /// Explorer folder are that vault's items already: within the same vault they move (cut, <paramref name="move"/>) or
    /// are copied (copied) on the cloud's side, nothing sent again and nothing of this PC deleted (the place in Windows
    /// Explorer follows the vault: moved into the folder they are in, nothing happens at all; copied there, "名前 -
    /// コピー.txt", as File Explorer does); from another vault they are refused. The rest are uploaded straight into the
    /// vault. The move or copy of the vault's own items is returned (null for none, or an upload). A cut pasted
    /// (<paramref name="pastedSequence"/>: the clipboard's sequence the paste read it under) is taken off the clipboard once
    /// it moved, as File Explorer's, only while that very clipboard is still there (F-4).
    /// </summary>
    private async Task<TransferJob?> ReceiveAsync(IReadOnlyList<string> paths, ExplorerLocation destination, bool move, DirectoryKey? key, uint? pastedSequence)
    {
        if (IsDemoVault(destination.FsId)) { RequestDemoUpgrade(); return null; }
        if (paths.Count == 0 || await FileSystemAsync(destination.FsId) is not { } fileSystem) return null;
        destination = destination with { Path = NormalizeNfc(destination.Path) };
        var inVault = paths.Select(path => (Path: path, Vault: VaultCatalog.ExplorerFolderOf(_settings.Vaults, path, id => _host.ProviderFor(id) is not null))).ToList();
        if (inVault.Any(item => item.Vault is { } found && found.Vault.Id != destination.FsId))
        {
            Dialogs.Message(this, Loc.T("別のドライブへは移動できません"), Loc.T("異なるドライブの間では移動できません。別のドライブへ移す場合は、一度PCに保存してからアップロードしてください。"));
            return null;
        }
        var own = inVault.Where(item => item.Vault is not null).Select(item => item.Vault!.Value.Destination).Where(path => path.Length > 0).ToList();
        var local = inVault.Where(item => item.Vault is null).Select(item => item.Path).ToList();
        // The files of this PC are checked before anything starts: a mixed drop or paste refused for them moves nothing
        // of the vault's either (Sol #4). Their sources are deleted after a cut only when each is proven outside every
        // vault's Windows Explorer folder by what it is, not only by how its path is spelled (an alias of a placeholder
        // there, "\\?\", a subst drive, an 8.3 name, is refused; one that cannot be told is uploaded and kept, B6).
        var provenOutside = false;
        if (local.Count > 0)
        {
            if (UploadChecks.SourceProblem(local, _settings.Vaults, out provenOutside) is var (title, message)) { Dialogs.Message(this, title, message); return null; }
            // (a cut of the desktop, documents and the like is refused: the folder itself would go once sent. A copy is fine.)
            if (move && UploadChecks.MoveProblem(local) is var (moveTitle, moveMessage)) { Dialogs.Message(this, moveTitle, moveMessage); return null; }
        }
        TransferJob? job = null;
        if (own.Count > 0)
        {
            var request = new VaultItemsRequest(destination.FsId, own, destination.Path, key);
            job = await (move ? MoveAsync(request) : CopyItemsAsync(request));
            if (move && pastedSequence is { } taken && job is not null && local.Count == 0) TakeCutOffClipboard(taken, ours: false);
        }
        if (local.Count == 0) return job;
        var lockCount = LockCount(destination.FsId);
        if (VaultOf(destination.FsId) is not { } vault) return job;
        if (!UploadChecks.ConfirmPinnedDestination(this, vault, destination.Path)) return job;
        if (!StillUnlocked(destination.FsId, lockCount)) return job;
        var localOnly = VaultCatalog.LocalOnlyFolders(vault);
        Google.GoogleAccountSession? quotaAccount = VaultPaths.IsGoogleDrive(vault.EncryptedFolder)
            && VaultAccounts.Resolve(vault, Google.GoogleAccounts.Current.Sessions) is VaultAccount.Bound bound
            ? bound.Session : null;
        // Normal copy/drop uses pure FileStream (requireReceipt: false) so every Windows filesystem works without Win32
        // handle checks. Cut on NTFS collects Contract E receipts; cut on exFAT/FAT32/SMB (provenOutside == false)
        // still uploads via FileStream with Opened == null so sources are safely preserved and reported in KeptSources.
        var sources = local.Select(path => (ITransferSource)new LocalTransferSource(path, requireReceipt: move && provenOutside)).ToList();
        // The upload has the vault opened for it alone (closed when it ends): closing this window does not stop it,
        // and its listener is detached once the transfer finishes so _listening never leaks across transfers (P1-11c).
        IVaultFileSystem? transferFs;
        try { transferFs = await TransferFileSystemAsync(destination.FsId, listen: true); }
        catch (Exception error) when (IsExpected(error))
        {
            ShowExpectedError(destination.FsId, lockCount, Loc.T("ドライブを確認できませんでした"), error);
            return job;
        }
        if (transferFs is null) return job;
        var dispatcher = Dispatcher;
        var destinationPath = destination.Path;
        var destinationName = destinationPath.Length == 0 ? vault.Name : VaultPaths.Name(destinationPath);
        async Task<ExistingFilePolicy?> ResolveUploadConflictsAsync(IReadOnlyList<string> conflicts, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (dispatcher.HasShutdownStarted || !NativeUnlock.HasKeyInMemory(vault.Id)) return null;
            ExistingFilePolicy? chosen;
            try
            {
                chosen = await dispatcher.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || !NativeUnlock.HasKeyInMemory(vault.Id)) return (ExistingFilePolicy?)null;
                    Window? promptOwner = NativeTransferProgress.Window is { IsVisible: true } transferWindow
                        ? transferWindow
                        : (!_closed && IsVisible ? this : null);
                    return Dialogs.AskConflict(promptOwner, conflicts, destinationName, upload: true, cancellationToken: ct);
                }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task;
            }
            catch (TaskCanceledException) when (ct.IsCancellationRequested || dispatcher.HasShutdownStarted)
            {
                return null;
            }
            if (chosen is null || ct.IsCancellationRequested || !NativeUnlock.HasKeyInMemory(vault.Id)) return null;
            if (chosen == ExistingFilePolicy.Overwrite)
            {
                var targets = conflicts.Select(rel => VaultPaths.Combine(destinationPath, rel)).Distinct(StringComparer.Ordinal).ToList();
                var uploadTargetInUse = await Task.Run(() =>
                {
                    foreach (var target in targets)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (VaultFilesInUse.FindInVaultTarget(vault, target) is { } open) return open;
                    }
                    return (FileInUseInfo?)null;
                }, ct);
                if (ct.IsCancellationRequested || dispatcher.HasShutdownStarted || !NativeUnlock.HasKeyInMemory(vault.Id)) return null;
                if (uploadTargetInUse is { } blockedInUse)
                {
                    try
                    {
                        await dispatcher.InvokeAsync(() =>
                        {
                            if (ct.IsCancellationRequested || !NativeUnlock.HasKeyInMemory(vault.Id)) return;
                            Window? promptOwner = NativeTransferProgress.Window is { IsVisible: true } transferWindow
                                ? transferWindow
                                : (!_closed && IsVisible ? this : null);
                            Dialogs.Message(promptOwner, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(blockedInUse));
                        }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task;
                    }
                    catch (TaskCanceledException) when (ct.IsCancellationRequested || dispatcher.HasShutdownStarted) { }
                    return null;
                }
            }
            return chosen;
        }
        // As after pasting cut files in Explorer: once conflicts are accepted, the cut is taken off the clipboard so it
        // is not pasted a second time. (Only a paste: a Shift-drop leaves the clipboard untouched.)
        Action? onAccepted = move && pastedSequence is { } pasted
            ? () =>
            {
                if (dispatcher.HasShutdownStarted) return;
                try { _ = dispatcher.BeginInvoke(() => TakeCutOffClipboard(pasted, ours: false)); }
                catch (TaskCanceledException) when (dispatcher.HasShutdownStarted) { }
            }
            : null;
        // Start the transfer and show TransferStatusWindow immediately (0s delay, "コピーの準備中…") while conflict
        // preflight and folder listing run in one parallelized pass inside the job.
        var upload = _host.Queue.Upload(transferFs, sources, destinationPath, ExistingFilePolicy.Skip, conflictingNames: null, deleteSources: move,
            localOnly: localOnly, owned: transferFs, destinationKey: key, provenOutside: provenOutside, quotaAccount: quotaAccount,
            resolveConflicts: ResolveUploadConflictsAsync, onAccepted: onAccepted);
        _ = upload.Finished.ContinueWith(_ => StopListening(transferFs), TaskScheduler.Default);
        _host.ShowTransfer(upload, new TransferPlaces(Path.GetDirectoryName(local[0]) ?? local[0], VaultPlace(vault, destinationPath)));
        return job;
    }

    /// <summary>
    /// A vault's folder as a place of Windows' transfer window: its folder in Windows Explorer (it need not be on this PC:
    /// the window shows its name), or one named after the vault when it has none.
    /// </summary>
    private static string VaultPlace(VaultProfile vault, string path)
    {
        var root = vault.SyncFolder.Length > 0 ? vault.SyncFolder : Path.Combine(Path.GetTempPath(), vault.Name);
        return path.Length == 0 ? root : Path.Combine(root, path.Replace('/', '\\'));
    }

    // ---------------------------------------------------------------- saving to this PC, opening

    private async Task SaveSelectionAsync()
    {
        if (IsDemoVault(_pane.FsId)) { RequestDemoUpgrade(); return; }
        var rows = SelectedRows;
        var fsId = _pane.FsId;
        var lockCount = LockCount(fsId);
        if (rows.Count == 0 || await FileSystemAsync(fsId) is null) return;
        if (_closed || !StillUnlocked(fsId, lockCount)) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("保存先のフォルダーを選択") };
        if (dialog.ShowDialog(this) != true) return;
        if (_closed || !StillUnlocked(fsId, lockCount)) return;
        var knownTopBytes = rows.Where(row => !row.IsDirectory).Aggregate(0L, (acc, row) => TransferQueue.SaturatingAdd(acc, row.Item.Size));
        if (knownTopBytes > 0 && FreeSpaceChecks.TryGetAvailableFreeSpace(dialog.FolderName) is { } free && knownTopBytes > free)
        {
            Dialogs.Message(this, Loc.T("ディスクの空き容量が不足しています"),
                Loc.F("保存先のドライブの空き容量が不足しています（必要: {0}、空き: {1}）。不要なファイルを整理するか、別の保存先を選択してください。",
                    FileSizes.Short(knownTopBytes), FileSizes.Short(free)));
            return;
        }
        // (the save has the vault opened for it alone, as an upload does)
        if (await TransferFileSystemAsync(fsId) is not { } own) return;
        if (_closed || !StillUnlocked(fsId, lockCount))
        {
            await own.DisposeAsync();
            return;
        }
        var job = _host.Queue.SaveToPc(own, rows.Select(row => row.Item).ToList(), dialog.FolderName, owned: own);
        _host.ShowTransfer(job, new TransferPlaces(VaultOf(fsId) is { } vault ? VaultPlace(vault, _pane.FsId == fsId ? _pane.Path : "") : RootName(fsId), dialog.FolderName));
    }

    /// <summary>
    /// Opens a folder (here) or a file: every file, videos and music included, in Windows' program for it
    /// (<see cref="OpenWithDefaultAppAsync"/>), as Windows Explorer opens it.
    /// </summary>
    private async Task OpenAsync(ExplorerRow row)
    {
        if (row.IsDirectory) { await NavigateAsync(new ExplorerLocation(_pane.FsId, row.Path)); return; }
        await OpenWithDefaultAppAsync(row, new ExplorerLocation(_pane.FsId, row.Path));
    }

    internal static List<string>? TryResolveMountedUsbPlaces(VaultProfile? vault, IReadOnlyList<string> relativeVaultPaths)
    {
        if (vault is not { UsbDriveMount: true }
            || !CryptDrive.Windows.DokanUsbDriveProvider.IsDriverInstalled
            || CryptDrive.Windows.DokanUsbDriveProvider.MountedLetterFor(vault.Id) is null
            || relativeVaultPaths.Count == 0)
            return null;
        var places = new List<string>(relativeVaultPaths.Count);
        foreach (var path in relativeVaultPaths)
        {
            if (TryResolveMountedUsbFilePath(vault, path) is not { } usbPath) return null;
            places.Add(usbPath);
        }
        return places;
    }

    internal static string? TryResolveMountedUsbFilePath(VaultProfile? vault, string relativeVaultPath)
    {
        if (vault is not { UsbDriveMount: true }
            || !CryptDrive.Windows.DokanUsbDriveProvider.IsDriverInstalled
            || CryptDrive.Windows.DokanUsbDriveProvider.MountedLetterFor(vault.Id) is not { } usbLetter)
            return null;
        var rel = relativeVaultPath.Replace('/', '\\').TrimStart('\\');
        if (rel.Length == 0) return null;
        var parts = rel.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => part is "." or "..")) return null;
        var usbRoot = $"{char.ToUpperInvariant(usbLetter)}:\\";
        return Path.Combine(usbRoot, string.Join('\\', parts));
    }

    /// <summary>Files currently being prepared or downloaded to open via <see cref="OpenWithDefaultAppAsync"/> (prevents double-click races before the first await).</summary>
    private readonly HashSet<string> _openingTargets = new(StringComparer.Ordinal);

    /// <summary>
    /// Opens a file in Windows' program for it: when the vault is mounted as a Virtual USB Drive (<c>D:..Z:</c>),
    /// launches <c>&lt;DriveLetter&gt;:\&lt;path&gt;</c> directly without extracting a temporary copy; when connected to
    /// Windows Explorer (Cloud Files), creates its placeholder if needed (<see cref="ExplorerPlacesAsync"/>) and opens
    /// it from the sync folder so changes go back into the vault. Only when the vault is neither mounted as a Virtual
    /// USB Drive nor connected to Windows Explorer is it decrypted into a read-only copy in this user's temporary
    /// folder, removed when the explorer closes.
    /// </summary>
    private async Task OpenWithDefaultAppAsync(ExplorerRow row, ExplorerLocation location)
    {
        var openKey = $"{location.FsId}:{location.Path}";
        if (_openingTargets.Contains(openKey) || _host.Queue.Jobs.Any(job => job.IsActive && string.Equals(job.OpenTargetKey, openKey, StringComparison.Ordinal)))
        {
            if (NativeTransferProgress.Window is { IsVisible: true } openWindow)
            {
                if (openWindow.WindowState == WindowState.Minimized) openWindow.WindowState = WindowState.Normal;
                openWindow.Activate();
            }
            return;
        }
        _openingTargets.Add(openKey);
        var lockCount = LockCount(location.FsId);
        try
        {
            // Google Docs / Internet Shortcut (.url): ONLY open validated https:// URLs in the default browser; never fall through to StartFile/ShellExecute.
            if (Vault.DriveNameCodec.IsInternetShortcutPath(row.Name) || Vault.DriveNameCodec.IsInternetShortcutPath(location.Path))
            {
                try
                {
                    string? httpsUrl = null;
                    if (await FileSystemAsync(location.FsId) is { } fs)
                        httpsUrl = await TryReadSafeInternetShortcutUrlAsync(fs, location.Path, row.Item.Size, row.Item.Version, CancellationToken.None);
                    if (_closed || !StillUnlocked(location.FsId, lockCount)) return;
                    if (httpsUrl is not null)
                    {
                        if (IsDemoVault(location.FsId))
                        {
                            DemoVault.MarkDownloaded(location.Path);
                            if (_pane.FsId == location.FsId)
                            {
                                ReadLocalStates(_pane);
                                UpdateStatus();
                            }
                        }
                        if (CryptDriveWindow.OpenBrowserForTesting.Value is { } testOpen) testOpen(httpsUrl);
                        else Process.Start(new ProcessStartInfo(httpsUrl) { UseShellExecute = true });
                    }
                    else
                    {
                        Dialogs.Message(this, Loc.T("ショートカットを開けませんでした"),
                            Loc.T("安全のため、https:// 以外のインターネットショートカット（.url）は開けません。"));
                    }
                }
                catch (Exception error) when (IsExpected(error))
                {
                    if (!_closed) Dialogs.Message(this, Loc.T("ショートカットを開けませんでした"), error.Message);
                }
                return;
            }
            var parentFolder = VaultPaths.Parent(location.Path);
            if (TryResolveMountedUsbFilePath(VaultOf(location.FsId), location.Path) is { } usbFile
                && await Task.Run(() => File.Exists(usbFile)))
            {
                if (_closed || !StillUnlocked(location.FsId, lockCount)) return;
                StartFile(usbFile);
                return;
            }
            if (VaultOf(location.FsId) is { ExplorerSync: true, SyncFolder.Length: > 0 } vault && _host.ProviderFor(vault.Id) is { } provider && Directory.Exists(vault.SyncFolder))
            {
                var places = await ExplorerPlacesAsync(vault.SyncFolder, parentFolder, [location.Path], provider.RefreshDirectoryAsync);
                if (_closed || !StillUnlocked(location.FsId, lockCount)) return;
                if (places is [var synced] && File.Exists(synced))
                {
                    var localState = ExplorerRow.ReadLocalState(synced, isDirectory: false);
                    if (localState is LocalState.Available or LocalState.AlwaysAvailable)
                    {
                        StartFile(synced);
                        return;
                    }
                    if (row.Item.Size > 0 && FreeSpaceChecks.TryGetAvailableFreeSpace(synced) is { } syncFree && row.Item.Size > syncFree)
                    {
                        Dialogs.Message(this, Loc.T("ディスクの空き容量が不足しています"),
                            Loc.F("「{0}」を開くにはこのPCに {1} の空き容量が必要です（現在の空き容量: {2}）。",
                                row.Name, FileSizes.Short(row.Item.Size), FileSizes.Short(syncFree)));
                        return;
                    }
                    var hydrateJob = new TransferJob(Loc.F("{0} をダウンロード", row.Name), parentFolder, async (job, token) =>
                    {
                        var total = Math.Max(1, row.Item.Size);
                        var estimate = new TransferEstimate();
                        var clock = Stopwatch.StartNew();
                        var pausedAtStart = job.PausedTime;
                        var seenResumes = job.ResumeCount;
                        var lastReport = DateTime.MinValue;
                        var doing = Loc.T("ダウンロード中");
                        void ReportProgress(long done, long knownTotal, bool force = false)
                        {
                            var now = DateTime.UtcNow;
                            if (!force && now - lastReport < TimeSpan.FromMilliseconds(200)) return;
                            lastReport = now;
                            var activeElapsed = clock.Elapsed - (job.PausedTime - pausedAtStart);
                            if (job.ResumeCount != seenResumes)
                            {
                                seenResumes = job.ResumeCount;
                                estimate.ResetWindow(activeElapsed, done);
                            }
                            else
                            {
                                estimate.Sample(activeElapsed, done);
                            }
                            var effectiveTotal = Math.Max(1, Math.Max(knownTotal, done));
                            _host.Queue.Report(job, new TransferProgress(row.Name, done, effectiveTotal, estimate.BytesPerSecond, estimate.Remaining(effectiveTotal - done), 0, 1), doing);
                        }
                        ReportProgress(0, total, force: true);
                        await provider.HydrateWithProgressAsync(synced, job, (done, knownTotal) => ReportProgress(done, knownTotal), token).ConfigureAwait(false);
                        _host.Queue.Report(job, 100, Loc.T("ダウンロードしました"));
                    }, location.FsId)
                    {
                        Kind = TransferKind.Download,
                        Queued = false,
                        HasOpenWhenDoneOption = true,
                        OpenWhenDone = true,
                        OpenTargetKey = openKey,
                        NotifiedTitle = Loc.F("{0} をダウンロード", TransferQueue.ItemCount(1)),
                        IconName = row.Name,
                        IconIsDirectory = false
                    };
                    _host.Queue.Enqueue(hydrateJob);
                    _host.ShowTransfer(hydrateJob, new TransferPlaces(VaultPlace(vault, parentFolder), Path.GetDirectoryName(synced)!));
                    await hydrateJob.Finished;
                    if (hydrateJob.State == TransferState.Completed)
                    {
                        if (_closed || !StillUnlocked(location.FsId, lockCount)) return;
                        _localStates[synced] = ExplorerRow.ReadLocalState(synced, isDirectory: false);
                        if (_pane.FsId == location.FsId) Render(_pane);
                        if (hydrateJob.OpenWhenDone) StartFile(synced);
                    }
                    return;
                }
            }
            var isDemo = IsDemoVault(location.FsId);
            if (isDemo && DemoVault.IsDownloaded(location.Path) && DemoVault.TryGetCachedExtract(_windowId, location.Path) is { } cachedFile)
            {
                StartFile(cachedFile);
                _status.Text = Loc.F("「{0}」を閲覧専用（デモ）で開きました。", row.Name);
                return;
            }
            IVaultFileSystem? transferFs = await TransferFileSystemAsync(location.FsId);
            IAsyncDisposable? owned = transferFs;
            if (transferFs is null)
            {
                transferFs = await FileSystemAsync(location.FsId);
                owned = null;
            }
            if (transferFs is null) return;
            if (_closed || !StillUnlocked(location.FsId, lockCount))
            {
                if (owned is not null) await owned.DisposeAsync();
                return;
            }
            if (row.Item.Size > 0 && FreeSpaceChecks.TryGetAvailableFreeSpace(Path.GetTempPath()) is { } tempFree && row.Item.Size > tempFree)
            {
                if (owned is not null) await owned.DisposeAsync();
                Dialogs.Message(this, Loc.T("ディスクの空き容量が不足しています"),
                    Loc.F("「{0}」を開くにはこのPCに {1} の空き容量が必要です（現在の空き容量: {2}）。",
                        row.Name, FileSizes.Short(row.Item.Size), FileSizes.Short(tempFree)));
                return;
            }
            if (isDemo && DemoVault.IsDownloaded(location.Path))
            {
                try
                {
                    var localExtract = await OpenedFiles.ExtractAsync(transferFs, row.Item, _windowId);
                    if (_closed || !StillUnlocked(location.FsId, lockCount))
                    {
                        if (_closed) OpenedFiles.CleanUp(_windowId);
                        else OpenedFiles.CleanUpVault(location.FsId);
                        return;
                    }
                    DemoVault.MarkDownloaded(location.Path, _windowId, localExtract);
                    if (_pane.FsId == location.FsId)
                    {
                        ReadLocalStates(_pane);
                        UpdateStatus();
                    }
                    StartFile(localExtract);
                    _status.Text = Loc.F("「{0}」を閲覧専用（デモ）で開きました。", row.Name);
                    return;
                }
                catch (Exception error) when (IsExpected(error))
                {
                    if (!_closed) Dialogs.Message(this, Loc.T("ファイルを開けませんでした"), error.Message);
                    return;
                }
                finally
                {
                    if (owned is not null) await owned.DisposeAsync();
                }
            }
            string? extractedFile = null;
            var total = Math.Max(1, row.Item.Size);
            var fallbackJob = new TransferJob(Loc.F("{0} をダウンロード", row.Name), parentFolder, async (job, token) =>
            {
                var doing = Loc.T("ダウンロード中");
                var estimate = new TransferEstimate();
                var clock = Stopwatch.StartNew();
                var pausedAtStart = job.PausedTime;
                var seenResumes = job.ResumeCount;
                var lastReport = DateTime.MinValue;
                var progressGate = new object();
                long maxDone = 0;
                void ReportProgress(long done, long knownTotal, bool force = false)
                {
                    lock (progressGate)
                    {
                        var now = DateTime.UtcNow;
                        if (!force && now - lastReport < TimeSpan.FromMilliseconds(100)) return;
                        lastReport = now;
                        if (done > maxDone) maxDone = done;
                        var reportedDone = maxDone;
                        var activeElapsed = clock.Elapsed - (job.PausedTime - pausedAtStart);
                        if (job.ResumeCount != seenResumes)
                        {
                            seenResumes = job.ResumeCount;
                            estimate.ResetWindow(activeElapsed, reportedDone);
                        }
                        else
                        {
                            estimate.Sample(activeElapsed, reportedDone);
                        }
                        var effectiveTotal = Math.Max(1, Math.Max(knownTotal, reportedDone));
                        var itemsDone = reportedDone >= effectiveTotal ? 1 : 0;
                        _host.Queue.Report(job, new TransferProgress(row.Name, reportedDone, effectiveTotal, estimate.BytesPerSecond, estimate.Remaining(effectiveTotal - reportedDone), itemsDone, 1), doing);
                    }
                }
                ReportProgress(0, total, force: true);
                extractedFile = await OpenedFiles.ExtractAsync(transferFs, row.Item, _windowId, job, (done, knownTotal) => ReportProgress(done, knownTotal), token).ConfigureAwait(false);
                ReportProgress(total, total, force: true);
                job.Made(location.Path, false);
                _host.Queue.Report(job, 100, Loc.T("ダウンロードしました"));
            }, location.FsId)
            {
                Kind = TransferKind.Download,
                Queued = false,
                Owned = owned,
                HasOpenWhenDoneOption = !isDemo,
                OpenWhenDone = true,
                OpenTargetKey = openKey,
                NotifiedTitle = Loc.F("{0} をダウンロード", TransferQueue.ItemCount(1)),
                IconName = row.Name,
                IconIsDirectory = false
            };
            _host.Queue.Enqueue(fallbackJob);
            TransferPlaces transferPlaces;
            if (isDemo)
            {
                var demoSource = parentFolder.Length == 0 ? Loc.T("デモドライブ") : $"{Loc.T("デモドライブ")}\\{parentFolder.Replace('/', '\\')}";
                transferPlaces = new TransferPlaces(demoSource, Loc.T("このPC"));
            }
            else
            {
                transferPlaces = new TransferPlaces(VaultOf(location.FsId) is { } openVault ? VaultPlace(openVault, parentFolder) : RootName(location.FsId), OpenedFiles.Folder);
            }
            _host.ShowTransfer(fallbackJob, transferPlaces);
            await fallbackJob.Finished;
            if (extractedFile is not null && (_closed || !StillUnlocked(location.FsId, lockCount)))
            {
                if (_closed) OpenedFiles.CleanUp(_windowId);
                else OpenedFiles.CleanUpVault(location.FsId);
                return;
            }
            if (fallbackJob.State == TransferState.Completed && extractedFile is not null)
            {
                if (isDemo)
                {
                    DemoVault.MarkDownloaded(location.Path, _windowId, extractedFile);
                    if (_pane.FsId == location.FsId)
                    {
                        ReadLocalStates(_pane);
                        UpdateStatus();
                    }
                    if (fallbackJob.OpenWhenDone)
                    {
                        StartFile(extractedFile);
                        _status.Text = Loc.F("「{0}」を閲覧専用（デモ）で開きました。", row.Name);
                    }
                }
                else if (fallbackJob.OpenWhenDone)
                {
                    StartFile(extractedFile);
                    _status.Text = Loc.F("「{0}」を読み取り専用で開きました。変更をドライブに残すには、PCへ保存して編集してからアップロードしてください。", row.Name);
                }
                else
                {
                    UpdateStatus();
                }
            }
            else if (!_closed)
            {
                UpdateStatus();
            }
        }
        finally
        {
            _openingTargets.Remove(openKey);
        }
    }

    private void Start(string file)
    {
        if (!SystemPrograms.TryResolveSafeLaunchTarget(file, out var target))
        {
            var message = SystemPrograms.IsInternetShortcutPath(file)
                ? Loc.T("安全のため、https:// 以外のインターネットショートカット（.url）は開けません。")
                : Loc.T("開けませんでした");
            Dialogs.Message(_closed ? null : this, Loc.T("ファイルを開けませんでした"), message);
            return;
        }
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            var message = string.IsNullOrWhiteSpace(error.Message) ? Loc.T("開けませんでした") : error.Message;
            Dialogs.Message(_closed ? null : this, Loc.T("ファイルを開けませんでした"), message);
        }
    }

    /// <summary>
    /// "エクスプローラーで開く": the folder shown here, opened in Windows Explorer (the vault's folder there, at the same
    /// place). A folder Windows Explorer has not shown yet (deep down, or just made here) may have no placeholder on this
    /// PC yet, so the way down is made first (<see cref="PrepareExplorerFolderAsync"/>).
    /// </summary>
    internal static bool UsesVirtualUsbForOpen(VaultProfile vault, bool hasExplorerProvider) =>
        CryptDrive.Windows.TrayApplication.EffectivelyUsesVirtualUsb(vault, hasExplorerProvider);

    private async Task OpenInWindowsExplorerAsync()
    {
        if (IsDemoVault(_pane.FsId)) { RequestDemoUpgrade(); return; }
        var fsId = _pane.FsId;
        var lockCount = LockCount(fsId);
        if (VaultOf(fsId) is not { } vault) return;
        var path = _pane.Path;
        if (UsesVirtualUsbForOpen(vault, _host.ProviderFor(vault.Id) is not null))
        {
            if (CryptDrive.Windows.DokanUsbDriveProvider.MountedLetterFor(vault.Id) is not { } usbLetter)
            {
                Dialogs.Message(this, Loc.T("まだ開けません"), Loc.T("Google ドライブに接続しています。数秒お待ちください…"));
                return;
            }
            var usbRoot = $"{char.ToUpperInvariant(usbLetter)}:\\";
            var sub = path.Replace('/', '\\').Trim('\\');
            var target = sub.Length == 0 ? usbRoot : Path.Combine(usbRoot, sub);
            var (rootReady, openFolder) = await Task.Run(() =>
            {
                if (!Directory.Exists(usbRoot)) return (false, usbRoot);
                return (true, Directory.Exists(target) ? target : usbRoot);
            });
            if (_closed || !StillUnlocked(fsId, lockCount)) return;
            if (!rootReady)
            {
                Dialogs.Message(this, Loc.T("まだ開けません"), Loc.T("Google ドライブに接続しています。数秒お待ちください…"));
                return;
            }
            try { AppIcon.OpenInExplorer(usbRoot, AppIcon.RelativeInside(usbRoot, openFolder)); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                Dialogs.Message(this, Loc.T("開けませんでした"), error.Message);
            }
            return;
        }
        if (vault.SyncFolder.Length == 0 || _host.ProviderFor(vault.Id) is not { } provider || !Directory.Exists(vault.SyncFolder))
        {
            // (only for the few seconds after unlocking, while Google Drive is being connected)
            Dialogs.Message(this, Loc.T("まだ開けません"), Loc.T("Google ドライブに接続しています。数秒お待ちください…"));
            return;
        }
        var folder = await PrepareExplorerFolderAsync(vault.SyncFolder, path, provider.RefreshDirectoryAsync);
        if (_closed || !StillUnlocked(fsId, lockCount)) return;
        // (not all the way down yet: asked for again soon, so a folder made a moment ago follows)
        if (!SamePath(folder, Path.Combine(vault.SyncFolder, path.Replace('/', '\\')))) provider.RefreshSoon();
        // (under the vault's own entry of the navigation pane: the vault's folder, and the path reached inside it)
        try { AppIcon.OpenInExplorer(vault.SyncFolder, AppIcon.RelativeInside(vault.SyncFolder, folder)); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Dialogs.Message(this, Loc.T("開けませんでした"), error.Message);
        }
    }

    private static bool SamePath(string a, string b) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Makes sure the folders from the vault's Explorer folder <paramref name="root"/> down to <paramref name="path"/> ('/'
    /// separated, "" for the top) are on this PC, one step at a time from the top: a step not there yet is looked for in
    /// its parent (listing a folder Windows has not filled yet asks the provider for its placeholders), and then asked
    /// of the vault (<paramref name="refresh"/>, the provider's <see cref="CloudFilesProvider.RefreshDirectoryAsync"/>,
    /// which makes the placeholders of a folder's items). Returns the deepest folder on the way that is there (the folder
    /// itself, or the nearest above it), worked out off the window's thread and within <paramref name="timeout"/>.
    /// </summary>
    internal static async Task<string> PrepareExplorerFolderAsync(string root, string path, Func<string, Task>? refresh, TimeSpan? timeout = null)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(part => part is "." or "..")) return root;
        var reached = root;
        var work = Task.Run(async () =>
        {
            var current = root;
            var relative = "";
            foreach (var part in parts)
            {
                var next = Path.Combine(current, part);
                if (!Directory.Exists(next))
                {
                    try { _ = Directory.EnumerateFileSystemEntries(current).Take(1).ToList(); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                if (!Directory.Exists(next) && refresh is not null)
                {
                    try { await refresh(relative); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
                    {
                        Console.Error.WriteLine($"Could not prepare {AppLog.Redacted(relative)} for Explorer: {AppLog.Describe(error)}");
                    }
                }
                if (!Directory.Exists(next)) break;
                current = next;
                relative = relative.Length == 0 ? part : relative + "/" + part;
                Volatile.Write(ref reached, current);
            }
        });
        await Task.WhenAny(work, Task.Delay(timeout ?? TimeSpan.FromSeconds(8)));
        return Volatile.Read(ref reached);
    }

    // ---------------------------------------------------------------- dragging

    private Point? _dragStart;
    private (ExplorerPane Pane, ExplorerLocation Location, PaneDisplayMode Mode)? _dragView;
    private ExplorerRow? _pressedSelected;

    private void WireDragAndDrop()
    {
        _list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragStart = null;
            _dragView = null;
            _pressedSelected = null;
            if (ItemsControl.ContainerFromElement(_list, e.OriginalSource as DependencyObject) is not ListViewItem { Content: ExplorerRow row } || row.IsGhost || row.IsEditing) return;
            // (an item's check box ticks that item alone, the others staying selected: it is not a press on the row)
            if (FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) is not null) return;
            _dragStart = e.GetPosition(_list);
            _dragView = (_pane, _pane.Location, ModeOf(_pane));
            // Pressing one of several selected items keeps them all selected (they may be dragged together), as Explorer does.
            if (_list.SelectedItems.Count > 1 && _list.SelectedItems.Contains(row) && Keyboard.Modifiers == ModifierKeys.None)
            {
                _pressedSelected = row;
                e.Handled = true;
                _list.Focus();
            }
        };
        _list.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (_pressedSelected is { } row
                && _dragView is { } upView
                && ReferenceEquals(upView.Pane, _pane) && upView.Location == _pane.Location && upView.Mode == ModeOf(_pane))
            {
                _list.SelectedItems.Clear();
                _list.SelectedItem = row;
            }
            _pressedSelected = null;
            _dragStart = null;
            _dragView = null;
        };
        _list.PreviewMouseMove += (_, e) =>
        {
            if (_dragStart is not { } start || _dragView is not { } dragView || e.LeftButton != MouseButtonState.Pressed || _band.IsMouseCaptured) return;
            if (!ReferenceEquals(dragView.Pane, _pane) || dragView.Location != _pane.Location || dragView.Mode != ModeOf(_pane))
            {
                _dragStart = null;
                _dragView = null;
                _pressedSelected = null;
                return;
            }
            var now = e.GetPosition(_list);
            if (Math.Abs(now.X - start.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(now.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _dragStart = null;
            _dragView = null;
            _pressedSelected = null;
            var rows = SelectedRows;
            if (rows.Count == 0) return;
            // What is dragged: the vault and its items, as they are now (a drop acts on these, whatever is shown then).
            var data = ItemsData(_pane.FsId, rows.Select(row => row.Path).ToList(), preferredEffect: null);
            // With the vault shown in Windows Explorer, their places there go too, as File Explorer drags them: dropped in a
            // File Explorer window or on the desktop, Windows may COPY them (Ctrl, or a plain drag where Windows copies:
            // "名前 - コピー.txt" into the folder they are in, a download elsewhere), never MOVE them: a move out of the
            // vault's folder makes the provider retire the vault's item before Windows has finished (Sol #1), so a drop
            // Windows would make a move is called off at the source (<see cref="ShellDropAllowed"/>: the "no" cursor, and
            // nothing happens). Nothing is deleted here for a drop made elsewhere, whatever DoDragDrop answers. Dropped in
            // an explorer window, the vault's own format is read first (moved, with Ctrl copied, both on the cloud's side),
            // as before.
            var dragPlaces = ExplorerPlacesNow(_pane.FsId, rows);
            if (dragPlaces is not var (places, isVirtualUsb))
            {
                DragDrop.DoDragDrop(_list, data, DragDropEffects.Move | DragDropEffects.Copy);
                return;
            }
            AddDragExplorerPlaces(data, places, isVirtualUsb);
            _dragFeedback = DragDropEffects.None;
            _dragModifiers = _feedbackModifiers = ModifiersOf(Keyboard.Modifiers);
            _list.GiveFeedback += OutsideFeedback;
            _list.QueryContinueDrag += OutsideDrop;
            try { DragDrop.DoDragDrop(_list, data, DragDropEffects.Move | DragDropEffects.Copy | DragDropEffects.Link); }
            finally
            {
                _list.GiveFeedback -= OutsideFeedback;
                _list.QueryContinueDrag -= OutsideDrop;
                s_dragOverExplorer = false;
            }
        };
        // The list itself: onto a folder row, that folder; elsewhere, the folder shown.
        AttachDropTarget(_list, () => _pane.Location, rowAware: true);
    }

    /// <summary>Whether the drag now is over an explorer window (any: they share one UI thread). Set by their drop targets, cleared on leaving.</summary>
    private static bool s_dragOverExplorer;

    /// <summary>The effect the target under this window's own drag answered last, and the keys held when it answered.</summary>
    private DragDropEffects _dragFeedback;
    private DragDropKeyStates _feedbackModifiers, _dragModifiers;

    private static DragDropKeyStates ModifiersOf(DragDropKeyStates keys) => keys & (DragDropKeyStates.ShiftKey | DragDropKeyStates.ControlKey | DragDropKeyStates.AltKey);

    private static DragDropKeyStates ModifiersOf(ModifierKeys keys) =>
        ((keys & ModifierKeys.Shift) != 0 ? DragDropKeyStates.ShiftKey : 0) | ((keys & ModifierKeys.Control) != 0 ? DragDropKeyStates.ControlKey : 0)
        | ((keys & ModifierKeys.Alt) != 0 ? DragDropKeyStates.AltKey : 0);

    /// <summary>
    /// Whether a drop of the explorer's own drag that is about to happen may go through: over an explorer window, always
    /// (the vault's own format is read there); outside them, only a drop Windows makes a copy of: the target's last answer
    /// (<paramref name="feedback"/>) holds no move, and Shift (Windows' "move") is not held without Ctrl (Ctrl+Shift: a
    /// shortcut). Windows is never handed a MOVE of the vault's items (B5).
    /// </summary>
    internal static bool ShellDropAllowed(bool overExplorer, DragDropEffects feedback, DragDropKeyStates keys) =>
        overExplorer || ((feedback & DragDropEffects.Move) == 0
            && ((keys & DragDropKeyStates.ShiftKey) == 0 || (keys & DragDropKeyStates.ControlKey) != 0));

    /// <summary>The explorer's own drag over something else than an explorer window: what Windows would move shows "no".</summary>
    private void OutsideFeedback(object sender, GiveFeedbackEventArgs e)
    {
        _dragFeedback = e.Effects;
        _feedbackModifiers = _dragModifiers;
        if (s_dragOverExplorer || (e.Effects & DragDropEffects.Move) == 0) return;
        Mouse.SetCursor(Cursors.No);
        e.UseDefaultCursors = false;
        e.Handled = true;
    }

    /// <summary>
    /// The explorer's own drag, as the button is let go: outside the explorer's windows, a drop Windows would make a move
    /// is called off (<see cref="ShellDropAllowed"/>), and so is one whose keys changed since the target last answered (it
    /// answered for other keys).
    /// </summary>
    private void OutsideDrop(object sender, QueryContinueDragEventArgs e)
    {
        if (e.EscapePressed) return;
        if ((e.KeyStates & DragDropKeyStates.LeftMouseButton) != 0)
        {
            _dragModifiers = ModifiersOf(e.KeyStates);
            return;
        }
        if (s_dragOverExplorer || (ShellDropAllowed(overExplorer: false, _dragFeedback, e.KeyStates) && ModifiersOf(e.KeyStates) == _feedbackModifiers)) return;
        e.Action = DragAction.Cancel;
        e.Handled = true;
    }

    /// <summary>Makes an element take drops: the vault's own items (moved on the cloud's side) or files of this PC (uploaded).</summary>
    private void AttachDropTarget(UIElement element, Func<ExplorerLocation> target, bool rowAware = false, ExplorerPane? targetTab = null)
    {
        element.AllowDrop = true;
        // Where a drop goes: onto a folder's row, that folder; elsewhere on the list, the folder shown. Search results
        // are no folder: only a folder's row among them takes a drop (dropped on the results themselves, the items
        // found would all move into the folder searched; Windows Explorer's results take no drop either).
        ExplorerLocation? Where(DragEventArgs e) =>
            rowAware && ItemsControl.ContainerFromElement(_list, e.OriginalSource as DependencyObject) is ListViewItem { Content: ExplorerRow { IsDirectory: true, IsGhost: false } row }
                ? new ExplorerLocation(_pane.FsId, row.Path)
                : rowAware && _pane.ShowsSearch ? null : target();
        void Over(object sender, DragEventArgs e)
        {
            s_dragOverExplorer = true;
            var where = Where(e);
            e.Effects = DropEffect(e, where);
            if (rowAware) _dropHighlight.Visibility = e.Effects == DragDropEffects.None ? Visibility.Collapsed : Visibility.Visible;
            if (sender is Control control && !rowAware) control.Opacity = e.Effects == DragDropEffects.None ? 1 : 0.7;
            e.Handled = true;
        }
        void Leave(object sender, DragEventArgs e)
        {
            s_dragOverExplorer = false;
            _draggedFiles = null;
            if (rowAware) _dropHighlight.Visibility = Visibility.Collapsed;
            if (sender is Control control && !rowAware) control.Opacity = 1;
        }
        element.DragEnter += Over;
        element.DragOver += Over;
        element.DragLeave += Leave;
        element.Drop += (sender, e) =>
        {
            // (what reaches the drag's source: never more than computed here. Its effect, from the classification below,
            // read before Leave lets the drag's files go)
            var where = Where(e);
            var effect = where is { } target ? DropEffect(e, target) : DragDropEffects.None;
            var classified = _draggedFiles;
            Leave(sender, e);
            e.Handled = true;
            // What OLE hands back to the drag's source (WPF starts it at AllowedEffects): nothing unless set below.
            e.Effects = DragDropEffects.None;
            if (where is null || effect == DragDropEffects.None) return;
            if (IsDemoVault(where.Value.FsId))
            {
                Dispatcher.BeginInvoke(() => { if (!_closed) RequestDemoUpgrade(); });
                return;
            }
            if (TryGetDroppedItems(e.Data) is string items)
            {
                if (ItemsOf(items) is not var (fsId, paths)) return;
                if (fsId != where.Value.FsId)
                {
                    // Dispatch modal off OLE IDropTarget::Drop so drag-source explorer.exe never RPC-freezes (P-08).
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!_closed) Dialogs.Message(this, Loc.T("別のドライブへは移動できません"), Loc.T("異なるドライブの間では移動できません。別のドライブへ移す場合は、一度PCに保存してからアップロードしてください。"));
                    });
                    return;
                }
                // (the source is this app's own drag, which reads nothing back)
                e.Effects = effect;
                var destinationPath = where.Value.Path;
                var copy = effect == DragDropEffects.Copy;
                Dispatcher.BeginInvoke(() => { if (!_closed) _ = DropItemsAsync(new VaultItemsRequest(fsId, paths, destinationPath), copy, targetTab); });
                return;
            }
            var files = classified is { } known && ReferenceEquals(known.Data, e.Data) ? known.Files : DroppedFiles(e.Data);
            if (files.Count > 0)
            {
                // NEVER Move: a source told MOVE deletes its originals (F-1). Files of this PC are deleted here, with receipts,
                // after the upload; the vault's own items move on the cloud's side. Told MOVE, File Explorer would delete the
                // files before they are read, or the placeholders (NOTIFY_DELETE: the vault's item retired while it is moved).
                e.Effects = ReportedFileDropEffect(e.AllowedEffects);
                var dropTarget = where.Value;
                var move = effect == DragDropEffects.Move;
                // (moved or copied as File Explorer decides it: dispatched next frame so OLE Drop returns immediately, P-08)
                Dispatcher.BeginInvoke(() => { if (!_closed) _ = DropFilesAsync(files, dropTarget, move, targetTab); });
            }
        };
    }

    /// <summary>
    /// What a drop of files (CF_HDROP) reports to its source: a copy where the source allows one, else nothing; never a
    /// move, whatever is done here (the source would delete its originals: the explorer does its own moving and its own
    /// verified deleting, F-1).
    /// </summary>
    internal static DragDropEffects ReportedFileDropEffect(DragDropEffects allowed) =>
        (allowed & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.None;

    /// <summary>The files and folders a drop carries (CF_HDROP), as full paths; empty for none.</summary>
    private static IReadOnlyList<string> DroppedFiles(IDataObject data)
    {
        try
        {
            return data.GetData(DataFormats.FileDrop) is string[] files
                ? files.Where(path => path.Length > 0).Select(path => Path.GetFullPath(path).TrimEnd('\\')).ToList()
                : [];
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or System.Runtime.InteropServices.ExternalException)
        {
            Console.Error.WriteLine($"Could not read what was dropped: {error.GetType().Name}");
            return [];
        }
    }

    private static string? TryGetDroppedItems(IDataObject data)
    {
        try { return data.GetData(ItemsFormat) as string; }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException or NotSupportedException) { return null; }
    }

    private static bool TryHasFileDrop(IDataObject data)
    {
        try { return data.GetDataPresent(DataFormats.FileDrop); }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>
    /// The files of the drag over the window now, read and placed in the vaults once for it (DragOver asks many times a
    /// second: each time only strings are compared, F-7).
    /// </summary>
    private (IDataObject Data, IReadOnlyList<string> Files, IReadOnlyList<(string? VaultId, string Path)> Classified)? _draggedFiles;

    /// <summary>
    /// What a drop of the drag onto <paramref name="target"/> does, as offered while it is over it and as done when it is
    /// dropped: only what the drag's source allows (a copy-only source is never uploaded and then deleted, F-5).
    /// </summary>
    private DragDropEffects DropEffect(DragEventArgs e, ExplorerLocation? target)
    {
        if (target is not { } where || where.FsId.Length == 0
            || (!_fileSystems.ContainsKey(where.FsId) && !(VaultOf(where.FsId) is not null && NativeUnlock.HasKeyInMemory(where.FsId))))
            return DragDropEffects.None;
        DragDropEffects effect;
        if (TryGetDroppedItems(e.Data) is string items) effect = ItemsOf(items) is null ? DragDropEffects.None : ItemsDropEffect(items, where, e.KeyStates);
        else if (!TryHasFileDrop(e.Data)) return DragDropEffects.None;
        else
        {
            if (_draggedFiles is not { } known || !ReferenceEquals(known.Data, e.Data))
            {
                var files = DroppedFiles(e.Data);
                _draggedFiles = known = (e.Data, files, ClassifyFiles(files, _settings.Vaults, id => _host.ProviderFor(id) is not null));
            }
            effect = FileDropEffect(known.Classified, where, e.KeyStates);
        }
        // (what the source does not allow is not offered)
        return (effect & e.AllowedEffects) != 0 ? effect : DragDropEffects.None;
    }

    /// <summary>
    /// What a drop of a vault's items dragged in an explorer window (<paramref name="items"/>: its format) onto
    /// <paramref name="where"/> does: moved, with Ctrl copied (both on the cloud's side). Onto itself, or into its own folder
    /// or one inside it, nothing (copied into the folder it is in, with Ctrl, it gets a name of its own as in Explorer).
    /// </summary>
    internal static DragDropEffects ItemsDropEffect(string items, ExplorerLocation where, DragDropKeyStates keys)
    {
        var lines = items.Split('\n');
        var copy = (keys & DragDropKeyStates.ControlKey) != 0;
        if (lines[0] == where.FsId && lines.Skip(1).Any(path => where.Path == path || where.Path.StartsWith(path + "/", StringComparison.Ordinal))) return DragDropEffects.None;
        if (!copy && lines[0] == where.FsId && lines.Skip(1).All(path => VaultPaths.Parent(path) == where.Path)) return DragDropEffects.None;
        return copy ? DragDropEffects.Copy : DragDropEffects.Move;
    }

    /// <summary>
    /// The places of <paramref name="rows"/> in the vault's Windows Explorer folder for a drag starting now, without
    /// waiting (a drag starts at once): only while the vault is shown there and connected, and each item's place was
    /// already looked at on this PC (its "状態" read, so its folder is filled in and looking again costs nothing) and is
    /// there. Null otherwise, and for more than <see cref="MaxDragPlaces"/> items (the shell parses each place as the drag
    /// starts, on the window's thread, F-7): the drag carries the vault's own format only, as before (dropped in Windows
    /// Explorer, nothing happens).
    /// </summary>
    /// <summary>
    /// Attaches drag-out shell paths to <paramref name="data"/>: virtual USB drives carry <c>CF_HDROP</c> only
    /// (<c>ids: null</c>) so starting a drag never invokes synchronous <c>ILCreateFromPathW</c> / network I/O on the UI thread.
    /// </summary>
    internal static void AddDragExplorerPlaces(DataObject data, IReadOnlyList<string> places, bool isVirtualUsb)
    {
        if (isVirtualUsb) AddExplorerPlaces(data, places, ids: null, preferredEffect: null);
        else AddExplorerPlaces(data, places, preferredEffect: null);
    }

    private (IReadOnlyList<string> Places, bool IsVirtualUsb)? ExplorerPlacesNow(string fsId, IReadOnlyList<ExplorerRow> rows)
    {
        if (rows.Count == 0 || rows.Count > MaxDragPlaces) return null;
        if (ExplorerFolderFor(fsId) is var (vault, _))
        {
            var places = new List<string>(rows.Count);
            foreach (var row in rows)
            {
                if (row.IsGhost || LocalPlace(vault, row.Path) is not { } place || !_localStates.ContainsKey(place)) return null;
                if (row.IsDirectory ? !Directory.Exists(place) : !File.Exists(place)) return null;
                places.Add(place);
            }
            return (places, false);
        }
        if (VaultOf(fsId) is { } usbVault && rows.All(row => !row.IsGhost)
            && TryResolveMountedUsbPlaces(usbVault, rows.Select(row => row.Path).ToList()) is { } usbPlaces)
            return (usbPlaces, true);
        return null;
    }

    /// <summary>The most items a drag hands Windows as places of the vault's Windows Explorer folder.</summary>
    internal const int MaxDragPlaces = 256;

    // ---------------------------------------------------------------- the selection rectangle

    private enum BandSelectionStage { Idle, ClickPending, Dragging }

    private Point _bandStart;
    private readonly HashSet<ExplorerRow> _bandInitialSelection = [];
    private BandSelectionStage _bandStage = BandSelectionStage.Idle;

    private void BeginBandState(bool ctrl)
    {
        var additive = ctrl || _settings.ExplorerItemCheckBoxes;
        _bandStage = BandSelectionStage.ClickPending;
        _bandInitialSelection.Clear();
        if (additive)
        {
            foreach (var row in _list.SelectedItems.OfType<ExplorerRow>().Where(r => !r.IsGhost))
                _bandInitialSelection.Add(row);
        }
        else
        {
            _list.SelectedItems.Clear();
        }
    }

    private void FinishBandSelection(bool ctrl)
    {
        if (_bandStage != BandSelectionStage.Dragging && _settings.ExplorerItemCheckBoxes && !ctrl)
            _list.SelectedItems.Clear();
    }

    /// <summary>
    /// The list's item viewport in <see cref="_band"/> coordinates (below the column headers in Details view and inside
    /// any scroll bars), matching Windows 11 File Explorer so the rubber-band frame never overflows into other panes.
    /// </summary>
    internal Rect BandBounds()
    {
        if (FindAncestor<ScrollContentPresenter>(FindChild<ItemsPresenter>(_list)) is { ActualWidth: > 0, ActualHeight: > 0 } presenter
            && RowBounds(presenter, _band) is { Width: > 0, Height: > 0 } bounds)
            return bounds;
        return new Rect(0, 0, Math.Max(0, _band.ActualWidth), Math.Max(0, _band.ActualHeight));
    }

    private static Point ClampToBand(Point point, Rect bounds) =>
        new(Math.Clamp(point.X, bounds.Left, bounds.Right), Math.Clamp(point.Y, bounds.Top, bounds.Bottom));

    private void StartBand(Point position, bool ctrl)
    {
        _bandStart = ClampToBand(position, BandBounds());
        BeginBandState(ctrl);
        Canvas.SetLeft(_bandRectangle, _bandStart.X);
        Canvas.SetTop(_bandRectangle, _bandStart.Y);
        _bandRectangle.Width = 0;
        _bandRectangle.Height = 0;
        _bandRectangle.Visibility = Visibility.Visible;
        _band.IsHitTestVisible = true;
    }

    private void MoveBand(Point position)
    {
        var now = ClampToBand(position, BandBounds());
        var rectangle = new Rect(_bandStart, now);
        Canvas.SetLeft(_bandRectangle, rectangle.X);
        Canvas.SetTop(_bandRectangle, rectangle.Y);
        _bandRectangle.Width = rectangle.Width;
        _bandRectangle.Height = rectangle.Height;
        if (_bandStage == BandSelectionStage.Dragging || rectangle.Width >= 2 || rectangle.Height >= 2)
        {
            _bandStage = BandSelectionStage.Dragging;
            SelectInBand(rectangle);
        }
    }

    private void WireRubberBand()
    {
        _list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount > 1 || !StartsBand(e.OriginalSource as DependencyObject)) return;
            CommitRename();
            var ctrl = ((ModifiersForTesting?.Invoke() ?? Keyboard.Modifiers) & ModifierKeys.Control) != 0;
            StartBand(e.GetPosition(_band), ctrl);
            if (!_band.CaptureMouse())
            {
                EndBand();
                return;
            }
            _list.Focus();
            e.Handled = true;
        };
        _band.MouseMove += (_, e) =>
        {
            if (!_band.IsMouseCaptured) return;
            MoveBand(e.GetPosition(_band));
        };
        _band.MouseLeftButtonUp += (_, _) =>
        {
            var ctrl = ((ModifiersForTesting?.Invoke() ?? Keyboard.Modifiers) & ModifierKeys.Control) != 0;
            FinishBandSelection(ctrl);
            EndBand();
        };
        _band.LostMouseCapture += (_, _) => EndBand();
    }

    /// <summary>
    /// Whether a press on the list starts the selection rectangle: on its empty space (beside, between or below the
    /// items, in every view), never on an item, the column headers (their parting lines, the space after the last one:
    /// a press there drew the blue rectangle over the headers), a scroll bar or a check box.
    /// </summary>
    private bool StartsBand(DependencyObject? source) =>
        source is not null && ItemsControl.ContainerFromElement(_list, source) is not ListViewItem && !StartsNoBand(source);

    /// <summary>
    /// The items the selection rectangle (on its layer's coordinates) meets are selected, the others not (items captured in
    /// <see cref="_bandInitialSelection"/> when Ctrl is held or item check boxes are enabled stay selected while items added
    /// mid-drag unselect if the rectangle shrinks away from them).
    /// </summary>
    private void SelectInBand(Rect rectangle, IReadOnlySet<ExplorerRow>? preserved = null)
    {
        var keep = preserved ?? _bandInitialSelection;
        var viewport = BandBounds();
        var clipToViewport = viewport is { Width: > 0, Height: > 0 };
        foreach (var row in _pane.Rows)
        {
            // (an item drawn: laid out and not collapsed, whether or not it is scrolled into sight)
            if (row.IsGhost || _list.ItemContainerGenerator.ContainerFromItem(row) is not ListViewItem { Visibility: Visibility.Visible, ActualWidth: > 0 } container) continue;
            if (RowBounds(container, _band) is not { } bounds) continue;
            var visible = !clipToViewport || (bounds.Right > viewport.Left && bounds.Left < viewport.Right && bounds.Bottom > viewport.Top && bounds.Top < viewport.Bottom);
            var inside = visible && bounds.IntersectsWith(rectangle);
            var shouldSelect = inside || keep.Contains(row);
            if (shouldSelect && !container.IsSelected) _list.SelectedItems.Add(row);
            else if (!shouldSelect && container.IsSelected) _list.SelectedItems.Remove(row);
        }
    }

    /// <summary>
    /// A press that never starts the selection rectangle: on the column headers (a header, its edge that resizes it, the
    /// row they are in and the space after the last one), a scroll bar, or a check box.
    /// </summary>
    internal static bool StartsNoBand(DependencyObject? source) =>
        FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(source) is not null ||
        FindAncestor<GridViewColumnHeader>(source) is not null ||
        FindAncestor<GridViewHeaderRowPresenter>(source) is not null ||
        FindAncestor<System.Windows.Controls.Primitives.Thumb>(source) is not null ||
        FindAncestor<CheckBox>(source) is not null;

    /// <summary>
    /// Where a row is on the selection rectangle's layer. The layer lies over the list (beside it in the tree, not
    /// around it), so the row is placed through their common ancestor (<see cref="Visual.TransformToVisual"/>):
    /// <see cref="Visual.TransformToAncestor"/> threw "指定された Visual は、この Visual の先祖ではありません" at the first
    /// move of every drag started on the list's empty space while it had rows. Null for a row not in the window now.
    /// </summary>
    internal static Rect? RowBounds(FrameworkElement row, Visual layer)
    {
        try { return row.TransformToVisual(layer).TransformBounds(new Rect(0, 0, row.ActualWidth, row.ActualHeight)); }
        catch (InvalidOperationException) { return null; }
    }

    private void EndBand()
    {
        if (_band.IsMouseCaptured) _band.ReleaseMouseCapture();
        _bandRectangle.Visibility = Visibility.Collapsed;
        _band.IsHitTestVisible = false;
        _bandInitialSelection.Clear();
        _bandStage = BandSelectionStage.Idle;
    }

    // ---------------------------------------------------------------- helpers

    private static bool IsExpected(Exception error) =>
        error is IOException or HttpRequestException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or System.Security.Cryptography.CryptographicException or TaskCanceledException;

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null and not T) element = element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        return element as T;
    }

    private static T? FindChild<T>(DependencyObject parent, string? name = null) where T : FrameworkElement
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T found && (name is null || found.Name == name)) return found;
            if (FindChild<T>(child, name) is { } deeper) return deeper;
        }
        return null;
    }
    /// <summary>Reads and validates a <c>.url</c> file from the drive, returning a safe <c>https://</c> URL or null.</summary>
    internal static async Task<string?> TryReadSafeInternetShortcutUrlAsync(IVaultFileSystem fileSystem, string path, long size, string? expectedVersion, CancellationToken token)
    {
        const int maxBytes = 8192;
        if (Vault.DriveNameCodec.HasAlternateDataStream(path) || size is <= 0 or > maxBytes) return null;
        await using var stream = await fileSystem.OpenReadAsync(path, expectedVersion, token);
        var buffer = new byte[maxBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token);
            if (read == 0) break;
            total += read;
        }
        if (total is <= 0 or > maxBytes) return null;
        return Vault.DriveNameCodec.TryParseInternetShortcutHttpsUrl(buffer.AsSpan(0, total));
    }

    /// <summary>Extracts a validated HTTPS URL from a Windows <c>.url</c> Internet Shortcut file; returns null for non-HTTPS or malformed input.</summary>
    internal static string? TryParseInternetShortcutHttpsUrl(string content) =>
        Vault.DriveNameCodec.TryParseInternetShortcutHttpsUrl(content);
}

/// <summary>
/// Read-only temporary copies of files opened from PlainDrive's explorer when the drive is not mounted in Windows Explorer.
/// </summary>
internal static class OpenedFiles
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> RelativePaths = new(StringComparer.OrdinalIgnoreCase);

    public static string Folder => Path.Combine(AppSettings.SandboxFolder ?? Path.GetTempPath(), AppBrand.TempOpenFolderName);

    private static string NormalizeRelative(string path) => path.Replace('\\', '/').Trim('/');

    /// <summary>A window's or a vault's id as a folder name (letters, digits and '-' only: never a path of its own).</summary>
    private static string Safe(string id) => id.Length == 0 ? "_" : string.Concat(id.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_'));

    /// <param name="owner">The window that opens the file (its copies go when it closes).</param>
    public static Task<string> ExtractAsync(IVaultFileSystem fileSystem, VaultFsItem item, string owner) =>
        ExtractAsync(fileSystem, item, owner, job: null, onProgress: null, token: CancellationToken.None);

    /// <summary>Extracts a read-only temporary copy in 1 MiB chunks with optional pause/cancel and byte progress reporting.</summary>
    public static async Task<string> ExtractAsync(IVaultFileSystem fileSystem, VaultFsItem item, string owner, TransferJob? job, Action<long, long>? onProgress, CancellationToken token)
    {
        if (string.IsNullOrEmpty(item.Name) || !Vault.DriveNameCodec.IsSafeName(item.Name))
            throw new IOException($"Unsafe filename cannot be extracted: '{item.Name}'.");
        var folderPath = Path.Combine(Folder, Safe(owner), Safe(fileSystem.FsId), Guid.NewGuid().ToString("N")[..12]);
        var canonicalFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)) + Path.DirectorySeparatorChar;
        var file = Path.GetFullPath(Path.Combine(folderPath, item.Name));
        if (!file.StartsWith(canonicalFolder, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Resolved extraction path escapes temporary folder: '{item.Name}'.");
        Directory.CreateDirectory(Folder);
        var folder = Directory.CreateDirectory(folderPath).FullName;
        try
        {
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            await using (var input = await fileSystem.OpenReadAsync(item.Path, item.Version, token))
            {
                var expected = input.Length;
                var buffer = new byte[1 << 20];
                long copied = 0;
                try
                {
                    while (true)
                    {
                        if (job is not null) await job.WaitIfPausedAsync(token);
                        var read = await input.ReadAsync(buffer, token);
                        if (read == 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), token);
                        copied += read;
                        onProgress?.Invoke(copied, expected);
                    }
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer); }
                // (in every build: the copy is the whole of the one revision that was opened, or it is not left there)
                if (output.Length != expected) throw new Vault.StorageFileChangedException(item.Path);
            }
            if (Vault.VaultStorage.TryNormalizeFileTimeUtc(item.ModifiedUtc) is { } modifiedUtc)
            {
                try { File.SetLastWriteTimeUtc(file, modifiedUtc); }
                catch (Exception error) when (error is ArgumentOutOfRangeException or IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not set timestamp on opened copy: {AppLog.Describe(error)}");
                }
            }
            File.SetAttributes(file, FileAttributes.ReadOnly);
        }
        catch
        {
            DeleteTree(folder);
            throw;
        }
        RelativePaths[file] = NormalizeRelative(item.Path);
        return file;
    }

    /// <summary>Deletes everything that was opened, of every window (CryptDrive starts: what an earlier run left).</summary>
    public static void CleanUp() => DeleteTree(Folder);

    /// <summary>Deletes what <paramref name="owner"/> (a window) opened: the window closed.</summary>
    public static void CleanUp(string owner) => DeleteTree(Path.Combine(Folder, Safe(owner)));

    /// <summary>Deletes what was opened of one vault, in every window: the vault was locked.</summary>
    public static void CleanUpVault(string vaultId)
    {
        if (!Directory.Exists(Folder)) return;
        try
        {
            foreach (var window in Directory.EnumerateDirectories(Folder)) DeleteTree(Path.Combine(window, Safe(vaultId)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not look for opened copies: {AppLog.Describe(error)}"); }
    }

    /// <summary>
    /// Checks whether any extracted temp copy for <paramref name="vaultId"/> (optionally matching
    /// <paramref name="vaultRelativePath"/> or a descendant under that folder) is currently open in another app.
    /// </summary>
    public static FileInUseInfo? FindInUseForVault(string vaultId, string? vaultRelativePath = null)
    {
        if (string.IsNullOrEmpty(vaultId) || !Directory.Exists(Folder)) return null;
        var safeVault = Safe(vaultId);
        var target = string.IsNullOrWhiteSpace(vaultRelativePath) ? null : NormalizeRelative(vaultRelativePath);
        var targetPrefix = target is null ? null : target + "/";
        try
        {
            foreach (var window in Directory.EnumerateDirectories(Folder))
            {
                var vaultDir = Path.Combine(window, safeVault);
                if (!Directory.Exists(vaultDir)) continue;
                if (target is null)
                {
                    if (VaultFilesInUse.FindInDirectory(vaultDir, []) is { } open) return open;
                    continue;
                }
                foreach (var copyDir in Directory.EnumerateDirectories(vaultDir))
                {
                    foreach (var candidate in Directory.EnumerateFiles(copyDir))
                    {
                        var fullCandidate = Path.GetFullPath(candidate);
                        if (RelativePaths.TryGetValue(fullCandidate, out var recorded))
                        {
                            if (!string.Equals(recorded, target, StringComparison.OrdinalIgnoreCase) &&
                                !recorded.StartsWith(targetPrefix!, StringComparison.OrdinalIgnoreCase))
                                continue;
                        }
                        // If RelativePaths has no entry (e.g. extracted before an app restart while still held open),
                        // fail closed by probing whether the leftover temp file is still locked by an external app.
                        if (VaultFilesInUse.FindInFile(candidate) is { } open) return open;
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// Deletes the copies in a folder of CryptDrive's own (files still open in a program stay until the next time), and
    /// the folders left empty. Links are not followed, and no folder is deleted with what it holds
    /// (<see cref="LocalCleanup"/>).
    /// </summary>
    private static void DeleteTree(string root)
    {
        if (!Directory.Exists(root)) return;
        var folders = LocalCleanup.FoldersOf(root);
        foreach (var folder in folders)
        {
            try
            {
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
                {
                    try
                    {
                        if (file.LinkTarget is null && file.IsReadOnly) file.IsReadOnly = false;
                        file.Delete();
                        RelativePaths.TryRemove(Path.GetFullPath(file.FullName), out _);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not delete an opened copy yet: {AppLog.Describe(error)}"); }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not delete an opened copy yet: {AppLog.Describe(error)}"); }
        }
        // (the top folder itself stays for the next file; everything of this root goes)
        LocalCleanup.RemoveEmptyFolders(root == Folder ? folders.Where(folder => !string.Equals(folder, Path.GetFullPath(Folder), StringComparison.OrdinalIgnoreCase)) : folders);
    }
}
