#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CryptDrive.Crypto;
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Microsoft.Win32;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Full-stack GUI &amp; UI-to-backend glue verification suite directly exercising real WPF STA controls,
/// OS clipboard sequence guards, settings synchronization, TransferStatusWindow, tray tooltip priority derivation,
/// TransferQueue + LocalCleanup receipt protection, GoogleAuth PKCE/state/HTML escaping,
/// GoogleAccounts 401 vs 503 separation, DurableFile atomic persistence, DataProtection DPAPI tamper fail-closed,
/// built-in sabotage self-certification, and out-of-process isolated sandbox PlainDrive.exe smoke.
/// </summary>
[Collection(LanguageCollection.Name)]
[MeaningfulVerification(VerificationTier.Gate, zone: "Z4_GuiVisualAndInteractiveGlue")]
public sealed class FullStackGuiAndGlueVerificationTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "fullstack-gui-glue-" + Guid.NewGuid().ToString("N")[..8]);

    public FullStackGuiAndGlueVerificationTests()
    {
        Directory.CreateDirectory(_root);
        Loc.SetForTesting(Loc.Source);
    }

    public void Dispose()
    {
        AppSettings.PathForTesting.Value = null;
        GoogleAccount.SignedInForTesting.Value = null;
        GoogleAuth.ClientFileForTesting.Value = null;
        GoogleAuth.TokenFileForTesting.Value = null;
        GoogleAccounts.ForTesting.Value = null;
        StoreLicense.LicensedForTesting.Value = null;
        Dialogs.ShowForTesting = null;
        Loc.SetForTesting(Loc.Source);
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private void UseSettings(AppSettings settings)
    {
        AppSettings.PathForTesting.Value = Path.Combine(_root, "settings-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        GoogleAccount.SignedInForTesting.Value = "someone@example.com";
        StoreLicense.LicensedForTesting.Value = true;
        settings.Save();
    }

    private static VaultExplorerWindow NewExplorer(ExplorerHost? host = null, string? vaultId = null)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        host ??= new ExplorerHost
        {
            Queue = new TransferQueue(Dispatcher.CurrentDispatcher),
            ShowTransfer = (_, _) => { },
            ProviderFor = _ => null,
            OpenSettings = _ => { }
        };
        return new VaultExplorerWindow(host, vaultId) { ThemeMode = ThemeMode.Light, ShowActivated = false };
    }

    private static void Layout(VaultExplorerWindow window)
    {
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight));
        content.Arrange(new Rect(0, 0, VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight));
        content.UpdateLayout();
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        if (condition()) return;
        var frame = new DispatcherFrame();
        var check = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Background, (_, _) =>
        {
            if (condition()) frame.Continue = false;
        }, Dispatcher.CurrentDispatcher);
        var limit = new DispatcherTimer(timeout, DispatcherPriority.Normal, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
        check.Stop();
        limit.Stop();
    }

    private static Rect InsetItemRect(ListView list, ExplorerRow row)
    {
        var item = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(row));
        var bounds = item.TransformToVisual(list).TransformBounds(new Rect(0, 0, item.ActualWidth, item.ActualHeight));
        return new Rect(bounds.X + 4, bounds.Y + 4, Math.Max(4, bounds.Width - 8), Math.Max(4, bounds.Height - 8));
    }

    private static IReadOnlyList<string> SelectedNames(ListView list) =>
        list.SelectedItems.Cast<ExplorerRow>().Select(row => row.Name).Order(StringComparer.Ordinal).ToList();

    private static T? FindByAutomationId<T>(DependencyObject root, string id) where T : DependencyObject
    {
        if (root is T match && AutomationProperties.GetAutomationId(root) == id) return match;
        if (root is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                if (FindByAutomationId<T>(VisualTreeHelper.GetChild(root, i), id) is { } found) return found;
        }
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            if (FindByAutomationId<T>(child, id) is { } found) return found;
        return null;
    }

    private static void SetFileSystem(VaultExplorerWindow window, string fsId, IVaultFileSystem fs)
    {
        var dict = (Dictionary<string, IVaultFileSystem>)typeof(VaultExplorerWindow)
            .GetField("_fileSystems", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
        dict[fsId] = fs;
    }

    private static bool BandStartsAt(VaultExplorerWindow window, Point pointInList)
    {
        var hit = VisualTreeHelper.HitTest(window.ListForTesting, pointInList)?.VisualHit;
        var startsBand = typeof(VaultExplorerWindow).GetMethod("StartsBand", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (bool)startsBand.Invoke(window, [hit])!;
    }

    private static void SwitchToTab(VaultExplorerWindow window, int index)
    {
        var tabs = (List<ExplorerPane>)typeof(VaultExplorerWindow)
            .GetField("_tabs", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
        var switchTo = typeof(VaultExplorerWindow).GetMethod("SwitchTo", BindingFlags.NonPublic | BindingFlags.Instance)!;
        switchTo.Invoke(window, [tabs[index], false]);
    }

    // =========================================================================
    // Verification Oracles (shared by live tests & sabotage self-certification)
    // =========================================================================

    private static void VerifyRubberBandSelectionOracle(
        IReadOnlyList<string> expectedNames,
        IReadOnlyList<string> actualNames,
        string context)
    {
        if (!expectedNames.SequenceEqual(actualNames, StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"[{context}] Rubber-band selection mismatch: expected [{string.Join(", ", expectedNames)}], got [{string.Join(", ", actualNames)}].");
    }

    private static void VerifyFocusGuardOracle(
        bool eventHandled,
        int deleteTriggeredCount,
        bool inlineRenameStarted,
        string focusTarget)
    {
        if (eventHandled || deleteTriggeredCount > 0 || inlineRenameStarted)
            throw new InvalidOperationException(
                $"[{focusTarget}] Focus guard broken: handled={eventHandled}, deletes={deleteTriggeredCount}, rename={inlineRenameStarted}.");
    }

    private static void VerifyLocalFilePreservedWithoutVerifiedReceiptOracle(
        bool fileStillExists,
        string? actualContent,
        string expectedContent,
        string context)
    {
        if (!fileStillExists || !string.Equals(actualContent, expectedContent, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"[{context}] Unverified local file was deleted or corrupted: exists={fileStillExists}, content={actualContent ?? "<null>"}.");
    }

    private static void VerifyTransient503DoesNotDemoteAccountOracle(
        GoogleAccountState actualState,
        string context)
    {
        if (actualState != GoogleAccountState.Active)
            throw new InvalidOperationException(
                $"[{context}] Transient 503 falsely disconnected/demoted account to {actualState}.");
    }

    private static void VerifyTrayTooltipPriorityOracle(
        string actualStatus,
        string expectedStatus,
        string context)
    {
        if (!string.Equals(actualStatus, expectedStatus, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"[{context}] Tray tooltip priority mismatch: expected '{expectedStatus}', got '{actualStatus}'.");
    }

    // =========================================================================
    // 1. Real STA VaultExplorerWindow: BandSelectionStage, Rubber-Band,
    //    Full-List Gutter (A09), Viewport Clamping, and Tab Selection Isolation
    // =========================================================================

    [Fact]
    public void Explorer_rubber_band_full_stack_checkboxes_shrink_clamp_full_list_gutter_and_tab_isolation()
    {
        var bandEnum = typeof(VaultExplorerWindow).GetNestedType("BandSelectionStage", BindingFlags.NonPublic);
        Assert.NotNull(bandEnum);
        Assert.Equal(["Idle", "ClickPending", "Dragging"], Enum.GetNames(bandEnum!));

        UseSettings(new AppSettings { ExplorerItemCheckBoxes = true });
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var window = NewExplorer();
            try
            {
                window.ShowItemsForTesting(Enumerable.Range(1, 5).Select(i => new VaultFsItem($"f{i}.txt", $"f{i}.txt", false, i * 10, DateTime.UtcNow)));
                Layout(window);
                var list = window.ListForTesting;
                var rows = window.RowsForTesting;

                // Additive marquee + mid-drag shrink with ExplorerItemCheckBoxes = true
                window.SelectForTesting([rows[0]]);
                var r1 = InsetItemRect(list, rows[1]);
                var r2 = InsetItemRect(list, rows[2]);
                window.DragBandForTesting([Rect.Union(r1, r2), r1]);
                VerifyRubberBandSelectionOracle(["f1.txt", "f2.txt"], SelectedNames(list), "checkboxes-shrink");

                // Ctrl + blank click preserves; plain blank click clears
                window.DragBandForTesting([], ctrl: true);
                VerifyRubberBandSelectionOracle(["f1.txt", "f2.txt"], SelectedNames(list), "checkboxes-ctrl-blank");
                window.DragBandForTesting([], ctrl: false);
                VerifyRubberBandSelectionOracle([], SelectedNames(list), "checkboxes-plain-blank");

                // ExplorerItemCheckBoxes = false replaces selection
                window.SetViewForTesting(s => s with { ExplorerItemCheckBoxes = false });
                Layout(window);
                rows = window.RowsForTesting;
                window.SelectForTesting([rows[0]]);
                window.BandForTesting(InsetItemRect(list, rows[3]));
                VerifyRubberBandSelectionOracle(["f4.txt"], SelectedNames(list), "checkboxes-off-replace");

                // Viewport clamp in Details & LargeIcons
                Assert.True(window.BandClipToBoundsForTesting);
                foreach (var mode in new[] { "Details", "LargeIcons" })
                {
                    window.SetViewForTesting(s => s with { ExplorerViewMode = mode });
                    Layout(window);
                    var bounds = window.BandBounds();
                    Assert.True(bounds.Width > 0 && bounds.Height > 0);
                    var start = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                    var clampedTl = window.DragBandFrameForTesting(start, new Point(-300, -300));
                    var clampedBr = window.DragBandFrameForTesting(start, new Point(list.ActualWidth + 300, list.ActualHeight + 300));
                    Assert.Equal(bounds.Left, clampedTl.Left, precision: 3);
                    Assert.Equal(bounds.Top, clampedTl.Top, precision: 3);
                    Assert.Equal(bounds.Right, clampedBr.Right, precision: 3);
                    Assert.Equal(bounds.Bottom, clampedBr.Bottom, precision: 3);
                }

                // A09: Full Details list (45 rows overflowing viewport height) must still expose right & bottom gutter
                window.SetViewForTesting(s => s with { ExplorerViewMode = "Details" });
                window.ShowItemsForTesting(Enumerable.Range(1, 45).Select(i => new VaultFsItem($"row-{i:D2}.txt", $"row-{i:D2}.txt", false, i * 100, DateTime.UtcNow)));
                Layout(window);
                Assert.True(list.Padding.Right >= 16, $"Expected right gutter padding >= 16, got {list.Padding.Right}");
                Assert.True(list.Padding.Bottom >= 20, $"Expected bottom gutter padding >= 20, got {list.Padding.Bottom}");
                var fullBounds = window.BandBounds();
                var firstContainer = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(window.RowsForTesting[0]));
                var rowRect = firstContainer.TransformToVisual(list).TransformBounds(new Rect(0, 0, firstContainer.ActualWidth, firstContainer.ActualHeight));
                var rightGutterPoint = new Point(fullBounds.Right + (list.Padding.Right / 2.0), rowRect.Top + (rowRect.Height / 2.0));
                Assert.True(BandStartsAt(window, rightGutterPoint),
                    $"A09: Right gutter at ({rightGutterPoint.X:F1}, {rightGutterPoint.Y:F1}) must start rubber-band even when 45 rows fill Details view.");
                var bottomGutterPoint = new Point(fullBounds.Left + 40, fullBounds.Bottom + (list.Padding.Bottom / 2.0));
                Assert.True(BandStartsAt(window, bottomGutterPoint),
                    $"A09: Bottom gutter at ({bottomGutterPoint.X:F1}, {bottomGutterPoint.Y:F1}) must start rubber-band even when 45 rows fill Details view.");
                var insideFirstRow = firstContainer.TranslatePoint(new Point(24, firstContainer.ActualHeight / 2), list);
                Assert.False(BandStartsAt(window, insideFirstRow), "Clicking directly on a row must not start rubber-band.");

                // Tab switch selection non-leakage
                window.SelectForTesting([window.RowsForTesting[0], window.RowsForTesting[1]]);
                Assert.Equal(2, list.SelectedItems.Count);
                using var source = new HwndSource(new HwndSourceParameters("tab-switch-test"));
                window.ModifiersForTesting = () => ModifierKeys.Control;
                window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.T) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                window.ModifiersForTesting = null;
                Assert.Equal(2, window.PanesForTesting.Count);
                SwitchToTab(window, 1);
                Layout(window);
                VerifyRubberBandSelectionOracle([], SelectedNames(list), "tab-switch-isolation");
            }
            finally { window.Close(); }
        });
    }

    // =========================================================================
    // 2. Focus Guard: Delete / F2 must NOT misfire when TreeView or Button has focus
    // =========================================================================

    [Fact]
    public void Explorer_focus_guard_blocks_Delete_and_F2_when_tree_or_button_has_focus()
    {
        var vaultDir = Directory.CreateDirectory(Path.Combine(_root, "focus-drive")).FullName;
        var vault = new VaultProfile { Id = "v-focus", Name = "FocusDrive", EncryptedFolder = vaultDir };
        UseSettings(new AppSettings { Vaults = [vault] });
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            NativeUnlock.Connect(vault);
            var deleteDialogCalls = 0;
            Dialogs.ShowForTesting = _ => deleteDialogCalls++;
            var window = NewExplorer(vaultId: "v-focus");
            try
            {
                var fs = new ScriptedVaultFileSystem("v-focus", "FocusDrive",
                    [new VaultFsItem("alpha.txt", "alpha.txt", false, 10, DateTime.UtcNow, Version: "v1")]);
                SetFileSystem(window, "v-focus", fs);
                window.ShowItemsForTesting(fs.Items);
                Layout(window);
                window.SelectForTesting([window.RowsForTesting[0]]);

                using var source = new HwndSource(new HwndSourceParameters("focus-guard-test"));
                var externalButton = new Button { Content = "Toolbar" };

                foreach (var (name, element) in new (string, IInputElement)[] { ("TreeView", window.TreeForTesting), ("Button", externalButton) })
                {
                    window.FocusedElementForTesting = () => element;
                    foreach (var keyCode in new[] { Key.Delete, Key.F2 })
                    {
                        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, keyCode) { RoutedEvent = UIElement.PreviewKeyDownEvent };
                        window.RaiseEvent(args);
                        VerifyFocusGuardOracle(args.Handled, deleteDialogCalls + fs.DeleteCalls, window.RowsForTesting[0].IsEditing, $"{name}:{keyCode}");
                    }
                }

                // Positive control: focusing the list itself enables F2 inline rename
                window.FocusedElementForTesting = () => window.ListForTesting;
                var listF2 = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F2) { RoutedEvent = UIElement.PreviewKeyDownEvent };
                window.RaiseEvent(listF2);
                Assert.True(listF2.Handled);
                Assert.True(window.RowsForTesting[0].IsEditing);
            }
            finally
            {
                Dialogs.ShowForTesting = null;
                window.Close();
                NativeUnlock.Forget(vault);
            }
        });
    }

    // =========================================================================
    // 3. A05 + A27 + A37: Zero-OS-Clipboard-Mutation Paste & Copy Guard Proof
    // =========================================================================

    [Fact]
    public void Explorer_PasteAsync_and_CopySelectionAsync_guard_without_mutating_real_OS_clipboard()
    {
        var syncFolder = Directory.CreateDirectory(Path.Combine(_root, "clip-sync")).FullName;
        var vaultDir = Directory.CreateDirectory(Path.Combine(_root, "clip-drive")).FullName;
        var vault = new VaultProfile
        {
            Id = "v-clip",
            Name = "ClipDrive",
            EncryptedFolder = vaultDir,
            ExplorerSync = true,
            SyncFolder = syncFolder
        };
        UseSettings(new AppSettings { Vaults = [vault] });

        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            NativeUnlock.Connect(vault);

            var dispatcher = Dispatcher.CurrentDispatcher;
            var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var provider = new CloudFilesProvider(syncFolder, new BlockingListBackend(refreshEntered, refreshRelease.Task))
            {
                VaultId = vault.Id,
                BaselineFile = Path.Combine(_root, "clip.sync")
            };

            var shownJobs = new List<TransferJob>();
            var host = new ExplorerHost
            {
                Queue = new TransferQueue(dispatcher),
                ShowTransfer = (job, _) => shownJobs.Add(job),
                ProviderFor = id => id == vault.Id ? provider : null,
                OpenSettings = _ => { }
            };

            var explorer = new VaultExplorerWindow(host, vault.Id) { ShowActivated = false };
            var osSeqBefore = GetClipboardSequenceNumber();
            try
            {
                var inMemoryData = VaultExplorerWindow.ItemsData(vault.Id, ["doc.txt", "sub/a.txt"], VaultExplorerWindow.CopyEffect);
                var rawItems = Assert.IsType<string>(inMemoryData.GetData(AppBrand.ClipboardItemsFormat));
                var parsed = VaultExplorerWindow.ItemsOf(rawItems);
                Assert.NotNull(parsed);
                Assert.Equal(vault.Id, parsed!.Value.FsId);
                Assert.Equal(["doc.txt", "sub/a.txt"], parsed.Value.Paths);
                Assert.Null(VaultExplorerWindow.ItemsOf(vault.Id));
                Assert.Null(VaultExplorerWindow.ItemsOf($"{vault.Id}\n"));

                var pasteFs = new ScriptedVaultFileSystem(
                    vault.Id,
                    vault.Name,
                    [new VaultFsItem("doc.txt", "doc.txt", false, 12, DateTime.UtcNow, Version: "v1")]);
                SetFileSystem(explorer, vault.Id, pasteFs);
                var loadTask = explorer.LoadForTesting();
                PumpUntil(() => loadTask.IsCompleted, TimeSpan.FromSeconds(5));
                loadTask.GetAwaiter().GetResult();

                // A05: PasteAsync rejects mismatched expectedSequence before touching IVaultFileSystem or OS clipboard
                var pasteAsync = typeof(VaultExplorerWindow).GetMethod("PasteAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var mismatchedSeq = unchecked(GetClipboardSequenceNumber() + 1);
                var pasteTask = (Task<TransferJob?>)pasteAsync.Invoke(explorer, [(uint?)mismatchedSeq])!;
                PumpUntil(() => pasteTask.IsCompleted, TimeSpan.FromSeconds(5));
                Assert.Throws<InvalidOperationException>(() => pasteTask.GetAwaiter().GetResult());
                Assert.Empty(shownJobs);
                Assert.Equal(0, pasteFs.CopyCalls);
                Assert.Equal(0, pasteFs.MoveCalls);

                // A27: CopySelectionAsync aborts cleanly if drive disconnects mid-await and NEVER writes to OS clipboard
                explorer.SelectForTesting([explorer.RowsForTesting.Single(r => r.Name == "doc.txt")]);
                var copyAsync = typeof(VaultExplorerWindow).GetMethod("CopySelectionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var copyTask = (Task)copyAsync.Invoke(explorer, null)!;

                PumpUntil(() => refreshEntered.Task.IsCompleted, TimeSpan.FromSeconds(5));
                Assert.True(refreshEntered.Task.IsCompleted, "CopySelectionAsync should await placeholder refresh.");

                NativeUnlock.Lock(vault, persistDisconnected: false);
                refreshRelease.SetResult();

                PumpUntil(() => copyTask.IsCompleted, TimeSpan.FromSeconds(5));
                copyTask.GetAwaiter().GetResult();

                var copyField = typeof(VaultExplorerWindow).GetField("_copy", BindingFlags.NonPublic | BindingFlags.Instance)!;
                Assert.Null(copyField.GetValue(explorer));
                Assert.Equal(osSeqBefore, GetClipboardSequenceNumber());
            }
            finally
            {
                refreshRelease.TrySetResult();
                explorer.Close();
                NativeUnlock.Forget(vault);
            }
        });
    }

    // =========================================================================
    // 4. B-08 & B-09: Explorer Delete-Confirm Sync to General Page,
    //    TransferStatusWindow STA Smoke, and Deterministic Tray Tooltip Priority
    // =========================================================================

    [Fact]
    public void Explorer_delete_confirm_skip_syncs_General_settings_toggle_TransferStatusWindow_and_Tray_tooltip_priority()
    {
        var vaultDir = Directory.CreateDirectory(Path.Combine(_root, "b08-drive")).FullName;
        var vault = new VaultProfile { Id = "v-b08", Name = "B08Drive", EncryptedFolder = vaultDir };
        UseSettings(new AppSettings { Vaults = [vault], ConfirmExplorerDelete = true });

        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            NativeUnlock.Connect(vault);

            var settingsWindow = new CryptDriveWindow(_ => null, () => [])
            {
                AllowClose = true,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20_000,
                Top = -20_000,
                Opacity = 0
            };
            VaultExplorerWindow? capturedExplorer = null;
            settingsWindow.ShowExplorerForTesting = w => capturedExplorer = w;

            Dialogs.ShowForTesting = dialog =>
            {
                if (FindByAutomationId<CheckBox>(dialog, "DontShowAgainCheckBox") is { } skip)
                    skip.IsChecked = true;
                if (FindByAutomationId<Button>(dialog, "ConfirmOkButton") is { } ok)
                    ok.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            };

            var transferWin = new TransferStatusWindow { ShowActivated = false };
            try
            {
                Assert.NotNull(transferWin.Content);

                settingsWindow.Show(CryptDriveWindow.Page.General);
                Assert.True(settingsWindow.IsVisible);

                var initialToggle = FindByAutomationId<ToggleButton>(settingsWindow, "ConfirmExplorerDeleteToggle");
                Assert.NotNull(initialToggle);
                Assert.True(initialToggle!.IsChecked);

                settingsWindow.OpenExplorer(vault.Id);
                Assert.NotNull(capturedExplorer);
                var fakeFs = new ScriptedVaultFileSystem(vault.Id, vault.Name,
                    [new VaultFsItem("bye.txt", "bye.txt", false, 8, DateTime.UtcNow, Version: "v1")]);
                SetFileSystem(capturedExplorer!, vault.Id, fakeFs);

                var load = capturedExplorer!.LoadForTesting();
                PumpUntil(() => load.IsCompleted, TimeSpan.FromSeconds(5));
                capturedExplorer.SelectForTesting([capturedExplorer.RowsForTesting.Single(r => r.Name == "bye.txt")]);

                var deleteAsync = typeof(VaultExplorerWindow).GetMethod("DeleteSelectionAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var del = (Task)deleteAsync.Invoke(capturedExplorer, null)!;
                PumpUntil(() => del.IsCompleted, TimeSpan.FromSeconds(5));
                del.GetAwaiter().GetResult();

                PumpUntil(() => FindByAutomationId<ToggleButton>(settingsWindow, "ConfirmExplorerDeleteToggle")?.IsChecked == false,
                    TimeSpan.FromSeconds(5));

                Assert.False(AppSettings.Load().ConfirmExplorerDelete);
                var updatedToggle = FindByAutomationId<ToggleButton>(settingsWindow, "ConfirmExplorerDeleteToggle");
                Assert.NotNull(updatedToggle);
                Assert.False(updatedToggle!.IsChecked);
            }
            finally
            {
                Dialogs.ShowForTesting = null;
                transferWin.Close();
                capturedExplorer?.Close();
                settingsWindow.Close();
                NativeUnlock.Forget(vault);
            }
        });

        // B-09: Deterministic Tray Tooltip Priority: Transferring > NeedsReauth > Warning > Normal
        Loc.SetForTesting(Loc.Source);
        var reauthJa = Loc.T("Google にログインしてください（PlainDrive ウィンドウの「アカウント」）。");
        var normalJa = Loc.T("ドライブを表示しています");

        VerifyTrayTooltipPriorityOracle(
            TrayApplication.DeriveTooltipStatus(isBusy: true, activitySummary: "2 個をアップロード中…", needsReauth: true, warningVaultName: "Work"),
            "2 個をアップロード中…",
            "B09-transfer-wins");
        VerifyTrayTooltipPriorityOracle(
            TrayApplication.DeriveTooltipStatus(isBusy: false, activitySummary: "", needsReauth: true, warningVaultName: "Work"),
            reauthJa,
            "B09-reauth-survives-idle");
        VerifyTrayTooltipPriorityOracle(
            TrayApplication.DeriveTooltipStatus(isBusy: false, activitySummary: "", needsReauth: false, warningVaultName: "Work"),
            "Work に接続できません",
            "B09-warning-survives-idle");
        VerifyTrayTooltipPriorityOracle(
            TrayApplication.DeriveTooltipStatus(isBusy: false, activitySummary: "", needsReauth: false, warningVaultName: null),
            normalJa,
            "B09-normal-idle");

        Loc.SetForTesting("en", new Dictionary<string, string>
        {
            [reauthJa] = "Please sign in to Google (Account in PlainDrive window).",
            [normalJa] = "Showing drives"
        });
        Assert.NotEqual(reauthJa, TrayApplication.DeriveTooltipStatus(false, null, needsReauth: true, warningVaultName: null));
        Assert.NotEqual(normalJa, TrayApplication.DeriveTooltipStatus(false, null, needsReauth: false, warningVaultName: null));
    }

    // =========================================================================
    // 5. TransferQueue + LocalCleanup: Receipt Verification Protects Local Files
    // =========================================================================

    [Fact]
    public async Task TransferQueue_and_LocalCleanup_protect_local_file_before_receipt_verification()
    {
        Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();

        try
        {
            var queue = new TransferQueue(dispatcher!);

            // Case A: Upload fails before confirmation -> local file MUST NOT be deleted
            var failDir = Directory.CreateDirectory(Path.Combine(_root, "tq-fail")).FullName;
            var failFile = Path.Combine(failDir, "keep-on-error.txt");
            await File.WriteAllTextAsync(failFile, "precious-before-fail");
            var failFs = new ScriptedVaultFileSystem("v-tq-fail", "FailDrive", [],
                onWriteAsync: (_, _, _) => throw new IOException("simulated cloud upload drop"));

            var failJob = dispatcher!.Invoke(() => queue.Upload(
                failFs,
                [new LocalTransferSource(failFile, requireReceipt: true)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: true));
            await failJob.Finished.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TransferState.Failed, failJob.State);
            VerifyLocalFilePreservedWithoutVerifiedReceiptOracle(
                File.Exists(failFile),
                File.Exists(failFile) ? await File.ReadAllTextAsync(failFile) : null,
                "precious-before-fail",
                "upload-failure-keeps-local");

            // Case B: Local file modified during upload -> receipt mismatch MUST keep local file
            var mutDir = Directory.CreateDirectory(Path.Combine(_root, "tq-mut")).FullName;
            var mutFile = Path.Combine(mutDir, "edited-mid-flight.txt");
            await File.WriteAllTextAsync(mutFile, "v1-uploaded-content");
            var mutFs = new ScriptedVaultFileSystem("v-tq-mut", "MutDrive", [],
                onWriteAsync: async (path, source, ct) =>
                {
                    long length;
                    await using (var input = await source.OpenReadAsync(ct))
                    using (var sink = new MemoryStream())
                    {
                        await input.CopyToAsync(sink, ct);
                        length = sink.Length;
                    }
                    await File.WriteAllTextAsync(mutFile, "v2-newer-local-edit-must-survive", ct);
                    return new VaultFsItem(path, Path.GetFileName(path), false, length, DateTime.UtcNow, Version: "rev-1", ObjectId: "obj-mut");
                });

            var mutJob = dispatcher!.Invoke(() => queue.Upload(
                mutFs,
                [new LocalTransferSource(mutFile, requireReceipt: true)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: true));
            await mutJob.Finished.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TransferState.Completed, mutJob.State);
            VerifyLocalFilePreservedWithoutVerifiedReceiptOracle(
                File.Exists(mutFile),
                File.Exists(mutFile) ? await File.ReadAllTextAsync(mutFile) : null,
                "v2-newer-local-edit-must-survive",
                "mid-flight-local-edit-keeps-local");

            // Case C: Clean unmodified move upload -> verified receipt deletes local file safely
            var okDir = Directory.CreateDirectory(Path.Combine(_root, "tq-ok")).FullName;
            var okFile = Path.Combine(okDir, "clean-move.txt");
            await File.WriteAllTextAsync(okFile, "clean-move-payload");
            var okFs = new ScriptedVaultFileSystem("v-tq-ok", "OkDrive", [],
                onWriteAsync: async (path, source, ct) =>
                {
                    long length;
                    await using (var input = await source.OpenReadAsync(ct))
                    using (var sink = new MemoryStream())
                    {
                        await input.CopyToAsync(sink, ct);
                        length = sink.Length;
                    }
                    return new VaultFsItem(path, Path.GetFileName(path), false, length, DateTime.UtcNow, Version: "rev-1", ObjectId: "obj-ok");
                });

            var okJob = dispatcher!.Invoke(() => queue.Upload(
                okFs,
                [new LocalTransferSource(okFile, requireReceipt: true)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: true));
            await okJob.Finished.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TransferState.Completed, okJob.State);
            Assert.False(File.Exists(okFile), "Clean verified move upload must remove the verified local file.");
        }
        finally
        {
            dispatcher!.InvokeShutdown();
        }
    }

    // =========================================================================
    // 6. GoogleAuth (PKCE S256 / State Mismatch / HTML Escaping),
    //    GoogleAccounts (401 vs 503), DurableFile & DataProtection DPAPI
    // =========================================================================

    [Fact]
    public async Task GoogleAuth_PKCE_S256_state_rejection_HTML_escape_GoogleAccounts_401_vs_503_and_DurableFile_DataProtection()
    {
        var clientFile = Path.Combine(_root, "google-client.json");
        var tokenFile = Path.Combine(_root, "google-token.bin");
        GoogleAuth.ClientFileForTesting.Value = clientFile;
        GoogleAuth.TokenFileForTesting.Value = tokenFile;
        GoogleAuth.RegisterClient("client-pkce-test", "secret-pkce-test", "proj-test");

        var auth = new GoogleAuth();
        var pending = Channel.CreateUnbounded<Stream>();
        auth.AcceptForTesting = async ct => await pending.Reader.ReadAsync(ct);
        auth.OfficialPageCheckForTesting = _ => Task.FromResult(false);

        Dictionary<string, string>? exchangedForm = null;
        auth.PostTokenForTesting = (form, _) =>
        {
            exchangedForm = new Dictionary<string, string>(form, StringComparer.Ordinal);
            return Task.FromResult<JsonNode>(new JsonObject
            {
                ["access_token"] = "access-pkce-ok",
                ["refresh_token"] = "refresh-pkce-ok",
                ["expires_in"] = 3600,
                ["scope"] = GoogleAuth.DriveScope,
                ["id_token"] = FakeIdToken("pkce@example.com", "sub-pkce")
            });
        };

        var openedUrl = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signInTask = auth.SignInAsync(
            expectedEmail: null,
            openBrowser: url => openedUrl.TrySetResult(url),
            CancellationToken.None);

        var authUrl = await openedUrl.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var query = ParseQuery(authUrl);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.False(string.IsNullOrWhiteSpace(query["code_challenge"]));
        Assert.False(string.IsNullOrWhiteSpace(query["state"]));

        var forgedResponse = await SendLoopbackRequestAsync(pending, "/?state=forged-wrong-state&code=evil-code");
        Assert.Contains("404", forgedResponse);
        Assert.Null(exchangedForm);
        Assert.False(signInTask.IsCompleted);

        var okResponse = await SendLoopbackRequestAsync(pending, $"/?state={Uri.EscapeDataString(query["state"])}&code=good-code");
        Assert.Contains("200", okResponse);
        var signedInEmail = await signInTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("pkce@example.com", signedInEmail);
        Assert.NotNull(exchangedForm);
        Assert.True(exchangedForm!.TryGetValue("code_verifier", out var verifier) && verifier.Length >= 43);
        var computedChallenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        Assert.Equal(query["code_challenge"], computedChallenge);

        const string xss = """<script>alert("xss")</script>&'""";
        foreach (var html in new[]
        {
            GoogleAuthPage.Connected(xss),
            GoogleAuthPage.Failed(xss),
            GoogleAuthPage.DriveNotGranted("""https://accounts.google.com/o/oauth2/v2/auth?x="><script>alert(1)</script>""")
        })
        {
            Assert.DoesNotContain("<script>alert(", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("&lt;script&gt;", html, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(TokenReply.GrantRevoked, GoogleAuth.Classify(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""").Kind);
        Assert.Equal(TokenReply.ClientRejected, GoogleAuth.Classify(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""").Kind);
        Assert.Equal(TokenReply.Indeterminate, GoogleAuth.Classify(HttpStatusCode.ServiceUnavailable, "Service Unavailable").Kind);

        var accountsDir = Directory.CreateDirectory(Path.Combine(_root, "accounts")).FullName;
        var registry = new GoogleAccountRegistry(accountsDir, legacyFile: null)
        {
            ClientForTesting = () => ("client-pkce-test", "secret-pkce-test"),
            DriveCheckForTesting = (_, _) => Task.CompletedTask
        };
        var acc401 = (await registry.CommitSignInAsync(
            new GoogleSignInRequest(),
            new GoogleSignInCandidate("revoked@example.com", "sub-401", "client-pkce-test", "a1", "ref-401", 3600),
            CancellationToken.None)).Session;
        var acc503 = (await registry.CommitSignInAsync(
            new GoogleSignInRequest(),
            new GoogleSignInCandidate("transient@example.com", "sub-503", "client-pkce-test", "a2", "ref-503", 3600),
            CancellationToken.None)).Session;
        acc401.InvalidateAccessToken("a1");
        acc503.InvalidateAccessToken("a2");

        registry.PostTokenForTesting = (form, _) => form["refresh_token"] == "ref-401"
            ? Task.FromResult<(TokenReply, JsonNode?)>((TokenReply.GrantRevoked, null))
            : Task.FromResult<(TokenReply, JsonNode?)>((TokenReply.Indeterminate, null));

        await Assert.ThrowsAsync<GoogleSignInRequiredException>(() => acc401.AccessTokenAsync(CancellationToken.None));
        Assert.Equal(GoogleAccountState.NeedsReauth, acc401.State);

        await Assert.ThrowsAsync<GoogleUnreachableException>(() => acc503.AccessTokenAsync(CancellationToken.None));
        VerifyTransient503DoesNotDemoteAccountOracle(acc503.State, "live-503-separation");

        var durablePath = Path.Combine(_root, "durable-state.bin");
        var entropy = "PlainDrive.FullStackTest.Entropy"u8.ToArray();
        var otherEntropy = "PlainDrive.FullStackTest.OtherEntropy"u8.ToArray();
        var payloadV1 = "payload-version-one-123456"u8.ToArray();
        var payloadV2 = "payload-version-two-abcdef"u8.ToArray();

        Assert.Null(DurableFile.Read(durablePath, entropy));

        DurableFile.Write(durablePath, payloadV1, entropy);
        Assert.Equal(payloadV1, DurableFile.Read(durablePath, entropy));
        Assert.Empty(Directory.EnumerateFiles(_root, ".durable-state.bin.*.tmp"));

        DurableFile.Write(durablePath, payloadV2, entropy);
        Assert.Equal(payloadV2, DurableFile.Read(durablePath, entropy));
        Assert.Empty(Directory.EnumerateFiles(_root, ".durable-state.bin.*.tmp"));

        Assert.Throws<CryptographicException>(() => DurableFile.Read(durablePath, otherEntropy));
        File.WriteAllBytes(durablePath, [0xDE, 0xAD, 0xBE, 0xEF]);
        Assert.Throws<CryptographicException>(() => DurableFile.Read(durablePath, entropy));

        // Direct DataProtection DPAPI round-trip & tamper fail-closed
        var dpapiBlob = DataProtection.Protect(payloadV1, entropy);
        Assert.Equal(payloadV1, DataProtection.Unprotect(dpapiBlob, entropy));
        dpapiBlob[^1] ^= 0xFF;
        Assert.Throws<CryptographicException>(() => DataProtection.Unprotect(dpapiBlob, entropy));
    }

    // =========================================================================
    // 7. Built-in Sabotage Self-Certification (Every Mutant MUST Fail RED)
    // =========================================================================

    [Fact]
    public void Sabotage_self_certification_proves_all_planted_mutants_fail_RED()
    {
        var m1 = Assert.Throws<InvalidOperationException>(() =>
            VerifyRubberBandSelectionOracle(["f1.txt", "f2.txt"], ["f1.txt", "f2.txt", "f3.txt"], "mutant-stale-selection"));
        Assert.Contains("Rubber-band selection mismatch", m1.Message);

        var m2 = Assert.Throws<InvalidOperationException>(() =>
            VerifyFocusGuardOracle(eventHandled: true, deleteTriggeredCount: 1, inlineRenameStarted: false, focusTarget: "mutant-tree-delete"));
        Assert.Contains("Focus guard broken", m2.Message);

        var m3 = Assert.Throws<InvalidOperationException>(() =>
            VerifyLocalFilePreservedWithoutVerifiedReceiptOracle(fileStillExists: false, actualContent: null, expectedContent: "keep", context: "mutant-unverified-delete"));
        Assert.Contains("Unverified local file was deleted", m3.Message);

        var m4 = Assert.Throws<InvalidOperationException>(() =>
            VerifyTransient503DoesNotDemoteAccountOracle(GoogleAccountState.NeedsReauth, "mutant-503-disconnect"));
        Assert.Contains("Transient 503 falsely disconnected", m4.Message);

        var m5 = Assert.Throws<InvalidOperationException>(() =>
            VerifyTrayTooltipPriorityOracle(Loc.T("ドライブを表示しています"), Loc.T("Google にログインしてください（PlainDrive ウィンドウの「アカウント」）。"), "mutant-tooltip-overwrite"));
        Assert.Contains("Tray tooltip priority mismatch", m5.Message);
    }

    // =========================================================================
    // 8. Out-of-Process Real PlainDrive.exe Isolated Sandbox Smoke Verification
    // =========================================================================

    [Fact]
    public async Task OutOfProcess_PlainDriveExe_isolated_sandbox_spawns_real_HWND_without_registry_pollution_and_quits_cleanly()
    {
        foreach (var stale in Directory.EnumerateDirectories(Path.GetTempPath(), "plaindrive-oop-smoke-*"))
        {
            try { Directory.Delete(stale, recursive: true); }
            catch (Exception) { }
        }

        var exePath = ResolvePlainDriveExePath();
        Assert.True(File.Exists(exePath), $"Built non-Store PlainDrive.exe not found at '{exePath}'.");

        var sandboxDir = Path.Combine(Path.GetTempPath(), "plaindrive-oop-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandboxDir);

        var scopedPrefix = TrayApplication.KernelPrefixForSandboxFolder(sandboxDir);
        Assert.Matches(@"^Local\\PlainDrive\.Sandbox\.[0-9A-F]{8}\.$", scopedPrefix);
        var quitEventName = scopedPrefix + "Quit";

        static string? ReadProtocolCommand()
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\plaindrive\shell\open\command");
            return key?.GetValue(null) as string;
        }

        // Sandbox-isolated out-of-process smoke: never write sentinels into live host %TEMP%\PlainDrive-open
        // or snapshot live host %LOCALAPPDATA%\PlainDrive (which can be actively updated by a running host PlainDrive.exe).
        var sandboxOpenDir = Path.Combine(sandboxDir, "open-sentinel");
        Directory.CreateDirectory(sandboxOpenDir);
        var sentinelFile = Path.Combine(sandboxOpenDir, $"sentinel-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(sentinelFile, "sandbox-sentinel-must-survive");

        var regBefore = ReadProtocolCommand();

        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath)!
        };
        psi.ArgumentList.Add("gui");
        psi.Environment[AppBrand.SandboxDirEnvVar] = sandboxDir;
        psi.Environment[AppBrand.LicenseModeEnvVar] = "unlicensed";

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        try
        {
            var foundWindow = false;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(20))
            {
                Assert.False(proc.HasExited, $"PlainDrive.exe exited unexpectedly with code {(proc.HasExited ? proc.ExitCode : -1)}.");
                if (HasVisibleTopLevelWindow(proc.Id, minWidth: 600, minHeight: 400))
                {
                    foundWindow = true;
                    break;
                }
                await Task.Delay(150);
            }
            Assert.True(foundWindow, $"Out-of-process PlainDrive.exe (PID {proc.Id}) did not spawn a visible top-level HWND >= 600x400 within 20s.");
            Assert.Equal(regBefore, ReadProtocolCommand());

            EventWaitHandle? quitEvent = null;
            var waitQuit = Stopwatch.StartNew();
            while (waitQuit.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (EventWaitHandle.TryOpenExisting(quitEventName, out quitEvent)) break;
                await Task.Delay(100);
            }
            Assert.NotNull(quitEvent);
            using (quitEvent) Assert.True(quitEvent.Set(), $"Failed to signal '{quitEventName}'.");

            using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await proc.WaitForExitAsync(exitCts.Token);
            Assert.True(proc.HasExited);
            Assert.Equal(0, proc.ExitCode);

            Assert.True(File.Exists(sentinelFile), "Sandbox PlainDrive.exe must NOT delete unrelated files.");
            Assert.Equal(regBefore, ReadProtocolCommand());
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); proc.WaitForExit(3000); }
                catch (Exception) { }
            }
            for (var attempt = 0; attempt < 15 && Directory.Exists(sandboxDir); attempt++)
            {
                try { Directory.Delete(sandboxDir, recursive: true); }
                catch (Exception) { await Task.Delay(150); }
            }
        }

        Assert.True(proc.HasExited);
        Assert.False(Directory.Exists(sandboxDir), $"Sandbox folder '{sandboxDir}' was not cleaned up.");
    }

    private static string ResolvePlainDriveExePath()
    {
        var exeName = AppBrand.ProcessName + ".exe";
        var beside = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(beside)) return beside;
        var preferRelease = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var binDir = Path.Combine(dir.FullName, "src", "CryptDrive", "bin");
            if (!Directory.Exists(binDir)) continue;
            var found = Directory.EnumerateFiles(binDir, exeName, SearchOption.AllDirectories)
                .Where(p => !p.Contains("Store", StringComparison.OrdinalIgnoreCase)
                         && !p.Contains("AppPackages", StringComparison.OrdinalIgnoreCase)
                         && !p.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => preferRelease == p.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (found is not null) return found;
        }
        return beside;
    }

    private static bool HasVisibleTopLevelWindow(int pid, int minWidth, int minHeight)
    {
        var found = false;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var windowPid);
            if ((int)windowPid != pid) return true;
            if (GetWindowRect(hwnd, out var rect) && (rect.Right - rect.Left) >= minWidth && (rect.Bottom - rect.Top) >= minHeight)
            {
                found = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    // =========================================================================
    // Test Helpers & Doubles
    // =========================================================================

    private static string FakeIdToken(string email, string sub)
    {
        static string Part(string json) => Base64Url(Encoding.UTF8.GetBytes(json));
        return $"{Part("""{"alg":"none"}""")}.{Part($$"""{"email":"{{email}}","sub":"{{sub}}"}""")}.";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Dictionary<string, string> ParseQuery(string url)
    {
        var query = new Uri(url).Query.TrimStart('?');
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx < 0) dict[Uri.UnescapeDataString(pair)] = "";
            else dict[Uri.UnescapeDataString(pair[..idx])] = Uri.UnescapeDataString(pair[(idx + 1)..]);
        }
        return dict;
    }

    private static async Task<string> SendLoopbackRequestAsync(Channel<Stream> pending, string pathAndQuery)
    {
        var requestBytes = Encoding.ASCII.GetBytes($"GET {pathAndQuery} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        var stream = new LoopbackExchangeStream(requestBytes);
        await pending.Writer.WriteAsync(stream);
        return await stream.ResponseTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class LoopbackExchangeStream(byte[] request) : Stream
    {
        private readonly MemoryStream _read = new(request);
        private readonly MemoryStream _write = new();
        private readonly TaskCompletionSource<string> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> ResponseTask => _done.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _read.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _write.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            _done.TrySetResult(Encoding.UTF8.GetString(_write.ToArray()));
            base.Dispose(disposing);
        }
    }

    private sealed class ScriptedVaultFileSystem(
        string fsId,
        string displayName,
        IReadOnlyList<VaultFsItem> initialItems,
        Func<Task>? onDirectoryKeyAsync = null,
        Func<string, ITransferSource, CancellationToken, Task<VaultFsItem>>? onWriteAsync = null) : IVaultFileSystem
    {
        private readonly List<VaultFsItem> _items = [.. initialItems];
        public IReadOnlyList<VaultFsItem> Items => _items;
        public int DeleteCalls { get; private set; }
        public int CopyCalls { get; private set; }
        public int MoveCalls { get; private set; }

        public string FsId => fsId;
        public string DisplayName => displayName;
        public event Action<string>? Changed;

        public Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VaultFsItem>>(_items.Where(i => VaultStorage.Parent(i.Path) == folder).ToList());

        public Task<VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.FirstOrDefault(i => i.Path == path));

        public async Task<DirectoryKey?> DirectoryKeyAsync(string folder, CancellationToken cancellationToken = default)
        {
            if (onDirectoryKeyAsync is not null) await onDirectoryKeyAsync();
            return new DirectoryKey(fsId, folder.Length == 0 ? DirectoryKey.Top : $"dir-{folder}");
        }

        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream("data"u8.ToArray()));

        public async Task WriteAsync(string path, ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null)
        {
            VaultFsItem item;
            if (onWriteAsync is not null)
            {
                item = await onWriteAsync(path, source, cancellationToken);
            }
            else
            {
                await using var input = await source.OpenReadAsync(cancellationToken);
                using var ms = new MemoryStream();
                await input.CopyToAsync(ms, cancellationToken);
                item = new VaultFsItem(path, Path.GetFileName(path), false, ms.Length, DateTime.UtcNow, Version: "v1", ObjectId: "obj-" + path);
            }
            _items.RemoveAll(i => i.Path == path);
            _items.Add(item);
            progress?.Invoke(item.Size);
            Changed?.Invoke(VaultStorage.Parent(path));
        }

        public Task CreateFolderAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
        {
            DeleteCalls++;
            _items.RemoveAll(i => i.Path == path);
            Changed?.Invoke(VaultStorage.Parent(path));
            return Task.CompletedTask;
        }

        public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default)
        {
            MoveCalls++;
            return Task.CompletedTask;
        }

        public Task CopyAsync(string from, string to, CancellationToken cancellationToken = default)
        {
            CopyCalls++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task SafeLaunchTarget_and_TrayFormerRootLifecycle_FailClosedAndRecoverCleanly()
    {
        // 1) SystemPrograms: ControlPanel, ADS/scheme detection, .url HTTPS-only fail-closed parsing
        var cp = SystemPrograms.ControlPanel("desk.cpl");
        Assert.Equal(SystemPrograms.ControlPanelPath, cp.FileName);
        Assert.Contains("desk.cpl", cp.ArgumentList);
        Assert.True(SystemPrograms.HasAlternateDataStreamOrSchemeColon(@"C:\temp\a.url::$DATA"));
        Assert.True(SystemPrograms.HasAlternateDataStreamOrSchemeColon(@"\\?\C:\temp\a.txt:stream"));
        Assert.True(SystemPrograms.HasAlternateDataStreamOrSchemeColon("file:///c:/windows/win.ini"));
        Assert.False(SystemPrograms.HasAlternateDataStreamOrSchemeColon(@"C:\temp\normal.txt"));
        Assert.True(SystemPrograms.IsInternetShortcutPath(@"C:\temp\doc.url "));
        Assert.True(SystemPrograms.IsInternetShortcutPath(@"\\?\C:\temp\doc.url::$DATA"));
        Assert.False(SystemPrograms.IsInternetShortcutPath(@"C:\temp\doc.txt"));

        var validUrlFile = Path.Combine(_root, "doc.url");
        File.WriteAllText(validUrlFile, "[InternetShortcut]\r\nURL=https://docs.google.com/document/d/abc\r\n");
        Assert.True(SystemPrograms.TryResolveSafeLaunchTarget(validUrlFile, out var resolvedUrl));
        Assert.Equal("https://docs.google.com/document/d/abc", resolvedUrl);

        var ansiUrlFile = Path.Combine(_root, "ansi.url");
        File.WriteAllBytes(ansiUrlFile, [.. "[InternetShortcut]\r\n; "u8, 0x82, 0xA0, .. "\r\nURL=https://example.com/ok\r\n"u8]);
        Assert.True(SystemPrograms.TryResolveSafeLaunchTarget(ansiUrlFile, out var ansiResolved));
        Assert.Equal("https://example.com/ok", ansiResolved);

        var httpUrlFile = Path.Combine(_root, "bad-http.url");
        File.WriteAllText(httpUrlFile, "[InternetShortcut]\r\nURL=http://example.com/insecure\r\n");
        Assert.False(SystemPrograms.TryResolveSafeLaunchTarget(httpUrlFile, out _));

        var dupUrlFile = Path.Combine(_root, "dup.url");
        File.WriteAllText(dupUrlFile, "[InternetShortcut]\r\nURL=https://a.example/\r\nURL=https://b.example/\r\n");
        Assert.False(SystemPrograms.TryResolveSafeLaunchTarget(dupUrlFile, out _));

        var userInfoUrlFile = Path.Combine(_root, "userinfo.url");
        File.WriteAllText(userInfoUrlFile, "[InternetShortcut]\r\nURL=https://user@example.com/x\r\n");
        Assert.False(SystemPrograms.TryResolveSafeLaunchTarget(userInfoUrlFile, out _));

        Assert.False(SystemPrograms.TryResolveSafeLaunchTarget(validUrlFile + "::$DATA", out _));
        Assert.True(SystemPrograms.TryResolveSafeLaunchTarget("https://example.com/direct", out var directHttps));
        Assert.Equal("https://example.com/direct", directHttps);
        Assert.False(SystemPrograms.TryResolveSafeLaunchTarget("https://user@example.com/direct", out _));
        var plainFile = Path.Combine(_root, "plain.txt");
        Assert.True(SystemPrograms.TryResolveSafeLaunchTarget(plainFile, out var plainResolved));
        Assert.Equal(plainFile, plainResolved);

        // 2) TrayApplication former sync-root lifecycle helpers (PreRegisterFormerRoots / RefreshSurvivingBridges / CollectShutdownHideTargets)
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
        try
        {
            var rootA = Path.Combine(_root, "sync-a");
            var rootB = Path.Combine(_root, "sync-b");
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);
            var v1 = new VaultProfile { Id = "v1", Name = "Drive A", EncryptedFolder = "googledrive:a", SyncFolder = rootA, ExplorerSync = true, UsbDriveMount = false };
            var v1Renamed = new VaultProfile { Id = "v1", Name = "Drive A2", EncryptedFolder = "googledrive:a", SyncFolder = rootA, ExplorerSync = true, UsbDriveMount = false };
            var v2 = new VaultProfile { Id = "v2", Name = "Drive B", EncryptedFolder = "googledrive:b", SyncFolder = rootB, ExplorerSync = true, UsbDriveMount = false };
            var v2Usb = new VaultProfile { Id = "v2", Name = "Drive B", EncryptedFolder = "googledrive:b", SyncFolder = rootB, ExplorerSync = true, UsbDriveMount = true };

            using var cts1 = new CancellationTokenSource();
            using var cts2 = new CancellationTokenSource();
            var b1 = new TrayApplication.Bridge(v1, virtualUsb: false, cts1, Task.CompletedTask);
            var b2 = new TrayApplication.Bridge(v2, virtualUsb: false, cts2, Task.CompletedTask);
            var wanted = new Dictionary<string, VaultProfile> { ["v1"] = v1Renamed, ["v2"] = v2Usb };
            TrayApplication.RefreshSurvivingBridges([b1, b2], new HashSet<TrayApplication.Bridge> { b2 }, new HashSet<TrayApplication.Bridge>(), wanted);
            Assert.Equal("Drive A2", b1.Vault.Name);
            Assert.False(b1.DeferredVirtualUsb);

            var pending = new Dictionary<(string VaultId, string FormerRootUpper), TrayApplication.PendingFormerRoot>();
            TrayApplication.PreRegisterFormerRoots([b2], wanted, pending);
            Assert.Single(pending);

            var gate = new object();
            var providers = new System.Collections.Concurrent.ConcurrentDictionary<string, CloudFilesProvider>();
            var targets = TrayApplication.CollectShutdownHideTargets(
                [b1, b2], [b2], [.. pending.Values], gate, providers,
                isRegistered: _ => false, directoryExists: Directory.Exists);
            Assert.Contains(targets, t => t.VaultId == "v2");

            var bridgesMap = new Dictionary<string, TrayApplication.Bridge> { ["v1"] = b1 };
            Assert.False(await TrayApplication.TryCleanUpFormerSyncRootCoreAsync(
                new TrayApplication.PendingFormerRoot("v2", rootB, "Drive B"),
                () => true, CancellationToken.None, bridgesMap, gate, providers, isRegistered: _ => false));
            Assert.True(await TrayApplication.TryCleanUpFormerSyncRootCoreAsync(
                new TrayApplication.PendingFormerRoot("v2", Path.Combine(_root, "gone"), "Drive B"),
                () => false, CancellationToken.None, bridgesMap, gate, providers, isRegistered: _ => false));
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
        }
    }

    private sealed class BlockingListBackend(TaskCompletionSource entered, Task release) : IVaultBackend
    {
        public VaultIndex Index { get; } = new();
        public async Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return [];
        }
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.FromResult<VaultEntry?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
