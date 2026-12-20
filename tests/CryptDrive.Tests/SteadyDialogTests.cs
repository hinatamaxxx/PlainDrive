using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CryptDrive.Localization;
using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// A check box, a switch or the eye of a password never changes the size of the window it is in: the lock dialog's
/// words under "このPCに保存した自動解錠キーも削除する" keep room for the longer of their two texts in every language, and
/// a password input is as tall shown as hidden.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class SteadyDialogTests
{
    private static T Find<T>(DependencyObject parent, Func<T, bool> which) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T found && which(found)) return found;
            if (Find(child, which) is { } deeper) return deeper;
        }
        return null!;
    }

    [Fact]
    public void TheLockDialogKeepsItsSizeWhenItsBoxIsCheckedInEveryLanguage()
    {
        WindowPagesTests.OnSta(() =>
        {
            try
            {
                foreach (var (code, _) in Loc.Languages.Where(language => language.Code.Length > 0))
                {
                    Loc.SetForTesting(code);
                    var sizes = new List<(double Width, double Height)>();
                    string? first = null, checkedText = null;
                    Dialogs.ShowForTesting = window =>
                    {
                        // (the app's icon is made once, on another test's thread)
                        window.Icon = null;
                        window.ShowActivated = false;
                        window.Left = -20000;
                        window.Top = -20000;
                        window.Show();
                        window.UpdateLayout();
                        var box = Find<CheckBox>(window, check => System.Windows.Automation.AutomationProperties.GetAutomationId(check) == "ConfirmOption");
                        var note = Find<TextBlock>(window, text => System.Windows.Automation.AutomationProperties.GetAutomationId(text) == "ConfirmOptionNote");
                        first = note.Text;
                        sizes.Add((window.ActualWidth, window.ActualHeight));
                        foreach (var on in new[] { true, false, true })
                        {
                            box.IsChecked = on;
                            window.UpdateLayout();
                            if (on) checkedText = note.Text;
                            sizes.Add((window.ActualWidth, window.ActualHeight));
                        }
                        window.Close();
                    };
                    const string shortNote = "Option is off: current settings stay unchanged.";
                    const string longNote = "Option is on: this longer explanatory note wraps across multiple lines to verify that Dialogs.ConfirmWithCheck reserves enough vertical room up front so toggling the checkbox never resizes the dialog window.";
                    string NoteFor(bool on) => on ? longNote : shortNote;
                    Dialogs.ConfirmWithCheck(null, "Confirm action?", "Verify steady height when toggling an option.", "Enable additional option", NoteFor, Loc.T("ロックする"), cancelText: Loc.T("しない"));
                    Assert.Equal(4, sizes.Count);
                    // The words do change; the window does not, not by a fraction of a DIP.
                    Assert.Equal(shortNote, first);
                    Assert.Equal(longNote, checkedText);
                    Assert.All(sizes, size => Assert.Equal(sizes[0], size));
                }
            }
            finally
            {
                Dialogs.ShowForTesting = null;
                Loc.SetForTesting(Loc.Source);
            }
        });
    }

    [Fact]
    public void ThePasswordInputIsAsTallShownAsHidden()
    {
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var box = new SecretBox { Width = 400 };
            var window = new Window { Content = box, SizeToContent = SizeToContent.Height, Width = 440, ShowActivated = false, Left = -20000, Top = -20000 };
            try
            {
                window.Show();
                box.Password = "pa ss 日本語!";
                window.UpdateLayout();
                var heights = new List<double> { window.ActualHeight };
                foreach (var show in new[] { true, false, true, false })
                {
                    box.Reveal(show);
                    window.UpdateLayout();
                    heights.Add(window.ActualHeight);
                }
                Assert.All(heights, height => Assert.Equal(heights[0], height));
                Assert.Equal("pa ss 日本語!", box.Password);
            }
            finally { window.Close(); }
        });
    }

    /// <summary>The room kept for words that change: the longest of them, whichever is shown.</summary>
    [Fact]
    public void ASteadyNoteIsAsTallAsItsLongestText()
    {
        WindowPagesTests.OnSta(() =>
        {
            var (area, said) = Dialogs.SteadyNote(["短い", string.Concat(Enumerable.Repeat("長い文章です。", 30))], () => new TextBlock { TextWrapping = TextWrapping.Wrap });
            said.Text = "短い";
            area.Measure(new Size(300, double.PositiveInfinity));
            var tall = area.DesiredSize.Height;
            said.Text = string.Concat(Enumerable.Repeat("長い文章です。", 30));
            area.Measure(new Size(300, double.PositiveInfinity));
            Assert.Equal(tall, area.DesiredSize.Height);
            Assert.True(tall > 40);
            Assert.All(area.Children.OfType<TextBlock>().Where(text => !ReferenceEquals(text, said)), sizer =>
            {
                Assert.Equal(Visibility.Hidden, sizer.Visibility);
                Assert.False(sizer.IsHitTestVisible);
                Assert.False(sizer.Focusable);
            });
        });
    }
}
