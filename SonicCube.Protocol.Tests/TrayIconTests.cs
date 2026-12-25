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
    public void KeyOnTheIcon_OpensThePanelOnce()
    {
        var input = new TrayIconInput { SendsContextMenu = true };
        int opened = 0;
        // Windows reports Enter twice and Space once. The second report is read after the Panel was started.
        foreach (long time in new long[] { 1000, 2100, 5000 })
            if (input.Read(Win32.NIN_KEYSELECT, time, DoubleClickTime) == TrayIconAction.OpenPanel)
            {
                opened++;
                input.IgnoreClicks(time + 1000, DoubleClickTime);
            }
        Assert.AreEqual(2, opened);
    }

    [TestMethod]
    [DataRow(2673, 2130)]
    [DataRow(-1280, 700)]
    [DataRow(5000, -40)]
    public void Menu_OpensAtTheIconAndNotAtTheMouse(int x, int y)
    {
        var mouse = new Win32.POINT { x = 11, y = 22 };
        var reported = (IntPtr)(long)(uint)(y << 16 | x & 0xFFFF); // as Windows sends it
        var position = new TrayIconInput { SendsContextMenu = true }.GetMenuPosition(reported, mouse);
        Assert.AreEqual((x, y), (position.x, position.y));
        // Without version 4, this value is the number of the icon.
        position = new TrayIconInput().GetMenuPosition(1, mouse);
        Assert.AreEqual((11, 22), (position.x, position.y));
    }

    /// <summary>Behaves like the taskbar: the same icon cannot be added twice, and does not exist before it is added.</summary>
    private sealed class FakeTaskbar
    {
        public bool HasIcon, Refuses, AnswersTooLate, KnowsVersion4 = true;
        public int Failures, Updates;

        public bool Notify(uint message)
        {
            bool done = !Refuses;
            switch (message)
            {
                case Win32.NIM_ADD: done &= !HasIcon; HasIcon |= done; break;
                case Win32.NIM_DELETE: done &= HasIcon; HasIcon &= !done; break;
                case Win32.NIM_SETVERSION: done &= HasIcon && KnowsVersion4; break;
                case Win32.NIM_MODIFY:
                    Assert.IsTrue(HasIcon, "Only an icon that is there can be changed.");
                    Updates++;
                    break;
                default: Assert.Fail($"Unexpected message {message}."); break;
            }
            if (AnswersTooLate) done = false;
            if (message == Win32.NIM_ADD && !done) Failures++;
            return done;
        }
    }

    [TestMethod]
    [DataRow(false)] // The taskbar is not there yet.
    [DataRow(true)] // It is so busy that Windows gives up waiting, but it does add the icon.
    public void RefusedIcon_CanBeAddedLater(bool existsAnyway)
    {
        var taskbar = new FakeTaskbar { Refuses = !existsAnyway, AnswersTooLate = existsAnyway };
        var icon = new TrayIconKeeper(taskbar.Notify);
        for (int i = 0; i < 3; i++) Assert.IsFalse(icon.Add());
        Assert.AreEqual(existsAnyway, taskbar.HasIcon);
        taskbar.Refuses = taskbar.AnswersTooLate = false;
        Assert.IsTrue(icon.Add());
        Assert.IsTrue(taskbar.HasIcon && icon.HasVersion4);
        Assert.AreEqual(3, taskbar.Failures);

        // The taskbar was restarted without the icon, or announces a new scaling and still has it.
        foreach (bool restarted in new[] { true, false })
        {
            if (restarted) taskbar.HasIcon = false;
            Assert.IsTrue(icon.Add());
            Assert.IsTrue(taskbar.HasIcon);
        }
        icon.Remove();
        Assert.IsFalse(taskbar.HasIcon);
    }

    [TestMethod]
    public void IconThatWasOnlyReportedAsRefused_IsRemovedOnExit()
    {
        var taskbar = new FakeTaskbar { AnswersTooLate = true };
        var icon = new TrayIconKeeper(taskbar.Notify);
        Assert.IsFalse(icon.Add());
        Assert.IsTrue(taskbar.HasIcon);
        icon.Remove();
        Assert.IsFalse(taskbar.HasIcon);
    }

    [TestMethod]
    public void ChangedIcon_IsShownOnlyWhileThereIsOne()
    {
        var taskbar = new FakeTaskbar { Refuses = true };
        var icon = new TrayIconKeeper(taskbar.Notify);
        icon.Update();
        Assert.IsFalse(icon.Add());
        icon.Update();
        Assert.AreEqual(0, taskbar.Updates);
        taskbar.Refuses = false;
        Assert.IsTrue(icon.Add());
        icon.Update();
        icon.Update();
        Assert.AreEqual(2, taskbar.Updates);
        icon.Remove();
        icon.Update();
        Assert.AreEqual(2, taskbar.Updates);
    }

    [TestMethod]
    public void OldTaskbar_IsRecognized()
    {
        var icon = new TrayIconKeeper(new FakeTaskbar { KnowsVersion4 = false }.Notify);
        Assert.IsTrue(icon.Add());
        Assert.IsFalse(icon.HasVersion4);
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
