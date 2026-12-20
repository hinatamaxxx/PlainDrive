using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Real-HWND tests for CryptDrive's standard WPF Fluent <see cref="FittedComboBox"/> +
/// <see cref="CryptDriveWindow.GuardDropDown"/> (replacing the deleted 901-line Win11ComboBox).
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class Win11ComboBoxTests
{
    [Fact]
    public void Standard_fitted_combobox_opens_selects_blocks_closed_wheel_and_closes_on_host_move()
    {
        WindowPagesTests.OnSta(() =>
        {
            var box = new FittedComboBox();
            box.Items.Add(new ComboBoxItem { Content = "短" });
            box.Items.Add(new ComboBoxItem { Content = "とても長い選択肢の名前 (Deutsch / 日本語)" });
            box.Items.Add(new ComboBoxItem { Content = "English" });
            box.SelectedIndex = 0;
            CryptDriveWindow.GuardDropDown(box);

            var window = new Window
            {
                Width = 420,
                Height = 260,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = new StackPanel { Children = { box } }
            };
            window.Show();
            try
            {
                // Real HWND exists and FittedComboBox sizes to widest item even when shortest is selected.
                Assert.NotEqual(IntPtr.Zero, new WindowInteropHelper(window).Handle);
                window.UpdateLayout();
                Assert.Equal(360, box.MaxDropDownHeight);
                var shortWidth = box.ActualWidth;
                box.SelectedIndex = 1;
                window.UpdateLayout();
                Assert.True(Math.Abs(box.ActualWidth - shortWidth) < 2, $"Width shifted from {shortWidth} to {box.ActualWidth}");

                // Closed wheel must be swallowed so scrolling a settings page never silently flips a dropdown.
                box.SelectedIndex = 0;
                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = box
                };
                box.RaiseEvent(wheel);
                Assert.True(wheel.Handled);
                Assert.Equal(0, box.SelectedIndex);

                // Opening with real HWND works cleanly, changing selection works, and moving host window closes it.
                box.IsDropDownOpen = true;
                window.UpdateLayout();
                Assert.True(box.IsDropDownOpen);

                box.SelectedIndex = 2;
                Assert.Equal(2, box.SelectedIndex);

                box.IsDropDownOpen = true;
                window.Left += 10;
                Assert.False(box.IsDropDownOpen);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
