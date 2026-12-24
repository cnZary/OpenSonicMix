using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SonicCube.Panel.Controls;
using SonicCube.Panel.Ipc;
using SonicCube.Panel.Views;
using SonicCube.Protocol.Models;

namespace SonicCube.Panel.Tests;

// Called from the existing window test so Application and language callbacks stay on one STA.
public sealed partial class SimulationTests
{
    private static void AssertControlsStayPutUntilSlowTrayAnswers()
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
            tray.Broadcast();
            PumpUntil(() => Field<bool>(window, "_synced"));
            int Pending() => Field<Dictionary<uint, long>>(window, "_floatRequests").Count
                + Field<Dictionary<(int Module, int Parameter), long>>(window, "_fxRequests").Count;

            var controls = ContinuousControls(window);
            double[] Values() => controls.Select(c => ContinuousValue(c.Control)).ToArray();
            void AssertValues(double[] expected, string message)
            {
                var actual = Values();
                for (int i = 0; i < controls.Length; i++)
                    Assert.AreEqual(expected[i], actual[i], 0.001, $"{controls[i].Name}: {message}");
            }

            // A snapshot for some other change arrives long after the edits, but before their answers.
            var before = Values();
            foreach (var (_, control) in controls) ControlInteractionTests.Wheel(control);
            var edited = Values();
            for (int i = 0; i < controls.Length; i++) Assert.AreNotEqual(before[i], edited[i], controls[i].Name);
            PumpUntil(() => tray.WaitingWrites == controls.Length);
            Thread.Sleep(700);
            ShowUnrelatedChange(window, tray);
            AssertValues(edited, "must not jump back while its write is waiting.");

            for (int left = controls.Length - 1; left >= 0; left--)
            {
                tray.Answer();
                PumpUntil(() => Pending() == left);
                AssertValues(edited, "must keep the accepted value.");
            }

            // Once answered, every control follows the device again.
            FillDevice(tray, offset: 3);
            ShowUnrelatedChange(window, tray);
            var moved = Values();
            for (int i = 0; i < controls.Length; i++) Assert.AreNotEqual(edited[i], moved[i], controls[i].Name);

            // The answer to an older edit must not replace a newer one.
            foreach (var (_, control) in controls)
            {
                ControlInteractionTests.Wheel(control);
                ControlInteractionTests.Wheel(control);
            }
            edited = Values();
            for (int left = controls.Length * 2 - 1; left >= 0; left--)
            {
                tray.Answer();
                ShowUnrelatedChange(window, tray);
                AssertValues(edited, "must ignore the answer to an older edit.");
            }
            PumpUntil(() => Pending() == 0);
            AssertValues(edited, "must keep the newest accepted value.");

            // A write that is rejected or replaced shows the device's value and does not stay locked.
            foreach (string error in new[] { "verify", "superseded" })
            {
                before = Values();
                foreach (var (_, control) in controls) ControlInteractionTests.Wheel(control);
                foreach (var _ in controls) tray.Answer(error);
                PumpUntil(() => Pending() == 0);
                AssertValues(before, $"must return to the device's value after \"{error}\".");
            }

            // Answers that never come because the device went away must not keep the controls locked.
            foreach (var (_, control) in controls) ControlInteractionTests.Wheel(control);
            InvokePrivate(window, "OnDeviceConnectionChanged", false);
            AssertValues(before, "must return to the last known value on disconnect.");
            FillDevice(tray, offset: 8);
            ShowUnrelatedChange(window, tray);
            var reconnected = Values();
            for (int i = 0; i < controls.Length; i++) Assert.AreNotEqual(before[i], reconnected[i], controls[i].Name);
        }
        finally
        {
            SuppressShutdown(window);
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }
    }

    private static (string Name, FrameworkElement Control)[] ContinuousControls(MainWindow window)
    {
        var effects = (EffectSectionView)window.FindName("Fx")!;
        effects.ShowEffect(4);
        effects.ShowEffect(1);
        effects.ShowEffect(0);
        static Grid KnobHost(FrameworkElement view) => (Grid)view.FindName("KnobHost");
        var mic = Field<InputChannelView>(window, "Mic1");
        return
        [
            ("SEND", (KnobControl)mic.FindName("SendKnob")),
            ("PAN", (PanSliderControl)mic.FindName("Pan")),
            ("COMP", KnobHost(Field<AlgorithmEditorView>(effects, "_comp")).Children.OfType<KnobControl>().First()),
            ("CH2 EQ", ((Grid)KnobHost(Field<AlgorithmEditorView>(effects, "_eq2")).Children[0]).Children.OfType<LinearFaderControl>().Single()),
            ("EQ volume", (LinearFaderControl)Field<GlobalEqEditorView>(effects, "_graphEq").FindName("Vol")),
            ("REVERB", KnobHost((FrameworkElement)window.FindName("Rvb")!).Children.OfType<KnobControl>().First()),
        ];
    }

    private static double ContinuousValue(FrameworkElement control) =>
        (double)control.GetType().GetProperty("Value")!.GetValue(control)!;

    /// <summary>Keeps every value low in its range, so one wheel step up is always possible.</summary>
    private static void FillDevice(FakeTray tray, int offset)
    {
        tray.State.MonoSw = 1;
        tray.State.ReverbOn = 1;
        tray.State.Send[0] = (20 + offset) / 100f;
        tray.State.Phase[0] = 10 + offset;
        foreach (var module in FxCatalog.Modules)
        {
            var algorithm = module.Algorithms[0];
            tray.State.FxAlg[module.ModuleId] = algorithm.FxId;
            foreach (var param in algorithm.Params)
                tray.State.FxParaVal[module.ModuleId * PresetState.ParamsPerModule + param.AlgId] = param.Min + offset * param.Step;
        }
    }

    /// <summary>Changes something none of the controls show, and waits until the window has taken the snapshot.</summary>
    private static void ShowUnrelatedChange(MainWindow window, FakeTray tray)
    {
        int muted = tray.State.MuteSw[3] ^= 1;
        tray.Broadcast();
        PumpUntil(() => Field<PresetState>(window, "_preset").MuteSw[3] == muted);
    }
}
