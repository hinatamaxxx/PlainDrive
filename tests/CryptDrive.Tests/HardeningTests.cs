using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// UI safety checks: choice dialogs laid out so no choice is cut off, and password advice without refusing a short one.
/// </summary>
public sealed class HardeningTests
{
    [Theory]
    [InlineData(new[] { "はい", "いいえ" }, false)]
    [InlineData(new[] { "パスワードで解錠", "回復キーで解錠" }, false)]
    [InlineData(new[] { "Unlock with password", "Unlock with recovery key" }, true)]
    [InlineData(new[] { "Fotos", "Arbeit", "Privat" }, true)]
    public void Many_or_long_choices_are_stacked(string[] options, bool stacked) =>
        Assert.Equal(stacked, Dialogs.StacksChoices(options));

    [Fact]
    public void A_short_password_gets_a_hint_but_is_not_refused()
    {
        Assert.NotNull(CryptDriveWindow.PasswordAdvice("short"));
        Assert.Null(CryptDriveWindow.PasswordAdvice("long enough"));
        Assert.Null(CryptDriveWindow.PasswordAdvice(""));
    }
}
