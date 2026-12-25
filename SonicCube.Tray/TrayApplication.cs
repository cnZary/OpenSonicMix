using SonicCube.Protocol.Commands;
using SonicCube.Tray.Device;
using SonicCube.Tray.Native;
using SonicCube.Tray.Settings;

namespace SonicCube.Tray;

/// <summary>
/// Win32 原生托盘窗口(见需求 4.2)。
/// 隐藏消息窗口 + 长期托盘图标 + 消息循环;左键打开面板,右键快速菜单;
/// 处理 Explorer 重启(TaskbarCreated)恢复图标、电源广播、设备变化通知。
/// 消息循环不被 MIDI 操作阻塞(所有设备操作走异步命令协调器)。
/// </summary>
internal sealed class TrayApplication : IDisposable
{
    private const uint WmTrayCallback = Win32.WM_USER + 1;
    private const uint WmIconOutdated = Win32.WM_USER + 2;
    private const uint TrayIconId = 1;
    private const int RetryTimerId = 1;
    private const uint RetryDelayMs = 2000;

    // 菜单命令 ID
    private const int Cmd48V = 1001;
    private const int CmdEfx = 1002;
    private const int CmdMonitor = 1003;
    private const int CmdOnAir = 1004;
    private const int CmdMasterMute = 1005;
    private const int CmdMono = 1006;
    private const int CmdModeLow = 1010;
    private const int CmdModeFast = 1011;
    private const int CmdOpenPanel = 1020;
    private const int CmdExit = 1021;

    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private int _iconSize;
    private TrayIconView? _iconView; // what _hIcon and the tooltip show
    private int _iconOutdated; // 1 while a WmIconOutdated is on its way
    private uint _taskbarCreatedMsg;
    private Win32.WndProcDelegate? _wndProc; // 保持委托存活
    private readonly TrayIconKeeper _icon;
    private readonly TrayIconInput _iconInput = new();
    private bool _showLoadWarning;

    private readonly DeviceCoordinator _coordinator;
    private readonly WorkModeManager _modeManager;
    private readonly SettingsStore _settings;
    private readonly Ipc.IpcServer _ipc;

    public TrayApplication(DeviceCoordinator coordinator, WorkModeManager modeManager, SettingsStore settings, Ipc.IpcServer ipc)
    {
        _coordinator = coordinator;
        _modeManager = modeManager;
        _settings = settings;
        _ipc = ipc;
        _icon = new TrayIconKeeper(NotifyIcon);
        _showLoadWarning = settings.LoadWarning is not null;
    }

    public unsafe int Run()
    {
        _taskbarCreatedMsg = Win32.RegisterWindowMessage("TaskbarCreated");

        _wndProc = WndProc;
        IntPtr hInstance = Win32.GetModuleHandle(null);
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
            lpfnWndProc = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = AllocString("SonicCubeTrayWnd"),
        };
        Win32.RegisterClassEx(&wc);

        _hwnd = Win32.CreateHiddenWindow("SonicCubeTrayWnd", "SonicCubeTray", hInstance);

        _coordinator.DeviceMessage += (address, _) =>
        {
            if (CommandAddress.TypeOf(address) is CommandAddress.Preset or CommandAddress.Send or CommandAddress.VolumePot or CommandAddress.MuteSwitch)
                QueueIconUpdate();
        };
        _coordinator.StateChanged += _ => QueueIconUpdate();
        _settings.Changed += _ => QueueIconUpdate();
        AddTrayIcon();

        // 消息循环
        Win32.MSG msg;
        int r;
        while ((r = Win32.GetMessage(&msg, IntPtr.Zero, 0, 0)) != 0)
        {
            if (r == -1) break;
            Win32.TranslateMessage(&msg);
            Win32.DispatchMessage(&msg);
        }
        return 0;
    }

    private static IntPtr AllocString(string s)
    {
        var ptr = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(s);
        _allocated.Add(ptr);
        return ptr;
    }
    private static readonly List<IntPtr> _allocated = new();

    /// <summary>Called on any thread. Several changes in a row lead to one update.</summary>
    private void QueueIconUpdate()
    {
        if (Interlocked.Exchange(ref _iconOutdated, 1) == 0 && !Win32.PostMessage(_hwnd, WmIconOutdated, IntPtr.Zero, IntPtr.Zero))
            Volatile.Write(ref _iconOutdated, 0);
    }

    /// <summary>Draws the icon again if it has to look different, for example at another display scaling.</summary>
    /// <returns>Whether the icon or its text has changed.</returns>
    private bool RefreshIcon()
    {
        var settings = _settings.Current;
        var state = _coordinator.GetSwitchStates().HasData ? _coordinator.GetStateSnapshot() : null;
        var view = TrayIconView.Create(settings.TrayIcon, state, settings.Mode == WorkMode.FastConnection, Localization.TrayStrings.Language);
        int size = Win32.GetTrayIconSize();
        if (view == _iconView && size == _iconSize) return false;
        if (_hIcon == IntPtr.Zero || size != _iconSize || view.Knob != _iconView?.Knob)
        {
            IntPtr old = _hIcon;
            _hIcon = view.Knob is { } knob ? KnobIcon.Create(knob, size) : IntPtr.Zero;
            if (_hIcon == IntPtr.Zero) _hIcon = Win32.LoadImage(Win32.GetModuleHandle(null), Win32.IDI_APPLICATION, Win32.IMAGE_ICON, size, size, 0);
            if (_hIcon == IntPtr.Zero) _hIcon = Win32.CopyIcon(Win32.LoadIcon(IntPtr.Zero, Win32.IDI_APPLICATION));
            if (old != IntPtr.Zero) Win32.DestroyIcon(old); // The taskbar has its own copy.
        }
        (_iconView, _iconSize) = (view, size);
        return true;
    }

    private void AddTrayIcon()
    {
        RefreshIcon();
        if (!_icon.Add())
        {
            Win32.SetTimer(_hwnd, RetryTimerId, RetryDelayMs, IntPtr.Zero);
            return;
        }
        Win32.KillTimer(_hwnd, RetryTimerId);
        _iconInput.SendsContextMenu = _icon.HasVersion4;
        if (!_showLoadWarning) return;
        _showLoadWarning = false; // A notification needs the icon, so it had to wait until now.
        ShowBalloon(S(Localization.TrayStrings.Key.SettingsReset), S(Localization.TrayStrings.Key.SettingsResetHint));
    }

    private unsafe bool NotifyIcon(uint message)
    {
        var nid = BuildNotifyIcon();
        if (message == Win32.NIM_SETVERSION) nid.uVersion = Win32.NOTIFYICON_VERSION_4;
        return Win32.Shell_NotifyIcon(message, &nid);
    }

    private Win32.NOTIFYICONDATAW BuildNotifyIcon()
    {
        var nid = new Win32.NOTIFYICONDATAW
        {
            cbSize = NotifyIconDataSize,
            hWnd = _hwnd,
            uID = TrayIconId,
            // Version 4 hides the standard tooltip unless NIF_SHOWTIP asks for it.
            uFlags = Win32.NIF_MESSAGE | Win32.NIF_ICON | Win32.NIF_TIP | Win32.NIF_SHOWTIP,
            uCallbackMessage = WmTrayCallback,
            hIcon = _hIcon,
        };
        SetTipText(ref nid, _iconView?.Tip ?? "");
        return nid;
    }

    private static unsafe readonly uint NotifyIconDataSize = (uint)sizeof(Win32.NOTIFYICONDATAW);

    private static unsafe void SetTipText(ref Win32.NOTIFYICONDATAW nid, string tip)
    {
        Win32.NOTIFYICONDATAW* p = (Win32.NOTIFYICONDATAW*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref nid);
        int n = Math.Min(tip.Length, 127);
        for (int i = 0; i < n; i++) p->szTip[i] = tip[i];
        p->szTip[n] = '\0';
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == _taskbarCreatedMsg)
        {
            // Explorer 重启:恢复托盘图标。Windows also sends this when the display scaling changes.
            AddTrayIcon();
            return IntPtr.Zero;
        }

        switch (msg)
        {
            case WmTrayCallback:
                HandleTrayCallback(wParam, lParam);
                return IntPtr.Zero;

            case WmIconOutdated:
                Volatile.Write(ref _iconOutdated, 0); // First: a change from now on needs another message.
                if (RefreshIcon()) _icon.Update();
                return IntPtr.Zero;

            case Win32.WM_TIMER when wParam == RetryTimerId:
                AddTrayIcon();
                return IntPtr.Zero;

            case Win32.WM_COMMAND:
                HandleCommand(wParam.ToInt32() & 0xFFFF, _coordinator.GetSwitchStates());
                return IntPtr.Zero;

            case Win32.WM_POWERBROADCAST:
                HandlePowerBroadcast(wParam);
                return (IntPtr)1; // TRUE

            case Win32.WM_DEVICECHANGE:
                // 设备变化:快速连接模式的重连由 MonitorLoop 低频扫描兜底;
                // 此处仅记录,避免在消息循环里做重活。
                Logging.Logger.Debug("Tray", $"WM_DEVICECHANGE wParam=0x{wParam.ToInt64():X}");
                return (IntPtr)1;

            case Win32.WM_DESTROY:
                _icon.Remove();
                Win32.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Win32.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void HandleTrayCallback(IntPtr wParam, IntPtr lParam)
    {
        uint message = (uint)(lParam.ToInt64() & 0xFFFF);
        uint doubleClickTime = Win32.GetDoubleClickTime();
        switch (_iconInput.Read(message, Environment.TickCount64, doubleClickTime))
        {
            case TrayIconAction.OpenPanel:
                OpenPanel();
                _iconInput.IgnoreClicks(Environment.TickCount64, doubleClickTime);
                break;
            case TrayIconAction.ShowMenu:
                Win32.GetCursorPos(out var mouse);
                ShowContextMenu(_iconInput.GetMenuPosition(wParam, mouse));
                break;
        }
    }

    // ── 快速菜单 ────────────────────────────────────────────

    private void ShowContextMenu(Win32.POINT position)
    {
        var menu = Win32.CreatePopupMenu();

        // 六个快速开关:已连接=实时勾选;低占用空闲=断开前最后状态;未连接过=全不勾。
        var sw = _coordinator.GetSwitchStates();
        void AddSwitch(int cmdId, Localization.TrayStrings.Key key, QuickSwitch quickSwitch)
        {
            uint flags = Win32.MF_STRING;
            if (sw.IsOn(quickSwitch))
                flags |= (uint)Win32.MF_CHECKED;
            else
                flags |= (uint)Win32.MF_UNCHECKED;
            Win32.AppendMenu(menu, flags, (IntPtr)cmdId, S(key));
        }
        AddSwitch(Cmd48V, Localization.TrayStrings.Key.Switch48V, QuickSwitch.Phantom48V);
        AddSwitch(CmdEfx, Localization.TrayStrings.Key.SwitchEFX, QuickSwitch.Efx);
        AddSwitch(CmdMonitor, Localization.TrayStrings.Key.SwitchMonitor, QuickSwitch.Monitor);
        AddSwitch(CmdOnAir, Localization.TrayStrings.Key.SwitchOnAir, QuickSwitch.OnAir);
        AddSwitch(CmdMasterMute, Localization.TrayStrings.Key.SwitchMasterMute, QuickSwitch.MasterMute);
        AddSwitch(CmdMono, Localization.TrayStrings.Key.SwitchMono, QuickSwitch.Mono);
        Win32.AppendMenu(menu, Win32.MF_SEPARATOR, IntPtr.Zero, null);

        // 工作模式子菜单(单选)。
        var modeMenu = Win32.CreatePopupMenu();
        var mode = _modeManager.CurrentMode;
        uint lowFlags = Win32.MF_STRING | (uint)(mode == WorkMode.LowResource ? Win32.MF_CHECKED : Win32.MF_UNCHECKED);
        uint fastFlags = Win32.MF_STRING | (uint)(mode == WorkMode.FastConnection ? Win32.MF_CHECKED : Win32.MF_UNCHECKED);
        Win32.AppendMenu(modeMenu, lowFlags | Win32.MF_RADIOCHECK, (IntPtr)CmdModeLow, S(Localization.TrayStrings.Key.ModeLowResource));
        Win32.AppendMenu(modeMenu, fastFlags | Win32.MF_RADIOCHECK, (IntPtr)CmdModeFast, S(Localization.TrayStrings.Key.ModeFastConnection));
        Win32.AppendMenu(menu, Win32.MF_STRING | Win32.MF_POPUP, modeMenu, S(Localization.TrayStrings.Key.WorkMode));
        Win32.AppendMenu(menu, Win32.MF_SEPARATOR, IntPtr.Zero, null);

        Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdOpenPanel, S(Localization.TrayStrings.Key.OpenPanel));
        Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdExit, S(Localization.TrayStrings.Key.Exit));

        // 菜单需要前台窗口才能正确收回焦点。
        Win32.SetForegroundWindow(_hwnd);
        int cmd = Win32.TrackPopupMenuEx(menu,
            Win32.TPM_RETURNCMD | Win32.TPM_NONOTIFY | Win32.TPM_RIGHTBUTTON | Win32.TPM_BOTTOMALIGN,
            position.x, position.y, _hwnd, IntPtr.Zero);
        Win32.DestroyMenu(menu);
        Win32.PostMessage(_hwnd, Win32.WM_NULL, IntPtr.Zero, IntPtr.Zero);

        if (cmd != 0) HandleCommand(cmd, sw);
    }

    private static string S(Localization.TrayStrings.Key k) => Localization.TrayStrings.Get(k);

    private void HandleCommand(int cmd, DeviceCoordinator.SwitchStateSnapshot shown)
    {
        switch (cmd)
        {
            case Cmd48V: ToggleSwitch(QuickSwitch.Phantom48V, shown); break;
            case CmdEfx: ToggleSwitch(QuickSwitch.Efx, shown); break;
            case CmdMonitor: ToggleSwitch(QuickSwitch.Monitor, shown); break;
            case CmdOnAir: ToggleSwitch(QuickSwitch.OnAir, shown); break;
            case CmdMasterMute: ToggleSwitch(QuickSwitch.MasterMute, shown); break;
            case CmdMono: ToggleSwitch(QuickSwitch.Mono, shown); break;
            case CmdModeLow: ChangeMode(WorkMode.LowResource); break;
            case CmdModeFast: ChangeMode(WorkMode.FastConnection); break;
            case CmdOpenPanel: OpenPanel(); break;
            case CmdExit: RequestExit(); break;
        }
    }

    /// <summary>快速开关:立即响应菜单,操作进异步队列,失败给通知。</summary>
    private void ToggleSwitch(QuickSwitch sw, DeviceCoordinator.SwitchStateSnapshot shown)
    {
        bool on = !shown.IsOn(sw); // The user wants the opposite of what the menu showed.
        _ = Task.Run(async () =>
        {
            var r = await _coordinator.SetSwitchAsync(sw, on, ActionSource.ManualTray);
            _modeManager.NotifyUserActivity();
            if (r.Success) return;
            Logging.Logger.Warn("Tray", $"{sw} 切换失败: {r.ErrorCode} {r.ErrorDetail}");
            if (r.ErrorCode is not ("busy" or "shutdown"))
                ShowBalloon(S(Localization.TrayStrings.Key.ErrToggleFailed), S(Localization.TrayStrings.ErrorMessage(r.ErrorCode)));
        });
    }

    private void ChangeMode(WorkMode mode)
    {
        // The reason is already in the log.
        if (!_modeManager.TrySetMode(mode, out _))
            ShowBalloon(S(Localization.TrayStrings.Key.ErrModeNotChanged), S(Localization.TrayStrings.Key.ErrSaveSettings));
    }

    private unsafe void ShowBalloon(string title, string body)
    {
        var nid = BuildNotifyIcon();
        nid.uFlags = Win32.NIF_INFO | Win32.NIF_SHOWTIP;
        Win32.NOTIFYICONDATAW* p = (Win32.NOTIFYICONDATAW*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref nid);
        int tn = Math.Min(title.Length, 63);
        for (int i = 0; i < tn; i++) p->szInfoTitle[i] = title[i];
        p->szInfoTitle[tn] = '\0';
        int bn = Math.Min(body.Length, 255);
        for (int i = 0; i < bn; i++) p->szInfo[i] = body[i];
        p->szInfo[bn] = '\0';
        nid.dwInfoFlags = 0x3; // NIIF_WARNING
        Win32.Shell_NotifyIcon(Win32.NIM_MODIFY, &nid);
    }

    // ── Panel 启动 ──────────────────────────────────────────

    private void OpenPanel()
    {
        if (PanelLauncher.Start(AppContext.BaseDirectory) is { } problem)
            ShowBalloon(S(Localization.TrayStrings.Key.ErrOpenPanel), S(problem));
    }

    private void HandlePowerBroadcast(IntPtr wParam)
    {
        int evt = wParam.ToInt32();
        switch (evt)
        {
            case Win32.PBT_APMSUSPEND:
                Logging.Logger.Info("Tray", "系统休眠");
                // 休眠:MIDI 句柄将失效,但不在此处做重活;唤醒时重评估。
                _modeManager.NotifySystemSuspending();
                break;
            // PBT_APMRESUMESUSPEND can follow for the same wake-up and must not disconnect a second time.
            case Win32.PBT_APMRESUMEAUTOMATIC:
                Logging.Logger.Info("Tray", "系统唤醒,重新评估设备连接");
                // 不能仅因唤醒就重开 48V;交给快速模式的重连状态机按可信离线→在线处理。
                _modeManager.NotifySystemResumed();
                break;
        }
    }

    private void RequestExit()
    {
        Logging.Logger.Info("Tray", "退出托盘");
        _modeManager.Shutdown();
        _ipc.Stop();
        _coordinator.Shutdown();
        _icon.Remove();
        Win32.DestroyWindow(_hwnd);
    }

    public void Dispose()
    {
        _icon.Remove();
        if (_hIcon != IntPtr.Zero) Win32.DestroyIcon(_hIcon);
        _hIcon = IntPtr.Zero;
        foreach (var p in _allocated)
            System.Runtime.InteropServices.Marshal.FreeHGlobal(p);
    }
}
