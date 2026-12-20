using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CryptDrive.Upload;

/// <summary>
/// A password input with Windows 11's eye button inside it (at the right end of the box, over its padding), so what was typed can be checked before it is used (a
/// vault's password cannot be recovered). Hidden, the text is in a <see cref="PasswordBox"/>; shown, it is moved into a
/// <see cref="TextBox"/> (and back, the TextBox emptied, when hidden again), so it is never kept in both at once. The
/// box not in use is hidden, not taken away (<see cref="Visibility.Hidden"/>: no focus, no clicks, out of the Tab order),
/// so the input keeps the height of the taller of the two: pressing the eye never changes the size of the dialog.
/// </summary>
public sealed class SecretBox : Grid
{
    private const string ShowGlyph = "";
    private const string HideGlyph = "";

    /// <summary>The room at the right of the text, under the eye button, so what is typed never runs beneath it.</summary>
    internal static readonly Thickness InputPadding = new(10, 6, 36, 6);

    private readonly PasswordBox _hidden = new() { Padding = InputPadding };
    private readonly TextBox _shown = new() { Visibility = Visibility.Hidden, IsUndoEnabled = false, Padding = InputPadding };
    private readonly TextBlock _glyph = new() { Text = ShowGlyph, FontFamily = CryptDriveWindow.IconFont, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _eye;
    private bool _moving;

    /// <summary>The text changed (typed, set or cleared; not when it only moves between hidden and shown).</summary>
    public event Action? PasswordChanged;

    public SecretBox()
    {
        SetAutomationName(Loc.T("パスワード"), "VaultPassword");
        // (as a PasswordBox does: no IME, so a shown password is typed exactly as a hidden one)
        InputMethod.SetIsInputMethodEnabled(_shown, false);
        // (a password shown is copied out only with the marks of a secret, and never dragged out: as the recovery key, run-5-neon #3)
        Dialogs.ProtectSecretText(_shown);
        Children.Add(_hidden);
        Children.Add(_shown);
        // Inside the box, at its right end (one cell, the button over the input), as Windows 11's password boxes: no
        // background of its own until the pointer is on it (a faint rounded one then).
        _eye = ModernChrome.IconButton(ShowGlyph, Loc.T("パスワードを表示"), () => { });
        _eye.Content = _glyph;
        _eye.Width = 30;
        _eye.Height = 26;
        _eye.Margin = new Thickness(0, 0, 4, 0);
        _eye.HorizontalAlignment = HorizontalAlignment.Right;
        _eye.VerticalAlignment = VerticalAlignment.Center;
        _eye.Focusable = false;
        _eye.IsTabStop = false;
        _eye.Cursor = Cursors.Arrow;
        // (out of the Tab order, so Tab goes from this input straight to the next one: a password manager's auto-type
        // presses Tab between the fields it fills)
        KeyboardNavigation.SetIsTabStop(_eye, false);
        Children.Add(_eye);
        _hidden.PasswordChanged += (_, _) => { if (!_moving) PasswordChanged?.Invoke(); };
        _shown.TextChanged += (_, _) => { if (!_moving) PasswordChanged?.Invoke(); };
        _eye.Click += (_, _) => Reveal(!IsRevealed);
        // The box itself can take the focus (a window giving it back, a password manager's auto-type), and hands it on
        // to the input that is showing at once; it is no stop of its own for Tab, so Tab still goes from input to input.
        Focusable = true;
        FocusVisualStyle = null;
        KeyboardNavigation.SetIsTabStop(this, false);
        GotFocus += (_, e) => { if (ReferenceEquals(e.OriginalSource, this)) FocusInput(); };
    }

    /// <summary>
    /// Names the input (both boxes) for password managers and screen readers: <paramref name="name"/> as read out,
    /// <paramref name="automationId"/> ("VaultPassword", "VaultPasswordConfirm") as matched.
    /// </summary>
    public void SetAutomationName(string name, string automationId)
    {
        foreach (var box in new Control[] { _hidden, _shown })
        {
            System.Windows.Automation.AutomationProperties.SetName(box, name);
            System.Windows.Automation.AutomationProperties.SetAutomationId(box, automationId);
        }
    }

    /// <summary>Selects what was typed (to be typed over after a wrong password).</summary>
    public void SelectAll()
    {
        if (IsRevealed) _shown.SelectAll();
        else _hidden.SelectAll();
    }

    /// <summary>Whether the text is shown (the eye was pressed).</summary>
    public bool IsRevealed => _shown.Visibility == Visibility.Visible;

    public string Password
    {
        get => IsRevealed ? _shown.Text : _hidden.Password;
        set
        {
            if (IsRevealed) _shown.Text = value;
            else _hidden.Password = value;
        }
    }

    /// <summary>Shows or hides the text, moving it to the other box and keeping the focus in the input.</summary>
    public void Reveal(bool show)
    {
        if (show == IsRevealed) return;
        _moving = true;
        try
        {
            if (show)
            {
                _shown.Text = _hidden.Password;
                _hidden.Clear();
                _hidden.Visibility = Visibility.Hidden;
                _shown.Visibility = Visibility.Visible;
            }
            else
            {
                _hidden.Password = _shown.Text;
                _shown.Clear();
                _shown.Visibility = Visibility.Hidden;
                _hidden.Visibility = Visibility.Visible;
            }
        }
        finally { _moving = false; }
        _glyph.Text = show ? HideGlyph : ShowGlyph;
        _eye.ToolTip = show ? Loc.T("パスワードを隠す") : Loc.T("パスワードを表示");
        System.Windows.Automation.AutomationProperties.SetName(_eye, (string)_eye.ToolTip);
        FocusInput();
    }

    /// <summary>Empties both boxes (the text is gone whether it was shown or hidden).</summary>
    public void Clear()
    {
        _moving = true;
        try
        {
            _hidden.Clear();
            _shown.Clear();
        }
        finally { _moving = false; }
        PasswordChanged?.Invoke();
    }

    /// <summary>Puts the keyboard focus in the input that is showing, with the caret at the end.</summary>
    public void FocusInput()
    {
        if (!IsRevealed)
        {
            _hidden.Focus();
            if (System.Windows.Documents.EditingCommands.MoveToLineEnd.CanExecute(null, _hidden))
                System.Windows.Documents.EditingCommands.MoveToLineEnd.Execute(null, _hidden);
            return;
        }
        _shown.Focus();
        _shown.CaretIndex = _shown.Text.Length;
    }
}
