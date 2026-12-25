using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SonicCube.Panel.Localization;
using SonicCube.Panel.Views;
using SonicCube.Shared.Ipc;

namespace SonicCube.Panel.Tests;

// Called from the existing window test so Application and language callbacks stay on one STA.
public sealed partial class SimulationTests
{
    private static void AssertSettingsFitSmallScreens()
    {
        var original = Loc.Culture;
        try
        {
            foreach (string language in new[] { "en-US", "zh-CN" })
            {
                // The height left by the taskbar, in units of 1/96 inch: pixels divided by the scaling.
                foreach (var (screen, height, scrolls) in new[]
                {
                    ("1920x1080 at 100%", 1040.0, false),
                    ("1920x1080 at 150%", 680, false),
                    ("1920x1080 at 175%", 577, true),
                    ("1366x768 at 125%", 574, true),
                    ("1920x1080 at 200%", 500, true),
                    ("1366x768 at 150%", 472, true),
                })
                {
                    // Both languages need the same height, so the lowest screens are enough for the second one.
                    if (language == "zh-CN" && height > 500) continue;
                    string where = $"{language}, {screen}";
                    Loc.Apply(language);
                    WithSettingsWindow(new SettingsDto { Language = language, WorkMode = "lowResource" }, height, (settings, area) =>
                    {
                        AssertInside(settings, area, where);
                        AssertReachable(settings, scrolls, where);

                        // A long error message makes the window grow while it is open.
                        ((TextBlock)settings.FindName("SaveStatus")!).Text = string.Concat(Enumerable.Repeat("The settings could not be saved. ", 8));
                        double before = settings.ActualHeight;
                        Settle();
                        if (!scrolls && height > 1000) Assert.IsGreaterThan(before + 20, settings.ActualHeight, where);
                        AssertInside(settings, area, where + ", after growing");
                        // Whether it has to scroll now depends on how many lines the message takes at this scaling.
                        AssertReachable(settings, scrolls ? true : null, where + ", after growing");

                        ((TextBlock)settings.FindName("SaveStatus")!).Text = "";
                        Settle();
                        Assert.AreEqual(before, settings.ActualHeight, 1, $"{where}: the height must follow the content back.");
                        Assert.AreEqual(SizeToContent.Height, settings.SizeToContent, where);
                    });
                }
            }
        }
        finally { Loc.SetCulture(original); }
    }

    private static void AssertWheelScrollsTheSettingsNotTheLists()
    {
        var original = Loc.Culture;
        try
        {
            Loc.Apply("en-US");
            WithSettingsWindow(new SettingsDto { Language = "en-US" }, 450, (settings, _) =>
            {
                int saves = 0;
                settings.SettingsSaved += _ => saves++;
                var fields = (ScrollViewer)settings.FindName("FieldsScroll")!;
                foreach (var (name, selected) in new[] { ("Lang", 1), ("TrayIcon", 0) })
                {
                    var list = (ComboBox)settings.FindName(name)!;
                    Keyboard.Focus(list); // The box only reacts to the wheel while it has the keyboard focus.
                    Assert.IsTrue(list.IsKeyboardFocusWithin);

                    Assert.IsTrue(Scroll(list, -120));
                    Settle();
                    Assert.IsGreaterThan(0, fields.VerticalOffset, "The settings must scroll down.");
                    Assert.IsTrue(Scroll(list, 120));
                    Assert.IsTrue(Scroll(list, 120));
                    Settle();
                    Assert.AreEqual(0, fields.VerticalOffset);
                    Assert.AreEqual(selected, list.SelectedIndex, $"{name}: the wheel must not pick another entry.");
                    Assert.AreEqual("en-US", Loc.Culture.Name);
                    Assert.AreEqual(0, saves);

                    list.IsDropDownOpen = true;
                    Assert.IsFalse(Scroll(list, -120, previewOnly: true), "The open list must still scroll.");
                    list.IsDropDownOpen = false;
                }
            });
        }
        finally { Loc.SetCulture(original); }
    }

    /// <summary>Shows the window where nobody sees it, on a pretended screen of the given height, starting too low on it.</summary>
    private static void WithSettingsWindow(SettingsDto values, double screenHeight, Action<SettingsWindow, Rect> check)
    {
        var area = new Rect(-20000, -20000, 1000, screenHeight);
        var settings = new SettingsWindow(null, values)
        {
            ScreenArea = () => area, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = area.Left + 200, Top = area.Bottom - 100, ShowInTaskbar = false,
        };
        try
        {
            settings.Show();
            Settle();
            check(settings, area);
        }
        finally { settings.Close(); }
    }

    private static void Settle() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static void AssertInside(Window window, Rect area, string where)
    {
        Assert.IsGreaterThanOrEqualTo(area.Top - 1, window.Top, $"{where}: the title bar must be on the screen.");
        Assert.IsLessThanOrEqualTo(area.Bottom + 1, window.Top + window.ActualHeight, $"{where}: the bottom must be on the screen.");
    }

    private static void AssertReachable(SettingsWindow settings, bool? mustScroll, string where)
    {
        var fields = (ScrollViewer)settings.FindName("FieldsScroll")!;
        bool scrolls = mustScroll ?? fields.ScrollableHeight > 0;
        Assert.AreEqual(scrolls, fields.ScrollableHeight > 0, $"{where}: scrolling, {fields.ExtentHeight} in {fields.ViewportHeight}");
        Assert.AreEqual(scrolls, fields.ComputedVerticalScrollBarVisibility == Visibility.Visible, where);
        var content = (FrameworkElement)settings.Content;
        Assert.IsTrue(IsVisibleIn(content, (FrameworkElement)settings.FindName("CloseBtn")!), $"{where}: the OK button must be visible.");
        foreach (string name in new[] { "OpenLog", "Reapply", "Enable48V", "ModeFast", "TrayIcon", "Lang" })
        {
            var field = (FrameworkElement)settings.FindName(name)!;
            field.BringIntoView();
            Settle();
            Assert.IsTrue(IsVisibleIn(fields, field), $"{where}: {name} must be reachable.");
        }
    }

    private static bool IsVisibleIn(FrameworkElement container, FrameworkElement part) =>
        new Rect(-1, -1, container.ActualWidth + 2, container.ActualHeight + 2)
            .Contains(part.TransformToAncestor(container).TransformBounds(new Rect(part.RenderSize)));
}
