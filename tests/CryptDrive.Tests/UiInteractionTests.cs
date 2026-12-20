using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CryptDrive.Localization;
using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The window's controls as a user drives them, on a WPF (STA) thread of their own: the password box with its eye
/// button, the on/off switch that waits for its change to be saved, the drop-down list that the mouse wheel does not
/// switch, and the progress ring. Nothing is shown on screen and no setting is read or written.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class UiInteractionTests
{
    /// <summary>Runs <paramref name="test"/> on a new STA thread (WPF's controls need one), rethrowing what it threw.</summary>
    private static void OnSta(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "the STA test did not finish");
        failure?.Throw();
    }

    private static PasswordBox HiddenBox(SecretBox box) => box.Children.OfType<PasswordBox>().Single();
    private static TextBox ShownBox(SecretBox box) => box.Children.OfType<TextBox>().Single();
    private static Button Eye(SecretBox box) => box.Children.OfType<Button>().Single();
    private static void Click(ButtonBase button) => typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(button, null);

    // ---------------------------------------------------------------- the password box

    [Fact]
    public void ThePasswordTypedHiddenIsShownExactlyByTheEyeAndHiddenAgain()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            var changes = 0;
            box.PasswordChanged += () => changes++;
            HiddenBox(box).Password = "pa ss 日本語!";
            Assert.Equal("pa ss 日本語!", box.Password);
            Assert.False(box.IsRevealed);
            Assert.Equal(1, changes);

            // The eye: the same text in plain sight, and the hidden box emptied (never kept in both).
            Click(Eye(box));
            Assert.True(box.IsRevealed);
            Assert.Equal(Visibility.Visible, ShownBox(box).Visibility);
            // (hidden, not taken away: the input keeps its height)
            Assert.Equal(Visibility.Hidden, HiddenBox(box).Visibility);
            Assert.Equal("pa ss 日本語!", ShownBox(box).Text);
            Assert.Equal("", HiddenBox(box).Password);
            // Moving between the boxes is not a change.
            Assert.Equal(1, changes);

            // Typed while shown: the password follows, and says so (the hint under it follows the same event).
            ShownBox(box).Text = "longer password";
            Assert.Equal("longer password", box.Password);
            Assert.Equal(2, changes);

            // Hidden again: in the password box only.
            Click(Eye(box));
            Assert.False(box.IsRevealed);
            Assert.Equal("longer password", HiddenBox(box).Password);
            Assert.Equal("", ShownBox(box).Text);
            Assert.Equal("longer password", box.Password);
            Assert.Equal(2, changes);
        });
    }

    [Fact]
    public void ClearingThePasswordEmptiesBothBoxes()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            var changes = 0;
            box.PasswordChanged += () => changes++;
            box.Password = "secret";
            box.Reveal(true);
            Assert.Equal("secret", ShownBox(box).Text);
            box.Clear();
            Assert.Equal("", box.Password);
            Assert.Equal("", ShownBox(box).Text);
            Assert.Equal("", HiddenBox(box).Password);
            Assert.Equal(2, changes);
            // Shown or hidden, nothing comes back.
            box.Reveal(false);
            Assert.Equal("", box.Password);
        });
    }

    [Fact]
    public void TheEyeSitsInsideTheBoxAtItsRightEnd()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            // One cell: the eye over the input, at its right end, the text kept clear of it by the input's padding.
            Assert.Empty(box.ColumnDefinitions);
            var eye = Eye(box);
            Assert.Equal(HorizontalAlignment.Right, eye.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Center, eye.VerticalAlignment);
            Assert.True(eye.Width + eye.Margin.Right <= SecretBox.InputPadding.Right);
            Assert.Equal(SecretBox.InputPadding, HiddenBox(box).Padding);
            Assert.Equal(SecretBox.InputPadding, ShownBox(box).Padding);
            box.Measure(new Size(300, 100));
            box.Arrange(new Rect(0, 0, 300, 40));
            Assert.Equal(300, HiddenBox(box).ActualWidth);
        });
    }

    [Fact]
    public void ThePasswordSetWhileShownGoesToTheShownBox()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            box.Reveal(true);
            box.Password = "abc";
            Assert.Equal("abc", ShownBox(box).Text);
            Assert.Equal("", HiddenBox(box).Password);
        });
    }

    // ---------------------------------------------------------------- the on/off switch

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSwitchDoesNotTurnOverBeforeItsChangeIsSaved(bool on)
    {
        OnSta(() =>
        {
            var asked = new List<bool>();
            var toggle = CryptDriveWindow.ToggleSwitch(on, asked.Add);
            Assert.Equal(on, toggle.IsChecked);
            // A click (the mouse, or Space): the change asked for is the other state, but the switch still shows the
            // state in effect (the page is built again with the new one once it is saved).
            Click(toggle);
            Assert.Equal(new[] { !on }, asked);
            Assert.Equal(on, toggle.IsChecked);
            Click(toggle);
            Assert.Equal(new[] { !on, !on }, asked);
            Assert.Equal(on, toggle.IsChecked);
        });
    }

    // ---------------------------------------------------------------- the drop-down list

    private static bool Wheel(UIElement target, int delta)
    {
        var preview = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
        target.RaiseEvent(preview);
        if (preview.Handled) return true;
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent };
        target.RaiseEvent(wheel);
        return wheel.Handled;
    }

    private static ComboBox Languages()
    {
        var box = new ComboBox();
        foreach (var name in new[] { "自動", "日本語", "English", "Deutsch", "한국어" }) box.Items.Add(new ComboBoxItem { Content = name });
        box.SelectedIndex = 1;
        return box;
    }

    [Fact]
    public void TheWheelOverAClosedListDoesNotChangeWhatIsChosen()
    {
        OnSta(() =>
        {
            var box = CryptDriveWindow.GuardDropDown(Languages());
            var changed = 0;
            box.SelectionChanged += (_, _) => changed++;
            box.Focus();
            for (var turn = 0; turn < 3; turn++)
            {
                Assert.True(Wheel(box, -120));
                Assert.True(Wheel(box, 120));
            }
            Assert.Equal(1, box.SelectedIndex);
            Assert.Equal(0, changed);
        });
    }

    [Fact]
    public void AClosedListIsNotTakenForAnOpenOne()
    {
        OnSta(() =>
        {
            var box = CryptDriveWindow.GuardDropDown(Languages());
            var item = (ComboBoxItem)box.Items[2];
            Assert.Equal(360, box.MaxDropDownHeight);
            // Neither the box nor what is in it says a list is open (so the page scrolls as usual).
            Assert.Null(CryptDriveWindow.OpenDropDown(box));
            Assert.Null(CryptDriveWindow.OpenDropDown(item));
            Assert.Null(CryptDriveWindow.OpenDropDown(null));
        });
    }

    [Fact]
    public void GuardDropDownAlignsSelectedItemCenterOverComboBoxCenter()
    {
        OnSta(() =>
        {
            var box = CryptDriveWindow.GuardDropDown(Languages());
            var window = new Window
            {
                Width = 420,
                Height = 300,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = new StackPanel
                {
                    Margin = new Thickness(40, 80, 40, 40),
                    Children = { box }
                }
            };
            window.Show();
            try
            {
                window.UpdateLayout();
                foreach (var index in new[] { 0, 2, 4 })
                {
                    box.SelectedIndex = index;
                    box.IsDropDownOpen = true;
                    window.UpdateLayout();
                    // Pump DispatcherPriority.Loaded so DropDownOpened reposition completes.
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    box.Dispatcher.BeginInvoke(() => frame.Continue = false, System.Windows.Threading.DispatcherPriority.Background);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);

                    var popup = Assert.IsType<System.Windows.Controls.Primitives.Popup>(box.Template.FindName("PART_Popup", box));
                    Assert.Equal(System.Windows.Controls.Primitives.PlacementMode.Custom, popup.Placement);
                    Assert.NotNull(popup.CustomPopupPlacementCallback);

                    var popupRoot = Assert.IsAssignableFrom<FrameworkElement>(popup.Child);
                    popupRoot.UpdateLayout();
                    var item = Assert.IsType<ComboBoxItem>(box.ItemContainerGenerator.ContainerFromIndex(index));
                    Assert.True(item.ActualHeight > 0, $"Expected ComboBoxItem {index} to have positive height.");

                    var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(box);
                    var targetSize = new Size(box.ActualWidth * dpi.DpiScaleX, box.ActualHeight * dpi.DpiScaleY);
                    var popupSize = new Size(popupRoot.ActualWidth * dpi.DpiScaleX, popupRoot.ActualHeight * dpi.DpiScaleY);
                    var placements = CryptDriveWindow.ComputeComboBoxPlacements(box, popup, popupSize, targetSize);

                    var itemCenterInPopupDip = item.TranslatePoint(new Point(0, item.ActualHeight / 2.0), popupRoot);
                    var placedItemCenterYPx = placements[0].Point.Y + itemCenterInPopupDip.Y * dpi.DpiScaleY;
                    var targetCenterYPx = targetSize.Height / 2.0;
                    Assert.True(Math.Abs(placedItemCenterYPx - targetCenterYPx) <= 1.0,
                        $"Index {index}: expected placed item center {placedItemCenterYPx:F2}px to align with target center {targetCenterYPx:F2}px");

                    if ((box.Template.FindName("DropDownBorder", box) ?? box.Template.FindName("dropDownBorder", box)) is FrameworkElement dropBorder)
                    {
                        if (SystemParameters.ClientAreaAnimation)
                            Assert.IsType<System.Windows.Media.ScaleTransform>(dropBorder.RenderTransform);
                        else
                            Assert.Same(System.Windows.Media.Transform.Identity, dropBorder.RenderTransform);
                    }

                    box.IsDropDownOpen = false;
                    var closeFrame = new System.Windows.Threading.DispatcherFrame();
                    box.Dispatcher.BeginInvoke(() => closeFrame.Continue = false, System.Windows.Threading.DispatcherPriority.Background);
                    System.Windows.Threading.Dispatcher.PushFrame(closeFrame);
                    if ((box.Template.FindName("DropDownBorder", box) ?? box.Template.FindName("dropDownBorder", box)) is FrameworkElement closedBorder)
                    {
                        Assert.Same(System.Windows.Media.Transform.Identity, closedBorder.RenderTransform);
                        Assert.Equal(1.0, closedBorder.Opacity);
                    }
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void DialogsCreateRecentersOnHeightChangeUnlessMovedByUser()
    {
        OnSta(() =>
        {
            static void Pump()
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.Background);
                Dispatcher.PushFrame(frame);
            }
            var area = SystemParameters.WorkArea;
            var owner = new Window
            {
                Width = 520,
                Height = 420,
                Left = area.Left + 80,
                Top = area.Top + 60,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = new Grid()
            };
            Window? dialog = null;
            owner.Show();
            try
            {
                dialog = Dialogs.Create(owner, "テスト", 360);
                dialog.ShowActivated = false;
                var spacer = new Border { Height = 120 };
                var body = Dialogs.Content(dialog, Dialogs.Footer(Dialogs.Action("閉じる", resourceHost: dialog)));
                body.Children.Add(spacer);
                dialog.Show();
                Pump();

                var initialTop = dialog.Top;
                var initialHeight = dialog.ActualHeight;
                var ownerCenterY = owner.Top + owner.ActualHeight / 2.0;
                Assert.True(Math.Abs((initialTop + initialHeight / 2.0) - ownerCenterY) <= 2.0);

                // Growing dialog height re-centers vertically on owner automatically.
                spacer.Height = 240;
                Pump();
                Assert.True(dialog.ActualHeight > initialHeight + 80);
                Assert.True(Math.Abs((dialog.Top + dialog.ActualHeight / 2.0) - ownerCenterY) <= 2.0,
                    $"Expected dialog center {dialog.Top + dialog.ActualHeight / 2.0:F1} to stay aligned with owner center {ownerCenterY:F1}");

                // Once moved by the user, subsequent height changes preserve the user's Top position.
                var manualTop = area.Top + 20;
                dialog.Top = manualTop;
                Pump();
                spacer.Height = 140;
                Pump();
                Assert.True(Math.Abs(dialog.Top - manualTop) <= 2.0,
                    $"Expected user-moved dialog to stay at Top={manualTop:F1}, got {dialog.Top:F1}");
            }
            finally
            {
                dialog?.Close();
                owner.Close();
            }
        });
    }

    // ---------------------------------------------------------------- the progress ring

    [Fact]
    public void TheProgressRingTurnsFromTheStartAndStopsWhenItLeavesTheWindow()
    {
        OnSta(() =>
        {
            foreach (var size in new[] { 10.0, 12, 14, 24 })
            {
                var ring = CryptDriveWindow.Spinner(size);
                Assert.Equal(size, ring.Width);
                Assert.Equal(size, ring.Height);
                Assert.False(ring.IsHitTestVisible);
                var rotation = Assert.IsType<RotateTransform>(ring.RenderTransform);
                Assert.Equal(new Point(0.5, 0.5), ring.RenderTransformOrigin);
                // Turning from the moment it is made (put in a button, a dialog, anywhere), with Windows' animations off
                // too: it never looks stuck.
                Assert.True(rotation.HasAnimatedProperties);
                ring.Measure(new Size(100, 100));
                ring.Arrange(new Rect(0, 0, size, size));
                // Gone from the page (built again): the turning stops, so no clock is left running behind it.
                ring.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                Assert.False(rotation.HasAnimatedProperties);
                // Back in a window: it turns again.
                ring.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.True(rotation.HasAnimatedProperties);
                ring.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            }
        });
    }

    [Fact]
    public void ABusyAccentButtonShowsTheRingInItsTextColourAndAShortWord()
    {
        OnSta(() =>
        {
            var busy = Dialogs.BusyContent("解錠中…");
            var ring = Assert.IsAssignableFrom<FrameworkElement>(busy.Children[0]);
            Assert.True(((RotateTransform)ring.RenderTransform).HasAnimatedProperties);
            Assert.Equal("解錠中…", Assert.IsType<TextBlock>(busy.Children[1]).Text);
            ring.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        });
    }

    // ---------------------------------------------------------------- standard ToolTipService placement

    [Fact]
    public void DisabledControlsUseStandardToolTipPlacementAbove()
    {
        OnSta(() =>
        {
            var greyed = CryptDriveWindow.ConfigureEnabled(new Button { Content = "解錠する" }, false, "先にログインしてください");
            Assert.Equal(PlacementMode.Top, ToolTipService.GetPlacement(greyed));
            Assert.True(ToolTipService.GetShowOnDisabled(greyed));
            Assert.Equal("先にログインしてください", greyed.ToolTip);

            var menuItem = CryptDriveWindow.ConfigureEnabled(new MenuItem(), false, "理由");
            Assert.NotEqual(PlacementMode.Top, ToolTipService.GetPlacement(menuItem));
        });
    }

    [Fact]
    public void TheSettingsAndTheExplorerHaveTaskbarButtonsOfTheirOwn()
    {
        Assert.NotEqual(WindowIdentity.Settings, WindowIdentity.Explorer);
        Assert.StartsWith(AppBrand.IdentityName + ".", WindowIdentity.Settings);
        Assert.StartsWith(AppBrand.IdentityName + ".", WindowIdentity.Explorer);
        // (no window yet: nothing is set, and nothing fails)
        Assert.False(WindowIdentity.Set(IntPtr.Zero, WindowIdentity.Explorer));
        // The explorer's own icon (a folder with PlainDrive's badge) is in the app, every size up to 256.
        Assert.NotNull(CryptDriveWindow.ExplorerIconImage);
        Assert.Equal(256, ((System.Windows.Media.Imaging.BitmapSource)CryptDriveWindow.ExplorerIconImage!).PixelWidth);
        using var stream = typeof(CryptDriveWindow).Assembly.GetManifestResourceStream("CryptDrive.Assets.PlainDrive-explorer.ico");
        Assert.NotNull(stream);
        var sizes = new System.Windows.Media.Imaging.IconBitmapDecoder(stream!, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames.Select(frame => frame.PixelWidth).ToHashSet();
        Assert.Superset(new HashSet<int> { 16, 24, 32, 48, 64, 128, 256 }, sizes);
    }

    [Fact]
    public void AWorkingLineHasTheRingAndTheWords()
    {
        OnSta(() =>
        {
            var line = CryptDriveWindow.Working("確認しています…", 12);
            Assert.Equal(2, line.Children.Count);
            Assert.IsType<Grid>(line.Children[0]);
            var words = Assert.IsType<TextBlock>(line.Children[1]);
            Assert.Equal("確認しています…", words.Text);
            Assert.Equal(TextWrapping.Wrap, words.TextWrapping);
            line.Measure(new Size(300, 200));
            Assert.True(line.DesiredSize.Height > 0);
        });
    }

    // ---------------------------------------------------------------- the password hint

    [Fact]
    public void AShortPasswordGetsAHintThatDoesNotStopIt()
    {
        Assert.Null(CryptDriveWindow.PasswordAdvice(""));
        Assert.NotNull(CryptDriveWindow.PasswordAdvice("a"));
        Assert.NotNull(CryptDriveWindow.PasswordAdvice(new string('x', 7)));
        Assert.Null(CryptDriveWindow.PasswordAdvice(new string('x', 8)));
    }

    // ---------------------------------------------------------------- the dialogs that wait for typing

    /// <summary>
    /// A dialog's main button ("表示する", "解錠する", "次へ") is not there until something is typed: a blue button that
    /// cannot be pressed reads as one to press. It comes, able to take Enter, with the first character (asked twice:
    /// once both inputs have one), and goes again when the input is emptied.
    /// </summary>
    [Fact]
    public void TheMainButtonShowsOnlyOnceSomethingIsTyped()
    {
        Assert.False(Dialogs.SecretTyped("", null, trim: false));
        Assert.True(Dialogs.SecretTyped("a", null, trim: false));
        // (a password is taken as typed, spaces too; a recovery key without the spaces around it)
        Assert.True(Dialogs.SecretTyped(" ", null, trim: false));
        Assert.False(Dialogs.SecretTyped("   ", null, trim: true));
        Assert.False(Dialogs.SecretTyped("a", "", trim: false));
        Assert.True(Dialogs.SecretTyped("a", "b", trim: false));
        OnSta(() =>
        {
            var button = new Button { IsDefault = true };
            Dialogs.ShowWhenReady(button, false);
            Assert.Equal(Visibility.Collapsed, button.Visibility);
            Assert.False(button.IsEnabled);
            Dialogs.ShowWhenReady(button, true);
            Assert.Equal(Visibility.Visible, button.Visibility);
            Assert.True(button.IsEnabled);
            Assert.True(button.IsDefault);
        });
    }

    /// <summary>
    /// The password box itself can be given the focus (by a window, by a password manager) and hands it on to its input at
    /// once; it is no stop of its own for Tab (auto-type presses Tab from input to input).
    /// </summary>
    [Fact]
    public void ThePasswordBoxHandsItsFocusToItsInput()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            var window = new Window { Content = box };
            Assert.True(box.Focusable);
            Assert.False(KeyboardNavigation.GetIsTabStop(box));
            box.RaiseEvent(new RoutedEventArgs(UIElement.GotFocusEvent, box));
            Assert.Same(HiddenBox(box), FocusManager.GetFocusedElement(window));
            // (the focus coming up from the input itself is not handed on again)
            HiddenBox(box).RaiseEvent(new RoutedEventArgs(UIElement.GotFocusEvent, HiddenBox(box)));
            Assert.Same(HiddenBox(box), FocusManager.GetFocusedElement(window));
            window.Close();
        });
    }

    /// <summary>
    /// Nothing of the app names a particular password manager or its shortcuts (1Password's Quick Access was taken out
    /// in 1.0, kept for a later update): not the password dialogs, not "新しい保管庫を作成", not the recovery key, in no
    /// language.
    /// </summary>
    [Fact]
    public void NoPasswordManagerIsNamedAnywhereInTheApp()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "CryptDrive.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var source = Path.Combine(folder!.FullName, "src", "CryptDrive");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(source, "Localization"), "*.json"))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.False(text.Contains("1Password", StringComparison.OrdinalIgnoreCase), $"{file} names 1Password");
            Assert.False(text.Contains("クイックアクセス", StringComparison.Ordinal), $"{file} names a password manager's Quick Access");
            Assert.False(text.Contains("Ctrl+Shift+Space", StringComparison.Ordinal), $"{file} names a password manager's keys");
        }
        Assert.Equal("パスワード管理アプリや紙に控え、他人に見られない場所に保管してください。",
            Loc.T("パスワード管理アプリや紙に控え、他人に見られない場所に保管してください。"));
    }

    /// <summary>
    /// A dialog opened from CryptDrive's explorer takes the explorer's icon (its window's and its strip's), as Windows'
    /// own dialogs take their program's; any other takes CryptDrive's. Only those two icons are ever shown.
    /// </summary>
    [Fact]
    public void ADialogOfTheExplorerHasTheExplorersIcon()
    {
        OnSta(() =>
        {
            Assert.False(Dialogs.IsExplorerWindow(null));
            var settings = new Window { Icon = CryptDriveWindow.AppIconImage };
            Assert.False(Dialogs.IsExplorerWindow(settings));
            Assert.Same(CryptDriveWindow.AppIconImage, Dialogs.StripIcon(settings));
            if (CryptDriveWindow.ExplorerIconImage is { } explorerIcon)
            {
                var explorer = new Window { Icon = explorerIcon };
                Assert.True(Dialogs.IsExplorerWindow(explorer));
                // (a dialog of the explorer's has its icon: its strip shows it too)
                Assert.Same(explorerIcon, Dialogs.StripIcon(explorer));
                explorer.Close();
            }
            settings.Close();
        });
    }
}
