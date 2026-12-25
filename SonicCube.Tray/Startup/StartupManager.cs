using System.Runtime.Versioning;
using Microsoft.Win32;

namespace SonicCube.Tray.Startup;

/// <summary>
/// Windows 登录自启管理(见需求第十二节)。
/// HKCU\Software\Microsoft\Windows\CurrentVersion\Run,仅启动 Tray,不需要管理员权限。
/// Windows can turn the entry off without removing it, for example in Task Manager.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Task Manager and the Windows settings note here which entries they have turned off.
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "SonicCube.Tray";
    private readonly string _runKey;
    private readonly string _approvedKey;

    public StartupManager() : this(RunKey, ApprovedKey) { }

    /// <summary>Only for tests, which must not touch the real autostart entries.</summary>
    internal StartupManager(string runKey, string approvedKey) => (_runKey, _approvedKey) = (runKey, approvedKey);

    /// <summary>Whether the entry was turned off in Task Manager, so that Windows ignores it.</summary>
    public bool IsBlocked
    {
        get
        {
            try
            {
                // The first byte is 2 or 6 for entries that are on, and 3 or 7 for those that are off.
                return Read(_approvedKey).Value is byte[] { Length: > 0 } state && (state[0] & 1) != 0;
            }
            catch (Exception ex)
            {
                Logging.Logger.Warn("Startup", $"读取自启状态失败: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// Carries out the user's choice. Turning it on also removes a block set in Task Manager.
    /// </summary>
    /// <returns>Null if Windows refused, otherwise an action that restores what was there before.</returns>
    public Action? Change(bool enable)
    {
        try
        {
            var (run, block) = (Read(_runKey), Read(_approvedKey));
            bool unblock = enable && IsBlocked;
            void Undo()
            {
                Try(() => Write(_runKey, run));
                if (unblock) Try(() => Write(_approvedKey, block));
            }
            // First the block: if Windows refuses that, there is nothing to undo yet.
            if (unblock && !Try(() => Write(_approvedKey, default))) return null;
            if (!Try(() => WriteEntry(enable))) { Undo(); return null; }
            return Undo;
        }
        catch (Exception ex)
        {
            Logging.Logger.Error("Startup", $"设置自启失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 与实际 EXE 路径同步(路径加引号,处理 EXE 移动后的路径更新)。
    /// Not the user's choice, so a block set in Task Manager stays.
    /// </summary>
    public void Repair(bool enable)
    {
        Try(() => WriteEntry(enable));
        if (enable && IsBlocked) Logging.Logger.Info("Startup", "登录自启已在 Windows 任务管理器中被禁用");
    }

    private void WriteEntry(bool enable)
    {
        if (enable && string.IsNullOrEmpty(Environment.ProcessPath)) throw new InvalidOperationException("程序路径未知");
        if (Write(_runKey, enable ? ($"\"{Environment.ProcessPath}\"", RegistryValueKind.String) : default))
            Logging.Logger.Info("Startup", enable ? "已启用 Windows 登录自启" : "已禁用 Windows 登录自启");
    }

    private static bool Try(Action change)
    {
        try { change(); return true; }
        catch (Exception ex)
        {
            Logging.Logger.Error("Startup", $"设置自启失败: {ex.Message}");
            return false;
        }
    }

    private static (object? Value, RegistryValueKind Kind) Read(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        object? value = key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value is null ? default : (value, key!.GetValueKind(ValueName));
    }

    /// <summary>Sets the value, or removes it for null. Returns whether something had to be changed.</summary>
    private static bool Write(string path, (object? Value, RegistryValueKind Kind) wanted)
    {
        // Nothing to change: this also succeeds where Windows does not allow changes.
        if (Equals(Read(path).Value, wanted.Value)) return false;
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: true)
            ?? throw new InvalidOperationException($"无法打开注册表项 {path}");
        if (wanted.Value is null) key.DeleteValue(ValueName, throwOnMissingValue: false);
        else key.SetValue(ValueName, wanted.Value, wanted.Kind);
        return true;
    }
}
