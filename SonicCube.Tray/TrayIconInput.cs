using SonicCube.Tray.Native;

namespace SonicCube.Tray;

internal enum TrayIconAction { None, OpenPanel, ShowMenu }

/// <summary>
/// Turns tray icon messages into one action per gesture. Windows reports a double-click as release,
/// double-click, release, a right-click as both a button release and a context menu request, and Enter twice.
/// </summary>
internal sealed class TrayIconInput
{
    private long _ignoreClicksUntil;

    /// <summary>True once Windows has accepted NOTIFYICON_VERSION_4, which adds WM_CONTEXTMENU.</summary>
    public bool SendsContextMenu { get; set; }

    public TrayIconAction Read(uint message, long now, uint doubleClickTime)
    {
        switch (message)
        {
            case Win32.WM_LBUTTONUP or Win32.NIN_KEYSELECT when now >= _ignoreClicksUntil:
                return TrayIconAction.OpenPanel;
            case Win32.WM_LBUTTONDBLCLK:
                // The first release has already opened the Panel; the second one is still to come.
                IgnoreClicks(now, doubleClickTime);
                return TrayIconAction.None;
            // WM_CONTEXTMENU also covers the keyboard, so prefer it whenever Windows sends it.
            case Win32.WM_CONTEXTMENU when SendsContextMenu:
            case Win32.WM_RBUTTONUP when !SendsContextMenu:
                return TrayIconAction.ShowMenu;
            default:
                return TrayIconAction.None;
        }
    }

    /// <summary>
    /// Where to show the menu, in real pixels: the clicked point, or the icon when the keyboard was used, wherever
    /// the mouse is then. Older versions do not report it, so there it is the position of the mouse.
    /// </summary>
    public Win32.POINT GetMenuPosition(IntPtr wParam, Win32.POINT mouse) =>
        // Left of or above the main screen, the numbers are negative.
        SendsContextMenu ? new() { x = unchecked((short)wParam), y = unchecked((short)(wParam >> 16)) } : mouse;

    /// <summary>Call after opening the Panel: starting it can take longer than the rest of a double-click.</summary>
    public void IgnoreClicks(long now, uint doubleClickTime) => _ignoreClicksUntil = now + doubleClickTime;
}
