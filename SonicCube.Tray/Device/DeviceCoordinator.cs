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
    private readonly SerialCommandQueue<FloatTarget, FloatWrite, CommandResult> _commands;

    /// <summary>What a float value belongs to: an address, or one parameter of an effect module.</summary>
    private readonly record struct FloatTarget(uint Address, int Module = -1, int Parameter = -1)
    {
        public static FloatTarget Fx(int module, int parameter) => new(CommandAddress.FxParameter, module, parameter);
    }

    /// <param name="TypeChange">The change of the effect type that this value was given for, if it had not been answered yet.</param>
    private readonly record struct FloatWrite(float Value, ActionSource Source, long RequestedAt, Task<CommandResult>? TypeChange)
    {
        /// <summary>The result if the device did not accept that type. The value must not go to the old one, which uses the same addresses.</summary>
        public CommandResult? Refusal => TypeChange is { IsCompleted: true } change && !change.Result.Success ? change.Result : null;
    }

    // The last change of the effect type of each module.
    private readonly Task<CommandResult>?[] _typeChanges = new Task<CommandResult>?[PresetState.ModuleCount];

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
        }, WriteLatestAsync);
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

    /// <summary>
    /// Queues a command that needs the device. It connects if necessary, see <see cref="RunOnDeviceAsync"/>.
    /// </summary>
    /// <param name="command">Receives true when it is being repeated on a new connection.</param>
    private Task<CommandResult> EnqueueOnDeviceAsync(ActionSource source, Func<bool, CancellationToken, Task<CommandResult>> command,
        TimeSpan? timeout, CancellationToken cancellationToken)
    {
        long requestedAt = Stopwatch.GetTimestamp();
        return EnqueueAndWaitAsync(ct => RunOnDeviceAsync(source, requestedAt, repeated => command(repeated, ct), ct), timeout, cancellationToken);
    }

    /// <summary>每条命令完成后触发(用于重置空闲计时)。</summary>
    public event Action? CommandCompleted;

    // ── 连接管理 ────────────────────────────────────────────

    /// <summary>
    /// 请求建立连接并完成握手(若已连接则直接成功)。幂等,不并发。
    /// An existing connection that no longer works is replaced.
    /// </summary>
    /// <param name="readAgain">
    /// Also reads all values from the device if it was connected already, as a new connection does. It does not
    /// report everything that is changed on the device itself.
    /// </param>
    public Task<CommandResult> EnsureConnectedAsync(ActionSource source, TimeSpan? timeout = null, bool readAgain = false)
    {
        long requestedAt = Stopwatch.GetTimestamp();
        return EnqueueAndWaitAsync(async ct =>
        {
            if (IsConnected && _session is { } session && await IsWorkingAsync(session, readAgain, ct).ConfigureAwait(false))
                return CommandResult.Ok();
            return await ConnectCoreAsync(source, requestedAt, ct).ConfigureAwait(false);
        }, timeout);
    }

    // Levels arrive about every 87 ms, so a longer silence is a reason to ask the device for an answer.
    private static readonly TimeSpan QuietLimit = TimeSpan.FromSeconds(1);
    // A device that sends nothing at all for this long, not even levels, while a command keeps asking is not just busy.
    private static readonly TimeSpan UnansweredLimit = TimeSpan.FromSeconds(1.5);
    // When the device last left a new connection unanswered. Only used on the command queue.
    private long _connectUnansweredAt = long.MinValue;

    /// <summary>
    /// Checks a connection that has gone quiet and closes it if it is dead. When the device drops out and returns
    /// between two looks at the port list, the ports seem unchanged, but the handles opened before never work again.
    /// </summary>
    /// <param name="readAll">Asks the device for all of its values in any case.</param>
    private async Task<bool> IsWorkingAsync(DeviceSession session, bool readAll, CancellationToken ct)
    {
        if (!readAll && session.QuietFor < QuietLimit) return true;
        long started = Stopwatch.GetTimestamp();
        try
        {
            if (readAll) await session.RequestAsync(CommandAddress.Preset, ct).ConfigureAwait(false);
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

    /// <param name="requestedAt">When the command was given, as a Stopwatch timestamp.</param>
    private async Task<CommandResult> ConnectCoreAsync(ActionSource source, long requestedAt, CancellationToken ct)
    {
        if (IsConnected && _session != null) return CommandResult.Ok();
        // Commands that were already waiting during that attempt have their answer. If each of them
        // waited for the device again, the time would add up.
        if (requestedAt <= _connectUnansweredAt) return CommandResult.Fail("timeout", "等待期间的连接尝试已超时");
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
            if (opened && !ct.IsCancellationRequested) _connectUnansweredAt = Stopwatch.GetTimestamp();
            Logging.Logger.Warn("Device", "连接/握手超时");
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
        long requestedAt = Stopwatch.GetTimestamp();
        return EnqueueAndWaitAsync(async ct =>
        {
            Logging.Logger.Info("Cmd", $"Toggle {sw} 开始 (source={source}, connected={IsConnected}, target={target?.ToString() ?? "toggle"})");
            var (address, name) = Describe(sw);
            if (address == 0) return CommandResult.Fail("unknown", "未知开关");
            return await RunOnDeviceAsync(source, requestedAt, repeated =>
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
    /// <param name="requestedAt">When the command was given, as a Stopwatch timestamp.</param>
    /// <param name="command">Receives true when it is being repeated.</param>
    private async Task<CommandResult> RunOnDeviceAsync(ActionSource source, long requestedAt, Func<bool, Task<CommandResult>> command, CancellationToken ct)
    {
        for (bool repeated = false; ; repeated = true)
        {
            var c = await EnsureConnectedInternalAsync(source, requestedAt, ct).ConfigureAwait(false);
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

    private Task<CommandResult> EnsureConnectedInternalAsync(ActionSource source, long requestedAt, CancellationToken ct) =>
        IsConnected && _session != null
            ? Task.FromResult(CommandResult.Ok())
            : ConnectCoreAsync(source, requestedAt, ct);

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

        // PHASE 联动(float,设备不回确认包且偶发丢包):两通道发送→读回一次,不一致重发。
        var results = await WriteFloatsAsync(
        [
            (new(CommandAddress.WithLocation(CommandAddress.Phase, 0)), target == 1 ? 0f : -50f),
            (new(CommandAddress.WithLocation(CommandAddress.Phase, 1)), target == 1 ? 0f : 50f),
        ], null, ct).ConfigureAwait(false);
        if (!results.All(r => r.Success))
            return CommandResult.Fail("verify", $"PHASE 联动失败(ch0={results[0].ErrorCode}, ch1={results[1].ErrorCode})");
        return CommandResult.Ok();
    }

    // ── 通用参数写入(供 IPC set_parameter)─────────────────

    // How often a value is sent before the command fails. Each try after the first follows a look at the device.
    private const int WriteAttempts = 3;

    /// <summary>
    /// 写 int 并验证。设备对「无变化的写入」可能不回包,电平洪峰期回包也可能迟到;
    /// 超时后读回当前值兜底验证,避免假超时(见需求 7.3:发送完成不代表成功,但已正确的值不应报错)。
    /// </summary>
    private Task<CommandResult> WriteIntVerifiedAsync(uint fullAddress, int value, CancellationToken ct) =>
        WriteConfirmedAsync(fullAddress, value, (fullAddress & 0xFF) == 0x11 ? CommandAddress.Global : CommandAddress.Preset,
            () => ReadCurrentInt(fullAddress) == value, ct);

    /// <param name="page">Contains the value. Reading it also updates the state that isApplied looks at.</param>
    private async Task<CommandResult> WriteConfirmedAsync(uint fullAddress, int value, uint page, Func<bool> isApplied, CancellationToken ct)
    {
        var s = _session!;
        for (int attempt = 0; attempt < WriteAttempts; attempt++)
        {
            try
            {
                await s.SetIntAsync(fullAddress, value, ct).ConfigureAwait(false);
                return CommandResult.Ok();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

            // The write may have been applied even though its reply was lost. The cache was not
            // updated either, so read the containing page from the device before sending it again.
            try { await s.RequestAsync(page, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return CommandResult.Fail("timeout", "设备未确认写入且读回超时");
            }
            if (isApplied()) return CommandResult.Ok();
        }
        return CommandResult.Fail("timeout", "设备未确认写入");
    }

    // Read-back tolerance must stay below one control step, or a lost small change looks applied.
    private const float DefaultTolerance = 0.05f;
    // SEND (0..1) and the Global EQ Q both move in steps of 0.01.
    private const float FineTolerance = 0.005f;
    private const int GlobalEqQParameter = 3;

    private static float Tolerance(FloatTarget target) =>
        CommandAddress.TypeOf(target.Address) == CommandAddress.Send
            || target is { Module: FxCatalog.ModuleGraphEq, Parameter: GlobalEqQParameter } ? FineTolerance : DefaultTolerance;

    /// <summary>
    /// 写 float 并验证(PHASE/SEND/VOLPOT/FX 参数):设备不回确认包且偶发丢包,因此发送→读回,不一致重发。
    /// All values are read back with a single request for the preset, and only those that did not arrive are sent again.
    /// </summary>
    /// <param name="hasNewer">Tells whether another value is already waiting for the same target. Then this one is not checked.</param>
    private async Task<CommandResult[]> WriteFloatsAsync(IReadOnlyList<(FloatTarget Target, float Value)> writes,
        Func<FloatTarget, bool>? hasNewer, CancellationToken ct)
    {
        var s = _session!;
        var results = new CommandResult[writes.Count];
        var open = Enumerable.Range(0, writes.Count).ToList();
        for (int attempt = 0; attempt < WriteAttempts; attempt++)
        {
            for (int i = 0; i < open.Count; i++)
            {
                if (i > 0) await Task.Delay(20, ct).ConfigureAwait(false);
                var (target, value) = writes[open[i]];
                await (target.Address == CommandAddress.FxParameter
                    ? s.SendFxParameterNoConfirmAsync(target.Module, target.Parameter, value, ct)
                    : s.SendFloatNoConfirmAsync(target.Address, value, ct)).ConfigureAwait(false);
            }
            await Task.Delay(70, ct).ConfigureAwait(false); // 留设备应用时间

            // While a control is being dragged, only its last value has to be right.
            open.RemoveAll(i =>
            {
                if (hasNewer?.Invoke(writes[i].Target) != true) return false;
                results[i] = CommandResult.Fail("superseded", null);
                return true;
            });
            if (open.Count == 0) return results;

            try { await s.RequestAsync(CommandAddress.Preset, ct).ConfigureAwait(false); } // 读回刷新缓存
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The request has been repeated already. Starting all over would only hold up the next commands.
                foreach (int i in open) results[i] = CommandResult.Fail("timeout", "读回验证超时");
                return results;
            }
            open.RemoveAll(i =>
            {
                if (!(Math.Abs(ReadCurrentFloat(writes[i].Target) - writes[i].Value) < Tolerance(writes[i].Target))) return false;
                results[i] = CommandResult.Ok();
                return true;
            });
            if (open.Count == 0) return results;
        }
        foreach (int i in open)
            results[i] = CommandResult.Fail("verify", $"读回值 {ReadCurrentFloat(writes[i].Target):0.000} 与目标 {writes[i].Value:0.000} 不符");
        return results;
    }

    /// <summary>Carries out the float writes that have been waiting in a row. Called by the command queue.</summary>
    private async Task<CommandResult[]> WriteLatestAsync(IReadOnlyList<KeyValuePair<FloatTarget, FloatWrite>> writes, CancellationToken ct)
    {
        // Commands are carried out in order, so by now it is known whether the device has accepted the effect types.
        var accepted = writes.Where(w => w.Value.Refusal is null).ToArray();
        var results = accepted.Length == 0 ? [] : await WriteAcceptedAsync(accepted, ct).ConfigureAwait(false);
        int next = 0;
        return writes.Select(w => w.Value.Refusal ?? results[next++]).ToArray();
    }

    private async Task<CommandResult[]> WriteAcceptedAsync(KeyValuePair<FloatTarget, FloatWrite>[] writes, CancellationToken ct)
    {
        CommandResult[]? results = null;
        var values = writes.Select(w => (w.Key, w.Value.Value)).ToArray();
        var overall = await RunOnDeviceAsync(writes[^1].Value.Source, writes.Max(w => w.Value.RequestedAt), async _ =>
        {
            results = await WriteFloatsAsync(values, _commands.HasNewer, ct).ConfigureAwait(false);
            return results.FirstOrDefault(r => !r.Success, CommandResult.Ok());
        }, ct).ConfigureAwait(false);
        if (results is null) Array.Fill(results = new CommandResult[writes.Length], overall);
        return results;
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

    private float ReadCurrentFloat(FloatTarget target)
    {
        var s = _session!;
        uint type = CommandAddress.TypeOf(target.Address);
        int loc = CommandAddress.LocationOf(target.Address);
        return type switch
        {
            CommandAddress.VolumePot => loc < 4 ? s.Preset.VolPot[loc] : float.NaN,
            CommandAddress.Phase => loc < 2 ? s.Preset.Phase[loc] : float.NaN,
            CommandAddress.Send => loc < 2 ? s.Preset.Send[loc] : float.NaN,
            CommandAddress.FxParameter => s.Preset.GetFxPara(target.Module, target.Parameter),
            _ => float.NaN,
        };
    }

    public Task<CommandResult> SetParameterAsync(uint fullAddress, int value, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        bool isEffectType = CommandAddress.TypeOf(fullAddress) == CommandAddress.FxAlgorithm && CommandAddress.LocationOf(fullAddress) < PresetState.ModuleCount;
        var command = EnqueueOnDeviceAsync(source, async (_, ct) =>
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
            if (isEffectType)
                return await WriteEffectTypeAsync(fullAddress, value, ct).ConfigureAwait(false);
            return await WriteIntVerifiedAsync(fullAddress, value, ct).ConfigureAwait(false);
        }, timeout, cancellationToken);
        if (isEffectType) _typeChanges[CommandAddress.LocationOf(fullAddress)] = command;
        return command;
    }

    /// <summary>
    /// Changes the effect type of a module. How a device answers if it does not accept one is not known, so an answer
    /// with another type only counts once the device has been asked which one it uses.
    /// </summary>
    private async Task<CommandResult> WriteEffectTypeAsync(uint fullAddress, int value, CancellationToken ct)
    {
        var result = await WriteIntVerifiedAsync(fullAddress, value, ct).ConfigureAwait(false);
        if (!result.Success || ReadCurrentInt(fullAddress) == value) return result;
        try { await _session!.RequestAsync(CommandAddress.Preset, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CommandResult.Fail("timeout", "读回验证超时");
        }
        int current = ReadCurrentInt(fullAddress);
        return current == value ? result : CommandResult.Fail("verify", $"设备未接受效果类型 0x{value:X8},仍为 0x{current:X8}");
    }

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
            // Without a confirmation, changed values still show that the reset has worked. If nothing has
            // changed either, the command may have been lost.
            bool done = false;
            for (int attempt = 0; attempt < 2 && !done; attempt++)
            {
                try
                {
                    await s.SetAsync(CommandAddress.CommandReset, [], ct).ConfigureAwait(false);
                    done = true;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

                // How long the device needs is not known: wait up to a second for the first change, and then
                // until two answers in a row are the same.
                byte[] after = before;
                for (int read = 0; read < 5; read++)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    byte[] current = await s.RequestAsync(CommandAddress.Preset, ct, patient: true).ConfigureAwait(false);
                    bool settled = current.AsSpan().SequenceEqual(after) && !current.AsSpan().SequenceEqual(before);
                    after = current;
                    if (settled) break;
                }
                done |= !after.AsSpan().SequenceEqual(before);
            }
            await s.RequestAsync(CommandAddress.Global, ct).ConfigureAwait(false);
            return done ? CommandResult.Ok() : CommandResult.Fail("timeout", "设备未确认重置");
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
        // 整包读回会刷新位图,按目标位核实
        var result = await WriteConfirmedAsync(addr, value, CommandAddress.Preset,
            () => s.Preset.IsModuleEnabled(module) == (value != 0), ct).ConfigureAwait(false);
        if (!result.Success) return result;
        s.SetModuleEnabled(module, value != 0);
        DeviceMessage?.Invoke(addr, []); // 让 IPC 端用合并后的位图重发快照
        return result;
    }

    public Task<CommandResult> SetParameterFloatAsync(uint fullAddress, float value, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        EnqueueFloatAsync(new(fullAddress), value, source, null, timeout, cancellationToken);

    /// <summary>Writes one value of an effect. While a new effect type is not answered yet, the value is meant for that type.</summary>
    public Task<CommandResult> SetFxParameterAsync(int module, int paramIndex, float value, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var typeChange = (uint)module < (uint)_typeChanges.Length ? _typeChanges[module] : null;
        return EnqueueFloatAsync(FloatTarget.Fx(module, paramIndex), value, source, typeChange is { IsCompleted: false } ? typeChange : null, timeout, cancellationToken);
    }

    private Task<CommandResult> EnqueueFloatAsync(FloatTarget target, float value, ActionSource source, Task<CommandResult>? typeChange, TimeSpan? timeout, CancellationToken cancellationToken) =>
        _commands.EnqueueLatest(target, new(value, source, Stopwatch.GetTimestamp(), typeChange), timeout ?? TimeSpan.FromSeconds(15), cancellationToken);

    /// <summary>
    /// 单模块重置:先关该模块开关,再把当前算法全部参数写回 FxCatalog 默认值。
    /// 模块关闭时设备仍应用参数写入(不回确认包,与 float 参数一致),故复用
    /// <see cref="WriteFloatsAsync"/>:整包读回核对全部参数,丢失的重发(最多 3 轮);参数间隔 ~20ms。
    /// 设备端算法不在目录(未知 fxId)时,退化为写该模块所有算法的全部参数默认值。
    /// </summary>
    public Task<CommandResult> ResetModuleAsync(int module, ActionSource source, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        EnqueueOnDeviceAsync(source, async (_, ct) =>
        {
            var s = _session!;
            // Checked before anything is switched off: the device also has a module without defaults (CAB).
            var mod = FxCatalog.GetModule(module);
            if (mod is null) return CommandResult.Fail("bad_param", $"未知模块: {module}");

            // 先关开关,后续写参即便丢包也不影响听感。
            var off = await WriteFxModuleEnableAsync(module, 0, ct).ConfigureAwait(false);
            if (!off.Success) return off;

            var alg = FxCatalog.FindAlgorithm(module, s.Preset.FxAlg[module]);
            var defs = alg is not null ? alg.Params
                : mod.Algorithms.SelectMany(a => a.Params).ToArray();
            // The algorithms of an unknown one share their parameter numbers, and each number holds a single value.
            var defaults = defs.GroupBy(p => p.AlgId).Select(same => same.Last()).ToArray();
            var results = await WriteFloatsAsync(defaults.Select(p => (FloatTarget.Fx(module, p.AlgId), p.Default)).ToArray(), null, ct).ConfigureAwait(false);
            var missing = defaults.Where((_, i) => !results[i].Success).ToArray();
            if (missing.Length == 0) return CommandResult.Ok();
            string detail = "未恢复默认值: " + string.Join(", ", missing.Select(p =>
                $"{p.Name}={s.Preset.GetFxPara(module, p.AlgId):0.00} (默认 {p.Default:0.00})"));
            Logging.Logger.Warn("Cmd", $"重置 {mod.Name} 失败,{detail}");
            return CommandResult.Fail(results.First(r => !r.Success).ErrorCode!, detail);
        }, timeout ?? TimeSpan.FromSeconds(20), cancellationToken);

    public void Shutdown()
    {
        _commands.Stop();
        // Never close MIDI ports concurrently with a write still unwinding cancellation.
        if (_commands.Completion.Wait(TimeSpan.FromSeconds(2))) DisposeSession();
        else _ = _commands.Completion.ContinueWith(_ => DisposeSession(), TaskScheduler.Default);
    }
}
