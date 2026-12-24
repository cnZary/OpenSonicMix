using System.IO.Pipes;
using System.Windows.Threading;
using SonicCube.Panel.Controls;
using SonicCube.Panel.Ipc;
using SonicCube.Panel.Views;
using SonicCube.Protocol.Models;
using SonicCube.Shared.Ipc;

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
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var accepted = server.WaitForConnectionAsync();
            var connecting = client.ConnectAsync();
            PumpUntil(() => accepted.IsCompleted && connecting.IsCompleted);
            using var connection = new PipeConnection(server);

            // Like the Tray: one write at a time, each followed by a full snapshot and then its reply.
            var device = new float[96];
            device[EqParameterBase + 2] = 1000;
            device[EqParameterBase + 3] = 1;
            long version = 0;
            var writes = new System.Collections.Concurrent.ConcurrentQueue<IpcMessage>();
            connection.MessageReceived += msg => { if (msg.Type == IpcMessageType.SetParameter) writes.Enqueue(msg); };
            connection.StartReadLoop();
            void Broadcast() => connection.Post(new IpcMessage
            {
                Type = IpcMessageType.StateChanged, Version = ++version,
                State = new DeviceStateDto { Connected = true, FxModuleEn = 31, FxParaVal = (float[])device.Clone() },
            });
            void Answer(bool success)
            {
                PumpUntil(() => !writes.IsEmpty);
                Assert.IsTrue(writes.TryDequeue(out var write));
                if (success) device[EqParameterBase + write.ParamIndex!.Value] = write.FloatValue!.Value;
                Broadcast();
                connection.Post(new IpcMessage { Type = IpcMessageType.CommandResult, RequestId = write.RequestId, Success = success, ErrorCode = success ? null : "verify" });
            }
            int Pending() => Field<Dictionary<(int Module, int Parameter), long>>(window, "_fxRequests").Count;

            var eq = GlobalEq(window);
            Broadcast();
            PumpUntil(() => Field<bool>(window, "_synced"));
            double Freq() => Field<double[]>(eq, "_freq")[1];
            double Gain() => Field<double[]>(eq, "_gain")[1];
            Assert.AreEqual(1000.0, Freq());

            DragPoint(eq, 1, 2000, 6);
            Answer(success: true);
            PumpUntil(() =>
            {
                Assert.AreEqual(6.0, Gain(), "The gain must not jump back while its own write is waiting.");
                return Pending() == 1;
            });
            Answer(success: true);
            PumpUntil(() => Pending() == 0);
            Assert.AreEqual(2000.0, Freq());
            Assert.AreEqual(6.0, Gain());

            // Once answered, the graph follows the device again, for example after a module reset.
            device[EqParameterBase + 2] = 1500;
            device[EqParameterBase + 4] = 2;
            Broadcast();
            PumpUntil(() => Freq() == 1500 && Gain() == 2);

            // A rejected value returns to the device's value; the accepted one stays.
            DragPoint(eq, 1, 3000, -9);
            Answer(success: true);
            Answer(success: false);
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
