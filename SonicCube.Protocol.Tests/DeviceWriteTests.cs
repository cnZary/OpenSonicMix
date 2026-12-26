using System.Diagnostics;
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
    [DataRow(0)]
    [DataRow(3)] // MID Q: a lost change of 0.01 must be noticed too.
    [DataRow(7)]
    public async Task ModuleReset_NoticesAnyParameterThatStaysWrong(int lost)
    {
        using var device = new EmulatedDevice { LosesParameter = index => index == lost };
        var defaults = device.UseGlobalEqWithOtherValues();
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var r = await coordinator.ResetModuleAsync(FxCatalog.ModuleGraphEq, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.AreEqual("verify", r.ErrorCode);
            StringAssert.Contains(r.ErrorDetail, defaults.Single(p => p.AlgId == lost).Name);
            foreach (var p in defaults.Where(p => p.AlgId != lost))
            {
                Assert.AreEqual(p.Default, device.FxParameter(FxCatalog.ModuleGraphEq, p.AlgId), p.Name);
                Assert.IsFalse(r.ErrorDetail!.Contains(p.Name), $"{p.Name} is right.");
            }
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(5)] // CAB: the device has this module, but there are no defaults for it.
    [DataRow(6)]
    public async Task ModuleReset_WithoutDefaultsLeavesTheModuleAlone(int module)
    {
        using var device = new EmulatedDevice();
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var r = await coordinator.ResetModuleAsync(module, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.AreEqual("bad_param", r.ErrorCode);
            Assert.AreEqual(0, device.WriteCount);
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    public async Task ModuleReset_SendsOnlyLostParametersAgain()
    {
        var sent = new int[PresetState.ParamsPerModule];
        // The second parameter is lost once and the fifth one twice.
        using var device = new EmulatedDevice { LosesParameter = index => sent[index]++ < (index == 1 ? 1 : index == 4 ? 2 : 0) };
        var defaults = device.UseGlobalEqWithOtherValues();
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var r = await coordinator.ResetModuleAsync(FxCatalog.ModuleGraphEq, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.IsTrue(r.Success, r.ErrorDetail);
            foreach (var p in defaults) Assert.AreEqual(p.Default, device.FxParameter(FxCatalog.ModuleGraphEq, p.AlgId), p.Name);
            CollectionAssert.AreEqual(new[] { 1, 2, 1, 1, 3, 1, 1, 1 }, sent.Take(8).ToArray());
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    public async Task ModuleReset_OfAnUnknownAlgorithmSucceeds()
    {
        using var device = new EmulatedDevice(); // Reports algorithm 0, which INST does not have.
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            Assert.IsNull(FxCatalog.FindAlgorithm(FxCatalog.ModuleInst, 0));
            var r = await coordinator.ResetModuleAsync(FxCatalog.ModuleInst, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.IsTrue(r.Success, r.ErrorDetail);
            for (int index = 0; index < 6; index++) Assert.AreEqual(50f, device.FxParameter(FxCatalog.ModuleInst, index));
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(true, 500)] // The device confirms first and changes its values later.
    [DataRow(false, 0)] // Whether a real device confirms a reset is not known.
    [DataRow(false, 300)]
    public async Task FullReset_SendsNoDataAndLoadsTheNewValues(bool confirms, int delay)
    {
        using var device = new EmulatedDevice { DropWriteReplies = !confirms, ResetDelay = delay, Efx = 1 };
        device.UseGlobalEqWithOtherValues();
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            Assert.IsTrue((await coordinator.EnsureConnectedAsync(ActionSource.ManualPanel).WaitAsync(Limit)).Success);
            Assert.AreEqual(1, coordinator.GetStateSnapshot().Efx);
            int updates = 0;
            coordinator.DeviceMessage += (address, _) => { if (address == CommandAddress.Preset) Interlocked.Increment(ref updates); };

            var r = await coordinator.SetParameterAsync(CommandAddress.CommandReset, 0, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.IsTrue(r.Success, r.ErrorDetail);
            Assert.AreEqual(0, device.ResetDataLength);
            var state = coordinator.GetStateSnapshot();
            Assert.AreEqual(EmulatedDevice.SendAfterReset, state.Send[0]);
            Assert.AreEqual(0f, state.FxParaVal[PresetState.ParamsPerModule], "first Global EQ parameter");
            Assert.AreEqual(0, state.Efx, "The reset also changes the global switches.");
            Assert.IsGreaterThan(0, updates, "The Panel gets the new values.");
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FullReset_WithoutAnyEffect(bool confirms)
    {
        using var device = new EmulatedDevice { DropWriteReplies = !confirms, IgnoredWrites = int.MaxValue };
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var r = await coordinator.SetParameterAsync(CommandAddress.CommandReset, 0, ActionSource.ManualPanel).WaitAsync(Limit);
            // Confirmed: everything already had its default. Not confirmed: the reset was probably lost.
            Assert.AreEqual(confirms ? null : "timeout", r.ErrorCode);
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
                Assert.IsTrue(manager.TrySetMode(WorkMode.LowResource, out _));
                Assert.IsTrue(manager.TrySetMode(WorkMode.FastConnection, out _));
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
            if (how == "mode switch") Assert.IsTrue(manager.TrySetMode(WorkMode.LowResource, out _));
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
                Assert.IsTrue(manager.TrySetMode(mode == WorkMode.LowResource ? WorkMode.FastConnection : WorkMode.LowResource, out _));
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

    /// <summary>A coordinator and manager with every automatic action enabled. The ports count as present unless told otherwise.</summary>
    internal sealed class Rig : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "soniccube-test-" + Guid.NewGuid().ToString("N"));
        private volatile bool _present = true;
        public readonly EmulatedDevice Device = new();
        public readonly DeviceCoordinator Coordinator;
        public readonly SettingsStore Settings;
        public readonly WorkModeManager Manager;
        public bool Present { set => _present = value; }
        /// <summary>How often the list of ports has been looked at.</summary>
        public int PortChecks;

        public Rig(WorkMode mode)
        {
            Coordinator = new DeviceCoordinator(() => _present ? Device.OpenSession() : throw new MidiException("not present"),
                () => { Interlocked.Increment(ref PortChecks); return _present; });
            Settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
            Settings.ApplyUpdate(s =>
            {
                s.Mode = mode;
                s.Startup.EnableEFX = s.Startup.Enable48V = s.Startup.PhantomPowerConsent = s.Startup.ReapplyOnReconnect = true;
            });
            Manager = new WorkModeManager(Coordinator, Settings);
        }

        /// <summary>Starts the manager and waits until its startup actions have turned both switches on.</summary>
        public async Task StartAsync()
        {
            Manager.Start();
            await WaitForAsync(() => Device.Efx == 1 && Device.Phantom48V == 1 && !Coordinator.HasPendingWork, "startup actions");
        }

        public async Task WaitForAsync(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow + Limit;
            while (!condition())
            {
                Assert.IsTrue(DateTime.UtcNow < deadline, what);
                await Task.Delay(20);
            }
        }

        /// <summary>The device returns with everything off, as after losing power.</summary>
        public void DropOut(bool silent = false)
        {
            Device.DropOut(silent);
            Device.TurnEverythingOff();
        }

        public void Dispose()
        {
            Manager.Shutdown();
            Coordinator.Shutdown();
            Device.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(int.MinValue, 5)]
    [DataRow(0, 5)]
    [DataRow(60, 60)]
    [DataRow(86_400, 86_400)]
    [DataRow(4_294_968, 86_400)] // The first value Task.Delay refuses.
    [DataRow(int.MaxValue, 86_400)]
    public void IdleTime_StaysWithinFiveSecondsAndOneDay(int setting, int expectedSeconds)
    {
        var delay = WorkModeManager.IdleDelay(setting);
        Assert.AreEqual(TimeSpan.FromSeconds(expectedSeconds), delay);
        using var cts = new CancellationTokenSource();
        Assert.IsFalse(Task.Delay(delay, cts.Token).IsCompleted); // Throws when the delay is out of range.
        cts.Cancel();
    }

    [TestMethod]
    public async Task OutOfRangeIdleTime_StillReleasesThePort()
    {
        using var rig = new Rig(WorkMode.LowResource);
        rig.Settings.ApplyUpdate(s => s.IdleDisconnectSeconds = -30);
        await rig.StartAsync();
        Assert.IsTrue(rig.Coordinator.IsConnected);
        await rig.WaitForAsync(() => !rig.Coordinator.IsConnected, "the port is released after the shortest idle time");
    }

    /// <summary>The tray menu and the Panel change the mode on different threads.</summary>
    [TestMethod]
    [DataRow(WorkMode.FastConnection)]
    [DataRow(WorkMode.LowResource)]
    public async Task WorkMode_ChangedFromSeveralThreads_LeavesExactlyWhatTheLastModeNeeds(WorkMode last)
    {
        using var rig = new Rig(WorkMode.FastConnection);
        await rig.StartAsync();
        var lifecycle = typeof(WorkModeManager).GetField("_lifecycleCts", BindingFlags.Instance | BindingFlags.NonPublic)!;
        const int threads = 4;
        using var together = new Barrier(threads, _ =>
        {
            // Both have to fit the mode that was saved last, whoever that was.
            Assert.AreEqual(rig.Settings.Current.Mode, rig.Manager.CurrentMode);
            Assert.AreEqual(rig.Manager.CurrentMode == WorkMode.FastConnection, lifecycle.GetValue(rig.Manager) is not null, "The monitor loop runs in fast mode only.");
        });
        await Task.WhenAll(Enumerable.Range(0, threads).Select(thread => Task.Run(() =>
        {
            for (int i = 0; i < 3000; i++)
            {
                Assert.IsTrue(together.SignalAndWait(Limit));
                // Like TrySetMode, but without writing the file, which would keep the changes too far apart to meet.
                rig.Settings.Current.Mode = (i + thread) % 2 == 0 ? WorkMode.LowResource : WorkMode.FastConnection;
                rig.Manager.ApplyPersistedMode();
            }
        }))).WaitAsync(3 * Limit);
        Assert.IsTrue(rig.Manager.TrySetMode(last, out _));
        Assert.AreEqual(last, rig.Manager.CurrentMode);
        await rig.WaitForAsync(() => !rig.Coordinator.HasPendingWork, "the connection attempts of all changes");

        // In fast mode, one loop looks at the ports every 2 seconds. In low-resource mode, nothing does.
        int before = Volatile.Read(ref rig.PortChecks);
        await Task.Delay(5000);
        int checks = Volatile.Read(ref rig.PortChecks) - before;
        if (last == WorkMode.FastConnection) Assert.IsTrue(checks is >= 1 and <= 3, $"{checks} checks");
        else Assert.AreEqual(0, checks);
    }

    [TestMethod]
    public async Task IdleTimer_RestartedFromSeveralThreads_NeitherFailsNorLeavesAnotherTimer()
    {
        using var rig = new Rig(WorkMode.LowResource);
        rig.Settings.ApplyUpdate(s => s.IdleDisconnectSeconds = AppSettings.MinIdleSeconds);
        await rig.StartAsync();
        // The end of a command and the reply to it both restart the timer, at nearly the same moment and on different
        // threads. An error here would leave the Panel without the reply.
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (clock.ElapsedMilliseconds < 1000) rig.Manager.NotifyUserActivity();
        }))).WaitAsync(Limit);

        rig.Settings.ApplyUpdate(s => s.IdleDisconnectSeconds = AppSettings.MaxIdleSeconds);
        rig.Manager.NotifyUserActivity(); // Replaces the last short timer, so none may be left.
        await Task.Delay(TimeSpan.FromSeconds(AppSettings.MinIdleSeconds + 1));
        Assert.IsTrue(rig.Coordinator.IsConnected, "Only the timer that was started last may release the port.");
    }

    [TestMethod]
    [DataRow(false, false, 1)]
    [DataRow(true, false, 1)]
    [DataRow(false, true, 0)]
    public async Task ShortDropout_IsNoticedWithoutAnyCommand(bool silent, bool userTurned48VOff, int expected48V)
    {
        using var rig = new Rig(WorkMode.FastConnection);
        await rig.StartAsync();
        if (userTurned48VOff)
            Assert.IsTrue((await rig.Coordinator.SetSwitchAsync(QuickSwitch.Phantom48V, false, ActionSource.ManualTray).WaitAsync(Limit)).Success);

        rig.DropOut(silent); // Too short for the port list to show it.
        await rig.WaitForAsync(() => rig.Device.Efx == 1, "EFX is on again");
        // Long enough for a wrongly enabled 48V, or for another reconnect just because this device sends no levels.
        await Task.Delay(4500);
        Assert.AreEqual(expected48V, rig.Device.Phantom48V, "48V");
        Assert.AreEqual(expected48V, rig.Coordinator.GetSwitchStates().Phantom48V, "The menu shows what the device has.");
        Assert.AreEqual(2, rig.Coordinator.ConnectEpoch, "One dropout, one new connection.");
    }

    [TestMethod]
    [DataRow("while restoring 48V")]
    [DataRow("before restoring anything")]
    public async Task SecondDropout_StillRestoresTheSwitches(string when)
    {
        using var rig = new Rig(WorkMode.FastConnection);
        await rig.StartAsync();
        rig.DropOut();
        if (when == "while restoring 48V")
        {
            rig.Device.BeforeWrite = address =>
            {
                if (address != CommandAddress.Phantom48V) return;
                rig.Device.BeforeWrite = null;
                rig.DropOut();
            };
        }
        else
        {
            // A command replaces the connection at once, and that one dies before the monitor loop has seen it.
            Assert.IsTrue((await rig.Coordinator.SetSwitchAsync(QuickSwitch.Monitor, true, ActionSource.ManualTray).WaitAsync(Limit)).Success);
            Assert.AreEqual(0, rig.Device.Phantom48V);
            rig.DropOut();
            Assert.IsTrue((await rig.Coordinator.SetSwitchAsync(QuickSwitch.Monitor, true, ActionSource.ManualTray).WaitAsync(Limit)).Success);
        }
        await rig.WaitForAsync(() => rig.Device.Efx == 1 && rig.Device.Phantom48V == 1, "both switches are on again");
        Assert.AreEqual(3, rig.Coordinator.ConnectEpoch);
    }

    [TestMethod]
    [DataRow("tray turns EFX off and on")]
    [DataRow("panel toggles 48V off")]
    [DataRow("panel switch")]
    [DataRow("panel fader")]
    [DataRow("effect knob")]
    [DataRow("module reset")]
    [DataRow("panel reopened")]
    public async Task AfterReplugging_LowResourceModeWorksAtOnce(string command)
    {
        using var rig = new Rig(WorkMode.LowResource);
        await rig.StartAsync();
        if (command.StartsWith("panel")) rig.Manager.NotifyPanelOpened();
        rig.DropOut();

        async Task Succeeds(Task<CommandResult> task)
        {
            var result = await task.WaitAsync(Limit);
            Assert.IsTrue(result.Success, $"{result.ErrorCode}: {result.ErrorDetail}");
        }
        var coordinator = rig.Coordinator;
        switch (command)
        {
            case "tray turns EFX off and on":
                await Succeeds(coordinator.SetSwitchAsync(QuickSwitch.Efx, false, ActionSource.ManualTray));
                Assert.AreEqual(0, rig.Device.Efx);
                await Succeeds(coordinator.SetSwitchAsync(QuickSwitch.Efx, true, ActionSource.ManualTray));
                Assert.AreEqual(1, rig.Device.Efx);
                break;
            case "panel toggles 48V off":
                // The button showed "on". The device lost that, but the click must not turn it on again.
                await Succeeds(coordinator.ToggleSwitchAsync(QuickSwitch.Phantom48V, ActionSource.ManualPanel));
                break;
            case "panel switch":
                await Succeeds(coordinator.SetParameterAsync(CommandAddress.Monitor, 1, ActionSource.ManualPanel));
                Assert.AreEqual(1, coordinator.GetSwitchStates().Monitor);
                break;
            case "panel fader":
                await Succeeds(coordinator.SetParameterFloatAsync(CommandAddress.Send, 0.5f, ActionSource.ManualPanel));
                Assert.AreEqual(0.5f, rig.Device.Send0);
                break;
            case "effect knob":
                await Succeeds(coordinator.SetFxParameterAsync(FxCatalog.ModuleComp, 0, 40, ActionSource.ManualPanel));
                Assert.AreEqual(40f, coordinator.GetStateSnapshot().FxParaVal[0]);
                break;
            case "module reset":
                await Succeeds(coordinator.ResetModuleAsync(FxCatalog.ModuleComp, ActionSource.ManualPanel));
                break;
            default:
                await Task.Delay(1200); // A connection is only checked once it has been quiet for a second.
                rig.Manager.NotifyPanelClosed();
                rig.Manager.NotifyPanelOpened();
                await rig.WaitForAsync(() => coordinator.ConnectEpoch == 2 && coordinator.IsConnected, "opening the Panel replaces it");
                break;
        }
        Assert.AreEqual(2, coordinator.ConnectEpoch);
        Assert.AreEqual(0, rig.Device.Phantom48V, "Reconnecting never turns on 48V in this mode.");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PanelWithoutConnection_LowResourceModeWaitsForTheDevice(bool panelStaysOpen)
    {
        using var rig = new Rig(WorkMode.LowResource);
        await rig.StartAsync();
        rig.Manager.NotifyPanelOpened();
        rig.Present = false;
        rig.DropOut();
        // The device is still unplugged, so the Panel now disables its controls and cannot send anything else.
        Assert.IsFalse((await rig.Coordinator.SetSwitchAsync(QuickSwitch.Monitor, true, ActionSource.ManualPanel).WaitAsync(Limit)).Success);
        Assert.IsFalse(rig.Coordinator.IsConnected);
        if (!panelStaysOpen) rig.Manager.NotifyPanelClosed();
        await Task.Delay(2500);
        rig.Present = true;

        if (panelStaysOpen) await rig.WaitForAsync(() => rig.Coordinator.IsConnected, "the device is found again");
        await Task.Delay(2500);
        Assert.AreEqual(panelStaysOpen, rig.Coordinator.IsConnected);
        Assert.AreEqual(0, rig.Device.Efx + rig.Device.Phantom48V, "This mode has no reconnect actions.");
    }

    /// <summary>The device does not report everything that is changed on it, so an old connection can hold old values.</summary>
    [TestMethod]
    [DataRow(WorkMode.FastConnection)]
    [DataRow(WorkMode.LowResource)]
    public async Task PanelOpened_ReadsEverythingFromTheDeviceAgain(WorkMode mode)
    {
        using var rig = new Rig(mode);
        await rig.StartAsync();
        for (int visit = 1; visit <= 2; visit++)
        {
            float send = 0.3f + visit / 10f;
            rig.Device.Send0 = send;
            rig.Device.Monitor = visit % 2;
            Assert.AreNotEqual(send, rig.Coordinator.GetStateSnapshot().Send[0], "The device has not reported it.");
            rig.Manager.NotifyPanelOpened();
            await rig.WaitForAsync(() => rig.Coordinator.GetStateSnapshot() is var state && state.Send[0] == send && state.Monitor == visit % 2,
                $"the values of visit {visit}");
            rig.Manager.NotifyPanelClosed();
        }
        Assert.AreEqual(1, rig.Coordinator.ConnectEpoch, "This does not need another connection.");
    }

    /// <summary>A mode change or a lost connection can find the Panel open just before it is closed, and start to look for the device just after.</summary>
    [TestMethod]
    public async Task PanelClosedJustBeforeTheSearchStarts_LowResourceModeDoesNotLookForTheDevice()
    {
        using var rig = new Rig(WorkMode.LowResource) { Present = false };
        rig.Manager.NotifyPanelOpened();
        await rig.WaitForAsync(() => !rig.Coordinator.HasPendingWork, "the first attempt");
        rig.Manager.NotifyPanelClosed();
        int before = Volatile.Read(ref rig.PortChecks);
        typeof(WorkModeManager).GetMethod("StartPanelReconnect", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(rig.Manager, null);
        await Task.Delay(4500); // It looks every 2 seconds.
        Assert.AreEqual(before, Volatile.Read(ref rig.PortChecks));
    }

    /// <summary>The user is told what to check, so "the port may be in use" must not appear when the device is unplugged.</summary>
    [TestMethod]
    [DataRow("unplugged", "not_found")]
    [DataRow("in use", "open_failed")]
    [DataRow("fails after opening", "error")]
    public async Task FailedConnection_SaysWhatIsWrong(string problem, string expected)
    {
        using var device = new EmulatedDevice();
        var coordinator = new DeviceCoordinator(() =>
        {
            if (problem != "fails after opening") throw new MidiException(problem) { DeviceMissing = problem == "unplugged" };
            var session = device.OpenSession();
            device.DropOut();
            return session;
        });
        try
        {
            var result = await coordinator.SetSwitchAsync(QuickSwitch.Efx, true, ActionSource.ManualTray).WaitAsync(Limit);
            Assert.IsFalse(result.Success);
            Assert.AreEqual(expected, result.ErrorCode);
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task PanelOpenedBeforeTheDevice_LowResourceModeConnectsOncePluggedIn(bool switchedFromFastMode, bool panelStaysOpen)
    {
        using var rig = new Rig(switchedFromFastMode ? WorkMode.FastConnection : WorkMode.LowResource);
        rig.Present = false;
        // In low-resource mode the startup actions look for the device too, but they give up after five minutes.
        // Not starting them here stands for a Tray that has been running for longer.
        if (switchedFromFastMode) rig.Manager.Start();
        rig.Manager.NotifyPanelOpened();
        await rig.WaitForAsync(() => !rig.Coordinator.HasPendingWork, "the first attempt has failed");
        Assert.IsFalse(rig.Coordinator.IsConnected);
        if (switchedFromFastMode) Assert.IsTrue(rig.Manager.TrySetMode(WorkMode.LowResource, out _));
        if (!panelStaysOpen) rig.Manager.NotifyPanelClosed();
        await Task.Delay(2500);
        rig.Present = true;

        if (panelStaysOpen) await rig.WaitForAsync(() => rig.Coordinator.IsConnected, "the device is found");
        await Task.Delay(2500);
        Assert.AreEqual(panelStaysOpen, rig.Coordinator.IsConnected);
        Assert.AreEqual(panelStaysOpen ? 1 : 0, rig.Coordinator.ConnectEpoch);
        Assert.AreEqual(0, rig.Device.Efx + rig.Device.Phantom48V, "Looking for the device for the Panel never starts automatic actions.");
    }

    [TestMethod]
    public async Task UnansweredCommand_LetsTheNextOneOpenANewConnection()
    {
        using var rig = new Rig(WorkMode.LowResource);
        rig.Device.ResponseTimeout = TimeSpan.FromMilliseconds(800);
        await rig.StartAsync();
        rig.DropOut(silent: true);
        var first = await rig.Coordinator.SetSwitchAsync(QuickSwitch.Efx, false, ActionSource.ManualTray).WaitAsync(Limit);
        Assert.AreEqual("timeout", first.ErrorCode);
        Assert.IsFalse(rig.Coordinator.IsConnected);
        Assert.IsTrue((await rig.Coordinator.SetSwitchAsync(QuickSwitch.Efx, true, ActionSource.ManualTray).WaitAsync(Limit)).Success);
        Assert.AreEqual(1, rig.Device.Efx);
    }

    [TestMethod]
    public async Task ConnectionLostBetweenMonoAndPhase_FinishesBoth()
    {
        using var rig = new Rig(WorkMode.LowResource);
        await rig.StartAsync();
        var coordinator = rig.Coordinator;
        Assert.IsTrue((await coordinator.SetSwitchAsync(QuickSwitch.Mono, true, ActionSource.ManualTray).WaitAsync(Limit)).Success);
        rig.Device.AfterWrite = address =>
        {
            if (address != CommandAddress.Mono) return;
            rig.Device.AfterWrite = null;
            rig.Device.DropOut(); // It keeps its power, and with it the new MONO state.
        };
        var result = await coordinator.SetSwitchAsync(QuickSwitch.Mono, false, ActionSource.ManualTray).WaitAsync(Limit);
        Assert.IsTrue(result.Success, result.ErrorDetail);
        Assert.AreEqual(2, coordinator.ConnectEpoch);
        Assert.AreEqual(0, rig.Device.Mono);
        Assert.AreEqual(-50f, rig.Device.Phase(0));
        Assert.AreEqual(50f, rig.Device.Phase(1));
    }

    [TestMethod]
    public async Task ModeSwitch_ReplacesADeadConnectionWithoutAutomaticActions()
    {
        using var rig = new Rig(WorkMode.LowResource);
        await rig.StartAsync();
        rig.DropOut();
        await Task.Delay(1200); // A connection is only checked once it has been quiet for a second.
        Assert.IsTrue(rig.Manager.TrySetMode(WorkMode.FastConnection, out _));
        await rig.WaitForAsync(() => rig.Coordinator.ConnectEpoch == 2 && rig.Coordinator.IsConnected, "a new connection");
        await Task.Delay(3000); // One round of the monitor loop.
        Assert.AreEqual(0, rig.Device.Efx + rig.Device.Phantom48V);
    }

    /// <summary>While a knob is dragged, the next value is always waiting already, so only the last one has to be read back.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)] // The device loses the last value once.
    public async Task Drag_ReadsBackOnlyTheLastValue(bool loseLast)
    {
        using var device = new EmulatedDevice();
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            Assert.IsTrue((await coordinator.EnsureConnectedAsync(ActionSource.ManualPanel).WaitAsync(Limit)).Success);
            int reads = device.PresetReads;
            const int steps = 10;
            var drag = new List<Task<CommandResult>>();
            var allSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Move()
            {
                drag.Add(coordinator.SetParameterFloatAsync(CommandAddress.Send, (drag.Count + 1) / (float)steps, ActionSource.ManualPanel));
                if (drag.Count == steps) allSent.SetResult();
            }
            // The knob is always moved again before the device has been given time to apply the last value.
            device.BeforeWrite = _ =>
            {
                if (drag.Count < steps) Move();
                else if (loseLast) { device.IgnoredWrites = 1; loseLast = false; }
            };
            int expectedReads = loseLast ? 2 : 1;
            Move();
            await allSent.Task.WaitAsync(Limit);
            var results = await Task.WhenAll(drag).WaitAsync(Limit);
            Assert.IsTrue(results[^1].Success, results[^1].ErrorDetail);
            Assert.IsTrue(results[..^1].All(r => r.ErrorCode == "superseded"));
            Assert.AreEqual(1f, device.Send0);
            Assert.AreEqual(1f, coordinator.GetStateSnapshot().Send[0], "The Panel is told the final value.");
            Assert.AreEqual(steps + expectedReads - 1, device.WriteCount, "The device gets every value, so that the sound follows.");
            Assert.AreEqual(expectedReads, device.PresetReads - reads);
        }
        finally { coordinator.Shutdown(); }
    }

    /// <summary>The Panel sends a new effect type together with the default value of each of its knobs, without waiting in between.</summary>
    [TestMethod]
    [DataRow("accepted", null)]
    [DataRow("accepted with an odd answer", null)]
    [DataRow("not answered", "timeout")]
    [DataRow("answered with the old type", "verify")]
    [DataRow("never sent", "timeout")]
    public async Task NewEffectType_SetsItsKnobsOnlyIfTheDeviceAcceptsIt(string how, string? expected)
    {
        const int module = FxCatalog.ModuleComp, oldType = 0, newType = 1;
        bool accepted = expected is null;
        using var device = new EmulatedDevice
        {
            RefusesEffectTypes = !accepted,
            EffectTypeAnswer = type => how switch { "accepted" => type, "not answered" => null, _ => oldType },
        };
        var parameters = FxCatalog.FindAlgorithm(module, newType)!.Params;
        var coordinator = new DeviceCoordinator(device.OpenSession);
        Task<CommandResult> Set(int target, int index, float value) => coordinator.SetFxParameterAsync(target, index, value, ActionSource.ManualPanel);
        try
        {
            foreach (var r in await Task.WhenAll(parameters.Select(p => Set(module, p.AlgId, p.Default + p.Step))).WaitAsync(Limit))
                Assert.IsTrue(r.Success, r.ErrorDetail);

            bool sent = how != "never sent";
            if (!sent) coordinator.Enqueue(ct => Task.Delay(500, ct));
            var change = coordinator.SetParameterAsync(CommandAddress.WithLocation(CommandAddress.FxAlgorithm, module), newType,
                ActionSource.ManualPanel, sent ? null : TimeSpan.FromMilliseconds(100));
            var knobs = parameters.Select(p => Set(module, p.AlgId, p.Default)).ToArray();
            // These wait together with the knobs but have nothing to do with the new type.
            var others = new[] { Set(FxCatalog.ModuleRvb, 0, 30f), coordinator.SetParameterFloatAsync(CommandAddress.Send, 0.5f, ActionSource.ManualPanel) };

            Assert.AreEqual(expected, (await change.WaitAsync(Limit)).ErrorCode);
            foreach (var r in await Task.WhenAll(knobs).WaitAsync(Limit)) Assert.AreEqual(expected, r.ErrorCode);
            foreach (var p in parameters)
                Assert.AreEqual(accepted ? p.Default : p.Default + p.Step, device.FxParameter(module, p.AlgId), p.Name);
            Assert.AreEqual(accepted ? newType : oldType, coordinator.GetStateSnapshot().FxAlg[module], "The Panel is told which type is in use.");

            foreach (var r in await Task.WhenAll(others).WaitAsync(Limit)) Assert.IsTrue(r.Success, r.ErrorDetail);
            Assert.AreEqual(30f, device.FxParameter(FxCatalog.ModuleRvb, 0));
            Assert.AreEqual(0.5f, device.Send0);

            // From now on the knobs belong to the type in use.
            Assert.IsTrue((await Set(module, parameters[0].AlgId, 12f).WaitAsync(Limit)).Success);
            Assert.AreEqual(12f, device.FxParameter(module, parameters[0].AlgId));
        }
        finally { coordinator.Shutdown(); }
    }

    /// <summary>Choosing an effect type sets each of its knobs.</summary>
    [TestMethod]
    [DataRow("nothing lost")]
    [DataRow("one lost once")]
    [DataRow("one never arrives")]
    public async Task ValuesWaitingInARow_AreVerifiedTogether(string problem)
    {
        int lost = 0;
        using var device = new EmulatedDevice
        {
            LosesParameter = index => index == 3 && problem != "nothing lost" && (++lost == 1 || problem == "one never arrives"),
        };
        var parameters = device.UseGlobalEqWithOtherValues();
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            Assert.IsTrue((await coordinator.EnsureConnectedAsync(ActionSource.ManualPanel).WaitAsync(Limit)).Success);
            int reads = device.PresetReads;
            // Stands for the write of the effect type, during which the Panel sends everything else.
            var release = new TaskCompletionSource();
            coordinator.Enqueue(ct => release.Task.WaitAsync(ct));
            var writes = parameters.Select(p => coordinator.SetFxParameterAsync(FxCatalog.ModuleGraphEq, p.AlgId, p.Default, ActionSource.ManualPanel)).ToArray();
            release.SetResult();
            var results = await Task.WhenAll(writes).WaitAsync(Limit);
            for (int i = 0; i < parameters.Length; i++)
            {
                bool wrong = problem == "one never arrives" && parameters[i].AlgId == 3;
                Assert.AreEqual(wrong ? "verify" : null, results[i].ErrorCode, parameters[i].Name);
                if (!wrong) Assert.AreEqual(parameters[i].Default, device.FxParameter(FxCatalog.ModuleGraphEq, parameters[i].AlgId), parameters[i].Name);
            }
            int rounds = problem switch { "nothing lost" => 1, "one lost once" => 2, _ => 3 };
            Assert.AreEqual(rounds, device.PresetReads - reads, "One look at the device checks them all.");
            Assert.AreEqual(parameters.Length + rounds - 1, device.WriteCount, "Only a lost value is sent again.");
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    public async Task Mono_ReadsBothChannelsBackTogether()
    {
        using var device = new EmulatedDevice();
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            Assert.IsTrue((await coordinator.EnsureConnectedAsync(ActionSource.ManualTray).WaitAsync(Limit)).Success);
            int reads = device.PresetReads;
            Assert.IsTrue((await coordinator.SetSwitchAsync(QuickSwitch.Mono, true, ActionSource.ManualTray).WaitAsync(Limit)).Success);
            Assert.IsTrue((await coordinator.SetSwitchAsync(QuickSwitch.Mono, false, ActionSource.ManualTray).WaitAsync(Limit)).Success);
            Assert.AreEqual((-50f, 50f), (device.Phase(0), device.Phase(1)));
            Assert.AreEqual(2, device.PresetReads - reads);
        }
        finally { coordinator.Shutdown(); }
    }

    /// <summary>With the waiting times of the real program: a device that has fallen silent must not hold up everything else.</summary>
    [TestMethod]
    [DataRow("fader")]
    [DataRow("switch")]
    [DataRow("module reset")]
    [DataRow("full reset")]
    public async Task SilentDevice_DoesNotBlockTheNextCommands(string command)
    {
        using var device = new EmulatedDevice { ResponseTimeout = new DeviceSession(new MidiDevice(new MidiLifecycleTests.FakeWinMm())).ResponseTimeout };
        bool silent = false;
        var coordinator = new DeviceCoordinator(() =>
        {
            var session = device.OpenSession();
            if (silent) device.DropOut(silent: true);
            return session;
        });
        try
        {
            Assert.IsTrue((await coordinator.EnsureConnectedAsync(ActionSource.ManualPanel).WaitAsync(Limit)).Success);
            silent = true;
            device.DropOut(silent: true);
            var time = System.Diagnostics.Stopwatch.StartNew();
            var first = command switch
            {
                "fader" => coordinator.SetParameterFloatAsync(CommandAddress.Send, 0.5f, ActionSource.ManualPanel),
                "switch" => coordinator.SetSwitchAsync(QuickSwitch.Efx, true, ActionSource.ManualPanel),
                "module reset" => coordinator.ResetModuleAsync(FxCatalog.ModuleComp, ActionSource.ManualPanel),
                _ => coordinator.SetParameterAsync(CommandAddress.CommandReset, 0, ActionSource.ManualPanel),
            };
            var others = Enumerable.Range(0, 6).Select(i => coordinator.SetSwitchAsync(QuickSwitch.Monitor, i % 2 == 0, ActionSource.ManualTray)).ToArray();

            Assert.AreEqual("timeout", (await first.WaitAsync(Limit)).ErrorCode);
            Assert.IsLessThan(4, time.Elapsed.TotalSeconds, "It took 10 to 15 seconds when each retry was repeated as well.");
            // One of the others tries a new connection. The rest does not wait for the same thing again.
            var results = await Task.WhenAll(others).WaitAsync(Limit);
            Assert.IsTrue(results.All(r => r.ErrorCode == "timeout"));
            Assert.IsLessThan(9, time.Elapsed.TotalSeconds);

            // The device is back. A new command must not be refused because of the earlier attempt.
            silent = false;
            Assert.IsTrue((await coordinator.SetSwitchAsync(QuickSwitch.Efx, true, ActionSource.ManualTray).WaitAsync(Limit)).Success);
            Assert.AreEqual(1, device.Efx);
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    [DataRow("connecting")] // It has just been plugged in.
    [DataRow("full reset")]
    public async Task DeviceThatNeedsAMoment_IsGivenIt(string when)
    {
        // Four tries, enough for any other request, take 0.8 seconds. These two allow twice as many.
        using var device = new EmulatedDevice { ResponseTimeout = TimeSpan.FromMilliseconds(200) };
        var coordinator = new DeviceCoordinator(() =>
        {
            var session = device.OpenSession();
            if (when == "connecting") device.Pause(1100);
            return session;
        });
        try
        {
            var connected = await coordinator.EnsureConnectedAsync(ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.IsTrue(connected.Success, connected.ErrorDetail);
            if (when == "connecting") return;
            device.AfterWrite = _ => device.Pause(1400);
            var reset = await coordinator.SetParameterAsync(CommandAddress.CommandReset, 0, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.IsTrue(reset.Success, reset.ErrorDetail);
            Assert.AreEqual(1, device.WriteCount, "The device was only busy; it must not be reset twice.");
            Assert.AreEqual(1, coordinator.ConnectEpoch);
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    public async Task FullReset_CommandLost_IsSentAgain()
    {
        using var device = new EmulatedDevice { IgnoredWrites = 1, DropWriteReplies = true };
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var result = await coordinator.SetParameterAsync(CommandAddress.CommandReset, 0, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.IsTrue(result.Success, result.ErrorDetail);
            Assert.AreEqual(2, device.WriteCount);
            Assert.AreEqual(EmulatedDevice.SendAfterReset, device.Send0);
        }
        finally { coordinator.Shutdown(); }
    }

    /// <summary>The device does not answer a write that changes nothing. Such a write must not be repeated until it does.</summary>
    [TestMethod]
    public async Task UnchangedSwitch_IsNotSentAgainAndAgain()
    {
        using var device = new EmulatedDevice { ConfirmsOnlyChanges = true, Monitor = 1 };
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            Assert.IsTrue((await coordinator.SetParameterAsync(CommandAddress.Monitor, 1, ActionSource.ManualPanel).WaitAsync(Limit)).Success);
            Assert.AreEqual(1, device.WriteCount);
        }
        finally { coordinator.Shutdown(); }
    }

    [TestMethod]
    [DataRow(1, null)]
    [DataRow(2, null)]
    [DataRow(3, "timeout")]
    public async Task Switch_WriteLost_IsSentAgain(int timesLost, string? expected)
    {
        using var device = new EmulatedDevice { ConfirmsOnlyChanges = true, IgnoredWrites = timesLost };
        var coordinator = new DeviceCoordinator(device.OpenSession);
        try
        {
            var result = await coordinator.SetParameterAsync(CommandAddress.Monitor, 1, ActionSource.ManualPanel).WaitAsync(Limit);
            Assert.AreEqual(expected, result.ErrorCode);
            Assert.AreEqual(expected is null ? 1 : 0, device.Monitor);
            Assert.AreEqual(Math.Min(timesLost + 1, 3), device.WriteCount);
        }
        finally { coordinator.Shutdown(); }
    }

    /// <summary>Answers requests from a byte-accurate preset/global image, with optional lost writes or replies.</summary>
    internal sealed class EmulatedDevice : IDisposable
    {
        private const int AlgorithmOffset = 16;
        private const int FxOffset = AlgorithmOffset + 6 * 4;
        private const int SendOffset = FxOffset + 96 * 4 + 8 + 6 * 4;
        private const int PhaseOffset = SendOffset - 2 * 4;
        private const int MonoOffset = SendOffset + 2 * 4;
        private readonly byte[] _preset = new byte[MonoOffset + 2];
        private readonly byte[] _global = new byte[8];
        private readonly CancellationTokenSource _stop = new();

        public int IgnoredWrites;
        public bool DropWriteReplies;
        public int WriteCount;
        public int Efx { get => Volatile.Read(ref _global[2]); set => Volatile.Write(ref _global[2], (byte)value); }
        public int Phantom48V { get => Volatile.Read(ref _global[1]); set => Volatile.Write(ref _global[1], (byte)value); }
        public int Monitor { get => Volatile.Read(ref _global[4]); set => Volatile.Write(ref _global[4], (byte)value); }
        public float Send0 { get => BitConverter.ToSingle(_preset, SendOffset); set => BitConverter.TryWriteBytes(_preset.AsSpan(SendOffset), value); }
        public float Phase(int channel) => BitConverter.ToSingle(_preset, PhaseOffset + channel * 4);
        public int Mono => _preset[MonoOffset];
        public float FxParameter(int module, int index) => BitConverter.ToSingle(_preset, FxOffset + (module * PresetState.ParamsPerModule + index) * 4);

        /// <summary>How often the whole preset has been requested.</summary>
        public int PresetReads;
        /// <summary>The real device does not answer a write that changes nothing.</summary>
        public bool ConfirmsOnlyChanges;

        /// <summary>Whether the device keeps its effect types when it is told to use others.</summary>
        public bool RefusesEffectTypes;
        /// <summary>Which type the device gives as its answer to a new one, or null if it does not answer.</summary>
        public Func<int, int?> EffectTypeAnswer = type => type;

        /// <summary>Whether the write of the effect parameter with this number is lost.</summary>
        public Func<int, bool>? LosesParameter;

        public const float SendAfterReset = 0.25f;
        /// <summary>How long the device keeps its old values after a reset, in milliseconds.</summary>
        public int ResetDelay;
        public int ResetDataLength = -1;

        /// <summary>Selects the Global EQ algorithm and moves each of its parameters one step away from the default.</summary>
        public FxParamDef[] UseGlobalEqWithOtherValues()
        {
            var algorithm = FxCatalog.GetModule(FxCatalog.ModuleGraphEq)!.Algorithms.Single();
            BitConverter.TryWriteBytes(_preset.AsSpan(AlgorithmOffset + FxCatalog.ModuleGraphEq * 4), algorithm.FxId);
            foreach (var p in algorithm.Params)
                BitConverter.TryWriteBytes(_preset.AsSpan(FxOffset + (FxCatalog.ModuleGraphEq * PresetState.ParamsPerModule + p.AlgId) * 4), p.Default + p.Step);
            return algorithm.Params;
        }

        private void LoadDefaults()
        {
            Array.Clear(_preset);
            Array.Clear(_global);
            BitConverter.TryWriteBytes(_preset.AsSpan(SendOffset), SendAfterReset);
        }

        /// <summary>Called with the address of each write, before and after it is applied.</summary>
        public Action<uint>? BeforeWrite, AfterWrite;
        public TimeSpan ResponseTimeout = TimeSpan.FromMilliseconds(250);
        private MidiLifecycleTests.FakeWinMm? _connection;
        private volatile MidiLifecycleTests.FakeWinMm? _ignored;

        /// <summary>
        /// The device drops out and returns: connections opened before stay open but are useless, while new ones work.
        /// Sending through an old one fails, or, with silent set, seems to work without ever getting an answer.
        /// </summary>
        public void DropOut(bool silent = false)
        {
            if (silent) _ignored = _connection;
            else _connection!.Dead = true;
        }

        /// <summary>The device does not answer for a moment, but the connection stays good.</summary>
        public void Pause(int milliseconds)
        {
            DropOut(silent: true);
            _ = Task.Delay(milliseconds).ContinueWith(_ => _ignored = null);
        }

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
            _connection = api;
            _ = Task.Run(() => RunAsync(api));
            return new DeviceSession(midi) { ResponseTimeout = ResponseTimeout };
        }

        private async Task RunAsync(MidiLifecycleTests.FakeWinMm api)
        {
            var parser = new SysExFrame.Parser();
            var messages = new List<(uint Address, byte[] Data)>();
            await foreach (var header in api.Sent.Reader.ReadAllAsync(_stop.Token))
            {
                byte[] frame = api.ReadOutput(header);
                api.CompleteOutput(header);
                if (_ignored == api) continue;
                messages.Clear();
                parser.Feed(frame, messages);
                foreach (var (address, data) in messages)
                {
                    if (frame[8] == (byte)FrameFlag.Request && address == CommandAddress.Preset) PresetReads++;
                    byte[]? reply = frame[8] == (byte)FrameFlag.Set ? Write(api, address, data) : address switch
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

        private byte[]? Write(MidiLifecycleTests.FakeWinMm api, uint address, byte[] data)
        {
            BeforeWrite?.Invoke(address);
            if (api.Dead) return null;
            var before = (Preset: _preset.ToArray(), Global: _global.ToArray());
            byte[]? reply = Apply(address, data);
            if (ConfirmsOnlyChanges && before.Preset.AsSpan().SequenceEqual(_preset) && before.Global.AsSpan().SequenceEqual(_global)) reply = null;
            AfterWrite?.Invoke(address);
            return api.Dead ? null : reply;
        }

        private byte[]? Apply(uint address, byte[] data)
        {
            WriteCount++;
            bool applied = IgnoredWrites == 0;
            if (!applied && IgnoredWrites != int.MaxValue) IgnoredWrites--;
            switch (address)
            {
                case CommandAddress.Send:
                    if (applied) data.CopyTo(_preset, SendOffset);
                    return null; // Float writes are never acknowledged.
                case CommandAddress.Phase or CommandAddress.Phase + (1u << 24):
                    if (applied) data.CopyTo(_preset, PhaseOffset + CommandAddress.LocationOf(address) * 4);
                    return null;
                case CommandAddress.CommandReset:
                    ResetDataLength = data.Length;
                    if (applied && ResetDelay == 0) LoadDefaults();
                    else if (applied) _ = Task.Delay(ResetDelay).ContinueWith(_ => LoadDefaults());
                    break;
                case var _ when CommandAddress.TypeOf(address) == CommandAddress.FxAlgorithm:
                    if (applied && !RefusesEffectTypes) data.CopyTo(_preset, AlgorithmOffset + CommandAddress.LocationOf(address) * 4);
                    return EffectTypeAnswer(Payload.ReadInt32(data)) is { } type ? Payload.Int32(type) : null;
                case CommandAddress.FxParameter:
                    if (applied && LosesParameter?.Invoke(Payload.ReadInt32(data.AsSpan(4))) != true)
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
