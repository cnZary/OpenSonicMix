using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SonicCube.Panel.Controls;
using SonicCube.Panel.Ipc;
using SonicCube.Panel.Localization;
using SonicCube.Panel.Views;
using SonicCube.Protocol.Models;
using SonicCube.Shared.Ipc;

namespace SonicCube.Panel.Tests;

// Called from the existing window test so Application and language callbacks stay on one STA.
public sealed partial class SimulationTests
{
    private static void AssertOpenSettingsFollowOutsideChanges()
    {
        var originalLanguage = Loc.Culture;
        Loc.Apply("en-US");
        using var client = new TrayClient("unused-" + Guid.NewGuid().ToString("N"));
        var window = new MainWindow(client, false);
        var settings = new SettingsWindow(null, Outside("fastConnection"));
        try
        {
            typeof(MainWindow).GetField("_settingsWindow", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, settings);
            var sent = new List<SettingsDto>();
            TaskCompletionSource<IpcMessage?>? reply = null;
            settings.SaveSettings = dto => { sent.Add(dto); return (reply = new()).Task; };
            var fast = (RadioButton)settings.FindName("ModeFast")!;
            var low = (RadioButton)settings.FindName("ModeLow")!;
            var onTop = (CheckBox)settings.FindName("AlwaysOnTop")!;
            var retry = (Button)settings.FindName("RetryBtn")!;
            void FromTray(SettingsDto dto) => Field<Action<SettingsDto>>(client, "SettingsUpdated").Invoke(dto);
            void Reply(bool success)
            {
                reply!.SetResult(new IpcMessage { Success = success, ErrorCode = success ? null : "timeout" });
                PumpUntil(() => !Field<bool>(settings, "_saving"));
            }

            // Idle window: it shows the change without saving, and the next save keeps it.
            FromTray(Outside("lowResource"));
            Assert.IsTrue(low.IsChecked);
            Assert.IsFalse(((CheckBox)settings.FindName("Reapply")!).IsEnabled);
            Assert.IsEmpty(sent);
            onTop.IsChecked = true;
            Assert.AreEqual("lowResource", sent[^1].WorkMode);

            // A change arriving during a save must survive the save's own success handling.
            FromTray(Outside("fastConnection", alwaysOnTop: true));
            Assert.IsTrue(low.IsChecked, "The controls must not move while a save is running.");
            Reply(success: true);
            Assert.IsTrue(fast.IsChecked);
            Assert.IsTrue(onTop.IsChecked);
            Assert.AreEqual("fastConnection", Field<SettingsDto>(window, "_settings").WorkMode);

            // A failed save must not be resent once its other values are outdated.
            onTop.IsChecked = false;
            Reply(success: false);
            Assert.AreEqual(Visibility.Visible, retry.Visibility);
            FromTray(Outside("lowResource", alwaysOnTop: true));
            Assert.AreEqual(Visibility.Collapsed, retry.Visibility);
            Assert.IsTrue(low.IsChecked);
            onTop.IsChecked = false;
            FromTray(Outside("fastConnection", alwaysOnTop: true));
            Reply(success: false);
            Assert.AreEqual(Visibility.Collapsed, retry.Visibility);
            Assert.IsTrue(fast.IsChecked);
            Assert.HasCount(3, sent);
        }
        finally
        {
            settings.Close();
            SuppressShutdown(window);
            Loc.SetCulture(originalLanguage);
        }
    }

    private static SettingsDto Outside(string mode, bool alwaysOnTop = false) =>
        new() { Language = "en-US", WorkMode = mode, AlwaysOnTop = alwaysOnTop };

    private static void AssertMetersClearOnDisconnect()
    {
        using var client = new TrayClient("unused-" + Guid.NewGuid().ToString("N"));
        var window = new MainWindow(client, false);
        try
        {
            var meters = new FrameworkElement[]
            {
                Field<InputChannelView>(window, "Mic1"), Field<InputChannelView>(window, "Line2"),
                Field<PlaybackChannelView>(window, "Usb"), Field<PlaybackChannelView>(window, "Otg"),
                (MasterOutView)window.FindName("Master")!,
            }.Select(view => (MeterBar)view.FindName("Meter")).ToArray();
            void AssertLevels(float expected)
            {
                foreach (var meter in meters)
                {
                    Assert.AreEqual(expected, Field<float>(meter, "_targetL"));
                    Assert.AreEqual(expected, Field<float>(meter, "_targetR"));
                }
            }
            var packet = Enumerable.Repeat(-6f, 10).ToArray();

            InvokePrivate(window, "ApplySnapshot", new DeviceStateDto { Connected = true });
            InvokePrivate(window, "ApplyMeters", packet);
            AssertLevels(-6);
            InvokePrivate(window, "OnDeviceConnectionChanged", false);
            AssertLevels(-100);
            InvokePrivate(window, "ApplyMeters", packet);
            AssertLevels(-100); // a packet that was still in flight
            InvokePrivate(window, "ApplySnapshot", new DeviceStateDto { Connected = true });
            InvokePrivate(window, "ApplyMeters", packet);
            AssertLevels(-6);
            InvokePrivate(window, "ApplySnapshot", new DeviceStateDto { Connected = false });
            AssertLevels(-100);
        }
        finally { SuppressShutdown(window); }
    }

    private static void AssertGlobalEqZeroLine()
    {
        const double height = 200;
        var eq = new GraphicEqControl();
        InvokePrivate(eq, "EnsureResources");
        InvokePrivate(eq, "EnsureStaticCache", 480.0, height, 1.0);
        var zeroPen = Field<Pen>(eq, "_zeroPen");
        var line = (LineGeometry)Field<DrawingGroup>(eq, "_staticBackdrop").Children
            .OfType<GeometryDrawing>().Single(drawing => ReferenceEquals(drawing.Pen, zeroPen)).Geometry;
        Assert.AreEqual(ValueMapping.EqGainToNorm(0) * height, line.StartPoint.Y, 1.0);
        Assert.AreEqual(line.StartPoint.Y, line.EndPoint.Y);
    }

    // Releasing the client must not close the window: that would shut down the shared Application.
    private static void SuppressShutdown(MainWindow window) =>
        typeof(MainWindow).GetField("_closing", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
}
