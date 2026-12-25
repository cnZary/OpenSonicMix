using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SonicCube.Panel.Controls;

/// <summary>
/// Shows its content at full size while there is room for it, and scales it down evenly when there is less.
/// Nothing is cut off, and the wheel stays free for the knobs and faders, which it would not with scrolling.
/// Set a margin here and not on the content: WPF does not scale margins, so the content would get too little room.
/// </summary>
public sealed class ShrinkToFit : Decorator
{
    /// <summary>The smallest space in which the content still fits at full size.</summary>
    public double NeededWidth { get; set; }
    public double NeededHeight { get; set; }

    protected override Size MeasureOverride(Size available)
    {
        if (Child is FrameworkElement content)
        {
            double scale = Math.Clamp(Math.Min(available.Width / NeededWidth, available.Height / NeededHeight), 0.1, 1);
            if (content.LayoutTransform.Value.M11 != scale)
            {
                content.LayoutTransform = scale < 1 ? new ScaleTransform(scale, scale) : Transform.Identity;
                // "Display" fits the letters to whole pixels at full size, which looks uneven once they are scaled.
                if (scale < 1) TextOptions.SetTextFormattingMode(content, TextFormattingMode.Ideal);
                else content.ClearValue(TextOptions.TextFormattingModeProperty);
            }
        }
        return base.MeasureOverride(available);
    }
}
