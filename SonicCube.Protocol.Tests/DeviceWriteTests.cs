using System.Reflection;
using SonicCube.Protocol.Commands;
using SonicCube.Protocol.Frames;
using SonicCube.Protocol.Models;
using SonicCube.Shared.Midi;
using SonicCube.Tray.Device;
using SonicCube.Tray.Settings;

namespace SonicCube.Protocol.Tests;

/// <summary>Drives the coordinator end to end against an emulated device; no real MIDI port is opened.</summary>
[TestClass]
public sealed class DeviceWriteTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task Send_LostSmallChange_IsRetried()
    {
        using var device = new EmulatedDevice { IgnoredWrites = 1 };
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var r = await coordinator.SetParameterFloatAsync(CommandAddress.Send, 0.01f, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.IsTrue(r.Success, r.ErrorDetail);
            Assert.AreEqual(0.01f, device.Send0);
            Assert.AreEqual(2, device.WriteCount);
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    public async Task GlobalEqQ_LostSmallChange_IsReportedAsFailure()
    {
        using var device = new EmulatedDevice { IgnoredWrites = int.MaxValue };
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var r = await coordinator.SetFxParameterAsync(FxCatalog.ModuleGraphEq, 3, 0.01f, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.AreEqual("verify", r.ErrorCode);
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    [DataRow(CommandAddress.Efx)]
    [DataRow(CommandAddress.Mono)]
    public async Task Switch_AppliedButReplyLost_SucceedsAfterReadingDevice(uint address)
    {
        using var device = new EmulatedDevice { DropWriteReplies = true };
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var r = await coordinator.SetParameterAsync(address, 1, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.IsTrue(r.Success, r.ErrorDetail);
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    public async Task Switch_WriteNeverApplied_ReportsTimeout()
    {
        using var device = new EmulatedDevice { DropWriteReplies = true, IgnoredWrites = int.MaxValue };
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var r = await coordinator.SetParameterAsync(CommandAddress.Efx, 1, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.AreEqual("timeout", r.ErrorCode);
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    public async Task Toggle_ReplyLost_SucceedsAndUpdatesState()
    {
        using var device = new EmulatedDevice { DropWriteReplies = true };
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            foreach (int expected in new[] { 1, 0 })
            {
                var r = await coordinator.ToggleSwitchAsync(QuickSwitch.Efx, ActionSource.ManualTray).WaitAsync(Limit);
                Assert.IsTrue(r.Success, r.ErrorDetail);
                Assert.AreEqual(expected, coordinator.GetSwitchStates().Efx);
                Assert.AreEqual(expected, device.Efx);
            }
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(true, 0)]
    public async Task StartupActions_AfterFailedLaunchConnection(bool switchModes, int expectedEfx)
    {
        string directory = Path.Combine(Path.GetTempPath(), "soniccube-test-" + Guid.NewGuid().ToString("N"));
        using var device = new EmulatedDevice();
        var launchFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool available = false;
        var coordinator = new DeviceCoordinator(() =>
        {
            if (Volatile.Read(ref available)) return device.OpenSession();
            launchFailed.TrySetResult();
            throw new MidiException("not present");
        }, () => true);
        var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
        settings.ApplyUpdate(s => { s.Mode = WorkMode.FastConnection; s.Startup.EnableEFX = true; });
        var manager = new WorkModeManager(coordinator, settings);
        try
        {
            manager.Start();
            await launchFailed.Task.WaitAsync(Limit);
            if (switchModes)
            {
                manager.SetMode(WorkMode.LowResource);
                manager.SetMode(WorkMode.FastConnection);
            }
            // Let commands queued against the missing device finish, then bring it online as the Panel would.
            await coordinator.EnqueueAndWaitAsync(_ => Task.FromResult(CommandResult.Ok())).WaitAsync(Limit);
            Volatile.Write(ref available, true);
            Assert.IsTrue((await coordinator.EnsureConnectedAsync(ActionSource.ManualPanel).WaitAsync(Limit)).Success);

            // The monitor loop runs every 2 seconds.
            var deadline = DateTime.UtcNow.AddSeconds(expectedEfx == 1 ? 8 : 3);
            while (device.Efx == 0 && DateTime.UtcNow < deadline) await Task.Delay(50);
            Assert.AreEqual(expectedEfx, device.Efx);
        }
        finally
        {
            manager.Shutdown();
            coordinator.Shutdown();
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(0, 0, true)]
    [DataRow(1, 1, true)]
    [DataRow(0, 0, false)]
    [DataRow(1, 1, false)]
    public async Task Waking_RestoresOnlyTheSwitchesThatWereOn(int beforeSleep, int expected, bool sleepAnnounced)
    {
        string directory = Path.Combine(Path.GetTempPath(), "soniccube-test-" + Guid.NewGuid().ToString("N"));
        using var device = new EmulatedDevice();
        var coordinator = new DeviceCoordinator(device.OpenSession);
        var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
        settings.ApplyUpdate(s =>
        {
            s.Mode = WorkMode.FastConnection;
            s.Startup.EnableEFX = s.Startup.Enable48V = s.Startup.PhantomPowerConsent = s.Startup.ReapplyOnReconnect = true;
        });
        var manager = new WorkModeManager(coordinator, settings);
        // The manager is not started: its monitor loop needs a real MIDI port, so this does what the loop would.
        async Task ReconnectAsync()
        {
            Assert.IsTrue((await coordinator.EnsureConnectedAsync(ActionSource.DeviceReconnect).WaitAsync(Limit)).Success);
            typeof(WorkModeManager).GetMethod("OnReconnected", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, [CancellationToken.None]);
            // The automatic actions queue one write after the other, so wait until they have settled.
            for (int quiet = 0; quiet < 6; quiet = coordinator.HasPendingWork ? 0 : quiet + 1) await Task.Delay(50);
        }
        try
        {
            device.Efx = device.Phantom48V = beforeSleep;
            Assert.IsTrue((await coordinator.EnsureConnectedAsync(ActionSource.ManualPanel).WaitAsync(Limit)).Success);
            if (sleepAnnounced) manager.NotifySystemSuspending();
            manager.NotifySystemResumed();
            await coordinator.EnqueueAndWaitAsync(_ => Task.FromResult(CommandResult.Ok())).WaitAsync(Limit);
            Assert.IsFalse(coordinator.IsConnected, "Handles from before sleep must not be reused.");

            device.Efx = device.Phantom48V = 0; // The device lost power while the computer slept.
            await ReconnectAsync();
            Assert.AreEqual(expected, device.Phantom48V, "48V");
            Assert.AreEqual(expected, device.Efx, "EFX");

            // Plugging the device in again later is an ordinary reconnect.
            device.Efx = device.Phantom48V = 0;
            await coordinator.DisconnectAsync("unplugged").WaitAsync(Limit);
            await ReconnectAsync();
            Assert.AreEqual(1, device.Phantom48V, "48V after replugging");
            Assert.AreEqual(1, device.Efx, "EFX after replugging");
        }
        finally
        {
            manager.Shutdown();
            coordinator.Shutdown();
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("panel", 0, 1, 1)]
    [DataRow("tray turns 48V off", 1, 0, 1)]
    [DataRow("panel turns 48V off", 1, 0, 1)]
    [DataRow("mode switch", 0, 0, 0)]
    [DataRow("panel after sleep", 0, 0, 1)]
    public async Task ReconnectMadeByTheUser_StillRunsTheAutomaticActions(string how, int phantomOnReturn, int expected48V, int expectedEfx)
    {
        string directory = Path.Combine(Path.GetTempPath(), "soniccube-test-" + Guid.NewGuid().ToString("N"));
        using var device = new EmulatedDevice();
        bool present = true;
        var coordinator = new DeviceCoordinator(
            () => Volatile.Read(ref present) ? device.OpenSession() : throw new MidiException("not present"),
            () => Volatile.Read(ref present));
        var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
        settings.ApplyUpdate(s =>
        {
            s.Mode = WorkMode.FastConnection;
            s.Startup.EnableEFX = s.Startup.Enable48V = s.Startup.PhantomPowerConsent = s.Startup.ReapplyOnReconnect = true;
        });
        var manager = new WorkModeManager(coordinator, settings);
        async Task WaitFor(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow + Limit;
            while (!condition())
            {
                Assert.IsTrue(DateTime.UtcNow < deadline, what);
                await Task.Delay(20);
            }
        }
        try
        {
            manager.Start();
            await WaitFor(() => device.Efx == 1 && device.Phantom48V == 1 && !coordinator.HasPendingWork, "startup actions");

            if (how == "panel after sleep")
            {
                // 48V was switched off before sleep; EFX was on.
                Assert.IsTrue((await coordinator.ToggleSwitchAsync(QuickSwitch.Phantom48V, ActionSource.ManualTray).WaitAsync(Limit)).Success);
                manager.NotifySystemSuspending();
                Volatile.Write(ref present, false);
                manager.NotifySystemResumed();
            }
            else Volatile.Write(ref present, false);
            await WaitFor(() => !coordinator.IsConnected, "the lost connection is noticed");
            device.Efx = 0;
            device.Phantom48V = phantomOnReturn;
            // Any attempt of the monitor loop fails until now, so the user's own action comes first.
            await coordinator.EnqueueAndWaitAsync(_ => Task.FromResult(CommandResult.Ok())).WaitAsync(Limit);
            if (how == "mode switch") manager.SetMode(WorkMode.LowResource);
            Volatile.Write(ref present, true);
            var result = how switch
            {
                "tray turns 48V off" => await coordinator.ToggleSwitchAsync(QuickSwitch.Phantom48V, ActionSource.ManualTray).WaitAsync(Limit),
                "panel turns 48V off" => await coordinator.SetParameterAsync(CommandAddress.Phantom48V, 0, ActionSource.ManualPanel).WaitAsync(Limit),
                "mode switch" => manager.TrySetMode(WorkMode.FastConnection, out _) ? CommandResult.Ok() : CommandResult.Fail("mode"),
                _ => await coordinator.EnsureConnectedAsync(ActionSource.ManualPanel).WaitAsync(Limit),
            };
            Assert.IsTrue(result.Success, result.ErrorDetail);

            // The monitor loop looks every 2 seconds. Wait past it, so that a switch turned on wrongly is seen too.
            await Task.Delay(3000);
            Assert.IsTrue(coordinator.IsConnected);
            Assert.AreEqual(expectedEfx, device.Efx, "EFX");
            Assert.AreEqual(expected48V, device.Phantom48V, "48V");
        }
        finally
        {
            manager.Shutdown();
            coordinator.Shutdown();
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(WorkMode.FastConnection, "nothing", 1, 1)]
    [DataRow(WorkMode.LowResource, "nothing", 1, 1)]
    [DataRow(WorkMode.FastConnection, "user turns 48V off", 0, 1)]
    [DataRow(WorkMode.FastConnection, "mode switch", 0, 0)]
    [DataRow(WorkMode.LowResource, "mode switch", 0, 0)]
    [DataRow(WorkMode.FastConnection, "settings turned off", 0, 0)]
    [DataRow(WorkMode.FastConnection, "reconnect", 0, 0)]
    [DataRow(WorkMode.FastConnection, "unplugged", 0, 0)]
    public async Task FailedStartupActions_AreRetriedUnlessSomethingChanges(WorkMode mode, string meanwhile, int expected48V, int expectedEfx)
    {
        string directory = Path.Combine(Path.GetTempPath(), "soniccube-test-" + Guid.NewGuid().ToString("N"));
        using var device = new EmulatedDevice { IgnoredWrites = int.MaxValue, DropWriteReplies = true };
        bool present = true, lost = false;
        var coordinator = new DeviceCoordinator(
            () => Volatile.Read(ref present) ? device.OpenSession() : throw new MidiException("not present"),
            () => Volatile.Read(ref present));
        coordinator.Disconnected += () => Volatile.Write(ref lost, true);
        var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
        settings.ApplyUpdate(s =>
        {
            s.Mode = mode;
            s.Startup.EnableEFX = s.Startup.Enable48V = s.Startup.PhantomPowerConsent = true;
            s.Startup.ReapplyOnReconnect = false; // Only the startup actions are wanted here.
        });
        var manager = new WorkModeManager(coordinator, settings);
        try
        {
            manager.Start();
            // Each action sends its write three times before giving up.
            var deadline = DateTime.UtcNow + Limit;
            while (Volatile.Read(ref device.WriteCount) < 6 || coordinator.HasPendingWork)
            {
                Assert.IsTrue(DateTime.UtcNow < deadline, "both actions fail first");
                await Task.Delay(20);
            }
            Assert.AreEqual(0, device.Phantom48V + device.Efx);

            if (meanwhile == "unplugged") Volatile.Write(ref present, false);
            else
            {
                device.IgnoredWrites = 0;
                device.DropWriteReplies = false;
            }
            if (meanwhile == "user turns 48V off")
                Assert.IsTrue((await coordinator.SetSwitchAsync(QuickSwitch.Phantom48V, false, ActionSource.ManualTray).WaitAsync(Limit)).Success);
            else if (meanwhile == "mode switch")
                manager.SetMode(mode == WorkMode.LowResource ? WorkMode.FastConnection : WorkMode.LowResource);
            else if (meanwhile == "settings turned off")
                settings.ApplyUpdate(s => s.Startup.EnableEFX = s.Startup.Enable48V = false);
            else if (meanwhile == "reconnect")
            {
                await coordinator.DisconnectAsync("test").WaitAsync(Limit);
                Assert.IsTrue((await coordinator.EnsureConnectedAsync(ActionSource.ManualPanel).WaitAsync(Limit)).Success);
            }

            await Task.Delay(3500); // The first retry comes after 2 seconds.
            Assert.AreEqual(expected48V, device.Phantom48V, "48V");
            Assert.AreEqual(expectedEfx, device.Efx, "EFX");
            if (meanwhile == "unplugged") Assert.IsTrue(lost, "Retrying must not keep the monitor loop from noticing this.");
        }
        finally
        {
            manager.Shutdown();
            coordinator.Shutdown();
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(QuickSwitch.Phantom48V)]
    [DataRow(QuickSwitch.Efx)]
    [DataRow(QuickSwitch.Monitor)]
    [DataRow(QuickSwitch.OnAir)]
    [DataRow(QuickSwitch.MasterMute)]
    [DataRow(QuickSwitch.Mono)]
    public async Task MenuClick_SetsTheOppositeOfWhatTheMenuShowed(QuickSwitch sw)
    {
        using var device = new EmulatedDevice();
        var coordinator = new DeviceCoordinator(device.OpenSession);
        // MONO also moves the channel phases, which this device does not store, so only its switch is checked.
        Task ClickAsync(DeviceCoordinator.SwitchStateSnapshot shown) =>
            coordinator.SetSwitchAsync(sw, !shown.IsOn(sw), ActionSource.ManualTray).WaitAsync(Limit);
        try
        {
            // Nothing is known before the first connection, so the menu shows the switch as off.
            Assert.IsFalse(coordinator.GetSwitchStates().IsOn(sw));
            await ClickAsync(coordinator.GetSwitchStates());
            Assert.IsTrue(coordinator.GetSwitchStates().IsOn(sw));

            // The port is released, then the switch is turned off on the device itself.
            await coordinator.DisconnectAsync("idle").WaitAsync(Limit);
            device.TurnEverythingOff();
            var shown = coordinator.GetSwitchStates();
            Assert.IsTrue(shown.IsOn(sw), "The menu still shows the last known state.");
            int writes = device.WriteCount;
            await ClickAsync(shown);
            Assert.IsFalse(coordinator.GetSwitchStates().IsOn(sw), "Clicking a switch shown as on must never turn it on.");
            Assert.AreEqual(writes, device.WriteCount, "The device is already in the wanted state.");

            // Clicking twice before the menu could update means the same thing twice.
            shown = coordinator.GetSwitchStates();
            await Task.WhenAll(ClickAsync(shown), ClickAsync(shown));
            Assert.IsTrue(coordinator.GetSwitchStates().IsOn(sw));
        }
        finally { coordinator.Shutdown(); }
    }

    /// <summary>Answers requests from a byte-accurate preset/global image, with optional lost writes or replies.</summary>
    private sealed class EmulatedDevice : IDisposable
    {
        private const int FxOffset = 16 + 6 * 4;
        private const int SendOffset = FxOffset + 96 * 4 + 8 + 6 * 4;
        private const int MonoOffset = SendOffset + 2 * 4;
        private readonly byte[] _preset = new byte[MonoOffset + 2];
        private readonly byte[] _global = new byte[8];
        private readonly CancellationTokenSource _stop = new();

        public int IgnoredWrites;
        public bool DropWriteReplies;
        public int WriteCount;
        public int Efx { get => Volatile.Read(ref _global[2]); set => Volatile.Write(ref _global[2], (byte)value); }
        public int Phantom48V { get => Volatile.Read(ref _global[1]); set => Volatile.Write(ref _global[1], (byte)value); }
        public float Send0 => BitConverter.ToSingle(_preset, SendOffset);

        public void TurnEverythingOff()
        {
            Array.Clear(_global);
            _preset[MonoOffset] = 0;
        }

        public DeviceSession OpenSession()
        {
            var api = new MidiLifecycleTests.FakeWinMm();
            var midi = new MidiDevice(api);
            midi.Open(0, 0, "fake input", "fake output");
            _ = Task.Run(() => RunAsync(api));
            return new DeviceSession(midi) { ResponseTimeout = TimeSpan.FromMilliseconds(250) };
        }

        private async Task RunAsync(MidiLifecycleTests.FakeWinMm api)
        {
            var parser = new SysExFrame.Parser();
            var messages = new List<(uint Address, byte[] Data)>();
            await foreach (var header in api.Sent.Reader.ReadAllAsync(_stop.Token))
            {
                byte[] frame = api.ReadOutput(header);
                api.CompleteOutput(header);
                messages.Clear();
                parser.Feed(frame, messages);
                foreach (var (address, data) in messages)
                {
                    byte[]? reply = frame[8] == (byte)FrameFlag.Set ? Write(address, data) : address switch
                    {
                        CommandAddress.Preset => _preset,
                        CommandAddress.Global => _global,
                        _ => [],
                    };
                    if (reply is null) continue;
                    foreach (var part in SysExFrame.Encode(address, FrameFlag.Set, reply))
                    {
                        while (api.AvailableInputCount == 0) await Task.Delay(1, _stop.Token);
                        api.Deliver(part);
                    }
                }
            }
        }

        private byte[]? Write(uint address, byte[] data)
        {
            WriteCount++;
            bool applied = IgnoredWrites == 0;
            if (!applied && IgnoredWrites != int.MaxValue) IgnoredWrites--;
            switch (address)
            {
                case CommandAddress.Send:
                    if (applied) data.CopyTo(_preset, SendOffset);
                    return null; // Float writes are never acknowledged.
                case CommandAddress.FxParameter:
                    if (applied)
                        data.AsSpan(8, 4).CopyTo(_preset.AsSpan(FxOffset
                            + (Payload.ReadInt32(data) * 16 + Payload.ReadInt32(data.AsSpan(4))) * 4));
                    return null;
                case CommandAddress.Mono:
                    if (applied) _preset[MonoOffset] = data[0];
                    break;
                case CommandAddress.Monitor:
                    if (applied) _global[4] = data[0];
                    break;
                case CommandAddress.OnAir:
                    if (applied) _global[5] = data[0];
                    break;
                case CommandAddress.MasterMute:
                    if (applied) _global[6] = data[0];
                    break;
                case CommandAddress.Efx:
                    if (applied) Efx = data[0];
                    break;
                case CommandAddress.Phantom48V:
                    if (applied) Phantom48V = data[0];
                    break;
            }
            return DropWriteReplies ? null : data;
        }

        public void Dispose() => _stop.Cancel();
    }
}
