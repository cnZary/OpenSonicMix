using System.Runtime.Versioning;
using SonicCube.Shared.Ipc;
using SonicCube.Tray.Startup;

namespace SonicCube.Tray.Settings;

/// <summary>Saves the settings that the Panel sends.</summary>
[SupportedOSPlatform("windows")]
public static class SettingsUpdate
{
    /// <summary>
    /// Changes only the fields that are set. If one of them is not valid, nothing is changed at all.
    /// "Start with Windows" also needs a registry entry: if Windows refuses to change it, nothing is
    /// saved, so the Panel never shows a setting that has no effect.
    /// </summary>
    /// <param name="autostartShown">What the Panel was last told about "Start with Windows".</param>
    /// <returns>Null once saved, otherwise the error code for the Panel.</returns>
    public static string? Apply(SettingsStore store, SettingsDto dto, StartupManager startup, bool autostartShown, out string? error)
    {
        var mode = WorkMode.LowResource;
        string? invalid =
            dto.WorkMode is not null && !AppSettings.TryParseMode(dto.WorkMode, out mode) ? $"workMode='{dto.WorkMode}'"
            : dto.Language is not (null or "auto" or "en-US" or "zh-CN") ? $"language='{dto.Language}'"
            : dto.IdleDisconnectSeconds is < AppSettings.MinIdleSeconds or > AppSettings.MaxIdleSeconds ? $"idleDisconnectSeconds={dto.IdleDisconnectSeconds}"
            : dto.TrayIcon is not null && TrayIconSource.Find(dto.TrayIcon) is null ? $"trayIcon='{dto.TrayIcon}'"
            : null;
        if (invalid is not null)
        {
            error = $"无效设置: {invalid}";
            Logging.Logger.Warn("Settings", error);
            return "bad_settings";
        }

        // Every save sends all fields. Only a value that differs from the one shown is the user's choice: an
        // unchanged one must not undo what was set in Task Manager since, or keep the others from being saved.
        bool? chosen = dto.StartWithWindows == autostartShown ? null : dto.StartWithWindows;
        Action? undo = null;
        if (chosen is { } enable && (undo = startup.Change(enable)) is null)
        {
            error = null; // The reason is already in the log.
            return "autostart";
        }

        bool saved = store.TryApplyUpdate(s =>
        {
            if (dto.Language != null) s.Language = dto.Language;
            if (chosen.HasValue) s.StartWithWindows = chosen.Value;
            if (dto.IdleDisconnectSeconds.HasValue) s.IdleDisconnectSeconds = dto.IdleDisconnectSeconds.Value;
            if (dto.Enable48V.HasValue) s.Startup.Enable48V = dto.Enable48V.Value;
            if (dto.EnableEFX.HasValue) s.Startup.EnableEFX = dto.EnableEFX.Value;
            if (dto.ReapplyOnReconnect.HasValue) s.Startup.ReapplyOnReconnect = dto.ReapplyOnReconnect.Value;
            if (dto.PhantomPowerConsent.HasValue) s.Startup.PhantomPowerConsent = dto.PhantomPowerConsent.Value;
            if (dto.AlwaysOnTop.HasValue) s.Panel.AlwaysOnTop = dto.AlwaysOnTop.Value;
            if (dto.TrayIcon != null) s.TrayIconValue = dto.TrayIcon;
            if (dto.WorkMode != null) s.Mode = mode;
        }, out error);
        if (!saved)
        {
            undo?.Invoke();
            return "settings_save";
        }
        // Repairs an entry that no longer matches, for example after settings.json was reset.
        if (chosen is null && dto.StartWithWindows.HasValue) startup.Repair(store.Current.StartWithWindows);
        return null;
    }
}
