using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SonicCube.Panel.Startup;

/// <summary>Keeps a window, including its title bar, inside the part of its screen that the taskbar leaves free.</summary>
internal static class ScreenFit
{
    private const uint NearestMonitor = 2;

    /// <summary>Call once the window has a handle; a window that already fits is not touched.</summary>
    public static void Apply(Window window)
    {
        if (WorkArea(window) is { } area) Apply(window, area);
    }

    internal static void Apply(Window window, Rect area)
    {
        if (!GetWindowRect(new WindowInteropHelper(window).Handle, out var pixels)) return;
        var bounds = ToUnits(window, pixels);
        double width = Math.Max(window.MinWidth, Math.Min(bounds.Width, area.Width));
        double height = Math.Max(window.MinHeight, Math.Min(bounds.Height, area.Height));
        if (width < bounds.Width) window.Width = width;
        if (height < bounds.Height) window.Height = height;
        // If even the smallest size is too large, the title bar stays reachable.
        double left = Math.Max(area.Left, Math.Min(bounds.Left, area.Right - width));
        double top = Math.Max(area.Top, Math.Min(bounds.Top, area.Bottom - height));
        if (left != bounds.Left) window.Left = left;
        if (top != bounds.Top) window.Top = top;
    }

    internal static Rect? WorkArea(Window window)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromWindow(new WindowInteropHelper(window).Handle, NearestMonitor);
        return GetMonitorInfo(monitor, ref info) ? ToUnits(window, info.Work) : null;
    }

    private static Rect ToUnits(Window window, PixelRect pixels)
    {
        var fromPixels = PresentationSource.FromVisual(window)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        return new Rect(fromPixels.Transform(new Point(pixels.Left, pixels.Top)), fromPixels.Transform(new Point(pixels.Right, pixels.Bottom)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public PixelRect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr handle, out PixelRect bounds);
}
