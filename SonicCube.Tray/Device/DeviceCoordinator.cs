using System.Diagnostics;
using SonicCube.Protocol.Commands;
using SonicCube.Protocol.Models;
using SonicCube.Shared.Midi;
using SonicCube.Shared.Ipc;

namespace SonicCube.Tray.Device;

/// <summary>设备连接状态。</summary>
public enum ConnectionState
{
    /// <summary>未连接,端口关闭。</summary>
    Disconnected,
    /// <summary>正在枚举/打开/握手。</summary>
    Connecting,
    /// <summary>已连接并完成握手、状态同步。</summary>
    Connected,
    /// <summary>(快速连接模式)设备掉线,等待重新发现。</summary>
    WaitingForDevice,
}

/// <summary>
/// 统一异步命令协调器(见需求第七节)。
/// 单异步工作泵串行处理所有 MIDI 操作:连接/断开/Toggle/写参数/自动动作。
/// 保证:不并发建连、不并发握手、命令与关端口不冲突、异常不崩溃、发送线程唯一。
/// </summary>
public sealed class DeviceCoordinator
{
    private readonly object _sync = new();
    private readonly SerialCommandQueue<(uint Address, int Module, int Parameter), CommandResult> _commands;

    private DeviceSession? _session;
    private ConnectionState _state = ConnectionState.Disconnected;
    private long _connectEpoch; // 每次成功建连递增,用于区分「可信离线→在线」转换与过期操作
    // The connection during which the user last operated a switch, by address. Only used on the command queue.
    private readonly Dictionary<uint, long> _userChangeEpochs = new();

    public event Action<ConnectionState>? StateChanged;
    public event Action? Connected;                 // 建连+握手+状态同步完成
    public event Action? Disconnected;
    /// <summary>The connection with this epoch turned out to be dead and was closed. Raised on the command queue.</summary>
    public event Action<long>? ConnectionLost;
    public event Action<float[]>? Meters;
    /// <summary>设备消息更新(供 IPC 广播 state_changed)。cmdAddr + data。</summary>
    public event Action<uint, byte[]>? DeviceMessage;

    public ConnectionState State { get { lock (_sync) return _state; } }
    public bool IsConnected => State == ConnectionState.Connected;
    public long ConnectEpoch { get { lock (_sync) return _connectEpoch; } }

    /// <summary>快速开关的最后已知状态(低占用模式释放后仍可用,见需求 4.2 菜单勾选)。</summary>
    public sealed class SwitchStateSnapshot
    {
        public int Phantom48V { get; set; }
        public int Efx { get; set; }
        public int Monitor { get; set; }
        public int OnAir { get; set; }
        public int MasterMute { get; set; }
        public int MonoSw { get; set; }
        /// <summary>是否已有有效数据(从未成功连接过则为 false)。</summary>
        public bool HasData { get; set; }

        /// <summary>Whether the tray menu shows this switch as on.</summary>
        public bool IsOn(QuickSwitch sw) => HasData && 1 == sw switch
        {
            QuickSwitch.Phantom48V => Phantom48V,
            QuickSwitch.Efx => Efx,
            QuickSwitch.Monitor => Monitor,
            QuickSwitch.OnAir => OnAir,
            QuickSwitch.MasterMute => MasterMute,
            QuickSwitch.Mono => MonoSw,
            _ => 0,
        };
    }

    // 会话存活期间的最新状态 + 断开前最后一次快照
    private readonly SwitchStateSnapshot _lastSnapshot = new();
    private DeviceStateDto? _lastStateSnapshot;

    /// <summary>获取六个快速开关的当前已知状态(已连接=实时;低占用空闲=断开前最后状态)。</summary>
    public SwitchStateSnapshot GetSwitchStates()
    {
        lock (_sync)
        {
            var s = _session;
            if (s != null && IsConnected)
            {
                var state = s.GetStateSnapshot(connected: true);
                return new SwitchStateSnapshot
                {
                    Phantom48V = state.Phantom48V,
                    Efx = state.Efx,
                    Monitor = state.Monitor,
                    OnAir = state.OnAir,
                    MasterMute = state.MasterMute,
                    MonoSw = state.MonoSw,
                    HasData = true,
                };
            }
            return new SwitchStateSnapshot
            {
                Phantom48V = _lastSnapshot.Phantom48V,
                Efx = _lastSnapshot.Efx,
                Monitor = _lastSnapshot.Monitor,
                OnAir = _lastSnapshot.OnAir,
                MasterMute = _lastSnapshot.MasterMute,
                MonoSw = _lastSnapshot.MonoSw,
                HasData = _lastSnapshot.HasData,
            };
        }
    }

    /// <summary>断开前把会话状态快照到 _lastSnapshot,供低占用模式菜单回显。</summary>
    private void CaptureLastSnapshot(DeviceSession s)
    {
        lock (_sync)
        {
            var state = s.GetStateSnapshot(connected: false);
            _lastStateSnapshot = state;
            _lastSnapshot.Phantom48V = state.Phantom48V;
            _lastSnapshot.Efx = state.Efx;
            _lastSnapshot.Monitor = state.Monitor;
            _lastSnapshot.OnAir = state.OnAir;
            _lastSnapshot.MasterMute = state.MasterMute;
            _lastSnapshot.MonoSw = state.MonoSw;
            _lastSnapshot.HasData = true;
        }
    }

    /// <summary>Panel 是否打开(打开时禁止低占用模式空闲断开)。</summary>
    public volatile bool PanelOpen;

    /// <summary>是否有待执行或进行中的命令(阻止空闲断开)。</summary>
    public bool HasPendingWork => _commands.HasPendingWork;

    private readonly Func<DeviceSession> _openSession;
    private readonly Func<bool>? _connectionAlive;

    public DeviceCoordinator() : this(DeviceSession.OpenFirst) { }

    /// <summary>Test seam: supplies sessions and port presence without touching real MIDI ports.</summary>
    internal DeviceCoordinator(Func<DeviceSession> openSession, Func<bool>? connectionAlive = null)
    {
        _openSession = openSession;
        _connectionAlive = connectionAlive;
        _commands = new((code, ex) =>
        {
            if (ex is not null) Logging.Logger.Error("Cmd", $"命令异常: {ex.Message}");
            return CommandResult.Fail(code, ex?.Message);
        });
        _commands.CommandCompleted += () => CommandCompleted?.Invoke();
    }

    private void SetState(ConnectionState s)
    {
        lock (_sync) _state = s;
        StateChanged?.Invoke(s);
    }

    public void Enqueue(Func<CancellationToken, Task> op) =>
        _ = EnqueueAndWaitAsync(async ct => { await op(ct).ConfigureAwait(false); return CommandResult.Ok(); });

    /// <summary>同步入队；超时从入队开始，包含排队与执行时间。离散命令隔断连续值合并。</summary>
    public Task<CommandResult> EnqueueAndWaitAsync(Func<CancellationToken, Task<CommandResult>> op, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _commands.Enqueue(op, timeout ?? TimeSpan.FromSeconds(15), cancellationToken);

    private Task<CommandResult> EnqueueLatestAsync((uint Address, int Module, int Parameter) key,
        Func<CancellationToken, Task<CommandResult>> op, TimeSpan timeout, CancellationToken cancellationToken) =>
        _commands.EnqueueLatest(key, op, timeout, cancellationToken);
    /// <summary>每条命令完成后触发(用于重置空闲计时)。</summary>
    public event Action? CommandCompleted;

    // ── 连接管理 ────────────────────────────────────────────

    /// <summary>
    /// 请求建立连接并完成握手(若已连接则直接成功)。幂等,不并发。
    /// An existing connection that no longer works is replaced.
    /// </summary>
    public Task<CommandResult> EnsureConnectedAsync(ActionSource source, TimeSpan? timeout = null)
    {
        return EnqueueAndWaitAsync(async ct =>
        {
            if (IsConnected && _session is { } session && await IsWorkingAsync(session, ct).ConfigureAwait(false))
                return CommandResult.Ok();
            return await ConnectCoreAsync(source, ct).ConfigureAwait(false);
        }, timeout ?? TimeSpan.FromSeconds(15));
    }

    // Levels arrive about every 87 ms, so a longer silence is a reason to ask the device for an answer.
    private static readonly TimeSpan QuietLimit = TimeSpan.FromSeconds(1);
    // A device that has not answered anything for this long is not just busy.
    private static readonly TimeSpan UnansweredLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Checks a connection that has gone quiet and closes it if it is dead. When the device drops out and returns
    /// between two looks at the port list, the ports seem unchanged, but the handles opened before never work again.
    /// </summary>
    private async Task<bool> IsWorkingAsync(DeviceSession session, CancellationToken ct)
    {
        if (session.QuietFor < QuietLimit) return true;
        long started = Stopwatch.GetTimestamp();
        try
        {
            await session.RequestAsync(CommandAddress.Global, ct).ConfigureAwait(false);
            return true;
        }
        catch (MidiException ex) { LoseConnection(ex.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // If it still sends something, a new connection would not help.
            if (session.QuietFor < Stopwatch.GetElapsedTime(started)) return true;
            LoseConnection("设备无响应");
        }
        return false;
    }

    private void LoseConnection(string reason)
    {
        long epoch = ConnectEpoch;
        Logging.Logger.Warn("Device", $"连接已失效,关闭端口 (epoch={epoch}): {reason}");
        DisposeSession();
        SetState(ConnectionState.Disconnected);
        Disconnected?.Invoke();
        ConnectionLost?.Invoke(epoch);
    }

    private async Task<CommandResult> ConnectCoreAsync(ActionSource source, CancellationToken ct)
    {
        if (IsConnected && _session != null) return CommandResult.Ok();
        SetState(ConnectionState.Connecting);
        bool opened = false;
        try
        {
            // 释放旧会话
            DisposeSession();
            Logging.Logger.Info("Device", "枚举并打开 MIDI 端口...");

            var session = await Task.Run(_openSession, ct).ConfigureAwait(false);
            opened = true;
            session.MetersReceived += OnMeters;
            session.MessageReceived += OnDeviceMessage;
            session.RawFrame += OnRawFrame;
            lock (_sync) _session = session;
            Logging.Logger.Info("Device", "端口已打开,开始握手...");

            await session.HandshakeAsync(ct).ConfigureAwait(false);

            lock (_sync) _connectEpoch++;
            SetState(ConnectionState.Connected);
            Logging.Logger.Info("Device", $"已连接 (source={source}, epoch={ConnectEpoch})");
            Connected?.Invoke();
            return CommandResult.Ok();
        }
        catch (MidiException ex)
        {
            Logging.Logger.Warn("Device", $"连接失败: {ex.Message}");
            DisposeSession();
            SetState(ConnectionState.Disconnected);
            // The user is told that "open_failed" may come from another program using the port, so it must fit.
            return CommandResult.Fail(ex.DeviceMissing ? "not_found" : opened ? "error" : "open_failed", ex.Message);
        }
        catch (OperationCanceledException)
        {
            DisposeSession();
            SetState(ConnectionState.Disconnected);
            return CommandResult.Fail("timeout", "连接/握手超时");
        }
        catch (Exception ex)
        {
            Logging.Logger.Error("Device", $"连接异常: {ex.Message}");
            DisposeSession();
            SetState(ConnectionState.Disconnected);
            return CommandResult.Fail("error", ex.Message);
        }
    }

    /// <summary>
    /// 连接存活检测:当前会话的输入/输出端口名是否仍能在系统中枚举到。
    /// WinMM 不会主动通知 SysEx 端口消失(物理拔出),供快速连接模式低频扫描调用。
    /// 会话为空、未打开或枚举异常时返回 false;轻量、不抛异常、线程安全。
    /// </summary>
    public bool IsConnectionAlive()
    {
        if (_connectionAlive != null) return _connectionAlive();
        try
        {
            DeviceSession? s;
            lock (_sync) s = _session;
            var dev = s?.Device;
            if (dev == null || !dev.IsOpen) return false;
            string? inName = dev.InName, outName = dev.OutName;
            if (string.IsNullOrEmpty(inName) || string.IsNullOrEmpty(outName)) return false;

            bool inFound = false, outFound = false;
            foreach (var (_, name) in MidiDevice.EnumerateInputs())
                if (string.Equals(name, inName, StringComparison.Ordinal)) { inFound = true; break; }
            foreach (var (_, name) in MidiDevice.EnumerateOutputs())
                if (string.Equals(name, outName, StringComparison.Ordinal)) { outFound = true; break; }
            return inFound && outFound;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Whether Windows currently lists the device's MIDI ports.</summary>
    public bool IsDevicePresent() => _connectionAlive?.Invoke()
        ?? (MidiDevice.EnumerateInputs().Count > 0 && MidiDevice.EnumerateOutputs().Count > 0);

    /// <summary>主动断开并释放端口(空闲释放/模式切换/退出)。</summary>
    public Task<CommandResult> DisconnectAsync(string reason)
    {
        return EnqueueAndWaitAsync(ct =>
        {
            Logging.Logger.Info("Device", $"断开连接: {reason}");
            DisposeSession();
            SetState(ConnectionState.Disconnected);
            Disconnected?.Invoke();
            return Task.FromResult(CommandResult.Ok());
        });
    }

    private void DisposeSession()
    {
        DeviceSession? s;
        lock (_sync)
        {
            s = _session;
            if (s != null && _state == ConnectionState.Connected) CaptureLastSnapshot(s);
            _session = null;
        }
        if (s != null)
        {
            try { s.MetersReceived -= OnMeters; s.MessageReceived -= OnDeviceMessage; s.RawFrame -= OnRawFrame; }
            catch { }
            try { s.Dispose(); } catch { }
        }
    }

    /// <summary>当前会话(仅工作线程使用)。</summary>
    public DeviceSession? Session => _session;

    /// <summary>Detach one coherent snapshot from the current connection and receive state.</summary>
    public DeviceStateDto GetStateSnapshot()
    {
        lock (_sync)
        {
            if (_session != null && _state == ConnectionState.Connected)
                return _session.GetStateSnapshot(connected: true);
            // A disconnected or partially synchronized session must not replace the last
            // confirmed values with defaults. Detach the retained state for every publication.
            return _lastStateSnapshot is { } state ? CopyDisconnectedState(state) : new DeviceStateDto();
        }
    }

    private static DeviceStateDto CopyDisconnectedState(DeviceStateDto state) => new()
    {
        Connected = false,
        Phantom48V = state.Phantom48V, Efx = state.Efx, ReverbOn = state.ReverbOn,
        Monitor = state.Monitor, OnAir = state.OnAir, MasterMute = state.MasterMute,
        InverseSw = (int[])state.InverseSw.Clone(), HpfSw = (int[])state.HpfSw.Clone(),
        LowCut = (int[])state.LowCut.Clone(), LoopbackSw = (int[])state.LoopbackSw.Clone(),
        DspRecSw = state.DspRecSw, FxModuleEn = state.FxModuleEn,
        FxAlg = (int[])state.FxAlg.Clone(), FxParaVal = (float[])state.FxParaVal.Clone(),
        MuteSw = (int[])state.MuteSw.Clone(), SoloSw = (int[])state.SoloSw.Clone(),
        VolPot = (float[])state.VolPot.Clone(), Phase = (float[])state.Phase.Clone(),
        Send = (float[])state.Send.Clone(), MonoSw = state.MonoSw,
    };

    // ── 事件转发 ────────────────────────────────────────────

    private void OnMeters(float[] m)
    {
        // Panel 未打开时不做电平业务处理(见 8.5)。回调只完成缓冲处理。
        if (PanelOpen) Meters?.Invoke(m);
        Logging.Logger.Meter(m);
    }

    private void OnDeviceMessage(uint cmdAddr, byte[] data)
    {
        // FXMODULEEN 的写入确认回包不携带新位图(见 WriteFxModuleEnableAsync),转发出去只会让
        // 订阅端收到一份合并前的旧位图(按钮闪回);合并后的位图由写入路径显式广播。
        if (CommandAddress.TypeOf(cmdAddr) == CommandAddress.FxModuleEnable) return;
        DeviceMessage?.Invoke(cmdAddr, data);
    }

    private void OnRawFrame(bool tx, byte[] frame)
    {
        // 原始帧日志(含 cmdAddr 提取供排查)。
        uint addr = 0;
        if (frame.Length >= 21)
        {
            // 解首个 nibble 对(cmdAddr 高字节先发)。简化:仅记录十六进制。
        }
        Logging.Logger.MidiFrame(tx, addr, frame);
    }

    // ── 快速开关 Toggle ─────────────────────────────────────

    /// <summary>
    /// 执行快速开关 Toggle(见 7.2):读当前有效状态 → 计算目标 → 发送 → 等回包 → 验证 → 更新缓存。
    /// 每次点击均按入队顺序执行。MONO 走 PHASE 联动组合。
    /// </summary>
    public Task<CommandResult> ToggleSwitchAsync(QuickSwitch sw, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        ChangeSwitchAsync(sw, null, source, timeout, cancellationToken);

    /// <summary>
    /// Turns a quick switch on or off. The tray menu and the Panel use this instead of toggling: they may show an
    /// older state, and toggling a switch that has changed since would do the opposite of the click.
    /// </summary>
    public Task<CommandResult> SetSwitchAsync(QuickSwitch sw, bool on, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        ChangeSwitchAsync(sw, on ? 1 : 0, source, timeout, cancellationToken);

    private Task<CommandResult> ChangeSwitchAsync(QuickSwitch sw, int? target, ActionSource source, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        return EnqueueAndWaitAsync(async ct =>
        {
            Logging.Logger.Info("Cmd", $"Toggle {sw} 开始 (source={source}, connected={IsConnected}, target={target?.ToString() ?? "toggle"})");
            var (address, name) = Describe(sw);
            if (address == 0) return CommandResult.Fail("unknown", "未知开关");
            return await RunOnDeviceAsync(source, repeated =>
            {
                // Decided only once: if this is repeated on a new connection, the device may have changed
                // meanwhile, but the click still means the opposite of what the user saw.
                target ??= ReadCurrentInt(address) == 1 ? 0 : 1;
                return sw == QuickSwitch.Mono
                    ? ToggleMonoAsync(target.Value, repeated, ct)
                    : DoToggleAsync(address, name, target.Value, ct);
            }, ct).ConfigureAwait(false);
        }, timeout ?? TimeSpan.FromSeconds(20), cancellationToken);
    }

    /// <summary>
    /// Connects if necessary and runs a command from the queue. If the connection turns out to be dead, a new one is
    /// opened and the command is repeated once, except for automatic actions: a new connection gets its own.
    /// </summary>
    /// <param name="command">Receives true when it is being repeated.</param>
    private async Task<CommandResult> RunOnDeviceAsync(ActionSource source, Func<bool, Task<CommandResult>> command, CancellationToken ct)
    {
        for (bool repeated = false; ; repeated = true)
        {
            var c = await EnsureConnectedInternalAsync(source, ct).ConfigureAwait(false);
            if (!c.Success) return c;
            var session = _session!;
            long started = Stopwatch.GetTimestamp();
            void CloseIfUnanswered()
            {
                var elapsed = Stopwatch.GetElapsedTime(started);
                if (elapsed >= UnansweredLimit && session.QuietFor >= elapsed) LoseConnection("设备无响应");
            }
            try
            {
                var result = await command(repeated).ConfigureAwait(false);
                if (!result.Success) CloseIfUnanswered();
                return result;
            }
            catch (OperationCanceledException)
            {
                CloseIfUnanswered();
                throw;
            }
            catch (MidiException ex)
            {
                LoseConnection(ex.Message);
                if (repeated || IsAutomatic(source)) return CommandResult.Fail("error", ex.Message);
            }
        }
    }

    /// <summary>Whether the user operated this switch on the current or last connection. Only for the command queue.</summary>
    internal bool WasSetByUser(uint address) => _userChangeEpochs.TryGetValue(address, out long epoch) && epoch == ConnectEpoch;

    private static bool IsAutomatic(ActionSource source) => source is ActionSource.Startup or ActionSource.DeviceReconnect;

    private Task<CommandResult> EnsureConnectedInternalAsync(ActionSource source, CancellationToken ct) =>
        IsConnected && _session != null
            ? Task.FromResult(CommandResult.Ok())
            : ConnectCoreAsync(source, ct);

    private static (uint Address, string Name) Describe(QuickSwitch sw) => sw switch
    {
        QuickSwitch.Phantom48V => (CommandAddress.Phantom48V, "48V"),
        QuickSwitch.Efx => (CommandAddress.Efx, "EFX"),
        QuickSwitch.Monitor => (CommandAddress.Monitor, "MONITOR"),
        QuickSwitch.OnAir => (CommandAddress.OnAir, "ONAIR"),
        QuickSwitch.MasterMute => (CommandAddress.MasterMute, "总静音"),
        QuickSwitch.Mono => (CommandAddress.Mono, "MONO"),
        _ => (0u, ""),
    };

    private async Task<CommandResult> DoToggleAsync(uint address, string name, int target, CancellationToken ct)
    {
        _userChangeEpochs[address] = ConnectEpoch; // Only the user toggles switches.

        if (ReadCurrentInt(address) == target) return CommandResult.Ok();
        var r = await WriteIntVerifiedAsync(address, target, ct).ConfigureAwait(false);
        if (!r.Success) return r;
        // A reply can also carry a value other than the one requested.
        return ReadCurrentInt(address) == target ? r : CommandResult.Fail("verify", $"{name} 回包值与目标不符");
    }

    /// <summary>
    /// MONO 联动(见 7.2):开 = MONO=1 + 两通道 PHASE=0;关 = MONO=0 + PHASE -50/+50。
    /// 保持顺序;部分失败时记录并返回失败。
    /// </summary>
    private async Task<CommandResult> ToggleMonoAsync(int target, bool repeated, CancellationToken ct)
    {
        if (_session!.Preset.MonoSw != target)
        {
            // MONO 是 int 开关,等设备确认回包。
            var r = await WriteIntVerifiedAsync(CommandAddress.Mono, target, ct).ConfigureAwait(false);
            if (!r.Success) return r;
        }
        // The connection may have died right after MONO was written, leaving PHASE unfinished.
        else if (!repeated) return CommandResult.Ok();

        // PHASE 联动(float,设备不回确认包且偶发丢包):逐通道发送→读回,不一致重发。
        float p0 = target == 1 ? 0f : -50f;
        float p1 = target == 1 ? 0f : 50f;
        var r0 = await WriteFloatVerifiedAsync(CommandAddress.WithLocation(CommandAddress.Phase, 0), p0, ct).ConfigureAwait(false);
        var r1 = await WriteFloatVerifiedAsync(CommandAddress.WithLocation(CommandAddress.Phase, 1), p1, ct).ConfigureAwait(false);
        if (!r0.Success || !r1.Success)
            return CommandResult.Fail("verify", $"PHASE 联动失败(ch0={r0.ErrorCode}, ch1={r1.ErrorCode})");
        return CommandResult.Ok();
    }

    // ── 通用参数写入(供 IPC set_parameter)─────────────────

    /// <summary>
    /// 写 int 并验证。设备对「无变化的写入」可能不回包,电平洪峰期回包也可能迟到;
    /// 超时后读回当前值兜底验证,避免假超时(见需求 7.3:发送完成不代表成功,但已正确的值不应报错)。
    /// </summary>
    private async Task<CommandResult> WriteIntVerifiedAsync(uint fullAddress, int value, CancellationToken ct)
    {
        var s = _session!;
        try
        {
            await s.SetIntAsync(fullAddress, value, ct).ConfigureAwait(false);
            return CommandResult.Ok();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The write may have been applied even though its reply was lost. The cache was not
            // updated either, so read the containing page from the device before deciding.
            if (ReadCurrentInt(fullAddress) != int.MinValue) // MinValue: the address has no readable state
            {
                uint page = (fullAddress & 0xFF) == 0x11 ? CommandAddress.Global : CommandAddress.Preset;
                try { await s.RequestAsync(page, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return CommandResult.Fail("timeout", "设备未确认写入且读回超时");
                }
                if (ReadCurrentInt(fullAddress) == value) return CommandResult.Ok();
            }
            return CommandResult.Fail("timeout", "设备未确认写入");
        }
    }

    // Read-back tolerance must stay below one control step, or a lost small change looks applied.
    private const float DefaultTolerance = 0.05f;
    // SEND (0..1) and the Global EQ Q both move in steps of 0.01.
    private const float FineTolerance = 0.005f;
    private const int GlobalEqQParameter = 3;

    private static float FxTolerance(int module, int paramIndex) =>
        module == FxCatalog.ModuleGraphEq && paramIndex == GlobalEqQParameter ? FineTolerance : DefaultTolerance;

    private async Task<CommandResult> WriteFloatVerifiedAsync(uint fullAddress, float value, CancellationToken ct)
    {
        var s = _session!;
        float tolerance = CommandAddress.TypeOf(fullAddress) == CommandAddress.Send ? FineTolerance : DefaultTolerance;
        // float 参数(PHASE/SEND/VOLPOT)设备不回确认包且偶发丢包:发送→读回,不一致重发,最多 3 次。
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await s.SendFloatNoConfirmAsync(fullAddress, value, ct).ConfigureAwait(false);
            await Task.Delay(70, ct).ConfigureAwait(false); // 留设备应用时间
            try
            {
                await s.RequestAsync(CommandAddress.Preset, ct).ConfigureAwait(false); // 读回刷新缓存
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt == 2) return CommandResult.Fail("timeout", "读回验证超时");
                continue;
            }
            float cur = ReadCurrentFloat(fullAddress);
            if (Math.Abs(cur - value) < tolerance) return CommandResult.Ok();
        }
        float final = ReadCurrentFloat(fullAddress);
        return CommandResult.Fail("verify", $"读回值 {final:0.000} 与目标 {value:0.000} 不符");
    }

    private int ReadCurrentInt(uint fullAddress)
    {
        var s = _session!;
        uint type = CommandAddress.TypeOf(fullAddress);
        int loc = CommandAddress.LocationOf(fullAddress);
        return type switch
        {
            CommandAddress.Efx => s.Global.Efx,
            CommandAddress.Phantom48V => s.Global.Phantom48V,
            CommandAddress.Monitor => s.Global.Monitor,
            CommandAddress.OnAir => s.Global.OnAir,
            CommandAddress.MasterMute => s.Global.MasterMute,
            CommandAddress.Mono => s.Preset.MonoSw,
            CommandAddress.Inverse => loc < 2 ? s.Preset.InverseSw[loc] : -1,
            CommandAddress.HpfSwitch => loc < 2 ? s.Preset.HpfSw[loc] : -1,
            CommandAddress.LowCut => loc < 2 ? s.Preset.LowCut[loc] : -1,
            CommandAddress.MuteSwitch => loc < 4 ? s.Preset.MuteSw[loc] : -1,
            CommandAddress.SoloSwitch => loc < 2 ? s.Preset.SoloSw[loc] : -1,
            CommandAddress.Loopback => loc < 2 ? s.Preset.LoopbackSw[loc] : -1,
            CommandAddress.DspRecSwitch => s.Preset.DspRecSw,
            CommandAddress.FxAlgorithm => loc < 6 ? s.Preset.FxAlg[loc] : -1,
            CommandAddress.FxModuleEnable => s.Preset.FxModuleEn,
            _ => int.MinValue,
        };
    }

    private float ReadCurrentFloat(uint fullAddress)
    {
        var s = _session!;
        uint type = CommandAddress.TypeOf(fullAddress);
        int loc = CommandAddress.LocationOf(fullAddress);
        return type switch
        {
            CommandAddress.VolumePot => loc < 4 ? s.Preset.VolPot[loc] : float.NaN,
            CommandAddress.Phase => loc < 2 ? s.Preset.Phase[loc] : float.NaN,
            CommandAddress.Send => loc < 2 ? s.Preset.Send[loc] : float.NaN,
            _ => float.NaN,
        };
    }

    public Task<CommandResult> SetParameterAsync(uint fullAddress, int value, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        EnqueueAndWaitAsync(ct => RunOnDeviceAsync(source, async _ =>
        {
            // An automatic action must not undo what the user has chosen since the device came online.
            // Checked here, on the command queue, so that a click queued before it always counts.
            if (!IsAutomatic(source))
                _userChangeEpochs[fullAddress] = ConnectEpoch;
            else if (WasSetByUser(fullAddress))
                return CommandResult.Fail("user_changed", "用户已手动操作该开关");
            if (CommandAddress.TypeOf(fullAddress) == CommandAddress.FxModuleEnable)
                return await WriteFxModuleEnableAsync(CommandAddress.LocationOf(fullAddress), value, ct).ConfigureAwait(false);
            if (fullAddress == CommandAddress.CommandReset)
                return await ResetPresetAsync(ct).ConfigureAwait(false);
            return await WriteIntVerifiedAsync(fullAddress, value, ct).ConfigureAwait(false);
        }, ct), timeout ?? TimeSpan.FromSeconds(15), cancellationToken);

    /// <summary>
    /// Resets the device. Unlike other writes, this command carries no data. An answer would not contain the
    /// new values either, so they are read from the device afterwards, which also updates the Panel.
    /// </summary>
    private async Task<CommandResult> ResetPresetAsync(CancellationToken ct)
    {
        var s = _session!;
        try
        {
            byte[] before = await s.RequestAsync(CommandAddress.Preset, ct).ConfigureAwait(false);
            bool confirmed = true;
            try { await s.SetAsync(CommandAddress.CommandReset, [], ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { confirmed = false; }

            // How long the device needs is not known: wait up to a second for the first change, and then
            // until two answers in a row are the same.
            byte[] after = before;
            for (int read = 0; read < 5; read++)
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                byte[] current = await s.RequestAsync(CommandAddress.Preset, ct).ConfigureAwait(false);
                bool settled = current.AsSpan().SequenceEqual(after) && !current.AsSpan().SequenceEqual(before);
                after = current;
                if (settled) break;
            }
            await s.RequestAsync(CommandAddress.Global, ct).ConfigureAwait(false);

            // Without a confirmation, changed values still show that the reset has worked.
            if (confirmed || !after.AsSpan().SequenceEqual(before)) return CommandResult.Ok();
            return CommandResult.Fail("timeout", "设备未确认重置");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CommandResult.Fail("timeout", "重置时读回超时");
        }
    }

    /// <summary>
    /// FXMODULEEN 专用写入(真机实测):设备按 location 置位/清位,但确认回包载荷恒为 0、不含新位图。
    /// 回包到达即视为写入成功,按写入值本地合并位图,并补一次广播
    /// (回包自身触发的广播携带的是合并前的旧位图);超时时读回整包预设按目标位核实。
    /// </summary>
    private async Task<CommandResult> WriteFxModuleEnableAsync(int module, int value, CancellationToken ct)
    {
        var s = _session!;
        if ((uint)module >= (uint)PresetState.ModuleCount)
            return CommandResult.Fail("bad_param", $"模块号越界: {module}");
        uint addr = CommandAddress.WithLocation(CommandAddress.FxModuleEnable, module);
        try
        {
            await s.SetIntAsync(addr, value, ct).ConfigureAwait(false);
            s.SetModuleEnabled(module, value != 0);
            DeviceMessage?.Invoke(addr, []); // 让 IPC 端用合并后的位图重发快照
            return CommandResult.Ok();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { await s.RequestAsync(CommandAddress.Preset, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return CommandResult.Fail("timeout", "设备未确认写入且读回超时");
            }
            // 整包读回已刷新位图,按目标位核实
            return s.Preset.IsModuleEnabled(module) == (value != 0)
                ? CommandResult.Ok()
                : CommandResult.Fail("timeout", "设备未确认写入");
        }
    }

    public Task<CommandResult> SetParameterFloatAsync(uint fullAddress, float value, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        EnqueueLatestAsync((fullAddress, -1, -1), ct =>
            RunOnDeviceAsync(source, _ => WriteFloatVerifiedAsync(fullAddress, value, ct), ct),
            timeout ?? TimeSpan.FromSeconds(15), cancellationToken);

    public Task<CommandResult> SetFxParameterAsync(int module, int paramIndex, float value, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        EnqueueLatestAsync((0, module, paramIndex), ct => RunOnDeviceAsync(source, async _ =>
        {
            var s = _session!;
            float tolerance = FxTolerance(module, paramIndex);
            // FX 参数(float)设备不回确认包且偶发丢包:发送→读回,不一致重发,最多 3 次。
            for (int attempt = 0; attempt < 3; attempt++)
            {
                await s.SendFxParameterNoConfirmAsync(module, paramIndex, value, ct).ConfigureAwait(false);
                await Task.Delay(70, ct).ConfigureAwait(false);
                try { await s.RequestAsync(CommandAddress.Preset, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (attempt == 2) return CommandResult.Fail("timeout", "FX 参数读回超时");
                    continue;
                }
                float cur = s.Preset.GetFxPara(module, paramIndex);
                if (Math.Abs(cur - value) < tolerance) return CommandResult.Ok();
            }
            float final = s.Preset.GetFxPara(module, paramIndex);
            return CommandResult.Fail("verify", $"FX 参数读回值 {final:0.000} 与目标 {value:0.000} 不符");
        }, ct), timeout ?? TimeSpan.FromSeconds(20), cancellationToken);

    /// <summary>
    /// 单模块重置:先关该模块开关,再把当前算法全部参数写回 FxCatalog 默认值。
    /// 模块关闭时设备仍应用参数写入(不回确认包,与 float 参数一致),故复用
    /// SendFxParameterNoConfirmAsync + 整包读回核对全部参数,丢失的重发(最多 3 轮);参数间隔 ~20ms。
    /// 设备端算法不在目录(未知 fxId)时,退化为写该模块所有算法的全部参数默认值。
    /// </summary>
    public Task<CommandResult> ResetModuleAsync(int module, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        EnqueueAndWaitAsync(ct => RunOnDeviceAsync(source, async _ =>
        {
            var s = _session!;
            if ((uint)module >= (uint)PresetState.ModuleCount)
                return CommandResult.Fail("bad_param", $"模块号越界: {module}");

            // 先关开关,后续写参即便丢包也不影响听感。
            var off = await WriteFxModuleEnableAsync(module, 0, ct).ConfigureAwait(false);
            if (!off.Success) return off;

            var mod = FxCatalog.GetModule(module);
            if (mod is null) return CommandResult.Fail("bad_param", $"未知模块: {module}");
            var alg = FxCatalog.FindAlgorithm(module, s.Preset.FxAlg[module]);
            var defs = alg is not null ? alg.Params
                : mod.Algorithms.SelectMany(a => a.Params).ToArray();
            // The algorithms of an unknown one share their parameter numbers, and each number holds a single value.
            var missing = defs.GroupBy(p => p.AlgId).Select(same => same.Last()).ToList();
            for (int attempt = 0; attempt < 3 && missing.Count > 0; attempt++)
            {
                foreach (var p in missing)
                {
                    await s.SendFxParameterNoConfirmAsync(module, p.AlgId, p.Default, ct).ConfigureAwait(false);
                    await Task.Delay(20, ct).ConfigureAwait(false);
                }
                await Task.Delay(50, ct).ConfigureAwait(false); // 留设备应用时间
                try { await s.RequestAsync(CommandAddress.Preset, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (attempt == 2) return CommandResult.Fail("timeout", "重置后读回超时");
                    continue;
                }
                missing.RemoveAll(p => Math.Abs(s.Preset.GetFxPara(module, p.AlgId) - p.Default) < FxTolerance(module, p.AlgId));
            }
            if (missing.Count == 0) return CommandResult.Ok();
            string detail = "未恢复默认值: " + string.Join(", ", missing.Select(p =>
                $"{p.Name}={s.Preset.GetFxPara(module, p.AlgId):0.00} (默认 {p.Default:0.00})"));
            Logging.Logger.Warn("Cmd", $"重置 {mod.Name} 失败,{detail}");
            return CommandResult.Fail("verify", detail);
        }, ct), timeout ?? TimeSpan.FromSeconds(20), cancellationToken);

    public void Shutdown()
    {
        _commands.Stop();
        // Never close MIDI ports concurrently with a write still unwinding cancellation.
        if (_commands.Completion.Wait(TimeSpan.FromSeconds(2))) DisposeSession();
        else _ = _commands.Completion.ContinueWith(_ => DisposeSession(), TaskScheduler.Default);
    }
}
