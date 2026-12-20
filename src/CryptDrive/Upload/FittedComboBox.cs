using System.Windows;
using System.Windows.Controls;

namespace CryptDrive.Upload;

/// <summary>
/// A drop-down list as wide as its own choices need, and no wider (Windows 11's Settings: each list its own width, with
/// no empty room at its right; owner, 2026-12-05): the widest of its choices with the theme's padding and chevron, the
/// same whichever is chosen, so it never grows or shrinks when another choice is picked. Worked out each time it is laid
/// out, in its window's font and theme (the language shown has its own font): the box as it measures for the choice
/// shown, plus what the widest choice's words need beyond the shown one's. Drawn with the theme's ComboBox style.
/// </summary>
internal sealed class FittedComboBox : ComboBox
{
    public FittedComboBox() => SetResourceReference(StyleProperty, typeof(ComboBox));

    protected override Size MeasureOverride(Size constraint)
    {
        var size = base.MeasureOverride(constraint);
        if (Items.Count == 0) return size;
        var shown = CryptDriveWindow.TextWidth(this, SelectedItem);
        var widest = Items.Cast<object?>().Max(item => CryptDriveWindow.TextWidth(this, item));
        var width = Math.Ceiling(size.Width + Math.Max(0, widest - shown));
        return new Size(double.IsInfinity(constraint.Width) ? width : Math.Min(width, constraint.Width), size.Height);
    }
}
