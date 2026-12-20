using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CryptDrive.Upload;

namespace CryptDrive.Explorer;

/// <summary>
/// The explorer's menus, laid out as Windows 11 (24H2) File Explorer's and coloured as CryptDrive (its indigo-violet and
/// the shield's emerald, not Windows' blue): one surface for every menu of the explorer (the list's right click, the
/// folders' pane, a tab, "新規作成 ▾", "並べ替え ▾", "表示 ▾" and their submenus) with 8 DIP corners, a 1 px border
/// and a soft shadow; rows 32 DIP high with a 4 DIP pill under the pointer; a 16 DIP icon column (left out of a menu
/// whose items have no icon); the keys at the right end, faint. On an item, the right click starts with a row of labelled
/// tiles (切り取り / コピー / 名前の変更 / 削除), then 開く (with the item's own icon) and the rest, as Windows 11's.
/// </summary>
public sealed partial class VaultExplorerWindow
{
    /// <summary>The list's right-click menu is at least this wide (DIP): room between the words and the keys.</summary>
    internal const double ListMenuMinWidth = 286;

    /// <summary>A row of a menu (DIP), as Windows 11's.</summary>
    internal const double MenuRowHeight = 32;

    /// <summary>A tile of the command row at the top of the list's menu (DIP).</summary>
    internal const double MenuTileWidth = 62, MenuTileHeight = 52;

    /// <summary>
    /// CryptDrive's colours for the explorer: the icon's indigo-violet (its lighter tone on dark) and the shield's
    /// emerald, used where Windows Explorer uses its blue.
    /// </summary>
    internal static class Brand
    {
        public static Color Indigo(bool dark) => dark ? Color.FromRgb(0x81, 0x8C, 0xF8) : Color.FromRgb(0x4F, 0x46, 0xE5);
        public static Color Violet => Color.FromRgb(0x63, 0x66, 0xF1);
        public static Color Emerald(bool dark) => dark ? Color.FromRgb(0x34, 0xD3, 0x99) : Color.FromRgb(0x10, 0xB9, 0x81);
    }

    /// <summary>The colours of the explorer's menus: a surface with a touch of indigo, its border, the pointer's pill, the words and the accents.</summary>
    internal static (Color Background, Color Border, Color Hover, Color Pressed, Color Foreground, Color Accent, Color Emerald) MenuColors(bool dark) => dark
        ? (Color.FromRgb(0x25, 0x26, 0x30), Color.FromRgb(0x3B, 0x3D, 0x4E), Color.FromRgb(0x31, 0x33, 0x42), Color.FromRgb(0x3A, 0x3D, 0x52),
            Color.FromRgb(0xF3, 0xF4, 0xF8), Brand.Indigo(true), Brand.Emerald(true))
        : (Color.FromRgb(0xF8, 0xF9, 0xFC), Color.FromRgb(0xDF, 0xE2, 0xEE), Color.FromArgb(0x14, 0x4F, 0x46, 0xE5), Color.FromArgb(0x24, 0x4F, 0x46, 0xE5),
            Color.FromRgb(0x1B, 0x1B, 0x1F), Brand.Indigo(false), Brand.Emerald(false));

    private const string MenuBackgroundKey = "PlainDriveMenuBackground", MenuBorderKey = "PlainDriveMenuBorder", MenuHoverKey = "PlainDriveMenuHover",
        MenuPressedKey = "PlainDriveMenuPressed", MenuForegroundKey = "PlainDriveMenuForeground", MenuAccentKey = "PlainDriveMenuAccent", MenuEmeraldKey = "PlainDriveMenuEmerald";

    // (each is the UI thread's own: a template made on one thread cannot be used on another)
    [ThreadStatic] private static ControlTemplate? _menuTemplate;
    [ThreadStatic] private static Style? _menuItemStyle;
    [ThreadStatic] private static Style? _menuSeparatorStyle;
    [ThreadStatic] private static ControlTemplate? _commandRowTemplate;
    [ThreadStatic] private static ControlTemplate? _tileTemplate;

    private const string Presentation = """xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" """;

    /// <summary>
    /// The room around a menu's surface inside its popup (DIP): the soft shadow fits in it whole. (With 6, 2, 6, 10 and a
    /// shadow of 18, the popup's edges cut the shadow off, and a faint grey box with hard edges showed around every
    /// menu on a light page: found on screen in the live E2E, 2026-12-03.)
    /// </summary>
    internal static readonly Thickness MenuShadowRoom = new(10, 8, 10, 12);

    /// <summary>
    /// The menu's surface (also a submenu's): 8 DIP corners, a 1 px border, a soft shadow below (drawn on a layer of its
    /// own, behind the words; blur 10, 2 down, so it ends inside <see cref="MenuShadowRoom"/>).
    /// </summary>
    private static string Surface(string content) => $$$"""
        <Grid Margin="{{{MenuShadowRoom.Left}}},{{{MenuShadowRoom.Top}}},{{{MenuShadowRoom.Right}}},{{{MenuShadowRoom.Bottom}}}">
          <Border Background="{DynamicResource {{{MenuBackgroundKey}}}}" CornerRadius="8">
            <Border.Effect><DropShadowEffect BlurRadius="10" ShadowDepth="2" Direction="270" Opacity="0.2" Color="#000000"/></Border.Effect>
          </Border>
          <Border Background="{DynamicResource {{{MenuBackgroundKey}}}}" BorderBrush="{DynamicResource {{{MenuBorderKey}}}}" BorderThickness="1" CornerRadius="8" Padding="0,4,0,4"
                  TextElement.Foreground="{DynamicResource {{{MenuForegroundKey}}}}">
            {{{content}}}
          </Border>
        </Grid>
        """;

    private static ControlTemplate MenuTemplate => _menuTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse($$$"""
        <ControlTemplate {{{Presentation}}} TargetType="ContextMenu">
          {{{Surface("""<ScrollViewer VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled"><ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle"/></ScrollViewer>""")}}}
        </ControlTemplate>
        """);

    /// <summary>
    /// A row of a menu: the icon (16 DIP, its column left out when the item has none), the words, the keys at the right
    /// end (faint), a chevron for a submenu (opened at its right, on the same surface); a 4 DIP pill under the pointer.
    /// </summary>
    private static Style MenuItemStyle => _menuItemStyle ??= (Style)System.Windows.Markup.XamlReader.Parse($$$"""
        <Style {{{Presentation}}} TargetType="MenuItem">
          <Setter Property="Foreground" Value="{DynamicResource {{{MenuForegroundKey}}}}"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="MenuItem">
                <Grid SnapsToDevicePixels="True">
                  <Border x:Name="Pill" Margin="4,1,4,1" MinHeight="{{{MenuRowHeight}}}" CornerRadius="4" Background="Transparent" Padding="10,0,12,0">
                    <Grid>
                      <Grid.ColumnDefinitions>
                        <ColumnDefinition Width="Auto"/>
                        <ColumnDefinition Width="*"/>
                        <ColumnDefinition Width="Auto"/>
                        <ColumnDefinition Width="Auto"/>
                      </Grid.ColumnDefinitions>
                      <ContentPresenter x:Name="IconHost" ContentSource="Icon" Width="16" Height="16" Margin="0,0,12,0" VerticalAlignment="Center" HorizontalAlignment="Center"/>
                      <ContentPresenter Grid.Column="1" ContentSource="Header" RecognizesAccessKey="True" VerticalAlignment="Center"/>
                      <TextBlock x:Name="Keys" Grid.Column="2" Text="{TemplateBinding InputGestureText}" Opacity="0.62" Margin="24,0,0,0" VerticalAlignment="Center" HorizontalAlignment="Right"/>
                      <TextBlock x:Name="Chevron" Grid.Column="3" Text="&#xE76C;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="10" Margin="12,0,0,0" VerticalAlignment="Center" Visibility="Collapsed"/>
                    </Grid>
                  </Border>
                  <Popup x:Name="PART_Popup" Placement="Right" HorizontalOffset="-8" VerticalOffset="-14" AllowsTransparency="True" Focusable="False" PopupAnimation="Fade"
                         IsOpen="{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}">
                    {{{Surface("""<ScrollViewer VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled" MinWidth="200"><ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle"/></ScrollViewer>""")}}}
                  </Popup>
                </Grid>
                <ControlTemplate.Triggers>
                  <Trigger Property="Icon" Value="{x:Null}"><Setter TargetName="IconHost" Property="Visibility" Value="Collapsed"/></Trigger>
                  <Trigger Property="InputGestureText" Value=""><Setter TargetName="Keys" Property="Visibility" Value="Collapsed"/></Trigger>
                  <Trigger Property="Role" Value="SubmenuHeader"><Setter TargetName="Chevron" Property="Visibility" Value="Visible"/></Trigger>
                  <Trigger Property="IsHighlighted" Value="True"><Setter TargetName="Pill" Property="Background" Value="{DynamicResource {{{MenuHoverKey}}}}"/></Trigger>
                  <Trigger Property="IsPressed" Value="True"><Setter TargetName="Pill" Property="Background" Value="{DynamicResource {{{MenuPressedKey}}}}"/></Trigger>
                  <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.38"/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """);

    /// <summary>A menu's dividing line: 1 px, the border's colour.</summary>
    private static Style MenuSeparatorStyle => _menuSeparatorStyle ??= (Style)System.Windows.Markup.XamlReader.Parse($$$"""
        <Style {{{Presentation}}} TargetType="Separator">
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="Separator">
                <Border Height="1" Margin="0,4,0,4" Background="{DynamicResource {{{MenuBorderKey}}}}" SnapsToDevicePixels="True"/>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """);

    /// <summary>The command row at the top of the list's menu: the tiles alone, no pill of its own.</summary>
    private static ControlTemplate CommandRowTemplate => _commandRowTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse($$$"""
        <ControlTemplate {{{Presentation}}} TargetType="MenuItem">
          <ContentPresenter ContentSource="Header" Margin="4,0,4,0"/>
        </ControlTemplate>
        """);

    /// <summary>A tile of the command row: its glyph above (18 DIP), its word below (11 DIP); a pill under the pointer.</summary>
    private static ControlTemplate TileTemplate => _tileTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse($$$"""
        <ControlTemplate {{{Presentation}}} TargetType="Button">
          <Border x:Name="Back" Background="Transparent" CornerRadius="4">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource {{{MenuHoverKey}}}}"/></Trigger>
            <Trigger Property="IsPressed" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource {{{MenuPressedKey}}}}"/></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.38"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    /// <summary>
    /// A menu of the explorer in its 12 DIP text (<see cref="ExplorerFontSize"/>), its items and the items of its
    /// submenus too (the theme's menu items have a size of their own, which the window's does not reach in a popup); a
    /// context menu also gets CryptDrive's menu surface (<see cref="ApplyMenuLook"/>).
    /// </summary>
    internal static T Compact<T>(T menu) where T : ItemsControl
    {
        menu.FontSize = ExplorerFontSize;
        foreach (var item in menu.Items.OfType<System.Windows.Controls.MenuItem>()) Compact(item);
        if (menu is ContextMenu context) ApplyMenuLook(context);
        return menu;
    }

    /// <summary>CryptDrive's menu surface, rows and colours on a context menu (and through it, its submenus), in the look in use.</summary>
    internal static void ApplyMenuLook(ContextMenu menu)
    {
        var colors = MenuColors(ModernChrome.IsDark());
        menu.Resources[MenuBackgroundKey] = Frozen(colors.Background);
        menu.Resources[MenuBorderKey] = Frozen(colors.Border);
        menu.Resources[MenuHoverKey] = Frozen(colors.Hover);
        menu.Resources[MenuPressedKey] = Frozen(colors.Pressed);
        menu.Resources[MenuForegroundKey] = Frozen(colors.Foreground);
        menu.Resources[MenuAccentKey] = Frozen(colors.Accent);
        menu.Resources[MenuEmeraldKey] = Frozen(colors.Emerald);
        menu.Resources[typeof(System.Windows.Controls.MenuItem)] = MenuItemStyle;
        menu.Resources[System.Windows.Controls.MenuItem.SeparatorStyleKey] = MenuSeparatorStyle;
        menu.Template = MenuTemplate;
        menu.HasDropShadow = false;
        menu.Background = Brushes.Transparent;
        menu.BorderThickness = new Thickness(0);
        menu.Padding = new Thickness(0);
        menu.Foreground = Frozen(colors.Foreground);
        // (bottom-anchored command dropdowns align flush with the anchor's left edge; cursor context menus sit 6 DIP right)
        menu.HorizontalOffset = menu.Placement == System.Windows.Controls.Primitives.PlacementMode.Bottom ? -MenuShadowRoom.Left : 6 - MenuShadowRoom.Left;
        menu.VerticalOffset = 2 - MenuShadowRoom.Top;
        // (a context menu is a window of its own: it takes the language shown and its font, not the PC's)
        Localization.UiFonts.Apply(menu);
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>What colour a menu icon takes: the words' (none), CryptDrive's indigo, or the shield's emerald.</summary>
    internal enum IconTone { Plain, Accent, Emerald }

    /// <summary>
    /// A menu icon: a Segoe Fluent glyph (16 DIP) in the words' colour or in CryptDrive's accent; with
    /// <paramref name="badge"/>, a small glyph in the accent at its lower right (the two tones of Windows 11's icons).
    /// </summary>
    private static FrameworkElement MenuIcon(string glyph, IconTone tone = IconTone.Plain, string? badge = null)
    {
        var grid = new Grid { Width = 16, Height = 16 };
        var main = new TextBlock { Text = glyph, FontFamily = CryptDriveWindow.IconFont, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Tone(main, tone);
        grid.Children.Add(main);
        if (badge is not null)
        {
            var mark = new TextBlock { Text = badge, FontFamily = CryptDriveWindow.IconFont, FontSize = 8, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -2, -2) };
            Tone(mark, IconTone.Accent);
            grid.Children.Add(mark);
        }
        return grid;
    }

    /// <summary>
    /// An icon's colour: CryptDrive's accent, the shield's emerald, or (plain) the menu's own words' colour. Every tone
    /// is set, the plain one too: an icon left to inherit took the colour of whatever it sat in, and inside a tile (a
    /// Button, whose colour is the theme's own for buttons) that was black on the dark menu.
    /// </summary>
    private static void Tone(TextBlock text, IconTone tone) => text.SetResourceReference(TextBlock.ForegroundProperty, tone switch
    {
        IconTone.Accent => MenuAccentKey,
        IconTone.Emerald => MenuEmeraldKey,
        _ => MenuForegroundKey
    });

    /// <summary>A row of a menu: its words, what it does, its icon (or none), whether it can be used, and its keys (shown at the right end).</summary>
    private static MenuItem MenuItem(string text, Action click, string? glyph = null, bool enabled = true, string? keys = null, IconTone tone = IconTone.Plain, string? badge = null) =>
        MenuItem(text, click, glyph is null ? null : MenuIcon(glyph, tone, badge), enabled, keys);

    private static MenuItem MenuItem(string text, Action click, FrameworkElement? icon, bool enabled = true, string? keys = null)
    {
        var item = new MenuItem { Header = text, IsEnabled = enabled, InputGestureText = keys ?? "", Icon = icon };
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>A submenu row ("表示 ›", "並べ替え ›", "新規作成 ›") holding <paramref name="items"/>.</summary>
    private static MenuItem Submenu(string text, string glyph, IEnumerable<Control> items, IconTone tone = IconTone.Plain)
    {
        var item = new MenuItem { Header = text, Icon = MenuIcon(glyph, tone) };
        foreach (var child in items) item.Items.Add(child);
        return item;
    }

    /// <summary>A tile of the command row: what it does, its word and glyph, its keys (in its tooltip), and whether it can be used.</summary>
    internal sealed record MenuTile(string Glyph, string Label, string Keys, Action Click, bool Enabled = true, IconTone Tone = IconTone.Plain);

    /// <summary>
    /// The row of labelled tiles at the top of the list's menu (Windows 11 24H2's: 切り取り / コピー / 名前の変更 / 削除 on
    /// an item, 貼り付け elsewhere); a click on a tile does what it says and closes the menu. Its tag is "CommandRow".
    /// </summary>
    private static MenuItem CommandRow(ContextMenu menu, IEnumerable<MenuTile> tiles)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        foreach (var tile in tiles)
        {
            var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var glyph = new TextBlock { Text = tile.Glyph, FontFamily = CryptDriveWindow.IconFont, FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center };
            Tone(glyph, tile.Tone);
            content.Children.Add(glyph);
            var label = new TextBlock { Text = tile.Label, FontSize = 11, Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            // (the word in the menu's colour by its own binding too: never a button style's, which was dark on the dark menu)
            Tone(label, IconTone.Plain);
            content.Children.Add(label);
            var tip = tile.Keys.Length > 0 ? $"{tile.Label} ({tile.Keys})" : tile.Label;
            var button = new Button
            {
                Content = content, Width = MenuTileWidth, Height = MenuTileHeight, Margin = new Thickness(0, 0, 2, 0), Template = TileTemplate,
                ToolTip = tip, IsEnabled = tile.Enabled, Tag = tile.Label, Focusable = false
            };
            // The tile's words take the menu's colour (#F3F4F8 on the dark menu), not a button's own from the theme
            // (which stayed black in a menu, itself a window apart from the one whose look was chosen).
            button.SetResourceReference(Control.ForegroundProperty, MenuForegroundKey);
            AutomationProperties.SetName(button, tip);
            button.Click += (_, _) => { menu.IsOpen = false; tile.Click(); };
            row.Children.Add(button);
        }
        return new MenuItem { Header = row, Template = CommandRowTemplate, StaysOpenOnClick = true, Focusable = false, Tag = "CommandRow" };
    }

    /// <summary>For the tests: the tiles of a menu's command row (its words, whether each can be used), in order.</summary>
    internal static IReadOnlyList<Button> CommandTilesForTesting(ContextMenu menu) =>
        menu.Items.OfType<System.Windows.Controls.MenuItem>().FirstOrDefault(item => item.Tag as string == "CommandRow")?.Header is StackPanel row ? row.Children.OfType<Button>().ToList() : [];

    // ---------------------------------------------------------------- the list's menu

    private void OnListContextMenu(object sender, ContextMenuEventArgs e)
    {
        var onItem = ItemsControl.ContainerFromElement(_list, e.OriginalSource as DependencyObject) is ListViewItem { Content: ExplorerRow { IsGhost: false } row } ? row : null;
        if (onItem is not null && !_list.SelectedItems.Contains(onItem)) { _list.SelectedItems.Clear(); _list.SelectedItems.Add(onItem); }
        _list.ContextMenu = ListMenu(onItem);
    }

    /// <summary>
    /// The list's menu, as Windows 11 (24H2) File Explorer's. On an item (<paramref name="onItem"/>): the tiles
    /// 切り取り / コピー / 名前の変更 (one item) / 削除; then 開く (the item's own icon, Enter: what a double click does),
    /// ファイルの場所を開く (a search result), 新しいタブで開く / 新しいウィンドウで開く (a folder), パスのコピー
    /// (Ctrl+Shift+C); then PCへ保存…. Elsewhere: the tile 貼り付け; then 表示 ›, 並べ替え ›, 最新の情報に更新 (F5);
    /// 新規作成 › (as "新規作成 ▾"); パスのコピー (the folder shown) and すべて選択 (Ctrl+A).
    /// </summary>
    private ContextMenu ListMenu(ExplorerRow? onItem)
    {
        var menu = new ContextMenu { MinWidth = ListMenuMinWidth };
        var writable = _fileSystems.ContainsKey(_pane.FsId) && _pane.Problem is null;
        if (onItem is not null)
        {
            menu.Items.Add(CommandRow(menu,
            [
                new MenuTile("", Loc.T("切り取り"), "Ctrl+X", CutSelection),
                new MenuTile("", Loc.T("コピー"), "Ctrl+C", () => _ = CopySelectionAsync(), Tone: IconTone.Accent),
                new MenuTile("", Loc.T("名前の変更"), "F2", () => BeginRename(), Enabled: SelectedRows.Count == 1, Tone: IconTone.Accent),
                new MenuTile("", Loc.T("削除"), "Delete", () => _ = DeleteSelectionAsync())
            ]));
            menu.Items.Add(new Separator());
            // "開く", as Windows 11 24H2 draws it: the item's own icon, normal weight, Enter at the right (what a double
            // click does: a folder here; a file in Windows' program for it, every kind of file alike).
            menu.Items.Add(MenuItem(Loc.T("開く"), () => _ = OpenAsync(onItem), ItemIcon(onItem), keys: "Enter"));
            // (a search result: its folder, with it selected there, as Windows 11's search results offer)
            if (_pane.ShowsSearch && SelectedRows.Count <= 1)
                menu.Items.Add(MenuItem(Loc.T("ファイルの場所を開く"), () => _menuAction = OpenFileLocationAsync(onItem), ""));
            if (onItem.IsDirectory && SelectedRows.Count <= 1)
            {
                menu.Items.Add(MenuItem(Loc.T("新しいタブで開く"), () => NewTab(new ExplorerLocation(_pane.FsId, onItem.Path)), "", badge: ""));
                menu.Items.Add(MenuItem(Loc.T("新しいウィンドウで開く"), () => OpenInNewWindow(new ExplorerLocation(_pane.FsId, onItem.Path)), ""));
            }
            menu.Items.Add(MenuItem(Loc.T("パスのコピー"), CopyPaths, "", keys: "Ctrl+Shift+C", tone: IconTone.Accent));
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItem(Loc.T("PCへ保存…"), () => _ = SaveSelectionAsync(), "", tone: IconTone.Emerald));
        }
        else
        {
            menu.Items.Add(CommandRow(menu, [new MenuTile("", Loc.T("貼り付け"), "Ctrl+V", () => _ = PasteAsync(), Enabled: (IsDemoVault(_pane.FsId) && !_pane.ShowsSearch) || (writable && !_pane.ShowsSearch && CanPaste()), Tone: IconTone.Accent)]));
            menu.Items.Add(new Separator());
            menu.Items.Add(Submenu(Loc.T("表示"), "", ViewMenuItems()));
            menu.Items.Add(Submenu(Loc.T("並べ替え"), "", SortMenuItems()));
            menu.Items.Add(MenuItem(Loc.T("最新の情報に更新"), Refresh, "", keys: "F5"));
            menu.Items.Add(new Separator());
            menu.Items.Add(Submenu(Loc.T("新規作成"), "", CreateMenuItems(), IconTone.Accent));
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItem(Loc.T("パスのコピー"), CopyPaths, "", keys: "Ctrl+Shift+C", tone: IconTone.Accent));
            menu.Items.Add(MenuItem(Loc.T("すべて選択"), () => _list.SelectAll(), "", keys: "Ctrl+A"));
        }
        return Compact(menu);
    }

    /// <summary>An item's own Windows icon (16 DIP), as "開く" shows it; the open glyph when Windows gives none.</summary>
    private static FrameworkElement ItemIcon(ExplorerRow row)
    {
        if (row.Icon is not { } icon) return MenuIcon("");
        var image = new Image { Source = icon, Width = 16, Height = 16 };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        return image;
    }

    /// <summary>Whether something can be pasted here: items cut or copied in this explorer, or files copied in Windows Explorer.</summary>
    private bool CanPaste()
    {
        if (_cut is not null || ClipboardVaultItems() is not null) return true;
        try { return ClipboardFiles().Paths.Count > 0; }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException) { return false; }
    }

    /// <summary>F5 and "最新の情報に更新": the folder listed again (and its place in the folders' pane).</summary>
    private void Refresh()
    {
        // (the status bar's notice goes: one still true is said again by the listing, post-fix S-2)
        (_attention, _attentionAt) = (null, null);
        _listings.Remove(_pane.Location);
        RefreshTreeFolder(_pane.FsId, _pane.Path);
        _ = LoadAsync(_pane, fresh: true);
    }

    /// <summary>
    /// "パスのコピー" (Ctrl+Shift+C): the selected items' real places in Windows (as Windows Explorer copies them), one a
    /// line; with nothing selected, the folder shown.
    /// </summary>
    private string PathsText() => SelectedRows.Count == 0
        ? RealPath(_pane.Location)
        : string.Join(Environment.NewLine, SelectedRows.Select(row => RealPath(new ExplorerLocation(_pane.FsId, row.Path))));

    private void CopyPaths()
    {
        var text = PathsText();
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException error) { Dialogs.Message(this, Loc.T("コピーできませんでした"), error.Message); }
    }
}
