using SonicCube.Tray.Device;
using SonicCube.Tray.Settings;

namespace SonicCube.Tray.Device;

/// <summary>
/// 工作模式管理器(见需求第五、六节)。
/// 低占用模式:按需连接 + 60 秒空闲释放 + 启动自动动作,不监听重连、不自动重连
/// (except while the Panel is open without a connection)。
/// 快速连接模式:保持连接 + 断线自动恢复 + 可选的重连自动动作。
/// 所有逻辑通过 DeviceCoordinator 串行化,不阻塞 Win32 消息循环。
/// </summary>
public sealed class WorkModeManager
{
    private readonly DeviceCoordinator _coordinator;
    private readonly SettingsStore _settings;

    private readonly object _sync = new();
    private readonly object _modeSync = new(); // Held while the work mode changes. Taken before _sync.
    private CancellationTokenSource? _idleCts;
    private CancellationTokenSource? _lifecycleCts; // 重连扫描 / 启动动作等待
    private CancellationTokenSource? _panelReconnectCts; // Low-resource mode: the open Panel has no device.
    private long _lastHandledReconnectEpoch = -1;
    private bool _startupActionsDone;   // 本进程周期内初始启动动作只执行一次
    // Fast mode: startup actions are still owed because the device has not come online since launch.
    private volatile bool _reconnectPendingInitial;
    // Fast mode: the last connection that was lost. Whoever makes the next one, it counts as a reconnect.
    private long _lostEpoch = -1;
    // The switches as they were before sleep or a dropout, and the connection that follows the one lost to it.
    private DeviceCoordinator.SwitchStateSnapshot? _beforeLoss;
    private long _restoreEpoch = -1;
    private long _actionsEpoch = -1; // The connection whose automatic actions are still running, including repeats.

    // Pauses before repeating automatic actions that the device did not accept.
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    /// <summary>The mode in effect. A new one is saved first and then takes effect in one step, see <see cref="ApplyPersistedMode"/>.</summary>
    public WorkMode CurrentMode => _mode;
    private volatile WorkMode _mode;

    public WorkModeManager(DeviceCoordinator coordinator, SettingsStore settings)
    {
        _coordinator = coordinator;
        _settings = settings;
        _mode = settings.Current.Mode;
        _coordinator.Connected += OnConnected;
        _coordinator.Disconnected += OnDisconnected;
        _coordinator.ConnectionLost += OnConnectionLost;
        _coordinator.CommandCompleted += OnCommandCompleted;
    }

    /// <summary>启动(Windows 登录或手动):读取配置,决定是否执行启动自动动作。</summary>
    public void Start()
    {
        lock (_modeSync) // The Panel can already be connected.
        {
            var s = _settings.Current;
            _mode = s.Mode;
            bool hasStartupAction = s.Startup.Enable48V || s.Startup.EnableEFX;

            if (_mode == WorkMode.FastConnection)
            {
                // 快速连接模式:持续保持连接;启动动作在首次建连后执行。
                _reconnectPendingInitial = true;
                StartFastConnectionDiscovery();
            }
            else
            {
                // 低占用模式:仅在有启动动作时按需连接执行。
                if (hasStartupAction)
                    RunStartupActionsWithRetry();
            }
        }
    }

    // ── 启动自动动作 ────────────────────────────────────────

    /// <summary>低占用模式:带 5 分钟窗口与 2 秒重试的启动自动动作。</summary>
    private void RunStartupActionsWithRetry()
    {
        var ct = RestartLifecycle();
        Task.Run(async () =>
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(5);
            while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                var c = await _coordinator.EnsureConnectedAsync(ActionSource.Startup, TimeSpan.FromSeconds(10));
                if (c.Success)
                {
                    await ExecuteStartupActionsOnceAsync(ActionSource.Startup, ct);
                    return;
                }
                try { await Task.Delay(2000, ct); } catch { return; }
            }
            Logging.Logger.Warn("Auto", "启动自动动作等待设备超时(5 分钟)");
        });
    }

    /// <summary>执行已启用的启动动作(每个进程周期仅一次;48V 需授权)。</summary>
    private async Task ExecuteStartupActionsOnceAsync(ActionSource source, CancellationToken ct)
    {
        if (_startupActionsDone && source == ActionSource.Startup) return;
        if (source == ActionSource.Startup) _startupActionsDone = true;
        await ExecuteStartupActionsAsync(source, ct);
    }

    /// <summary>
    /// Runs the automatic actions and repeats them a few times if the device did not accept them. Stops when the
    /// connection changes, because a new one has its own actions, or when the work mode changes (ct).
    /// </summary>
    private async Task ExecuteStartupActionsAsync(ActionSource source, CancellationToken ct, DeviceCoordinator.SwitchStateSnapshot? beforeLoss = null)
    {
        long epoch = _coordinator.ConnectEpoch;
        Volatile.Write(ref _actionsEpoch, epoch);
        try
        {
            for (int attempt = 0; !ct.IsCancellationRequested; attempt++)
            {
                if (await TryStartupActionsAsync(source, beforeLoss)) return;
                if (attempt == RetryDelays.Length)
                {
                    Logging.Logger.Warn("Auto", $"自动动作多次失败,不再重试 (source={source})");
                    return;
                }
                try { await Task.Delay(RetryDelays[attempt], ct); } catch (OperationCanceledException) { return; }
                if (!_coordinator.IsConnected || _coordinator.ConnectEpoch != epoch) return;
            }
        }
        finally { Interlocked.CompareExchange(ref _actionsEpoch, -1, epoch); }
    }

    /// <summary>核心:读取当前状态,对未开启且已授权的目标写入 1 并验证回包。</summary>
    /// <returns>False if a write failed and is worth repeating.</returns>
    private async Task<bool> TryStartupActionsAsync(ActionSource source, DeviceCoordinator.SwitchStateSnapshot? beforeLoss)
    {
        static bool Settled(CommandResult r) => r.Success || r.ErrorCode == "user_changed";
        bool settled = true;
        var s = _settings.Current.Startup;
        var session = _coordinator.Session;
        if (session == null || !_coordinator.IsConnected)
        {
            Logging.Logger.Warn("Auto", $"执行启动动作时未连接 (source={source})");
            return true;
        }

        // EFX
        if (s.EnableEFX)
        {
            if (beforeLoss?.Efx == 0)
                Logging.Logger.Info("Auto", "EFX 在休眠或掉线前已关闭,恢复后不自动开启");
            else if (session.Global.Efx == 1)
                Logging.Logger.Info("Auto", $"EFX 已开启,跳过 (source={source})");
            else
            {
                var r = await _coordinator.SetParameterAsync(Protocol.Commands.CommandAddress.Efx, 1, source);
                Logging.Logger.Info("Auto", $"EFX 自动开启 (source={source}) → {(r.Success ? "成功" : r.ErrorCode)}");
                settled &= Settled(r);
            }
        }

        // 48V(需授权)
        if (s.Enable48V)
        {
            if (!s.PhantomPowerConsent)
                Logging.Logger.Warn("Auto", $"48V 自动开启已启用但未获用户授权,跳过 (source={source})");
            else if (beforeLoss?.Phantom48V == 0)
                Logging.Logger.Info("Auto", "48V 在休眠或掉线前已关闭,恢复后不自动开启");
            else if (session.Global.Phantom48V == 1)
                Logging.Logger.Info("Auto", $"48V 已开启,跳过 (source={source})");
            else
            {
                var r = await _coordinator.SetParameterAsync(Protocol.Commands.CommandAddress.Phantom48V, 1, source);
                Logging.Logger.Info("Auto", $"48V 自动开启 (source={source}) → {(r.Success ? "成功" : r.ErrorCode)}");
                settled &= Settled(r);
            }
        }
        return settled;
    }

    // ── 快速连接模式发现 / 重连 ─────────────────────────────

    private void StartFastConnectionDiscovery()
    {
        var ct = RestartLifecycle();
        Task.Run(async () =>
        {
            // 初始:尝试连接;成功则执行启动动作(计入启动窗口)。
            var c = await _coordinator.EnsureConnectedAsync(ActionSource.Startup, TimeSpan.FromSeconds(10));
            if (c.Success)
            {
                _reconnectPendingInitial = false;
                // Not awaited: repeating a failed action must not hold up the monitor loop.
                _ = ExecuteStartupActionsOnceAsync(ActionSource.Startup, ct);
            }
            // 进入持续监控(重连循环由 OnDisconnected 驱动 + 低频扫描)。
            _ = MonitorLoopAsync(ct);
        });
    }

    /// <summary>Fast-connection mode: rescan every 2s after a disconnect and reconnect when the device is found, backing off up to 30s on repeated failures.</summary>
    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        var backoff = new ReconnectBackoff();
        while (!ct.IsCancellationRequested && CurrentMode == WorkMode.FastConnection)
        {
            try { await Task.Delay(2000, ct); } catch { return; }
            if (CurrentMode != WorkMode.FastConnection) return;

            // 存活检测:已连接但端口已从系统消失 = 物理拔出(WinMM 不主动通知 SysEx 端口消失)。
            // 先走正常断开流程(SetState + Disconnected 事件),再由下方重连逻辑接管。
            if (_coordinator.IsConnected && !_coordinator.IsConnectionAlive())
            {
                Logging.Logger.Info("Device", "快速连接模式:检测到设备端口消失,断开并重连");
                Volatile.Write(ref _lostEpoch, _coordinator.ConnectEpoch);
                await _coordinator.DisconnectAsync("设备端口消失");
            }
            // The device can also drop out and return between two of these checks. That leaves the ports listed
            // but the connection dead, so make sure it still works and replace it if not.
            if (_coordinator.IsConnected)
                await _coordinator.EnsureConnectedAsync(ActionSource.DeviceReconnect, TimeSpan.FromSeconds(10));

            if (_coordinator.IsConnected)
            {
                backoff.Reset();
                // The Panel or a manual command may have made this connection instead of this loop.
                long lost = Volatile.Read(ref _lostEpoch);
                if (_reconnectPendingInitial || (lost >= 0 && _coordinator.ConnectEpoch > lost)) OnReconnected(ct);
            }
            else if (await TryReconnectAsync(backoff, ActionSource.DeviceReconnect)) OnReconnected(ct);
        }
    }

    /// <summary>Connects if the device is back and the backoff allows another attempt.</summary>
    private async Task<bool> TryReconnectAsync(ReconnectBackoff backoff, ActionSource source)
    {
        if (_coordinator.HasPendingWork) return false;
        // 检查端口是否还在(端口消失 = 设备掉线);若掉线则重连。
        if (!_coordinator.IsDevicePresent())
        {
            backoff.Reset(); // A replugged device should be tried immediately.
            return false;
        }
        if (_coordinator.State != ConnectionState.Disconnected || !backoff.CanAttempt(Environment.TickCount64)) return false;

        Logging.Logger.Info("Device", "检测到设备,尝试重连");
        var c = await _coordinator.EnsureConnectedAsync(source, TimeSpan.FromSeconds(10));
        if (c.Success)
        {
            backoff.Reset();
            return true;
        }
        long delayMs = backoff.RecordFailure(Environment.TickCount64);
        Logging.Logger.Info("Device", $"重连失败,{delayMs / 1000} 秒后重试");
        return false;
    }

    /// <summary>A command or a check found the connection dead. Often it is replaced right away.</summary>
    private void OnConnectionLost(long epoch)
    {
        if (CurrentMode == WorkMode.FastConnection)
        {
            // This may have been a short dropout, so the next connection must not turn on more than was on before.
            var switches = _coordinator.GetSwitchStates();
            // If it died before its own automatic actions were done, the next connection still owes them, with the
            // same limits as before. Otherwise a second dropout would make 48V stay off.
            long lost = Volatile.Read(ref _lostEpoch);
            if (Volatile.Read(ref _actionsEpoch) == epoch
                || (lost >= 0 && epoch > lost && Volatile.Read(ref _lastHandledReconnectEpoch) != epoch))
            {
                DeviceCoordinator.SwitchStateSnapshot? limits;
                lock (_sync) limits = epoch == _restoreEpoch ? _beforeLoss : null;
                if (!_coordinator.WasSetByUser(Protocol.Commands.CommandAddress.Efx)) switches.Efx = limits?.Efx ?? 1;
                if (!_coordinator.WasSetByUser(Protocol.Commands.CommandAddress.Phantom48V)) switches.Phantom48V = limits?.Phantom48V ?? 1;
            }
            RememberSwitches(epoch, switches);
            Volatile.Write(ref _lostEpoch, epoch); // The monitor loop does the rest.
        }
        else if (_coordinator.PanelOpen) StartPanelReconnect();
    }

    /// <summary>
    /// Low-resource mode: without a connection the Panel's controls are disabled, so no command would ever open a
    /// new one. Looks for the device until there is a connection. Automatic actions do not apply in this mode.
    /// </summary>
    private void StartPanelReconnect()
    {
        CancellationToken ct;
        lock (_sync)
        {
            CancelPanelReconnect();
            _panelReconnectCts = new CancellationTokenSource();
            ct = _panelReconnectCts.Token;
        }
        _ = Task.Run(async () =>
        {
            var backoff = new ReconnectBackoff();
            while (true)
            {
                try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { return; }
                // The Panel can be closed at the very moment this is started, too early to cancel it.
                if (!_coordinator.PanelOpen || _coordinator.IsConnected || await TryReconnectAsync(backoff, ActionSource.ManualPanel)) return;
            }
        });
    }

    private void CancelPanelReconnect()
    {
        lock (_sync)
        {
            _panelReconnectCts?.Cancel();
            _panelReconnectCts?.Dispose();
            _panelReconnectCts = null;
        }
    }

    /// <summary>可信「离线→在线」转换后的处理:状态同步已在握手内完成;按需执行重连自动动作。</summary>
    private void OnReconnected(CancellationToken ct)
    {
        var s = _settings.Current;
        long epoch = _coordinator.ConnectEpoch;

        // 每个「设备上线事件」最多执行一次自动动作。
        if (epoch == _lastHandledReconnectEpoch) return;
        Volatile.Write(ref _lastHandledReconnectEpoch, epoch);

        // First time online since launch: the initial connection failed, so startup actions have not run yet.
        if (_reconnectPendingInitial)
        {
            _reconnectPendingInitial = false;
            Logging.Logger.Info("Auto", $"设备首次上线(epoch={epoch}),执行启动自动动作");
            _ = ExecuteStartupActionsOnceAsync(ActionSource.Startup, ct);
            return;
        }

        if (s.Mode == WorkMode.FastConnection && s.Startup.ReapplyOnReconnect)
        {
            Logging.Logger.Info("Auto", $"设备重连(epoch={epoch}),执行重连自动动作");
            DeviceCoordinator.SwitchStateSnapshot? beforeLoss;
            lock (_sync) beforeLoss = epoch == _restoreEpoch ? _beforeLoss : null;
            _ = ExecuteStartupActionsAsync(ActionSource.DeviceReconnect, ct, beforeLoss);
        }
        else
        {
            Logging.Logger.Info("Auto", $"设备重连(epoch={epoch}),重连自动动作已关闭,仅恢复连接与状态");
        }
    }

    // ── 系统休眠 / 唤醒 ─────────────────────────────────────

    /// <summary>
    /// Remembers which switches are on. The device can lose power during sleep, so the automatic actions may
    /// restore them after waking up, but waking up alone must never turn on 48V that the user had switched off.
    /// </summary>
    public void NotifySystemSuspending()
    {
        if (_coordinator.IsConnected) RememberSwitches(_coordinator.ConnectEpoch, _coordinator.GetSwitchStates());
    }

    /// <summary>The connection after this one may only restore the switches that are on in the snapshot.</summary>
    private void RememberSwitches(long epoch, DeviceCoordinator.SwitchStateSnapshot switches)
    {
        lock (_sync)
        {
            _beforeLoss = switches;
            _restoreEpoch = epoch + 1;
        }
    }

    /// <summary>Fast mode: drops the connection, whose MIDI handles may be dead, so the monitor loop opens a new one.</summary>
    public void NotifySystemResumed()
    {
        if (CurrentMode != WorkMode.FastConnection || !_coordinator.IsConnected) return;
        NotifySystemSuspending(); // Windows can go to sleep without announcing it.
        Volatile.Write(ref _lostEpoch, _coordinator.ConnectEpoch);
        _ = _coordinator.DisconnectAsync("系统唤醒后重评估");
    }

    private void OnConnected() { /* 状态已由握手同步 */ }

    private void OnDisconnected()
    {
        // 快速连接模式下的物理掉线:MonitorLoop 负责重新发现。
        // 此处无需动作,仅确保不会误判为「重连事件」。
    }

    // ── 60 秒空闲释放(低占用模式)──────────────────────────

    private void OnCommandCompleted()
    {
        if (CurrentMode != WorkMode.LowResource) return;
        ScheduleIdleDisconnect();
    }

    /// <summary>重置并开始空闲倒计时。</summary>
    public void ScheduleIdleDisconnect()
    {
        if (CurrentMode != WorkMode.LowResource) return;
        CancellationToken ct;
        // In one step: the end of a command and the reply to it restart the timer at nearly the same moment, on
        // different threads. In between, one could dispose the other's timer or leave it running.
        lock (_sync)
        {
            CancelIdle();
            _idleCts = new CancellationTokenSource();
            ct = _idleCts.Token;
        }
        _ = IdleCountdownAsync(IdleDelay(_settings.Current.IdleDisconnectSeconds), ct);
    }

    /// <summary>
    /// The idle time to use for a value from settings.json: 5 seconds to one day. Task.Delay throws
    /// for more than about 49 days, and the port would then never be released.
    /// </summary>
    internal static TimeSpan IdleDelay(int seconds) => TimeSpan.FromSeconds(Math.Clamp(seconds, AppSettings.MinIdleSeconds, AppSettings.MaxIdleSeconds));

    private async Task IdleCountdownAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            // 复查:仍有命令、Panel 打开、模式已切换、或已断开则放弃。
            if (ct.IsCancellationRequested) return;
            if (CurrentMode != WorkMode.LowResource) return;
            if (_coordinator.PanelOpen) { ScheduleIdleDisconnect(); return; }
            if (_coordinator.HasPendingWork) { ScheduleIdleDisconnect(); return; }
            if (!_coordinator.IsConnected) return; // 已释放,避免重复断开
            Logging.Logger.Info("Device", "低占用模式空闲超时,释放 MIDI 端口");
            await _coordinator.DisconnectAsync("低占用模式空闲超时");
        }
        catch (OperationCanceledException) { }
    }

    private void CancelIdle()
    {
        lock (_sync)
        {
            _idleCts?.Cancel();
            _idleCts?.Dispose();
            _idleCts = null;
        }
    }

    /// <summary>Ends what the last start or mode change began, and returns the token for what follows.</summary>
    private CancellationToken RestartLifecycle()
    {
        lock (_sync)
        {
            CancelLifecycle();
            _lifecycleCts = new CancellationTokenSource();
            return _lifecycleCts.Token;
        }
    }

    private void CancelLifecycle()
    {
        lock (_sync)
        {
            _lifecycleCts?.Cancel();
            _lifecycleCts?.Dispose();
            _lifecycleCts = null;
        }
    }

    // ── 模式切换 ────────────────────────────────────────────

    /// <summary>动态切换工作模式(见 5.5),不丢命令,不触发自动动作。配置保存失败时返回 false,模式不变。</summary>
    public bool TrySetMode(WorkMode mode, out string? error)
    {
        error = null;
        if (_settings.Current.Mode != mode && !_settings.TryApplyUpdate(s => s.Mode = mode, out error)) return false;
        ApplyPersistedMode();
        return true;
    }

    /// <summary>
    /// 完整设置事务保存成功后调用，只更新运行时，不重复保存。
    /// The tray menu and the Panel can change the mode at the same moment. Whoever comes last here finds the mode that
    /// was saved last, so it is also the one that stays in effect.
    /// </summary>
    public void ApplyPersistedMode()
    {
        lock (_modeSync)
        {
            var (old, mode) = (_mode, _settings.Current.Mode);
            if (old == mode) return;
            _mode = mode;
            Logging.Logger.Info("Mode", $"工作模式切换: {old} → {mode}");
            // Switching modes must never trigger automatic actions, including startup actions still owed.
            _reconnectPendingInitial = false;
            Volatile.Write(ref _lostEpoch, -1);
            CancelPanelReconnect();

            if (mode == WorkMode.FastConnection)
            {
                CancelIdle();
                // 不执行自动动作;仅建立/保持连接并启用断线恢复。
                RestartFastMonitor();
            }
            else // → 低占用
            {
                CancelLifecycle();
                // 不立即中断正在执行的命令;若无 Panel 且无命令则开始空闲倒计时。
                if (!_coordinator.PanelOpen)
                    ScheduleIdleDisconnect();
                else StartPanelReconnect(); // The monitor loop may still have been looking for the device.
            }
        }
    }

    private void RestartFastMonitor()
    {
        var ct = RestartLifecycle();
        Task.Run(async () =>
        {
            await _coordinator.EnsureConnectedAsync(ActionSource.ManualTray, TimeSpan.FromSeconds(10));
            if (ct.IsCancellationRequested) return;
            // The old connection may have died before the switch and been noticed only now.
            Volatile.Write(ref _lostEpoch, -1);
            await MonitorLoopAsync(ct);
        });
    }

    /// <summary>Panel 打开:取消空闲断开。</summary>
    public void NotifyPanelOpened()
    {
        _coordinator.PanelOpen = true;
        CancelIdle();
        // 确保连接以便 Panel 同步(作为独立 op,不在工作线程内嵌套入队)。
        // The values from an earlier connection may be hours old by now.
        _ = _coordinator.EnsureConnectedAsync(ActionSource.ManualPanel, TimeSpan.FromSeconds(10), readAgain: true);
        // The device may not be plugged in yet. In fast mode the monitor loop looks for it.
        if (CurrentMode == WorkMode.LowResource) StartPanelReconnect();
    }

    /// <summary>Panel 关闭:低占用模式开始空闲倒计时。</summary>
    public void NotifyPanelClosed()
    {
        _coordinator.PanelOpen = false;
        CancelPanelReconnect();
        if (CurrentMode == WorkMode.LowResource)
            ScheduleIdleDisconnect();
    }

    /// <summary>用户手动操作后调用:重置空闲计时(低占用模式)。</summary>
    public void NotifyUserActivity()
    {
        if (CurrentMode == WorkMode.LowResource)
            ScheduleIdleDisconnect();
    }

    public void Shutdown()
    {
        CancelIdle();
        CancelLifecycle();
        CancelPanelReconnect();
    }
}
