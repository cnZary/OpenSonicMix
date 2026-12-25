using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SonicCube.Panel.Controls;
using SonicCube.Panel.Startup;
using SonicCube.Panel.Views;

namespace SonicCube.Panel.Tests;

// Called from the existing window test so Application and language callbacks stay on one STA.
public sealed partial class SimulationTests
{
    private static void AssertWindowOpensInsideTheScreen()
    {
        // Too large for any screen. It gets its handle but is never shown.
        var window = new MainWindow(null, true) { Width = 9000, Height = 9000 };
        new WindowInteropHelper(window).EnsureHandle();
        var area = ScreenFit.WorkArea(window)!.Value;
        Assert.AreEqual(area.Top, window.Top, 1);
        Assert.AreEqual(area.Left, window.Left, 1);
        Assert.AreEqual(area.Height, window.Height, 1);
        Assert.AreEqual(area.Width, window.Width, 1);
    }

    private static void AssertWindowFitsSmallScreens()
    {
        const double far = -20000; // Shown, because hidden windows have no layout, but where nobody sees it.
        var window = new MainWindow(null, true) { ShowActivated = false, ShowInTaskbar = false };
        new WindowInteropHelper(window).EnsureHandle();
        window.Left = window.Top = far;
        window.Show();
        try
        {
            // Windows does not let a window grow larger than the screens of this computer, for example on a build server.
            bool Possible(double width, double height) =>
                width <= SystemParameters.MaximumWindowTrackWidth && height <= SystemParameters.MaximumWindowTrackHeight;

            // The space left by the taskbar, in units of 1/96 inch: pixels divided by the scaling.
            foreach (var (screen, width, height, fullSize) in new[]
            {
                ("1920x1080 at 100%", 1920.0, 1040.0, true),
                ("1920x1080 at 125%", 1536, 824, true),
                ("1920x1080 at 150%", 1280, 680, false),
                ("1920x1080 at 175%", 1097, 577, false),
                ("1366x768 at 100%", 1366, 728, false),
                ("1366x768 at 125%", 1093, 574, false),
                ("1280x1024 at 125%", 1024, 779, false),
                ("1280x1024 at 150%", 853, 643, false),
                ("1080x1920 at 125%", 864, 1496, false), // narrow: here the width decides
            })
            {
                if (!Possible(Math.Min(width, 1140), Math.Min(height, 940))) continue;
                var area = new Rect(far, far, width, height);
                window.Width = 1140;
                window.Height = 940;
                window.Left = area.Left + (width - 1140) / 2; // centered, as when it opens
                window.Top = area.Top + (height - 940) / 2;
                ScreenFit.Apply(window, area);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

                Assert.IsGreaterThanOrEqualTo(area.Top - 1, window.Top, $"{screen}: the title bar must be on the screen.");
                Assert.IsGreaterThanOrEqualTo(area.Left - 1, window.Left, screen);
                Assert.IsLessThanOrEqualTo(area.Bottom + 1, window.Top + window.ActualHeight, screen);
                Assert.IsLessThanOrEqualTo(area.Right + 1, window.Left + window.ActualWidth, screen);
                AssertEverythingIsVisible(window, screen, fullSize);
            }

            // The smallest size the user can choose, and back again.
            window.Width = window.Height = 1;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Assert.AreEqual(window.MinHeight, window.ActualHeight, 1);
            AssertEverythingIsVisible(window, "smallest size", fullSize: false);
            if (!Possible(1140, 940)) return;
            window.Width = 1140;
            window.Height = 940;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            AssertEverythingIsVisible(window, "full size again", fullSize: true);
        }
        finally
        {
            window.Hide(); // Closing it would shut down the shared Application.
            StopSimulationTimer(window);
        }
    }

    private static void AssertEverythingIsVisible(MainWindow window, string screen, bool fullSize)
    {
        var fit = (ShrinkToFit)window.Content;
        var content = (FrameworkElement)fit.Child;
        Assert.AreEqual(fullSize, content.LayoutTransform.Value.IsIdentity, $"{screen}: full size");
        Assert.AreEqual(fullSize ? TextFormattingMode.Display : TextFormattingMode.Ideal, TextOptions.GetTextFormattingMode(window.Master), screen);
        var space = new Rect(-1, -1, fit.ActualWidth + 2, fit.ActualHeight + 2);
        foreach (string name in new[] { "Mic1Host", "Line2Host", "UsbHost", "OtgHost", "Rvb", "Fx", "Master", "BottomBar" })
        {
            var part = (FrameworkElement)window.FindName(name);
            var bounds = part.TransformToAncestor(fit).TransformBounds(new Rect(part.RenderSize));
            Assert.IsTrue(space.Contains(bounds), $"{screen}: {name} at {bounds} must be inside {space}.");
            for (FrameworkElement? parent = part; parent != null && parent != fit; parent = VisualTreeHelper.GetParent(parent) as FrameworkElement)
            {
                // Rounding to whole pixels can trim a small fraction of a pixel, which nobody can see.
                var inner = new Rect(1, 1, parent.ActualWidth - 2, parent.ActualHeight - 2);
                if (LayoutInformation.GetLayoutClip(parent) is { } clip)
                    Assert.IsTrue(clip.Bounds.Contains(inner), $"{screen}: {name} must not be cut off, but only {clip.Bounds} of {parent.RenderSize} is visible.");
            }
        }
    }
}
