using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using SonicCube.Protocol.Commands;
using SonicCube.Protocol.Models;
using SonicCube.Shared.Ipc;
using SonicCube.Tray.Device;
using SonicCube.Tray.Ipc;
using SonicCube.Tray.Settings;

namespace SonicCube.Protocol.Tests;

/// <summary>Sends requests to the Tray through a pipe, like the Panel does. Behind it is an emulated device.</summary>
[TestClass]
[SupportedOSPlatform("windows")]
public sealed class IpcServerTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [TestMethod]
    [DataRow("""{"type":"set_work_mode","workMode":"turbo"}""", "bad_param")]
    [DataRow("""{"type":"set_work_mode","workMode":""}""", "bad_param")]
    [DataRow("""{"type":"set_work_mode"}""", "bad_param")]
    [DataRow("""{"type":"update_settings","settings":{"workMode":"turbo"}}""", "bad_settings")]
    [DataRow("""{"type":"update_settings","settings":{"alwaysOnTop":true,"workMode":""}}""", "bad_settings")]
    [DataRow("""{"type":"update_settings","settings":{"alwaysOnTop":true,"language":"xx-YY"}}""", "bad_settings")]
    [DataRow("""{"type":"update_settings","settings":{"alwaysOnTop":true,"language":"en-us"}}""", "bad_settings")]
    [DataRow("""{"type":"update_settings","settings":{"alwaysOnTop":true,"idleDisconnectSeconds":4}}""", "bad_settings")]
    [DataRow("""{"type":"update_settings","settings":{"alwaysOnTop":true,"idleDisconnectSeconds":86401}}""", "bad_settings")]
    [DataRow("""{"type":"update_settings","settings":{"alwaysOnTop":true,"trayIcon":"mic2Send"}}""", "bad_settings")]
    [DataRow("""{"type":"update_settings"}""", "bad_settings")]
    [DataRow("""{"type":"reset_module","module":5}""", "bad_param")] // CAB: the device has it, but there are no defaults for it.
    [DataRow("""{"type":"reset_module","module":6}""", "bad_param")]
    [DataRow("""{"type":"reset_module","module":-1}""", "bad_param")]
    [DataRow("""{"type":"reset_module"}""", "bad_param")]
    [DataRow("""{"type":"toggle_switch","switch":"0","intValue":1}""", "bad_switch")]
    [DataRow("""{"type":"toggle_switch","switch":"99","intValue":1}""", "bad_switch")]
    [DataRow("""{"type":"toggle_switch","switch":"Efx,Monitor","intValue":1}""", "bad_switch")]
    [DataRow("""{"type":"toggle_switch","switch":"","intValue":1}""", "bad_switch")]
    [DataRow("""{"type":"toggle_switch","intValue":1}""", "bad_switch")]
    [DataRow("""{"type":"toggle_switch","switch":"Efx","intValue":2}""", "bad_param")]
    [DataRow("""{"type":"set_parameter","address":196625,"intValue":1,"floatValue":0.5}""", "bad_param")]
    [DataRow("""{"type":"set_parameter","address":196625,"intValue":1,"module":1}""", "bad_param")]
    [DataRow("""{"type":"set_parameter","address":851984,"floatValue":0.5,"module":1,"paramIndex":7}""", "bad_param")]
    [DataRow("""{"type":"set_parameter","address":196627,"intValue":0}""", "bad_param")] // jumps to the firmware update mode
    [DataRow("""{"type":"no_such_request"}""", "unknown_type")]
    public async Task InvalidRequest_IsRefusedAndChangesNothing(string json, string errorCode)
    {
        await using var panel = await PanelConnection.OpenAsync();
        await panel.Rig.Coordinator.DisconnectAsync("test"); // A request that is carried out connects again.
        string settings = panel.Settings;
        int writes = panel.Rig.Device.WriteCount, notifications = 0;
        panel.Rig.Settings.Changed += _ => notifications++;

        var reply = await panel.SendAsync(json);

        Assert.AreEqual(errorCode, reply.ErrorCode);
        Assert.AreNotEqual(true, reply.Success);
        await panel.Rig.WaitForAsync(() => !panel.Rig.Coordinator.HasPendingWork, "nothing left to do");
        Assert.AreEqual(writes, panel.Rig.Device.WriteCount, "Nothing may be sent to the device.");
        Assert.IsFalse(panel.Rig.Coordinator.IsConnected, "The device must not be opened for it.");
        Assert.AreEqual(settings, panel.Settings);
        Assert.AreEqual(0, notifications);
        Assert.AreEqual(WorkMode.FastConnection, panel.Rig.Settings.Current.Mode);
    }

    [TestMethod]
    public async Task ValidRequests_TakeEffect()
    {
        await using var panel = await PanelConnection.OpenAsync();
        var rig = panel.Rig;
        async Task AcceptedAsync(string json)
        {
            var reply = await panel.SendAsync(json);
            Assert.IsTrue(reply.Success, $"{json}: {reply.ErrorCode} {reply.ErrorDetail}");
        }

        await AcceptedAsync("""{"type":"set_work_mode","workMode":"lowResource"}""");
        Assert.AreEqual(WorkMode.LowResource, rig.Settings.Current.Mode);
        await AcceptedAsync("""{"type":"set_work_mode","workMode":"fastConnection"}""");
        Assert.AreEqual(WorkMode.FastConnection, rig.Settings.Current.Mode);
        await AcceptedAsync("""{"type":"update_settings","settings":{"workMode":"lowResource"}}""");
        Assert.AreEqual(WorkMode.LowResource, rig.Settings.Current.Mode);
        foreach (string language in new[] { "en-US", "zh-CN", "auto" })
        {
            await AcceptedAsync($$$"""{"type":"update_settings","settings":{"language":"{{{language}}}"}}""");
            Assert.AreEqual(language, rig.Settings.Current.Language);
        }
        foreach (int seconds in new[] { 5, 86400 })
        {
            await AcceptedAsync($$$"""{"type":"update_settings","settings":{"idleDisconnectSeconds":{{{seconds}}}}}""");
            Assert.AreEqual(seconds, rig.Settings.Current.IdleDisconnectSeconds);
        }
        foreach (var source in TrayIconSource.All)
        {
            await AcceptedAsync($$$"""{"type":"update_settings","settings":{"trayIcon":"{{{source.Name}}}"}}""");
            Assert.AreEqual(source, rig.Settings.Current.TrayIcon);
            Assert.AreEqual(source.Name, (await panel.SendAsync("""{"type":"get_settings"}""")).Settings!.TrayIcon);
        }
        Assert.AreEqual(WorkMode.LowResource, rig.Settings.Current.Mode, "A field that is not sent stays as it is.");

        // The names the Panel uses.
        foreach (string name in new[] { "Phantom48V", "Efx", "Monitor", "OnAir", "MasterMute", "Mono" })
            await AcceptedAsync($$$"""{"type":"toggle_switch","switch":"{{{name}}}","intValue":1}""");
        Assert.AreEqual(3, rig.Device.Efx + rig.Device.Phantom48V + rig.Device.Mono);
        await AcceptedAsync("""{"type":"set_parameter","address":196625,"intValue":0}""");
        Assert.AreEqual(0, rig.Device.Efx);
        await AcceptedAsync("""{"type":"set_parameter","address":851984,"floatValue":0.5}""");
        Assert.AreEqual(0.5f, rig.Device.Send0);
        await AcceptedAsync("""{"type":"set_parameter","module":1,"paramIndex":7,"floatValue":80}""");
        Assert.AreEqual(80f, rig.Device.FxParameter(FxCatalog.ModuleGraphEq, 7));
        await AcceptedAsync("""{"type":"reset_module","module":1}""");
        Assert.AreEqual(50f, rig.Device.FxParameter(FxCatalog.ModuleGraphEq, 7));
    }

    [TestMethod]
    public async Task PanelThatStopsReading_IsDisconnectedAndCanComeBack()
    {
        await using var panel = await PanelConnection.OpenAsync(reads: false);
        var rig = panel.Rig;
        await panel.SubscribeWithoutReadingAsync();
        // Each change is reported to the Panel. Only a limited number of reports may wait for it.
        int changes = 0;
        for (; panel.IsConnectedInTray && changes < 4 * PipeConnection.MaxQueuedMessages; changes++)
            Assert.IsTrue((await rig.Coordinator.ToggleSwitchAsync(QuickSwitch.Monitor, ActionSource.ManualTray).WaitAsync(Limit)).Success);
        Assert.IsGreaterThan(PipeConnection.MaxQueuedMessages / 2, changes, "A Panel that is only slow keeps its connection.");
        await rig.WaitForAsync(() => !rig.Coordinator.PanelOpen, "the connection is closed");

        await panel.ReconnectAsync();
        var state = (await panel.SendAsync("""{"type":"get_state"}""")).State!;
        Assert.AreEqual(changes % 2, state.Monitor);
    }

    [TestMethod]
    public async Task ManyRequestsAtOnce_AreAllAnswered()
    {
        await using var panel = await PanelConnection.OpenAsync();
        // More than the Tray reads at once, but few enough for all the replies to wait in the queue.
        const int count = 900;
        const string json = """{"type":"get_state","errorDetail":"this only makes the request longer, so that together they are more than one read"}""";
        Assert.IsGreaterThan(IpcFraming.MaxMessageBytes + 1, count * json.Length);

        var replies = await panel.SendTogetherAsync(json, count);

        Assert.HasCount(count, replies);
        Assert.IsTrue(replies.All(reply => reply is { Success: true, State.Connected: true }));
        Assert.IsTrue(panel.IsConnectedInTray);
    }

    [TestMethod]
    public async Task AutostartTurnedOffInTaskManager_IsShownAndOnlyTheUserTurnsItOnAgain()
    {
        await using var panel = await PanelConnection.OpenAsync();
        var autostart = panel.Autostart;
        async Task<bool?> ShownAsync() => (await panel.SendAsync("""{"type":"get_settings"}""")).Settings!.StartWithWindows;
        // Like the Panel, which sends every field with each save. The Tray first reports the new settings and then answers.
        async Task<bool?> SaveAsync(bool startWithWindows, bool alwaysOnTop)
        {
            panel.TakeBroadcast();
            var reply = await panel.SendAsync($$$"""{"type":"update_settings","settings":{"startWithWindows":{{{JsonSerializer.Serialize(startWithWindows)}}},"alwaysOnTop":{{{JsonSerializer.Serialize(alwaysOnTop)}}}}}""");
            Assert.IsTrue(reply.Success, reply.ErrorCode);
            Assert.AreEqual(alwaysOnTop, panel.Rig.Settings.Current.Panel.AlwaysOnTop);
            return panel.TakeBroadcast()!.StartWithWindows;
        }

        await panel.SendAsync("""{"type":"subscribe"}""");
        Assert.IsFalse(await ShownAsync());
        Assert.IsTrue(await SaveAsync(startWithWindows: true, alwaysOnTop: false));
        Assert.IsTrue(autostart.WindowsStartsTheProgram);

        // Turned off in Task Manager while the settings window is open and still shows it as on.
        autostart.Block();
        Assert.IsFalse(await SaveAsync(startWithWindows: true, alwaysOnTop: true), "The window must now show what really happens.");
        Assert.IsFalse(autostart.WindowsStartsTheProgram, "Saving something else must not undo the choice made in Task Manager.");
        Assert.IsFalse(await SaveAsync(startWithWindows: false, alwaysOnTop: false));
        Assert.IsFalse(await ShownAsync());

        // Turned on again in Task Manager.
        autostart.Allow();
        Assert.IsTrue(await ShownAsync());
        autostart.Block();
        Assert.IsFalse(await ShownAsync());
        Assert.IsTrue(await SaveAsync(startWithWindows: true, alwaysOnTop: false), "The user turned it on in the settings window.");
        Assert.IsTrue(autostart.WindowsStartsTheProgram);

        Assert.IsFalse(await SaveAsync(startWithWindows: false, alwaysOnTop: false));
        Assert.IsNull(autostart.Entry);
        Assert.IsFalse(await ShownAsync());
    }

    [TestMethod]
    [DataRow(196625u, CommandAddress.Efx)]
    [DataRow(851984u, CommandAddress.Send)]
    [DataRow(196627u, CommandAddress.SysCommandJump)]
    public void AddressesInTheRequests_AreTheIntendedOnes(uint written, uint intended) => Assert.AreEqual(intended, written);

    [TestMethod]
    public async Task ReopenedPanel_ShowsWhatWasChangedOnTheDevice()
    {
        await using var panel = await PanelConnection.OpenAsync();
        Assert.IsTrue((await panel.SendAsync("""{"type":"subscribe"}""")).Success);
        await panel.Rig.WaitForAsync(() => panel.State is not null, "the first state");
        panel.Rig.Device.Send0 = 0.8f; // The device does not report this.
        await panel.ReconnectAsync();
        Assert.IsTrue((await panel.SendAsync("""{"type":"subscribe"}""")).Success);
        await panel.Rig.WaitForAsync(() => panel.State!.Send[0] == 0.8f, "the new value");
        Assert.IsTrue(panel.State!.Connected);
        Assert.AreEqual(1, panel.Rig.Coordinator.ConnectEpoch);
    }

    private sealed class PanelConnection : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<IpcMessage>> _replies = new();
        private readonly IpcServer _server;
        private SettingsDto? _broadcast;
        private volatile DeviceStateDto? _state;
        private PipeConnection _pipe;
        private readonly string _name;
        private int _requests;
        public DeviceWriteTests.Rig Rig { get; }
        public TestAutostart Autostart { get; }
        public string Settings => JsonSerializer.Serialize(Rig.Settings.Current, SettingsJsonContext.Default.AppSettings);

        private PanelConnection(DeviceWriteTests.Rig rig, TestAutostart autostart, IpcServer server, string name, PipeConnection pipe, bool reads)
        {
            (Rig, Autostart, _server, _name, _pipe) = (rig, autostart, server, name, pipe);
            if (reads) StartReading();
        }

        private void StartReading()
        {
            _pipe.MessageReceived += msg =>
            {
                if (msg.State is { } state) _state = state;
                if (msg.RequestId is { } id) _replies[id].TrySetResult(msg);
                else if (msg.Settings is { } settings) _broadcast = settings;
            };
            _pipe.StartReadLoop();
        }

        /// <summary>The settings that the Tray sent by itself since the last call.</summary>
        public SettingsDto? TakeBroadcast() => Interlocked.Exchange(ref _broadcast, null);

        /// <summary>What the Tray has sent most recently about the device.</summary>
        public DeviceStateDto? State => _state;

        public bool IsConnectedInTray => Rig.Coordinator.PanelOpen;

        public Task SubscribeWithoutReadingAsync() =>
            IpcFraming.WriteAsync(_pipe.Stream, new IpcMessage { Type = IpcMessageType.Subscribe }, CancellationToken.None);

        public async Task ReconnectAsync()
        {
            _pipe.Dispose();
            _pipe = new PipeConnection(await ConnectAsync(_name));
            StartReading();
        }

        private static async Task<NamedPipeClientStream> ConnectAsync(string name)
        {
            var stream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await stream.ConnectAsync((int)Limit.TotalMilliseconds);
            return stream;
        }

        /// <summary>Connects the Panel and waits until the Tray has opened the device for it.</summary>
        public static async Task<PanelConnection> OpenAsync(bool reads = true)
        {
            var rig = new DeviceWriteTests.Rig(WorkMode.FastConnection);
            rig.Device.UseGlobalEqWithOtherValues();
            string name = "soniccube-ipc-test-" + Guid.NewGuid().ToString("N");
            var autostart = new TestAutostart();
            var server = new IpcServer(rig.Coordinator, rig.Manager, rig.Settings, autostart.Manager, name);
            server.Start();
            var panel = new PanelConnection(rig, autostart, server, name, new PipeConnection(await ConnectAsync(name)), reads);
            await rig.WaitForAsync(() => rig.Coordinator.IsConnected && !rig.Coordinator.HasPendingWork, "the device is connected");
            return panel;
        }

        public async Task<IpcMessage> SendAsync(string json)
        {
            var request = JsonSerializer.Deserialize(json, IpcJsonContext.Default.IpcMessage)!;
            request.RequestId = $"r{++_requests}";
            var reply = _replies[request.RequestId] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await _pipe.SendAsync(request);
            return await reply.Task.WaitAsync(Limit);
        }

        /// <summary>Sends the request several times in a single write.</summary>
        public async Task<IpcMessage[]> SendTogetherAsync(string json, int count)
        {
            var request = JsonSerializer.Deserialize(json, IpcJsonContext.Default.IpcMessage)!;
            var text = new StringBuilder();
            var replies = new List<Task<IpcMessage>>();
            for (int i = 0; i < count; i++)
            {
                request.RequestId = $"r{++_requests}";
                replies.Add((_replies[request.RequestId] = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task);
                text.Append(Encoding.UTF8.GetString(IpcFraming.Serialize(request))).Append('\n');
            }
            await _pipe.Stream.WriteAsync(Encoding.UTF8.GetBytes(text.ToString()));
            return await Task.WhenAll(replies).WaitAsync(Limit);
        }

        public async ValueTask DisposeAsync()
        {
            _pipe.Dispose();
            await Rig.WaitForAsync(() => !Rig.Coordinator.PanelOpen, "the Tray notices that the Panel is gone");
            _server.Stop();
            Rig.Dispose();
            Autostart.Dispose();
        }
    }
}
