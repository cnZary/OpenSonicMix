using System.Diagnostics;
using SonicCube.Tray.Localization;
using SonicCube.Tray.Logging;

namespace SonicCube.Tray;

/// <summary>Starts the full panel. If it is already running, the new process brings its window to the front and exits.</summary>
internal static class PanelLauncher
{
    /// <returns>Null on success, otherwise the message that explains the problem to the user.</returns>
    public static TrayStrings.Key? Start(string folder)
    {
        string path = Path.Combine(folder, "SonicCube.Panel.exe");
        if (!File.Exists(path))
        {
            Logger.Warn("Tray", $"未找到 Panel: {path}");
            return TrayStrings.Key.ErrPanelMissing;
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Logger.Info("Tray", "已请求打开完整面板");
            return null;
        }
        catch (Exception ex)
        {
            Logger.Error("Tray", $"启动 Panel 失败: {ex.Message}");
            return TrayStrings.Key.ErrPanelStart;
        }
    }
}
