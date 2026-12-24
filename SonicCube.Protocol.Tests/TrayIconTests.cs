using System.Runtime.InteropServices;
using SonicCube.Tray;
using SonicCube.Tray.Native;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class TrayIconTests
{
    private const uint DoubleClickTime = 500;
    private const uint ButtonDown = 0x0201, RightButtonDown = 0x0204, MouseMove = 0x0200, Select = 0x0400;

    [TestMethod]
    public void DoubleClick_OpensThePanelOnce()
    {
        var input = new TrayIconInput();
        int opened = 0;
        // Starting the Panel blocks the message loop, so the rest of the gesture is read later.
        foreach (var (message, time) in new (uint, long)[]
        {
            (ButtonDown, 1000), (Win32.WM_LBUTTONUP, 1080), (Select, 1080),
            (Win32.WM_LBUTTONDBLCLK, 2100), (Win32.WM_LBUTTONUP, 2101), (Select, 2101),
        })
            if (input.Read(message, time, DoubleClickTime) == TrayIconAction.OpenPanel)
            {
                opened++;
                input.IgnoreClicks(2050, DoubleClickTime);
            }
        Assert.AreEqual(1, opened);
    }

    [TestMethod]
    public void SlowSecondClickOfADoubleClick_IsStillIgnored()
    {
        var input = new TrayIconInput();
        Assert.AreEqual(TrayIconAction.OpenPanel, input.Read(Win32.WM_LBUTTONUP, 50, DoubleClickTime));
        input.IgnoreClicks(60, DoubleClickTime);
        Assert.AreEqual(TrayIconAction.None, input.Read(Win32.WM_LBUTTONDBLCLK, 490, DoubleClickTime));
        Assert.AreEqual(TrayIconAction.None, input.Read(Win32.WM_LBUTTONUP, 620, DoubleClickTime));
    }

    [TestMethod]
    public void SeparateClicks_EachOpenThePanel()
    {
        var input = new TrayIconInput();
        foreach (long time in new long[] { 0, 600, 1200 })
        {
            Assert.AreEqual(TrayIconAction.OpenPanel, input.Read(Win32.WM_LBUTTONUP, time, DoubleClickTime));
            input.IgnoreClicks(time + 10, DoubleClickTime);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RightClick_ShowsOneMenu(bool sendsContextMenu)
    {
        var input = new TrayIconInput { SendsContextMenu = sendsContextMenu };
        var messages = new List<uint> { MouseMove, RightButtonDown, Win32.WM_RBUTTONUP };
        if (sendsContextMenu) messages.Add(Win32.WM_CONTEXTMENU);
        Assert.AreEqual(1, messages.Count(m => input.Read(m, 0, DoubleClickTime) == TrayIconAction.ShowMenu));
    }

    [TestMethod]
    public void HiddenWindow_ReceivesBroadcasts()
    {
        // Like TaskbarCreated, but with a name no other program knows, so the broadcast affects nobody else.
        string name = "SonicCubeTest-" + Guid.NewGuid().ToString("N");
        uint broadcast = Win32.RegisterWindowMessage(name);
        const uint last = Win32.WM_USER + 1;
        int received = 0;
        Win32.WndProcDelegate procedure = (window, message, wParam, lParam) =>
        {
            if (message == broadcast) received++;
            return Win32.DefWindowProc(window, message, wParam, lParam);
        };
        IntPtr className = Marshal.StringToHGlobalUni(name);
        IntPtr hwnd = IntPtr.Zero;
        try
        {
            unsafe
            {
                var windowClass = new Win32.WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(Win32.WNDCLASSEXW),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(procedure),
                    hInstance = Win32.GetModuleHandle(null),
                    lpszClassName = className,
                };
                Assert.AreNotEqual(0, (int)Win32.RegisterClassEx(&windowClass));
                hwnd = Win32.CreateHiddenWindow(name, name, windowClass.hInstance);
                Assert.AreNotEqual(IntPtr.Zero, hwnd);

                Assert.IsTrue(Win32.PostMessage((IntPtr)0xFFFF, broadcast, IntPtr.Zero, IntPtr.Zero)); // HWND_BROADCAST
                Assert.IsTrue(Win32.PostMessage(hwnd, last, IntPtr.Zero, IntPtr.Zero));
                Win32.MSG message;
                while (Win32.GetMessage(&message, IntPtr.Zero, 0, 0) > 0 && message.message != last)
                    Win32.DispatchMessage(&message);
            }
            Assert.AreEqual(1, received);
        }
        finally
        {
            if (hwnd != IntPtr.Zero) Win32.DestroyWindow(hwnd);
            Marshal.FreeHGlobal(className);
            GC.KeepAlive(procedure);
        }
    }
}
