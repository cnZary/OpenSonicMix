using System.Windows.Threading;
using SonicCube.Panel.Controls;
using SonicCube.Panel.Ipc;
using SonicCube.Panel.Views;
using SonicCube.Protocol.Models;

namespace SonicCube.Panel.Tests;

// Called from the existing window test so Application and language callbacks stay on one STA.
public sealed partial class SimulationTests
{
    private const int EqParameterBase = FxCatalog.ModuleGraphEq * PresetState.ParamsPerModule;

    private static void AssertSimulatedEqKeepsBothValues(MainWindow window)
    {
        var eq = GlobalEq(window);
        DragPoint(eq, 1, 2500, 7);
        var preset = Field<PresetState>(window, "_preset");
        Assert.AreEqual(2500f, preset.GetFxPara(FxCatalog.ModuleGraphEq, 2));
        Assert.AreEqual(7f, preset.GetFxPara(FxCatalog.ModuleGraphEq, 4), "The gain must not be replaced before it is sent.");
        Assert.AreEqual(7.0, Field<double[]>(eq, "_gain")[1]);
    }

    private static void AssertEqStaysPutWhileTrayAnswers()
    {
        var originalContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var client = new TrayClient(name);
        var window = new MainWindow(client, false);
        try
        {
            using var tray = new FakeTray(name, client);
            var device = tray.State.FxParaVal;
            device[EqParameterBase + 2] = 1000;
            device[EqParameterBase + 3] = 1;
            int Pending() => Field<Dictionary<(int Module, int Parameter), long>>(window, "_fxRequests").Count;

            var eq = GlobalEq(window);
            tray.Broadcast();
            PumpUntil(() => Field<bool>(window, "_synced"));
            double Freq() => Field<double[]>(eq, "_freq")[1];
            double Gain() => Field<double[]>(eq, "_gain")[1];
            Assert.AreEqual(1000.0, Freq());

            DragPoint(eq, 1, 2000, 6);
            tray.Answer();
            PumpUntil(() =>
            {
                Assert.AreEqual(6.0, Gain(), "The gain must not jump back while its own write is waiting.");
                return Pending() == 1;
            });
            tray.Answer();
            PumpUntil(() => Pending() == 0);
            Assert.AreEqual(2000.0, Freq());
            Assert.AreEqual(6.0, Gain());

            // Once answered, the graph follows the device again, for example after a module reset.
            device[EqParameterBase + 2] = 1500;
            device[EqParameterBase + 4] = 2;
            tray.Broadcast();
            PumpUntil(() => Freq() == 1500 && Gain() == 2);

            // A rejected value returns to the device's value; the accepted one stays.
            DragPoint(eq, 1, 3000, -9);
            tray.Answer();
            tray.Answer("verify");
            PumpUntil(() => Pending() == 0);
            Assert.AreEqual(3000.0, Freq());
            Assert.AreEqual(2.0, Gain());

            // Answers that never come because the device went away must not keep the graph locked.
            DragPoint(eq, 1, 4000, 12);
            InvokePrivate(window, "OnDeviceConnectionChanged", false);
            Assert.AreEqual(3000.0, Freq());
            Assert.AreEqual(2.0, Gain());
        }
        finally
        {
            SuppressShutdown(window);
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }
    }

    private static GraphicEqControl GlobalEq(MainWindow window)
    {
        var effects = (EffectSectionView)window.FindName("Fx")!;
        effects.ShowEffect(1);
        return (GraphicEqControl)Field<GlobalEqEditorView>(effects, "_graphEq").FindName("Eq")!;
    }

    private static void DragPoint(GraphicEqControl eq, int point, double freq, double gain)
    {
        Field<double[]>(eq, "_freq")[point] = freq;
        Field<double[]>(eq, "_gain")[point] = gain;
        InvokePrivate(eq, "Commit", point);
    }
}
