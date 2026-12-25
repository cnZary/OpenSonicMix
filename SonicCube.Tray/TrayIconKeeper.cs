using SonicCube.Tray.Logging;
using SonicCube.Tray.Native;

namespace SonicCube.Tray;

/// <summary>
/// Puts the icon into the notification area. Windows can refuse that, for example while the taskbar is still
/// starting or busy at sign-in, so the caller has to repeat <see cref="Add"/> until it succeeds.
/// </summary>
/// <param name="notify">Sends one of the NIM_ messages for the icon and returns whether Windows accepted it.</param>
internal sealed class TrayIconKeeper(Func<uint, bool> notify)
{
    private bool _mayExist, _failed;

    /// <summary>Whether Windows has accepted NOTIFYICON_VERSION_4 for the icon.</summary>
    public bool HasVersion4 { get; private set; }

    public bool Add()
    {
        // The same icon cannot be added twice. It can already be there after a change of the display scaling, or
        // when Windows did add it, but too late to report success.
        Remove();
        _mayExist = true;
        if (!notify(Win32.NIM_ADD))
        {
            if (!_failed) Logger.Warn("Tray", "添加托盘图标失败,将继续重试");
            _failed = true;
            return false;
        }
        if (_failed) Logger.Info("Tray", "托盘图标已添加");
        _failed = false;
        HasVersion4 = notify(Win32.NIM_SETVERSION);
        return true;
    }

    /// <summary>Shows a changed icon or text. If there is no icon at the moment, the next <see cref="Add"/> uses the new one.</summary>
    public void Update()
    {
        if (_mayExist && !_failed) notify(Win32.NIM_MODIFY);
    }

    public void Remove()
    {
        if (!_mayExist) return;
        notify(Win32.NIM_DELETE);
        _mayExist = false;
    }
}
