using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using SonicCube.Panel.Ipc;
using SonicCube.Panel.Views;
using SonicCube.Protocol.Models;

namespace SonicCube.Panel.Tests;

// Called from the existing window test so Application and language callbacks stay on one STA.
public sealed partial class SimulationTests
{
    private sealed record Switch(string Name, Func<bool> IsOn, Action Click);

    private static void AssertSwitchesKeepTheClickUntilAnswered()
    {
        var originalContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var client = new TrayClient(name);
        var window = new MainWindow(client, false);
        try
        {
            using var tray = new FakeTray(name, client);
            FillDevice(tray, offset: 0);
            tray.State.HpfSw[0] = tray.State.HpfSw[1] = 1; // makes 75/100 Hz available
            tray.Broadcast();
            PumpUntil(() => Field<bool>(window, "_synced"));
            int Pending() => Field<Dictionary<uint, (long Generation, int Value)>>(window, "_switchRequests").Count;
            // A snapshot for some other change, sent while a click may still be waiting.
            void ShowOtherChange()
            {
                float volume = tray.State.VolPot[3] = tray.State.VolPot[3] == -5 ? -6 : -5;
                tray.Broadcast();
                PumpUntil(() => Field<PresetState>(window, "_preset").VolPot[3] == volume);
            }

            foreach (var item in Switches(window))
            {
                bool before = item.IsOn();
                void AssertShows(bool expected, string message)
                {
                    ShowOtherChange();
                    Assert.AreEqual(expected, item.IsOn(), $"{item.Name}: {message}");
                }
                int?[] Asked(params bool[] values) => values.Select(on => (int?)(on ? 1 : 0)).ToArray();

                item.Click();
                AssertShows(!before, "must not jump back while the click is waiting.");
                item.Click();
                AssertShows(before, "must show the second click.");
                PumpUntil(() => tray.WaitingWrites == 2);
                CollectionAssert.AreEqual(Asked(!before, before), tray.WaitingValues, $"{item.Name}: must ask for what each click showed.");
                tray.Answer();
                AssertShows(before, "must ignore the answer to the older click.");
                Assert.AreEqual(1, Pending(), item.Name);
                tray.Answer();
                PumpUntil(() => Pending() == 0);
                AssertShows(before, "must keep the last click.");

                item.Click();
                foreach (string? error in new[] { "verify", "superseded", null })
                {
                    tray.Answer(error);
                    PumpUntil(() => Pending() == 0);
                    Assert.AreEqual(error == null ? !before : before, item.IsOn(), $"{item.Name}: must show the device's value after \"{error}\".");
                    if (error != null) item.Click();
                }

                // An answer that never comes because the device went away must not hold the click.
                item.Click();
                AssertShows(before, "must not jump back while the click is waiting.");
                PumpUntil(() => tray.WaitingWrites == 1);
                InvokePrivate(window, "OnDeviceConnectionChanged", false);
                Assert.AreEqual(!before, item.IsOn(), $"{item.Name}: must return to the last known value on disconnect.");
                Assert.AreEqual(0, Pending(), item.Name);
                tray.Answer("disconnected");
                AssertShows(!before, "must follow the device after reconnecting.");
                item.Click();
                tray.Answer();
                PumpUntil(() => Pending() == 0);
                AssertShows(before, "must accept clicks again.");
            }

            // MUTE and SOLO turn each other off; the last click wins, whatever is still waiting.
            var mute = Switches(window).Single(s => s.Name == "MIC1 BtnMute");
            var solo = Switches(window).Single(s => s.Name == "MIC1 BtnSolo");
            void AssertMuteAndSolo(bool muted, bool soloed)
            {
                ShowOtherChange();
                Assert.AreEqual(muted, mute.IsOn(), "MUTE");
                Assert.AreEqual(soloed, solo.IsOn(), "SOLO");
            }
            AssertMuteAndSolo(false, false);
            mute.Click();
            solo.Click();
            AssertMuteAndSolo(false, true);
            mute.Click();
            AssertMuteAndSolo(true, false);
            for (int i = 0; i < 3; i++)
            {
                tray.Answer();
                AssertMuteAndSolo(true, false);
            }
            PumpUntil(() => Pending() == 0);
            AssertMuteAndSolo(true, false);
        }
        finally
        {
            SuppressShutdown(window);
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }
    }

    private static List<Switch> Switches(MainWindow window)
    {
        static void Click(ToggleButton button) => ControlInteractionTests.Invoke(button, "OnClick");
        var effects = (EffectSectionView)window.FindName("Fx")!;
        effects.ShowEffect(2);
        var result = new List<Switch>();
        void Add(string view, FrameworkElement owner, params string[] names)
        {
            foreach (string name in names)
            {
                var button = (ToggleButton)owner.FindName(name)!;
                result.Add(new Switch($"{view} {name}", () => button.IsChecked == true, () => Click(button)));
            }
        }
        // Two buttons for one switch: clicking the one that is off changes it.
        void AddPair(string name, ToggleButton on, ToggleButton off) => result.Add(new Switch(name, () =>
        {
            Assert.AreNotEqual(on.IsChecked, off.IsChecked, $"{name}: exactly one of the two must be on.");
            return on.IsChecked == true;
        }, () => Click(on.IsChecked == true ? off : on)));

        // 75/100 Hz come first: they are only available while HPF is on.
        var cutoff = Field<ToggleButton[,]>(effects, "_hpfBtns");
        AddPair("MIC1 75/100 Hz", cutoff[0, 1], cutoff[0, 0]);
        AddPair("INST2 75/100 Hz", cutoff[1, 1], cutoff[1, 0]);
        Add("MIC1", Field<InputChannelView>(window, "Mic1"), "BtnComp", "BtnEq", "BtnHpf", "Btn48V", "BtnPhase", "BtnMute", "BtnSolo");
        Add("INST2", Field<InputChannelView>(window, "Line2"), "BtnComp", "BtnEq", "BtnHpf", "BtnPhase", "BtnMute", "BtnSolo");
        Add("USB", Field<PlaybackChannelView>(window, "Usb"), "BtnLoopback", "BtnMute");
        Add("OTG", Field<PlaybackChannelView>(window, "Otg"), "BtnLoopback", "BtnMute");
        var master = (FrameworkElement)window.FindName("Master")!;
        AddPair("DSP REC/MON", (ToggleButton)master.FindName("BtnDspRec")!, (ToggleButton)master.FindName("BtnDspMon")!);
        Add("MASTER", master, "BtnMasterMute", "BtnMono");
        Add("BOTTOM", (FrameworkElement)window.FindName("BottomBar")!, "BtnEfx", "BtnMonitor", "BtnOnAir");
        return result;
    }

    private static void AssertWheelLeavesTheClosedAlgorithmListAlone()
    {
        // The box only reacts to the wheel while it has the keyboard focus, which needs a real window.
        var comp = new AlgorithmEditorView(FxCatalog.ModuleComp);
        var reverb = new ReverbView();
        int changes = 0;
        comp.AlgorithmChangeRequested += _ => changes++;
        reverb.AlgorithmChangeRequested += _ => changes++;
        var host = new Window
        {
            Width = 400, Height = 300, Left = -10000, Top = -10000, WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false, Content = new StackPanel { Children = { comp, reverb } },
        };
        try
        {
            host.Show();
            foreach (var view in new FrameworkElement[] { comp, reverb })
            {
                var list = (ComboBox)view.FindName("AlgSelect")!;
                Assert.IsGreaterThan(1, list.Items.Count);
                list.SelectedIndex = 1;
                changes = 0;
                Keyboard.Focus(list);
                Assert.IsTrue(list.IsKeyboardFocusWithin);
                foreach (int delta in new[] { 120, -120, -120 }) Assert.IsTrue(Scroll(list, delta));
                Assert.AreEqual(1, list.SelectedIndex, "The wheel must not pick another algorithm.");
                Assert.AreEqual(0, changes);

                list.IsDropDownOpen = true;
                Assert.IsFalse(Scroll(list, -120, previewOnly: true), "The open list must still scroll.");
                list.IsDropDownOpen = false;
            }
        }
        finally { host.Close(); }
    }

    /// <summary>Turns the wheel the way WPF does: the preview event first, then the real one unless it was handled.</summary>
    private static bool Scroll(UIElement target, int delta, bool previewOnly = false)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        target.RaiseEvent(args);
        if (args.Handled || previewOnly) return args.Handled;
        target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.MouseWheelEvent });
        return false;
    }
}
