using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
using SonicCube.Panel.Ipc;
using SonicCube.Panel.Localization;
using SonicCube.Panel.Views;
using SonicCube.Shared.Ipc;

namespace SonicCube.Panel.Tests;

// Called from the existing window test so Application and language callbacks stay on one STA.
public sealed partial class SimulationTests
{
    private static void AssertMissingTrayIsNamedAndAwaited()
    {
        var originalLanguage = Loc.Culture;
        var originalContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        string program = System.IO.Path.Combine(System.IO.Path.GetTempPath(), name + ".exe");
        int starts = 0;
        using var client = new TrayClient(name) { StartProgram = _ => { starts++; throw new System.ComponentModel.Win32Exception(5); } };
        Loc.Apply("en-US");
        var window = new MainWindow(client, false) { TrayPath = program, TrayRetryDelay = TimeSpan.FromMilliseconds(1) };
        try
        {
            var bar = (BottomBarView)window.FindName("BottomBar");
            var text = (TextBlock)bar.FindName("StatusText");
            void AssertStatus(string key, string brush)
            {
                Assert.AreEqual(Loc.Get(key), text.Text);
                Assert.AreSame(bar.FindResource(brush), ((Ellipse)bar.FindName("StatusDot")).Fill, key);
            }
            AssertStatus("TrayConnecting", "BrushAmber");

            window.BeginSync();
            AssertStatus("TrayConnecting", "BrushAmber");
            PumpUntil(() => text.Text != Loc.Get("TrayConnecting"));
            AssertStatus("TrayMissing", "BrushError");
            StringAssert.Contains(text.Text, "SonicCube.Tray.exe");

            // The file is back, but it cannot be started.
            File.WriteAllText(program, "");
            PumpUntil(() => text.Text != Loc.Get("TrayMissing"));
            AssertStatus("TrayNotRunning", "BrushError");
            Loc.Apply("zh-CN");
            AssertStatus("TrayNotRunning", "BrushError");
            Loc.Apply("en-US");

            // Waiting goes on in the background and must not hide a newer message.
            InvokePrivate(window, "OpenSettings");
            string message = text.Text;
            StringAssert.Contains(message, Loc.Get("SettingsNotLoaded"));
            PumpUntil(() => Field<int>(client, "_failedAttempts") > 80);
            Assert.AreEqual(3, starts);
            Assert.AreEqual(message, text.Text);

            // Someone starts the Tray.
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var accepted = server.WaitForConnectionAsync();
            PumpUntil(() => accepted.IsCompleted);
            using var connection = new PipeConnection(server);
            var device = new DeviceStateDto { Connected = false };
            connection.MessageReceived += msg => connection.Post(new IpcMessage
            {
                Type = IpcMessageType.CommandResult, RequestId = msg.RequestId, Success = true,
                Settings = msg.Type == IpcMessageType.GetSettings ? new SettingsDto { Language = "en-US" } : null,
                State = msg.Type == IpcMessageType.GetState ? device : null,
            });
            connection.StartReadLoop();
            PumpUntil(() => text.Text != message);
            AssertStatus("DeviceDisconnected", "BrushError"); // Only now is this known.
            device = new DeviceStateDto { Connected = true };
            PumpUntil(() => Field<bool>(window, "_synced"));
            AssertStatus("DeviceConnected", "BrushOn");
            Assert.AreEqual(3, starts);
        }
        finally
        {
            SuppressShutdown(window);
            File.Delete(program);
            Loc.SetCulture(originalLanguage);
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }
    }

    private static void AssertSettingsAreReadAgainEachTime()
    {
        var originalLanguage = Loc.Culture;
        var originalContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var client = new TrayClient(name);
        // Shown, because a dialog needs an owner that has been shown, but where nobody sees it.
        var window = new MainWindow(client, false) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var accepted = server.WaitForConnectionAsync();
            var connecting = client.ConnectAsync();
            PumpUntil(() => accepted.IsCompleted && connecting.IsCompleted);
            using var connection = new PipeConnection(server);
            bool autostart = true, answers = true;
            connection.MessageReceived += msg =>
            {
                if (answers) connection.Post(new IpcMessage
                {
                    Type = IpcMessageType.CommandResult, RequestId = msg.RequestId, Success = true,
                    Settings = new SettingsDto { Language = "en-US", StartWithWindows = autostart },
                });
            };
            connection.StartReadLoop();
            window.Show();
            window.Left = window.Top = -20000;

            bool? OpenAndRead()
            {
                bool? shown = null;
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
                timer.Tick += (_, _) =>
                {
                    if (Field<SettingsWindow?>(window, "_settingsWindow") is not { IsVisible: true } settings) return;
                    timer.Stop();
                    shown = ((CheckBox)settings.FindName("StartWithWindows")!).IsChecked;
                    settings.Close();
                };
                timer.Start();
                InvokePrivate(window, "OpenSettings");
                try { PumpUntil(() => shown.HasValue); }
                finally { timer.Stop(); }
                return shown;
            }

            Assert.IsTrue(OpenAndRead());
            autostart = false; // turned off in Task Manager, which tells nobody
            Assert.IsFalse(OpenAndRead());
            autostart = true;
            answers = false;
            Assert.IsFalse(OpenAndRead(), "Without an answer, the known settings will do.");
        }
        finally
        {
            window.Hide(); // Closing it would shut down the shared Application.
            SuppressShutdown(window);
            Loc.SetCulture(originalLanguage);
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }
    }
}
