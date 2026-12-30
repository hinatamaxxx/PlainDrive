using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CryptDrive.Google;

namespace CryptDrive.Upload;

/// <summary>
/// "アカウント": the cloud accounts the vaults are kept in, several Google accounts signed in at once (案A,
/// gemini-multi-account-spec-and-copy.json): "＋ Google アカウントを追加…", the sign-in under way (one place for every
/// account), a card per account signed in (its space, its vaults, "ログアウト…" of that account only), a card per account
/// signed out that still has vaults on the list ("ログインする…" of that account), and one card for the Google API
/// client every account shares. With no account and no vault at all, connecting Google Drive
/// (<see cref="DirectGoogleConnectCard"/>) as before. There is no "switching" accounts any more: adding, signing in and
/// signing out, each of one account.
/// </summary>
public sealed partial class CryptDriveWindow
{
    /// <summary>"アカウント" (see the class).</summary>
    private void BuildAccount()
    {
        PageTitle(Loc.T("アカウント"));
        if (!Windows.StoreLicense.IsLicensed)
        {
            _content.Children.Add(LicenseOnboardingCard());
            if (GoogleAuth.HasClient)
            {
                _content.Children.Add(AddAccountBar());
                var demoTitle = SectionTitle(Loc.T("ログイン中のアカウント（デモ表示）"));
                System.Windows.Automation.AutomationProperties.SetAutomationId(demoTitle, "DemoSignedInAccountsTitle");
                _content.Children.Add(demoTitle);
                _content.Children.Add(DemoGoogleAccountCard());
            }
            _content.Children.Add(DirectGoogleConnectCard());
#if !STORE_BUILD
            if (SisterOAuthPreviewCard() is { } sisterPreviewUnlicensed)
                _content.Children.Add(sisterPreviewUnlicensed);
#endif
            return;
        }
        // (one snapshot of the accounts for the whole page: it never disagrees with itself half way, Fable §5.5)
        var registry = GoogleAccounts.Current;
        var sessions = registry.Sessions;
        var vaults = _settings.Vaults;
        var signedOut = SignedOutAccounts(vaults, sessions);
        // Sent here from "ドライブを追加": signing in goes back there.
        if (_returnAfterSignIn is { } back)
        {
            var note = Caption(Loc.F("ログインが完了すると「{0}」に戻ります。", Loc.T("ドライブを追加")));
            note.Margin = new Thickness(0, 0, 0, 8);
            System.Windows.Automation.AutomationProperties.SetAutomationId(note, "ReturnAfterSignIn");
            _content.Children.Add(note);
        }
        // The first time (no account at all, and no vault waiting for one): connecting Google Drive, as before.
        if (sessions.Count == 0 && signedOut.Count == 0 && !registry.AnyUnread)
        {
            _content.Children.Add(DirectGoogleConnectCard());
#if !STORE_BUILD
            if (SisterOAuthPreviewCard() is { } sisterPreviewEmpty)
                _content.Children.Add(sisterPreviewEmpty);
#endif
            return;
        }
        _content.Children.Add(AddAccountBar());
        var activeSessions = sessions.Where(session => session.State is GoogleAccountState.Active or GoogleAccountState.SigningOut).ToList();
        var reauthSessions = sessions.Where(session => session.State == GoogleAccountState.NeedsReauth).ToList();
        if (activeSessions.Count > 0 || registry.AnyUnread)
        {
            var title = SectionTitle(Loc.T("ログイン中のアカウント"));
            System.Windows.Automation.AutomationProperties.SetAutomationId(title, "SignedInAccountsTitle");
            _content.Children.Add(title);
        }
        foreach (var session in activeSessions) _content.Children.Add(GoogleAccountCard(session, vaults, sessions));
        // (a record that cannot be read now: said, never taken for "signed out"; it is read again by itself)
        if (registry.AnyUnread) _content.Children.Add(UnreadAccountCard());
        if (reauthSessions.Count > 0 || signedOut.Count > 0)
        {
            var title = SectionTitle(Loc.T("未ログインのアカウント"));
            title.Margin = new Thickness(0, 10, 0, 4);
            System.Windows.Automation.AutomationProperties.SetAutomationId(title, "SignedOutAccountsTitle");
            _content.Children.Add(title);
            foreach (var session in reauthSessions) _content.Children.Add(GoogleAccountCard(session, vaults, sessions));
            foreach (var (identity, count) in signedOut) _content.Children.Add(SignedOutAccountCard(identity, count));
        }
#if !STORE_BUILD
        if (GoogleAuth.IsSisterPreviewActive && !GoogleAuth.HasClient)
            _content.Children.Add(DirectGoogleConnectCard());
        else
            _content.Children.Add(GoogleApiCard());
        if (SisterOAuthPreviewCard() is { } sisterPreview)
            _content.Children.Add(sisterPreview);
#else
        _content.Children.Add(GoogleApiCard());
#endif
    }

    /// <summary>
    /// The accounts no longer signed in on this PC whose vaults are still on the list (each with how many), by address:
    /// what "アカウント" and "保管庫" show as "未ログイン" with "ログインする…".
    /// </summary>
    internal static IReadOnlyList<(GoogleAccountIdentity Identity, int Vaults)> SignedOutAccounts(IReadOnlyList<VaultProfile> vaults, IReadOnlyList<GoogleAccountSession> sessions) =>
        vaults.Select(vault => VaultAccounts.Resolve(vault, sessions)).OfType<VaultAccount.SignedOut>()
            .Where(signedOut => !sessions.Any(session =>
                session.State != GoogleAccountState.Removed
                && VaultAccounts.SameRecordedAccount(session.Identity, signedOut.Identity)))
            .GroupBy(signedOut => signedOut.Identity.CursorId, StringComparer.Ordinal)
            .Select(group => (group.First().Identity, group.Count()))
            .OrderBy(account => account.Identity.NormalizedEmail, StringComparer.Ordinal).ToList();

    /// <summary>
    /// All vaults belonging to an account, including vaults resolving to <see cref="VaultAccount.SignedOut"/> while the
    /// session is in <see cref="GoogleAccountState.SigningOut"/> (deduplicated by <see cref="VaultProfile.Id"/>).
    /// </summary>
    internal static IReadOnlyList<VaultProfile> VaultsOfAccount(
        GoogleAccountSession? session,
        GoogleAccountIdentity identity,
        IReadOnlyList<VaultProfile> vaults,
        IReadOnlyList<GoogleAccountSession> sessions)
    {
        var result = new List<VaultProfile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (session is not null)
        {
            foreach (var vault in VaultAccounts.Of(session, vaults, sessions))
                if (seen.Add(vault.Id)) result.Add(vault);
        }
        foreach (var vault in vaults)
        {
            if (VaultAccounts.Resolve(vault, sessions) is VaultAccount.SignedOut so
                && VaultAccounts.SameRecordedAccount(so.Identity, identity)
                && seen.Add(vault.Id))
            {
                result.Add(vault);
            }
        }
        return result;
    }

    /// <summary>"＋ Google アカウントを追加…" at the top (never greyed out by an open sign-in modal).</summary>
    private FrameworkElement AddAccountBar()
    {
        var licensed = Windows.StoreLicense.IsLicensed;
        var add = ActionButton(
            Loc.T("Google アカウントを追加…"),
            () =>
            {
                if (!Windows.StoreLicense.IsLicensed) { PromptLicenseUpgradeDialog(); return; }
                _ = SignInToGoogleAsync(new GoogleSignInRequest());
            },
            accent: licensed,
            glyph: "");
        System.Windows.Automation.AutomationProperties.SetAutomationId(add, "AddGoogleAccount");
        var bar = Row(add);
        bar.Margin = new Thickness(0, 0, 0, 10);
        return bar;
    }

    /// <summary>Preview card on "アカウント" while unlicensed with a verified API client, illustrating connected Google account &amp; quota UI.</summary>
    private Border DemoGoogleAccountCard()
    {
        var card = new StackPanel();
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "DemoGoogleAccountCard");
        card.Children.Add(AccountHeader(DemoVault.DemoAccountEmail, dim: false, AccountBadge("#16A34A", Loc.T("デモ表示"), "DemoAccountStatus")));

        const long demoLimit = 15L * 1024 * 1024 * 1024;
        const long demoUsage = 4509715660L;
        var meter = new StackPanel { Margin = new Thickness(0, 10, 0, 0), MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };
        var line = new DockPanel();
        var free = new TextBlock { Text = Loc.F("空き {0}", DriveSpace.Size(demoLimit - demoUsage)), FontSize = 12, Opacity = 0.75 };
        DockPanel.SetDock(free, Dock.Right);
        var used = new TextBlock { Text = Loc.F("{0} / {1} 使用", DriveSpace.Size(demoUsage), DriveSpace.Size(demoLimit)), FontSize = 12 };
        line.Children.Add(free);
        line.Children.Add(used);
        meter.Children.Add(line);
        meter.Children.Add(new ProgressBar
        {
            Height = 6,
            Maximum = 1,
            Value = DriveSpace.Used(demoLimit, demoUsage),
            Margin = new Thickness(0, 6, 0, 4),
            MinWidth = 320
        });
        meter.Children.Add(Caption(Loc.T("Google アカウントの容量表示イメージです（製品版では複数の Google アカウントを同時に接続して管理できます）。")));
        card.Children.Add(meter);

        card.Children.Add(Divider());
        var count = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top };
        count.Inlines.Add(new Run(Loc.T("1 個（デモドライブ）")));
        count.Inlines.Add(new Run("　"));
        var link = new Hyperlink(new Run(Loc.T("ドライブの一覧を開く")));
        System.Windows.Automation.AutomationProperties.SetAutomationId(link, "OpenDemoAccountVaults");
        link.Click += (_, _) => OpenAccountVaults(DemoVault.DemoAccountGroupKey);
        count.Inlines.Add(link);
        card.Children.Add(AccountInfoLine(Loc.T("登録中のドライブ"), count, "DemoAccountVaultCount"));

        var frame = Card(card, 10);
        frame.Padding = new Thickness(20, 16, 20, 14);
        return frame;
    }

    /// <summary>A small state on a card's right: a dot and its words.</summary>
    private static StackPanel AccountBadge(string color, string text, string automationId)
    {
        var status = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        status.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = (Brush)new BrushConverter().ConvertFromString(color)!, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        status.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        System.Windows.Automation.AutomationProperties.SetAutomationId(status, automationId);
        return status;
    }

    /// <summary>A card's header: the cloud's icon, "Google ドライブ" and the address, and on the right the account's state and optional overflow menu button.</summary>
    private Grid AccountHeader(string email, bool dim, UIElement badge, Button? moreButton = null)
    {
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new TextBlock { Text = "", FontFamily = IconFont, FontSize = 26, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center, Opacity = dim ? 0.55 : 1 };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        header.Children.Add(icon);
        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        who.Children.Add(Strong(Loc.T("Google ドライブ"), 15));
        var address = Caption(email);
        address.Margin = new Thickness(0, 1, 0, 0);
        System.Windows.Automation.AutomationProperties.SetAutomationId(address, "AccountEmail");
        who.Children.Add(address);
        Grid.SetColumn(who, 1);
        header.Children.Add(who);
        if (moreButton is not null)
        {
            moreButton.Margin = new Thickness(8, 0, -4, 0);
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(badge);
            right.Children.Add(moreButton);
            Grid.SetColumn(right, 2);
            header.Children.Add(right);
        }
        else
        {
            Grid.SetColumn(badge, 2);
            header.Children.Add(badge);
        }
        return header;
    }

    /// <summary>Compact top-right overflow ("⋯") button for an account card with an attached Fluent <see cref="ContextMenu"/>.</summary>
    private Button AccountMoreMenuButton(Action<ContextMenu> populate)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = "\uE712",
                FontFamily = IconFont,
                FontSize = 15,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            },
            Width = 32,
            Height = 28,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ToolTip = Loc.T("その他の操作")
        };
        if (TryFindResource("SubtleFillColorSecondaryBrush") is Brush hover)
            button.Resources["ButtonBackgroundPointerOver"] = hover;
        if (TryFindResource("SubtleFillColorTertiaryBrush") is Brush pressed)
            button.Resources["ButtonBackgroundPressed"] = pressed;
        button.Resources["ButtonBorderBrushPointerOver"] = Brushes.Transparent;
        button.Resources["ButtonBorderBrushPressed"] = Brushes.Transparent;
        System.Windows.Automation.AutomationProperties.SetAutomationId(button, "AccountMoreButton");
        System.Windows.Automation.AutomationProperties.SetName(button, Loc.T("その他の操作"));

        var menu = new ContextMenu();
        Localization.UiFonts.Apply(menu);
        void Rebuild()
        {
            menu.Items.Clear();
            populate(menu);
        }
        Rebuild();
        button.ContextMenu = menu;
        button.ContextMenuOpening += (_, _) => Rebuild();
        button.Click += (_, _) =>
        {
            Rebuild();
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        };
        return button;
    }

    /// <summary>Builds a menu item for an account card's overflow menu, with optional danger red styling.</summary>
    private MenuItem AccountMenuItem(string header, string glyph, string automationId, Func<Task> action,
        bool danger = false, bool enabled = true, string? disabledReason = null)
    {
        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = IconFont,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var item = new MenuItem { Header = header, Icon = icon };
        if (danger)
        {
            var dangerBrush = new SolidColorBrush(ModernChrome.IsDark()
                ? Color.FromRgb(0xF8, 0x71, 0x71)
                : Color.FromRgb(0xDC, 0x26, 0x26));
            dangerBrush.Freeze();
            icon.Foreground = dangerBrush;
            if (enabled) item.Foreground = dangerBrush;
            else icon.Opacity = 0.4;
        }
        System.Windows.Automation.AutomationProperties.SetAutomationId(item, automationId);
        ConfigureEnabled(item, enabled, disabledReason);
        item.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception error) { TellUnexpected(error); }
        };
        return item;
    }

    /// <summary>A labelled line of a card ("登録中の保管庫" and its count).</summary>
    private static Grid AccountInfoLine(string label, UIElement value, string? automationId, VerticalAlignment verticalAlignment = VerticalAlignment.Top)
    {
        var info = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        info.ColumnDefinitions.Add(new ColumnDefinition());
        var name = new TextBlock { Text = label, FontSize = 12.5, Opacity = 0.7, Margin = new Thickness(0, 3, 20, 3), VerticalAlignment = verticalAlignment };
        info.Children.Add(name);
        if (value is FrameworkElement element)
        {
            element.Margin = new Thickness(0, 3, 0, 3);
            element.VerticalAlignment = verticalAlignment;
        }
        if (automationId is not null)
            System.Windows.Automation.AutomationProperties.SetAutomationId(value, automationId);
        Grid.SetColumn(value, 1);
        info.Children.Add(value);
        return info;
    }

    /// <summary>
    /// One signed-in Google account's card: "Google ドライブ", its address, "接続中" (or "再ログインが必要") and a top-right
    /// overflow menu ("⋯") holding "ログアウト…" (active only) and "アカウントを削除…"; its own space; how many vaults of
    /// the list are in it ("0 個" too, with the way to the list); and "ログインする…" at the bottom only when it needs a
    /// sign-in again.
    /// </summary>
    private Border GoogleAccountCard(GoogleAccountSession session, IReadOnlyList<VaultProfile> vaults, IReadOnlyList<GoogleAccountSession> sessions)
    {
        var card = new StackPanel();
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "GoogleAccountCard");
        System.Windows.Automation.AutomationProperties.SetName(card, session.Email);
        var active = session.State == GoogleAccountState.Active;
        var connected = active || session.State == GoogleAccountState.SigningOut;
        var badge = connected
            ? AccountBadge("#16A34A", Loc.T("接続中"), "AccountStatus")
            : AccountBadge("#D97706", Loc.T("再ログインが必要"), "AccountStatus");
        var removalKey = AccountRemovalKey(session.Identity);
        var moreButton = AccountMoreMenuButton(menu =>
        {
            var signingOut = _signingOut.Contains(session.Key);
            var removing = _removingAccounts.Contains(removalKey);
            if (connected)
            {
                // (a sign-out still pending, its bridges not confirmed stopped, can be tried again: never two at once for one account)
                menu.Items.Add(AccountMenuItem(
                    Loc.T("ログアウト…"),
                    "\uF3B1",
                    "SignOutGoogle",
                    () => SignOutAccountAsync(session),
                    enabled: !signingOut && !removing,
                    disabledReason: signingOut ? Loc.T("ログアウト処理を実行中です") : Loc.T("削除処理を実行中です")));
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(AccountMenuItem(
                Loc.T("アカウントを削除…"),
                "\uE74D",
                "RemoveGoogleAccount",
                () => RemoveGoogleAccountAsync(session, session.Identity),
                danger: true,
                enabled: !signingOut && !removing,
                disabledReason: signingOut ? Loc.T("ログアウト処理を実行中です") : Loc.T("削除処理を実行中です")));
        });
        card.Children.Add(AccountHeader(session.Email, dim: !active, badge, moreButton));
        if (active) card.Children.Add(StorageMeter(session));
        else if (session.Reason is NeedsReauthReason.ClientChanged or NeedsReauthReason.ClientRejected)
        {
            var whyText = session.Reason == NeedsReauthReason.ClientRejected
                ? Loc.T("Google API の接続キー（OAuth クライアント）が無効化、または 6 か月以上の未使用により Google Cloud 側で削除されました（Google ドライブ上のデータは安全に残っています）。30 日以内なら Google Cloud で復元するか、接続設定ガイドから新しい JSON キーを作成して入れ替えてください。")
                : Loc.T("Google API の接続キーが変更または無効化されました。もう一度ログインするか、JSON キーを確認してください。");
            var why = Caption(whyText);
            why.Margin = new Thickness(40, 8, 0, 0);
            System.Windows.Automation.AutomationProperties.SetAutomationId(why, "AccountNeedsReauthReason");
            card.Children.Add(why);
        }
        card.Children.Add(Divider());

        var own = session.State == GoogleAccountState.SigningOut
            ? VaultsOfAccount(session, session.Identity, vaults, sessions)
            : VaultAccounts.Of(session, vaults, sessions);
        var count = new TextBlock { Text = Loc.F("{0} 個", own.Count), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetAutomationId(count, "AccountVaultCount");
        // (a quiet way to the list of the vaults, with none too: unfolds and scrolls to this account's group)
        var targetKey = AccountKey(session.Email);
        var openVaults = ActionButton(Loc.T("ドライブの一覧を開く"), () => OpenAccountVaults(targetKey));
        openVaults.Padding = new Thickness(12, 4, 12, 4);
        openVaults.Margin = new Thickness(12, 0, 0, 0);
        openVaults.VerticalAlignment = VerticalAlignment.Center;
        System.Windows.Automation.AutomationProperties.SetAutomationId(openVaults, "OpenAccountVaults");
        var vaultsRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        vaultsRow.Children.Add(count);
        vaultsRow.Children.Add(openVaults);
        card.Children.Add(AccountInfoLine(Loc.T("登録中のドライブ"), vaultsRow, automationId: null, VerticalAlignment.Center));

        if (!connected)
        {
            var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            // (this account's own slot only, once Google proves the same subject, post-audit P0-1a; a slot migrated from an
            // earlier version whose subject is not known yet is asked for by its address, and kept under the subject proven)
            var licensed = Windows.StoreLicense.IsLicensed;
            var signIn = ActionButton(Loc.T("ログインする…"), () => _ = SignInToGoogleAsync(new GoogleSignInRequest(session.Identity,
                ExpectedKey: session.Identity.HasSubject ? session.Key : null)), accent: licensed, glyph: "");
            ConfigureEnabled(signIn, licensed, LicenseRequiredReason);
            signIn.Margin = new Thickness(0, 0, 8, 4);
            System.Windows.Automation.AutomationProperties.SetAutomationId(signIn, "SignInGoogleAccount");
            actions.Children.Add(signIn);
            if (session.Reason == NeedsReauthReason.ClientRejected)
            {
                var reconfigure = ActionButton(Loc.T("接続キー（JSON）を再設定する…"), ShowGoogleSetupWizardDialog, glyph: "\uE8E5");
                reconfigure.Margin = new Thickness(0, 0, 8, 4);
                System.Windows.Automation.AutomationProperties.SetAutomationId(reconfigure, "ReconfigureGoogleClientButton");
                actions.Children.Add(reconfigure);
            }
            card.Children.Add(actions);
        }
        var frame = Card(card, 10);
        frame.Padding = new Thickness(20, 16, 20, 14);
        return frame;
    }

    /// <summary>An account whose record cannot be read now: said as such (read again by itself), never as signed out.</summary>
    private Border UnreadAccountCard()
    {
        var card = new StackPanel();
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "UnreadAccountCard");
        card.Children.Add(AccountHeader(Loc.T("ログイン情報を読み込めません（再試行中…）"), dim: true, AccountBadge("#9CA3AF", Loc.T("確認中…"), "AccountStatus")));
        var frame = Card(card, 10);
        frame.Padding = new Thickness(20, 16, 20, 14);
        return frame;
    }

    /// <summary>
    /// An account signed out on this PC whose vaults are still on the list: "Google ドライブ", its address, "未ログイン"
    /// and a top-right overflow menu ("⋯") holding "アカウントを削除…"; its vaults ("{0} 個（ログインすると利用できます）");
    /// and "ログインする…", which signs in that very account (another chosen in the browser is not kept).
    /// </summary>
    private Border SignedOutAccountCard(GoogleAccountIdentity identity, int vaults)
    {
        var card = new StackPanel();
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "SignedOutAccountCard");
        System.Windows.Automation.AutomationProperties.SetName(card, identity.Email);
        var removalKey = AccountRemovalKey(identity);
        var moreButton = AccountMoreMenuButton(menu =>
        {
            var removing = _removingAccounts.Contains(removalKey);
            menu.Items.Add(AccountMenuItem(
                Loc.T("アカウントを削除…"),
                "\uE74D",
                "RemoveGoogleAccount",
                () => RemoveGoogleAccountAsync(null, identity),
                danger: true,
                enabled: !removing,
                disabledReason: Loc.T("削除処理を実行中です")));
        });
        card.Children.Add(AccountHeader(identity.Email, dim: true, AccountBadge("#9CA3AF", Loc.T("未ログイン"), "AccountStatus"), moreButton));
        card.Children.Add(Divider());
        card.Children.Add(AccountInfoLine(Loc.T("登録中のドライブ"), new TextBlock { Text = Loc.F("{0} 個（ログインすると利用できます）", vaults), TextWrapping = TextWrapping.Wrap }, "AccountVaultCount"));
        var licensed = Windows.StoreLicense.IsLicensed;
        var signIn = ActionButton(Loc.T("ログインする…"), () => _ = SignInToGoogleAsync(new GoogleSignInRequest(identity)), accent: licensed, glyph: "");
        ConfigureEnabled(signIn, licensed, LicenseRequiredReason);
        System.Windows.Automation.AutomationProperties.SetAutomationId(signIn, "SignInGoogleAccount");
        var actions = Row(signIn);
        actions.Margin = new Thickness(0, 12, 0, 0);
        card.Children.Add(actions);
        var frame = Card(card, 10);
        frame.Padding = new Thickness(20, 16, 20, 14);
        return frame;
    }

    /// <summary>
    /// "Google API 接続（全アカウント共通）": the project of the user's own client, what that means, and
    /// "別の JSON キーに入れ替える…" (opens the overwrite warning → setup guide, once for every account).
    /// </summary>
    private Border GoogleApiCard()
    {
        var card = new StackPanel();
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "GoogleApiCard");
        card.Children.Add(Strong(Loc.T("Google API 接続（全アカウント共通）"), 14));
        var project = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetAutomationId(project, "AccountProject");
        project.Inlines.Add(new Run(Loc.F("プロジェクト：{0}（自分の OAuth クライアントで直接通信）", GoogleAccount.Project ?? "?")));
        project.Inlines.Add(new LineBreak());
        var how = new Run(Loc.T("自分の Google API 登録を使い、PlainDrive が Google ドライブと直接通信します。")) { FontSize = 12 };
        how.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
        project.Inlines.Add(how);
        card.Children.Add(project);
        var replaceJson = ActionButton(Loc.T("別の JSON キーに入れ替える…"), ShowGoogleSetupWizardDialog, glyph: "");
        replaceJson.Margin = new Thickness(0, 0, 8, 4);
        System.Windows.Automation.AutomationProperties.SetAutomationId(replaceJson, "ReplaceGoogleClient");
        var exportJson = ActionButton(Loc.T("接続キー（JSON）をバックアップ…"), ExportGoogleClientJson, glyph: "\uE74E");
        exportJson.Margin = new Thickness(0, 0, 8, 4);
        exportJson.IsEnabled = GoogleAuth.HasClient;
        System.Windows.Automation.AutomationProperties.SetAutomationId(exportJson, "ExportGoogleClient");
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(replaceJson);
        actions.Children.Add(exportJson);
        card.Children.Add(actions);
        var frame = Card(card, 10);
        frame.Padding = new Thickness(20, 16, 20, 14);
        return frame;
    }

    // ---------------------------------------------------------------- signing out of one account

    /// <summary>The Google accounts with an operation of the window under way (a vault being made or brought in): not signed out meanwhile.</summary>
    private readonly HashSet<GoogleAccountKey> _accountsInUse = [];

    /// <summary>The accounts whose sign-out is under way here (one at a time per account: two clicks never both delete).</summary>
    private readonly HashSet<GoogleAccountKey> _signingOut = [];

    /// <summary>The accounts whose full removal from this PC is under way here (prevents duplicate concurrent removals).</summary>
    private readonly HashSet<string> _removingAccounts = new(StringComparer.Ordinal);

    private static string AccountRemovalKey(GoogleAccountIdentity identity) => identity.CursorId;

    /// <summary>
    /// The ordering of a sign-out (post-audit P0-2a), apart from its questions: no request goes out for the account any
    /// more and its vaults resolve as signed out (their bridges no longer wanted); its vaults' keys leave memory; then
    /// <paramref name="release"/> waits until their Explorer folders were let go of as a locked vault's (Fable V-1: each
    /// bridge disconnects and takes its folder out of Explorer, its cloud-only placeholders removed, so no list of the
    /// vault's names is left in the folder); then <paramref name="settle"/> stops and drains their bridges (disconnected
    /// from Windows, every worker ended), and only then is the grant deleted. A settlement that fails leaves the account
    /// signing out with its grant intact (tried again by the next "ログアウト…", which begins nothing twice). A last step
    /// that fails (the record neither deleted nor marked revoked) never leaves it signing out: it needs a sign-in again
    /// (<see cref="GoogleAccountRegistry.FailSignOut"/>, Fable V-3), and the failure is thrown. Every other account and
    /// its bridges are left as they are.
    /// </summary>
    internal static async Task SettleAndCompleteSignOutAsync(GoogleAccountRegistry registry, GoogleAccountSession session, IReadOnlyList<VaultProfile> own, Func<Task> settle,
        Func<IReadOnlyList<VaultProfile>, Task>? release = null)
    {
        if (session.State != GoogleAccountState.SigningOut && !registry.BeginSignOut(session)) return;
        NativeUnlock.SuspendForAccount(own, session.Key);
        if (release is not null) await release(own);
        await settle();
        try { registry.CompleteSignOut(session); }
        catch (Exception)
        {
            registry.FailSignOut(session);
            throw;
        }
    }

    /// <summary>
    /// Waits (at most half a minute each) until the Explorer folders of <paramref name="vaults"/> were let go of, as when
    /// one is taken off the list (<see cref="ReleasedByExplorerAsync"/>): their bridges disconnected and took the folders
    /// out of Explorer as locked (Fable V-1). One that did not in time is written to the log; the sign-out goes on.
    /// </summary>
    private async Task ReleaseExplorerFoldersAsync(IReadOnlyList<VaultProfile> vaults)
    {
        var shown = vaults.Where(vault =>
            (vault.ExplorerSync && vault.SyncFolder.Length > 0)
            || Windows.DokanUsbDriveProvider.IsMountedOrStopping(vault.Id)
        ).ToList();
        var released = await Task.WhenAll(shown.Select(vault => ReleasedByExplorerAsync(vault)));
        for (var index = 0; index < shown.Count; index++)
            if (!released[index]) Console.Error.WriteLine($"Sign-out: {Windows.AppLog.Redacted(shown[index].Id)} was not let go of by Explorer in time.");
    }

    /// <summary>
    /// Whether an account is in use in memory (O(1), zero disk I/O): a transfer/download/delete of one of its vaults
    /// (or into its Drive), an Explorer folder sending or receiving, or a vault being made or brought in with it.
    /// Another account's work never keeps it from being signed out.
    /// </summary>
    internal bool AccountBusy(GoogleAccountSession session, IReadOnlyList<VaultProfile> accountVaults, bool includePendingVirtualUsbSaves = true)
    {
        var ids = accountVaults.Select(vault => vault.Id).ToHashSet(StringComparer.Ordinal);
        if (_queue.Jobs.Any(job => job.IsActive && (ids.Contains(job.VaultId) || job.Account == session.Key))) return true;
        if (_accountsInUse.Contains(session.Key)) return true;
        try { return accountVaults.Any(vault => IsVaultBusyWithTransfers(vault.Id, includePendingVirtualUsbSaves: includePendingVirtualUsbSaves)); }
        catch (InvalidOperationException) { return false; }
    }

    private async Task<(string Title, string Message)?> AccountSignOutBlockAsync(GoogleAccountSession session, IReadOnlyList<VaultProfile> own, bool includePendingVirtualUsbSaves = true)
    {
        string BusyText() => Loc.F("{0} のドライブでファイルの転送・ダウンロード・削除を実行中、または他のアプリで書き込み用に開いているファイルがあります。すべての操作を完了し、編集中のアプリを閉じてからログアウトしてください。", session.Email);
        if (AccountBusy(session, own, includePendingVirtualUsbSaves))
            return (Loc.T("転送中・編集中はログアウトできません"), BusyText());
        var writeTargets = own
            .Where(vault => vault.SyncFolder.Length > 0)
            .Select(vault => (vault.SyncFolder, LocalOnly: VaultCatalog.LocalOnlyFolders(vault)))
            .ToList();
        if (writeTargets.Count > 0 && await Task.Run(() => writeTargets.Any(target => Windows.CloudFilesProvider.HasFilesOpenForWriting(target.SyncFolder, target.LocalOnly))))
            return (Loc.T("転送中・編集中はログアウトできません"), BusyText());
        if (await Task.Run(() => Windows.VaultFilesInUse.FindInAnyVault(own)) is var (_, open))
            return (Loc.T("ファイルが使用中です"), Windows.VaultFilesInUse.OperationBlockedMessage(open));
        if (AccountBusy(session, own, includePendingVirtualUsbSaves))
            return (Loc.T("転送中・編集中はログアウトできません"), BusyText());
        return null;
    }

    /// <summary>
    /// "ログアウト…" of one account (Fable §5.6, 判断 1): not while that account is in use (looked at again after the
    /// question); asked first, saying whether other accounts stay signed in and how many of its vaults are unlocked. Then
    /// in this order: no request goes out for it any more; its vaults only are locked (their keys of automatic unlocking
    /// stay, and they open by themselves again once it is signed in again); their bridges stop; its record is deleted on
    /// this PC only (nothing is revoked at Google: another PC with the same key stays signed in); what was remembered of
    /// it goes. Every other account, its vaults, transfers and Explorer folders are left as they are.
    /// </summary>
    private async Task SignOutAccountAsync(GoogleAccountSession session)
    {
        if (IsSigningIn) return;
        if (!_signingOut.Add(session.Key)) return;
        string? signOutError = null;
        var attempted = false;
        try
        {
            var registry = GoogleAccounts.Current;
            var own = VaultsOfAccount(session, session.Identity, AppSettings.Load().Vaults, registry.Sessions);
            var (proceedPending, discardPending) = await ConfirmDiscardPendingVirtualUsbSavesAsync(DialogOwner, own.Select(v => v.Id).ToList());
            if (!proceedPending) return;
            if (await AccountSignOutBlockAsync(session, own, includePendingVirtualUsbSaves: !discardPending) is { } block)
            {
                Dialogs.Message(DialogOwner, block.Title, block.Message);
                return;
            }
            var connected = own.Count(NativeUnlock.IsConnected);
            var othersRemain = registry.ActiveSessions.Any(other => other != session);
            var message = othersRemain
                ? Loc.T("再度ログインするまで、このアカウントのドライブは利用できなくなります。Google ドライブ上のデータは消えません。他のログイン中アカウントには影響しません。")
                : Loc.T("再度ログインするまで、このアカウントのドライブは利用できなくなります。Google ドライブ上のデータは消えません。");
            if (connected > 0) message += "\n\n" + Loc.F("このアカウントの接続中ドライブ（{0} 個）は切断（非表示）になります。再度ログインすると自動で再接続されます。", connected);
            var confirmTitle = Loc.F("{0} からログアウトしますか？", session.Email);
            if (!Dialogs.Confirm(DialogOwner, confirmTitle, message, Loc.T("ログアウトする"), cancelFirst: true, cancelText: Loc.T("しない"))) return;
            // (a transfer or file open may have begun while the question was open: looked at again, E-14)
            own = VaultsOfAccount(session, session.Identity, AppSettings.Load().Vaults, registry.Sessions);
            if (await AccountSignOutBlockAsync(session, own, includePendingVirtualUsbSaves: !discardPending) is { } blockAfter)
            {
                Dialogs.Message(DialogOwner, blockAfter.Title, blockAfter.Message);
                return;
            }
            attempted = true;
            try
            {
                // Only this account's vaults: another account's keys and Explorer folders are not touched (M-4). Its bridges
                // are disconnected and drained before its grant goes (P0-2a); a tray that cannot confirm that is a setup error.
                var settle = BridgesSettled ?? throw new InvalidOperationException("No bridge settlement is wired for the sign-out.");
                await SettleAndCompleteSignOutAsync(registry, session, own, settle, ReleaseExplorerFoldersAsync);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Console.Error.WriteLine($"Sign-out: {Windows.AppLog.Describe(error)}");
                signOutError = error.Message;
            }
        }
        finally
        {
            _signingOut.Remove(session.Key);
            if (attempted)
            {
                if (session.State == GoogleAccountState.Removed)
                {
                    Vault.VaultStorage.Evict(session.Key);
                    DriveSpace.Forget(session.Key);
                    if (_driveVaultsAccount == session.Key) ForgetDriveVaults();
                    if (_chosenAccount == session.Key) _chosenAccount = null;
                }
                ApplySettings();
            }
        }
        if (signOutError is not null) Dialogs.Message(DialogOwner, Loc.T("ログアウトできませんでした"), signOutError);
    }

    // ---------------------------------------------------------------- removing an account and its local PC data

    /// <summary>Confirmation dialog for removing a Google account and all of its local PC data, reusing <see cref="AccountRemoveSummary"/>.</summary>
    internal static bool ConfirmRemoveAccount(Window? owner, GoogleAccountIdentity identity, IReadOnlyList<VaultProfile> own) =>
        Dialogs.Confirm(owner,
            Loc.T("アカウントをアプリから削除しますか？"),
            own.Count > 0
                ? Loc.F("「{0}」と、このアカウントに登録されているドライブ（{1} 個）をこのPCの PlainDrive から削除します。", identity.Email, own.Count) + "\n" + RemoveTransferNote
                : Loc.F("「{0}」をこのPCの PlainDrive から削除します。", identity.Email),
            Loc.T("アカウントを削除する"),
            cancelFirst: true,
            cancelText: Loc.T("しない"),
            visual: AccountRemoveSummary(own),
            width: RemoveDialogWidth);

    private async Task<(string Title, string Message)?> AccountRemovalBlockAsync(
        GoogleAccountSession? session, GoogleAccountIdentity identity, IReadOnlyList<VaultProfile> own, bool includePendingVirtualUsbSaves = true)
    {
        string BusyMessage() => Loc.F("{0} のドライブでファイルの転送・ダウンロード・削除を実行中、または他のアプリで書き込み用に開いているファイルがあります。すべての操作を完了し、編集中のアプリを閉じてからもう一度実行してください。", identity.Email);
        if (session is not null && (_accountsInUse.Contains(session.Key) || AccountBusy(session, own, includePendingVirtualUsbSaves)))
            return (TransferBlockTitle, BusyMessage());
        foreach (var vault in own)
        {
            if (await TransferBlockAsync(vault, includePendingVirtualUsbSaves: includePendingVirtualUsbSaves) is { } block)
                return block;
        }
        if (session is not null && (_accountsInUse.Contains(session.Key) || AccountBusy(session, own, includePendingVirtualUsbSaves)))
            return (TransferBlockTitle, BusyMessage());
        return null;
    }

    /// <summary>
    /// "アカウントを削除…": removes a Google account (active, needing re-auth, or signed-out) and all of its registered
    /// vaults and local PC data (sign-in token, vaults list entries, automatic unlock keys, search indices, Explorer entries,
    /// and local synced vault folders) while leaving the Google account and Google Drive files untouched.
    /// </summary>
    internal async Task RemoveGoogleAccountAsync(GoogleAccountSession? session, GoogleAccountIdentity identity)
    {
        if (IsSigningIn) return;
        if (session is not null && _signingOut.Contains(session.Key)) return;
        var removalKey = AccountRemovalKey(identity);
        if (!_removingAccounts.Add(removalKey)) return;
        try
        {
            var registry = GoogleAccounts.Current;
            IReadOnlyList<VaultProfile> OwnVaults() =>
                VaultsOfAccount(session, identity, AppSettings.Load().Vaults, registry.Sessions);

            var own = OwnVaults();
            var (proceedPending, discardPending) = await ConfirmDiscardPendingVirtualUsbSavesAsync(DialogOwner, own.Select(v => v.Id).ToList());
            if (!proceedPending) return;
            if (await AccountRemovalBlockAsync(session, identity, own, includePendingVirtualUsbSaves: !discardPending) is { } blockBefore)
            {
                Dialogs.Message(DialogOwner, blockBefore.Title, blockBefore.Message);
                Refresh();
                return;
            }
            if (!ConfirmRemoveAccount(DialogOwner, identity, own)) return;

            // Re-check after confirmation in case transfers, edits, or unsent files started while the dialog was open.
            own = OwnVaults();
            if (await AccountRemovalBlockAsync(session, identity, own, includePendingVirtualUsbSaves: !discardPending) is { } blockAfter)
            {
                Dialogs.Message(DialogOwner, blockAfter.Title, blockAfter.Message);
                Refresh();
                return;
            }

            // 1. Lock every vault belonging to this account, cancel queue jobs, and wait until Explorer releases its folders.
            foreach (var vault in own)
            {
                NativeUnlock.Lock(vault);
                await Queue.CancelVaultAsync(vault.Id);
                if (!await ReleasedByExplorerAsync(vault))
                {
                    Dialogs.Message(DialogOwner, Loc.T("まだ削除できません"), Loc.T("エクスプローラー連携の終了が完了しませんでした。数秒おいてからもう一度お試しください。"));
                    Refresh();
                    return;
                }
            }

            // 2. Settle bridges and remove the local Google account session token (if present).
            if (session is not null && session.State != GoogleAccountState.Removed)
            {
                if (!_signingOut.Add(session.Key)) return;
                string? removeError = null;
                try
                {
                    var settle = BridgesSettled ?? (() => Task.CompletedTask);
                    await SettleAndCompleteSignOutAsync(registry, session, own, settle, ReleaseExplorerFoldersAsync);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    Console.Error.WriteLine($"Account removal: {Windows.AppLog.Describe(error)}");
                    removeError = error.Message;
                }
                finally
                {
                    _signingOut.Remove(session.Key);
                    if (session.State == GoogleAccountState.Removed)
                    {
                        Vault.VaultStorage.Evict(session.Key);
                        DriveSpace.Forget(session.Key);
                        if (_driveVaultsAccount == session.Key) ForgetDriveVaults();
                        if (_chosenAccount == session.Key) _chosenAccount = null;
                    }
                }
                if (removeError is not null)
                {
                    ApplySettings();
                    Refresh();
                    Dialogs.Message(DialogOwner, Loc.T("アカウントを削除できませんでした"), removeError);
                    return;
                }
            }

            // 3. Remove all vaults belonging to this account from AppSettings (keeping other accounts' vaults intact).
            if (own.Count > 0)
            {
                var ownIds = own.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
                if (!Save(s => s with { Vaults = s.Vaults.Where(v => !ownIds.Contains(v.Id)).ToList() }))
                {
                    ApplySettings();
                    Refresh();
                    return;
                }
            }

            // 4. Forget automatic unlock keys & encrypted search indices, and delete synced local vault folders.
            var deletions = new List<Task<bool>>();
            foreach (var vault in own)
            {
                NativeUnlock.Forget(vault);
                ForgetSearchIndex(vault);
                if (vault.SyncFolder.Length > 0)
                    deletions.Add(DeleteLocalFolderWhenReleasedAsync(vault));
            }
            if (deletions.Count > 1)
                LastLocalFolderDeletion = Task.WhenAll(deletions);

            ApplySettings();
            Refresh();

            Dialogs.Message(DialogOwner,
                Loc.T("アカウントを削除しました"),
                own.Count > 0
                    ? Loc.F("「{0}」と登録されていたドライブのこのPC上の設定を削除しました。\nGoogle ドライブ上のファイルはそのまま残っています。", identity.Email)
                    : Loc.F("「{0}」をこのPCの PlainDrive から削除しました。", identity.Email),
                buttonText: Loc.T("OK"));
        }
        finally
        {
            _removingAccounts.Remove(removalKey);
        }
    }
}
