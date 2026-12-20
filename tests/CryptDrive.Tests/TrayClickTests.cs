using CryptDrive.Upload;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The notification-area icon's clicks (<see cref="TrayClickGate"/>): a left click acts at once when the double-click
/// does nothing; with a double-click action, a double-click never shows the single click's action, and a single click
/// acts only once Windows' double-click time is over.
/// </summary>
public sealed class TrayClickTests
{
    private static TrayClickGate Gate(TrayClickAction left, TrayClickAction right, TrayClickAction @double) =>
        new(() => new TrayClickSettings(left, right, @double));

    [Fact]
    public void A_new_installation_opens_the_progress_on_a_click_and_the_explorer_on_a_double_click()
    {
        Assert.Equal(new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer), TrayClickSettings.From(new AppSettings()));
        Assert.Equal(TrayClickSettings.Default, TrayClickSettings.From(new AppSettings()));
    }

    [Fact]
    public void Unknown_or_unsuitable_values_fall_back_to_the_defaults()
    {
        var read = TrayClickSettings.From(new AppSettings { TrayLeftClick = "Menu", TrayRightClick = "explorer", TrayDoubleClick = "nonsense" });
        Assert.Equal(TrayClickSettings.Default, read);
        var chosen = TrayClickSettings.From(new AppSettings { TrayLeftClick = "Flyout", TrayRightClick = "Menu", TrayDoubleClick = "Settings" });
        Assert.Equal(new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Menu, TrayClickAction.Settings), chosen);
    }

    [Fact]
    public void Without_a_double_click_action_a_left_click_acts_at_once()
    {
        var gate = Gate(TrayClickAction.Explorer, TrayClickAction.Flyout, TrayClickAction.None);
        var click = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Explorer, click.Run);
        Assert.False(click.StartWait);
        Assert.False(gate.Waiting);
        // The second click of a quick double-click does nothing (it does not undo the first).
        Assert.Equal(TrayClickAction.None, gate.LeftDoubleClick(flyoutOpen: false).Run);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void With_a_double_click_action_the_first_click_waits_and_a_double_click_shows_nothing_else()
    {
        var gate = Gate(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer);
        var first = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.None, first.Run);
        Assert.True(first.StartWait);
        Assert.True(gate.Waiting);

        var second = gate.LeftDoubleClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Explorer, second.Run);
        Assert.True(second.StopWait);
        Assert.False(gate.Waiting);
        // The wait was stopped: even if its tick came late, the single click's flyout never shows.
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void With_a_double_click_action_a_single_click_acts_once_the_wait_is_over()
    {
        var gate = Gate(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Settings);
        Assert.True(gate.LeftClick(flyoutOpen: false).StartWait);
        var over = gate.WaitOver();
        Assert.Equal(TrayClickAction.Flyout, over.Run);
        Assert.True(over.StopWait);
        Assert.False(gate.Waiting);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void A_click_on_the_open_flyout_closes_it_at_once()
    {
        var gate = Gate(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer);
        var left = gate.LeftClick(flyoutOpen: true);
        Assert.True(left.CloseFlyout);
        Assert.Equal(TrayClickAction.None, left.Run);
        Assert.False(left.StartWait);
        var right = gate.RightClick(flyoutOpen: true);
        Assert.True(right.CloseFlyout);
        Assert.Equal(TrayClickAction.None, right.Run);
    }

    [Fact]
    public void A_right_click_acts_at_once_and_drops_a_waiting_left_click()
    {
        var gate = Gate(TrayClickAction.Flyout, TrayClickAction.Menu, TrayClickAction.Explorer);
        Assert.True(gate.LeftClick(flyoutOpen: false).StartWait);
        var right = gate.RightClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Menu, right.Run);
        Assert.True(right.StopWait);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void A_changed_setting_applies_to_the_next_click()
    {
        var settings = new TrayClickSettings(TrayClickAction.Explorer, TrayClickAction.Flyout, TrayClickAction.None);
        var gate = new TrayClickGate(() => settings);
        Assert.Equal(TrayClickAction.Explorer, gate.LeftClick(false).Run);
        settings = settings with { Left = TrayClickAction.Settings, Double = TrayClickAction.Explorer };
        Assert.True(gate.LeftClick(false).StartWait);
        Assert.Equal(TrayClickAction.Settings, gate.WaitOver().Run);
    }

    [Fact]
    public void Two_left_clicks_within_double_click_wait_run_the_double_click_action_only()
    {
        var now = 1000L;
        var gate = new TrayClickGate(() => new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer), () => now, () => 500);
        var first = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.None, first.Run);
        Assert.True(first.StartWait);
        Assert.True(gate.Waiting);

        now += 120;
        var second = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Explorer, second.Run);
        Assert.True(second.StopWait);
        Assert.False(second.StartWait);
        Assert.False(gate.Waiting);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void Trailing_left_click_right_after_double_click_is_ignored()
    {
        var now = 2000L;
        var gate = new TrayClickGate(() => new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer), () => now, () => 500);
        Assert.True(gate.LeftClick(flyoutOpen: false).StartWait);

        now += 100;
        var dbl = gate.LeftDoubleClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Explorer, dbl.Run);
        Assert.True(dbl.StopWait);
        Assert.False(gate.Waiting);

        now += 20;
        var trailing = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickDecision.Nothing, trailing);
        Assert.False(gate.Waiting);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void Duplicate_double_click_after_two_left_clicks_runs_once_and_recovers_after_window()
    {
        var now = 3000L;
        var gate = new TrayClickGate(() => new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Settings), () => now, () => 500);
        Assert.True(gate.LeftClick(flyoutOpen: false).StartWait);

        now += 100;
        var second = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Settings, second.Run);
        Assert.True(second.StopWait);

        now += 10;
        var duplicate = gate.LeftDoubleClick(flyoutOpen: false);
        Assert.Equal(TrayClickDecision.Nothing, duplicate);
        Assert.False(gate.Waiting);

        // Once the double-click window passes, a normal single click waits and runs Left as usual.
        now += 600;
        var nextSingle = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.None, nextSingle.Run);
        Assert.True(nextSingle.StartWait);
        Assert.True(gate.Waiting);
        Assert.Equal(TrayClickAction.Flyout, gate.WaitOver().Run);
    }
}
