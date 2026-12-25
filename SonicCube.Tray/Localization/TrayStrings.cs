namespace SonicCube.Tray.Localization;

/// <summary>
/// Tray 轻量本地化(NativeAOT 兼容,避免 resx 卫星程序集的 AOT/裁剪问题)。
/// Panel 使用 resx;Tray 菜单文案较少,用字典实现中英双语。
/// </summary>
public static class TrayStrings
{
    public enum Key
    {
        AppTitle,
        Switch48V, SwitchEFX, SwitchMonitor, SwitchOnAir, SwitchMasterMute, SwitchMono,
        WorkMode, ModeLowResource, ModeFastConnection,
        OpenPanel, Exit,
        ErrOpenFailed, ErrOpenFailedHint, ErrToggleFailed, ErrTimeout, ErrNotConnected,
        ErrNotFound, ErrVerify, ErrDevice, ErrOpenPanel, ErrPanelMissing, ErrPanelStart,
        ErrModeNotChanged, ErrSaveSettings,
        StartupActionsDone, ReconnectActionsDone,
        SettingsReset, SettingsResetHint,
        Send, Volume, Muted, NoStateYet,
    }

    private static readonly Dictionary<Key, (string Zh, string En)> Table = new()
    {
        [Key.AppTitle] = ("SonicCubePanel", "SonicCubePanel"),
        [Key.Switch48V] = ("48V", "48V"),
        [Key.SwitchEFX] = ("EFX", "EFX"),
        [Key.SwitchMonitor] = ("MONITOR", "MONITOR"),
        [Key.SwitchOnAir] = ("ONAIR", "ONAIR"),
        [Key.SwitchMasterMute] = ("总静音", "Master Mute"),
        [Key.SwitchMono] = ("MONO", "MONO"),
        [Key.WorkMode] = ("工作模式", "Work Mode"),
        [Key.ModeLowResource] = ("低占用模式", "Low Resource Mode"),
        [Key.ModeFastConnection] = ("快速连接模式", "Fast Connection Mode"),
        [Key.OpenPanel] = ("打开完整面板", "Open Full Panel"),
        [Key.Exit] = ("退出", "Exit"),
        [Key.ErrOpenFailed] = ("无法打开 MIDI 设备", "Cannot open MIDI device"),
        [Key.ErrOpenFailedHint] = ("端口可能被其它程序(如 Sonic Mix)占用,请检查后重试", "The port may be in use by another program (e.g. Sonic Mix)."),
        [Key.ErrToggleFailed] = ("开关切换失败", "Switch toggle failed"),
        [Key.ErrTimeout] = ("设备响应超时", "Device response timeout"),
        [Key.ErrNotConnected] = ("设备未连接", "Device not connected"),
        [Key.ErrNotFound] = ("未找到 Sonic Cube II，请检查 USB 连接后重试", "Sonic Cube II was not found. Check the USB connection and try again."),
        [Key.ErrVerify] = ("设备未确认本次更改", "The device did not confirm the change."),
        [Key.ErrDevice] = (@"与设备通信时出错，详细信息见 %AppData%\SonicCubePanel\logs 中的日志", @"Communication with the device failed. The log in %AppData%\SonicCubePanel\logs has the details."),
        [Key.ErrOpenPanel] = ("无法打开完整面板", "Cannot open the full panel"),
        [Key.ErrPanelMissing] = ("未找到 SonicCube.Panel.exe，请将它与 SonicCube.Tray.exe 放在同一文件夹中", "SonicCube.Panel.exe was not found. It must be in the same folder as SonicCube.Tray.exe."),
        [Key.ErrPanelStart] = (@"SonicCube.Panel.exe 启动失败，详细信息见 %AppData%\SonicCubePanel\logs 中的日志", @"SonicCube.Panel.exe could not be started. The log in %AppData%\SonicCubePanel\logs has the details."),
        [Key.ErrModeNotChanged] = ("工作模式未更改", "The work mode was not changed"),
        [Key.ErrSaveSettings] = (@"无法保存设置，详细信息见 %AppData%\SonicCubePanel\logs 中的日志", @"The settings could not be saved. The log in %AppData%\SonicCubePanel\logs has the details."),
        [Key.StartupActionsDone] = ("启动自动动作已执行", "Startup actions applied"),
        [Key.ReconnectActionsDone] = ("重连自动动作已执行", "Reconnect actions applied"),
        [Key.SettingsReset] = ("设置已恢复为默认值", "Settings were reset to defaults"),
        [Key.SettingsResetHint] = (@"无法读取 settings.json。原文件保留在 %AppData%\SonicCubePanel 中。", @"settings.json could not be read. The old file is kept in %AppData%\SonicCubePanel."),
        [Key.Send] = ("发送量", "Send"),
        [Key.Volume] = ("音量", "Volume"),
        [Key.Muted] = ("已静音", "muted"),
        [Key.NoStateYet] = ("尚未连接过设备", "Not connected to the device yet"),
    };

    /// <summary>当前界面语言(zh / en)。</summary>
    public static string Language { get; set; } = DetectSystem();

    /// <summary>
    /// Asks Windows for the display language. The Tray is built with InvariantGlobalization, which
    /// makes CultureInfo.CurrentUICulture the invariant culture regardless of the system language.
    /// </summary>
    public static string DetectSystem()
    {
        try { return FromLanguageId(GetUserDefaultUILanguage()); }
        catch { return "en"; }
    }

    // The low 10 bits hold the primary language; 0x04 (LANG_CHINESE) covers every Chinese variant.
    internal static string FromLanguageId(ushort languageId) => (languageId & 0x3FF) == 0x04 ? "zh" : "en";

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    /// <summary>根据配置语言解析实际语言("auto" 跟随系统)。</summary>
    public static string Resolve(string configured)
    {
        if (string.Equals(configured, "auto", StringComparison.OrdinalIgnoreCase)) return DetectSystem();
        if (configured.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return "zh";
        return "en";
    }

    public static string Get(Key key) => Get(key, Language);

    internal static string Get(Key key, string language)
    {
        var (zh, en) = Table[key];
        return language == "zh" ? zh : en;
    }

    /// <summary>Explains why a command failed. The detail text that comes with the code is not translated and belongs in the log.</summary>
    public static Key ErrorMessage(string? errorCode) => errorCode switch
    {
        "not_found" => Key.ErrNotFound,
        "open_failed" => Key.ErrOpenFailedHint,
        "timeout" => Key.ErrTimeout,
        "verify" => Key.ErrVerify,
        _ => Key.ErrDevice,
    };
}
