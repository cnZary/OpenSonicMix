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
    private static void AssertEffectTypeKeepsItsValuesUntilAnswered()
    {
        var originalContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var client = new TrayClient(name);
        var window = new MainWindow(client, false);
        try
        {
            using var tray = new FakeTray(name, client);
            FillDevice(tray, offset: 2);
            tray.Broadcast();
            PumpUntil(() => Field<bool>(window, "_synced"));
            var effects = (EffectSectionView)window.FindName("Fx")!;

            // Page of the effect section, or -1 for the reverb, which is always visible.
            foreach (var (module, page, otherPage) in new[]
            {
                (FxCatalog.ModuleComp, 0, 3), (FxCatalog.ModuleInst, 3, 0), (FxCatalog.ModuleEq, 4, 0), (FxCatalog.ModuleRvb, -1, 0),
            })
            {
                if (page >= 0) effects.ShowEffect(page);
                var view = page >= 0 ? Field<ContentControl>(effects, "EditorHost").Content as FrameworkElement : window.FindName("Rvb") as FrameworkElement;
                var list = (ComboBox)view!.FindName("AlgSelect")!;
                var host = (Grid)view.FindName("KnobHost")!;
                var types = FxCatalog.GetModule(module)!.Algorithms;
                string what = types[0].DisplayName;
                double[] Values() => host.Children.Cast<FrameworkElement>()
                    .Select(c => ContinuousValue(c as KnobControl ?? (FrameworkElement)((Grid)c).Children.OfType<LinearFaderControl>().Single())).ToArray();
                double[] Defaults(int type) => types[type].Params.Select(p => (double)p.Default).ToArray();
                double[] Device(int type) => types[type].Params
                    .Select(p => Math.Clamp((double)tray.State.FxParaVal[module * PresetState.ParamsPerModule + p.AlgId], p.Min, p.Max)).ToArray();
                void AssertShows(int type, double[] values, string message)
                {
                    ShowUnrelatedChange(window, tray);
                    Assert.AreEqual(type, list.SelectedIndex, $"{what}: type, {message}");
                    CollectionAssert.AreEqual(values, Values(), $"{what}: [{string.Join(", ", Values())}] instead of [{string.Join(", ", values)}], {message}");
                }
                void AnswerAll(string? error = null)
                {
                    int waiting = tray.WaitingWrites;
                    for (int i = 0; i < waiting; i++) tray.Answer(error);
                    PumpUntil(() => PendingWrites(window) == 0);
                }

                AssertShows(0, Device(0), "before");
                CollectionAssert.AreNotEqual(Defaults(1), Device(1), "The device must still hold other values.");

                list.SelectedIndex = 1;
                PumpUntil(() => tray.WaitingWrites == 1 + types[1].Params.Length);
                AssertShows(1, Defaults(1), "while nothing is answered yet.");
                if (page >= 0)
                {
                    effects.ShowEffect(otherPage);
                    effects.ShowEffect(page);
                    AssertShows(1, Defaults(1), "after looking at another effect.");
                }
                // The device has the new type, but still the values of the old one.
                tray.Answer();
                AssertShows(1, Defaults(1), "once the type is answered.");
                for (int left = types[1].Params.Length - 1; left >= 0; left--)
                {
                    tray.Answer();
                    PumpUntil(() => PendingWrites(window) == left);
                    AssertShows(1, Defaults(1), $"with {left} values left.");
                }
                CollectionAssert.AreEqual(Defaults(1), Device(1));

                // Once answered, it follows the device again.
                foreach (var p in types[1].Params) tray.State.FxParaVal[module * PresetState.ParamsPerModule + p.AlgId] = p.Min + 3 * p.Step;
                AssertShows(1, Device(1), "after a change made elsewhere.");

                // Two types in a row: the answers for the first one no longer count.
                int last = types.Length - 1;
                list.SelectedIndex = last == 1 ? 0 : last;
                list.SelectedIndex = 0;
                PumpUntil(() => tray.WaitingWrites == 2 + types[last == 1 ? 0 : last].Params.Length + (last == 1 ? -1 : types[0].Params.Length));
                while (tray.WaitingWrites > 0)
                {
                    AssertShows(0, Defaults(0), $"with {tray.WaitingWrites} answers of two changes left.");
                    tray.Answer();
                }
                PumpUntil(() => PendingWrites(window) == 0);
                AssertShows(0, Defaults(0), "after two changes.");

                // A rejected change returns to what the device has.
                foreach (var p in types[0].Params) tray.State.FxParaVal[module * PresetState.ParamsPerModule + p.AlgId] = p.Min + 4 * p.Step;
                AssertShows(0, Device(0), "before the rejected change.");
                list.SelectedIndex = 1;
                PumpUntil(() => tray.WaitingWrites == 1 + types[1].Params.Length);
                AnswerAll("timeout");
                AssertShows(0, Device(0), "after a rejected change.");

                // Answers that never come because the device went away must not hold the change.
                list.SelectedIndex = 1;
                PumpUntil(() => tray.WaitingWrites == 1 + types[1].Params.Length);
                InvokePrivate(window, "OnDeviceConnectionChanged", false);
                Assert.AreEqual(0, list.SelectedIndex, what);
                CollectionAssert.AreEqual(Device(0), Values(), what);
                AnswerAll("disconnected");
                AssertShows(0, Device(0), "after reconnecting.");
            }
        }
        finally
        {
            SuppressShutdown(window);
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }
    }

    /// <summary>The number of writes the window still waits for.</summary>
    private static int PendingWrites(MainWindow window) => new[] { "_floatRequests", "_fxRequests", "_switchRequests" }
        .Sum(name => Field<System.Collections.ICollection>(window, name).Count);
}
