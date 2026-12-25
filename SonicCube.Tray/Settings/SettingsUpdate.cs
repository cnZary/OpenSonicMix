using SonicCube.Shared.Ipc;

namespace SonicCube.Tray.Settings;

/// <summary>Saves the settings that the Panel sends.</summary>
public static class SettingsUpdate
{
    /// <summary>
    /// Changes only the fields that are set. If one of them is not valid, nothing is changed at all.
    /// "Start with Windows" also needs a registry entry: if Windows refuses to change it, nothing is
    /// saved, so the Panel never shows a setting that has no effect.
    /// </summary>
    /// <param name="setAutostart">Adds or removes the registry entry and returns whether that worked.</param>
    /// <returns>Null once saved, otherwise the error code for the Panel.</returns>
    public static string? Apply(SettingsStore store, SettingsDto dto, Func<bool, bool> setAutostart, out string? error)
    {
        var mode = WorkMode.LowResource;
        string? invalid =
            dto.WorkMode is not null && !AppSettings.TryParseMode(dto.WorkMode, out mode) ? $"workMode='{dto.WorkMode}'"
            : dto.Language is not (null or "auto" or "en-US" or "zh-CN") ? $"language='{dto.Language}'"
            : dto.IdleDisconnectSeconds is < AppSettings.MinIdleSeconds or > AppSettings.MaxIdleSeconds ? $"idleDisconnectSeconds={dto.IdleDisconnectSeconds}"
            : null;
        if (invalid is not null)
        {
            error = $"无效设置: {invalid}";
            Logging.Logger.Warn("Settings", error);
            return "bad_settings";
        }

        bool autostartBefore = store.Current.StartWithWindows;
        // Every save sends all fields. An unchanged one must not keep the others from being saved.
        bool autostartChanges = dto.StartWithWindows is { } wanted && wanted != autostartBefore;
        if (autostartChanges && !setAutostart(!autostartBefore))
        {
            error = null; // The reason is already in the log.
            return "autostart";
        }

        bool saved = store.TryApplyUpdate(s =>
        {
            if (dto.Language != null) s.Language = dto.Language;
            if (dto.StartWithWindows.HasValue) s.StartWithWindows = dto.StartWithWindows.Value;
            if (dto.IdleDisconnectSeconds.HasValue) s.IdleDisconnectSeconds = dto.IdleDisconnectSeconds.Value;
            if (dto.Enable48V.HasValue) s.Startup.Enable48V = dto.Enable48V.Value;
            if (dto.EnableEFX.HasValue) s.Startup.EnableEFX = dto.EnableEFX.Value;
            if (dto.ReapplyOnReconnect.HasValue) s.Startup.ReapplyOnReconnect = dto.ReapplyOnReconnect.Value;
            if (dto.PhantomPowerConsent.HasValue) s.Startup.PhantomPowerConsent = dto.PhantomPowerConsent.Value;
            if (dto.AlwaysOnTop.HasValue) s.Panel.AlwaysOnTop = dto.AlwaysOnTop.Value;
            if (dto.WorkMode != null) s.Mode = mode;
        }, out error);
        if (!saved)
        {
            if (autostartChanges) setAutostart(autostartBefore);
            return "settings_save";
        }
        // Repairs an entry that no longer matches, for example after settings.json was reset.
        if (!autostartChanges && dto.StartWithWindows.HasValue) setAutostart(autostartBefore);
        return null;
    }
}
