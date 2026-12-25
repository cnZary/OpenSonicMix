using System.Globalization;
using System.IO.Pipes;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SonicCube.Panel.Ipc;
using SonicCube.Panel.Localization;
using SonicCube.Panel.Views;
using SonicCube.Shared.Ipc;

namespace SonicCube.Panel.Tests;

// Called from the existing window test so Application and language callbacks stay on one STA.
public sealed partial class SimulationTests
{
    private static void AssertAutoLanguageStaysSelected()
    {
        var original = Loc.Culture;
        // Start from the language that is not the system one, so choosing "auto" really switches it.
        string other = Loc.SystemUiCulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN";
        try
        {
            Loc.Apply("auto");
            var settings = new SettingsWindow(null, new SettingsDto { Language = "auto" });
            try
            {
                var languages = (ComboBox)settings.FindName("Lang")!;
                Assert.AreEqual(0, languages.SelectedIndex, "The default language must be visible when the window opens.");
                Assert.AreEqual(Loc.Get("LanguageAuto"), languages.SelectedItem);

                var saved = new List<string?>();
                settings.SettingsSaved += dto => saved.Add(dto.Language);
                languages.SelectedIndex = other == "en-US" ? 1 : 2;
                Assert.AreEqual(other, Loc.Culture.Name);
                languages.SelectedIndex = 0;
                Assert.AreEqual(Loc.SystemUiCulture.Name, Loc.Culture.Name);
                Assert.AreEqual(0, languages.SelectedIndex, "Switching the language must not clear the selection.");
                Assert.AreEqual(Loc.Get("LanguageAuto"), languages.SelectedItem);
                CollectionAssert.AreEqual(new[] { other, "auto" }, saved, "Restoring the selection must not save again.");
            }
            finally { settings.Close(); }
        }
        finally { Loc.SetCulture(original); }
    }

    private static void AssertEveryKindOfChineseShowsChineseTexts()
    {
        var original = Loc.Culture;
        try
        {
            foreach (var (windowsLanguage, title) in new[]
            {
                ("zh-CN", "设置"), ("zh-SG", "设置"), ("zh-TW", "设置"), ("zh-HK", "设置"), ("zh-Hant-TW", "设置"),
                ("en-GB", "Settings"), ("ja-JP", "Settings"),
            })
            {
                Loc.SetCulture(CultureInfo.GetCultureInfo(windowsLanguage));
                var settings = new SettingsWindow(null, new SettingsDto { Language = "auto" });
                try { Assert.AreEqual(title, settings.Title, windowsLanguage); }
                finally { settings.Close(); }
            }
        }
        finally { Loc.SetCulture(original); }
    }

    private static void AssertSettingsLoadBeforeEditing()
    {
        var originalLanguage = Loc.Culture;
        var originalContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var client = new TrayClient(name);
        var window = new MainWindow(client, false);
        try
        {
            // Not connected yet: the dialog must not open on placeholder defaults.
            InvokePrivate(window, "OpenSettings");
            Assert.IsFalse(Application.Current.Windows.OfType<SettingsWindow>().Any());
            Assert.IsFalse(Field<bool>(window, "_settingsLoaded"));
            StringAssert.Contains(((TextBlock)((BottomBarView)window.FindName("BottomBar")).FindName("StatusText")).Text,
                Loc.Get("SettingsNotLoaded"));

            // A Tray that only becomes reachable during the refresh loop must still deliver its settings.
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var accepted = server.WaitForConnectionAsync();
            InvokePrivate(window, "StartRefresh");
            PumpUntil(() => accepted.IsCompleted);
            using var connection = new PipeConnection(server);
            connection.MessageReceived += msg => connection.Post(new IpcMessage
            {
                Type = IpcMessageType.CommandResult, RequestId = msg.RequestId, Success = true,
                Settings = msg.Type == IpcMessageType.GetSettings
                    ? new SettingsDto { Language = "zh-CN", WorkMode = "lowResource", StartWithWindows = true, AlwaysOnTop = true }
                    : null,
                State = msg.Type == IpcMessageType.GetState ? new DeviceStateDto { Connected = true } : null,
            });
            connection.StartReadLoop();
            PumpUntil(() => Field<bool>(window, "_settingsLoaded") && Field<bool>(window, "_synced"));
            var loaded = Field<SettingsDto>(window, "_settings");
            Assert.AreEqual("lowResource", loaded.WorkMode);
            Assert.IsTrue(loaded.StartWithWindows);
            Assert.IsTrue(window.Topmost);
            Assert.AreEqual("zh-CN", Loc.Culture.Name);
        }
        finally
        {
            // Releasing the client must not close the window: that would shut down the shared Application.
            typeof(MainWindow).GetField("_closing", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            Loc.SetCulture(originalLanguage);
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.IsTrue(DateTime.UtcNow < deadline, "Timed out waiting for the window to catch up.");
            var frame = new DispatcherFrame();
            _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Assert.IsNull(typeof(App).GetField("_instance", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Application.Current),
                "Tests must never start the real application.");
            Thread.Sleep(5);
        }
    }
}
