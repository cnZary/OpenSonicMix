using System.Runtime.InteropServices;
using SonicCube.Shared.Ipc;
using SonicCube.Tray;
using SonicCube.Tray.Native;
using SonicCube.Tray.Settings;

namespace SonicCube.Protocol.Tests;

/// <summary>The knob in the tray icon: which value it shows, and how it is drawn.</summary>
[TestClass]
public sealed class LiveTrayIconTests
{
    private static readonly int[] Sizes = [16, 20, 24, 28, 32, 36, 40, 48, 64]; // for a scaling of 100 % to 400 %

    private static TrayIconSource Source(string name) => TrayIconSource.Find(name)!;

    private static DeviceStateDto State(bool connected = true) => new()
    {
        Connected = connected, Send = [0.3f, 0.7f], VolPot = [-51, 0, 10, -20], MuteSw = [0, 0, 0, 0],
    };

    [TestMethod]
    [DataRow(0f, 0, "0%")]
    [DataRow(0.04f, 0, "4%")]
    [DataRow(0.05f, 1, "5%")]
    [DataRow(0.14f, 1, "14%")]
    [DataRow(0.15f, 2, "15%")]
    [DataRow(0.45f, 5, "45%")] // The float is slightly smaller than 0.45.
    [DataRow(0.5f, 5, "50%")]
    [DataRow(0.94f, 9, "94%")]
    [DataRow(0.95f, 10, "95%")]
    [DataRow(1f, 10, "100%")]
    [DataRow(1.5f, 10, "100%")]
    public void SendLevel_MovesTheKnobInStepsOfTenPercent(float send, int step, string text)
    {
        var state = State();
        state.Send[0] = send;
        var view = TrayIconView.Create(TrayIconSource.Default, state, true, "en");
        Assert.AreEqual(new KnobPicture(step, true, false), view.Knob);
        Assert.AreEqual($"SonicCubePanel\nMIC 1 Send: {text}", view.Tip);
    }

    [TestMethod]
    [DataRow("mic1Send", 3, "MIC 1 发送量: 30%")]
    [DataRow("line2Send", 7, "LINE/INST 2 发送量: 70%")]
    [DataRow("mic1Volume", 0, "MIC 1 音量: -∞ dB")]
    [DataRow("line2Volume", 7, "LINE/INST 2 音量: 0 dB")] // Like the fader, which stands at 71 % for 0 dB.
    [DataRow("usbVolume", 10, "USB 音量: 10 dB")]
    [DataRow("otgVolume", 3, "OTG 音量: -20 dB")]
    public void EverySource_ShowsItsOwnValue(string name, int step, string text)
    {
        var view = TrayIconView.Create(Source(name), State(), true, "zh");
        Assert.AreEqual(new KnobPicture(step, true, false), view.Knob);
        Assert.AreEqual($"SonicCubePanel\n{text}", view.Tip);
    }

    [TestMethod]
    public void EverySource_IsMutedByItsOwnChannel()
    {
        foreach (var source in TrayIconSource.All.Where(s => s != TrayIconSource.Fixed))
            for (int muted = 0; muted < 4; muted++)
            {
                var state = State();
                state.MuteSw[muted] = 1;
                var view = TrayIconView.Create(source, state, true, "en");
                Assert.AreEqual(muted == source.Channel, view.Knob!.Value.IsMuted, source.Name);
                Assert.AreEqual(muted == source.Channel, view.Tip.EndsWith(" (muted)"), view.Tip);
            }
    }

    [TestMethod]
    public void DisconnectedDevice_IsGreyOnlyIfItShouldBeConnected()
    {
        var fast = TrayIconView.Create(TrayIconSource.Default, State(connected: false), true, "en");
        Assert.AreEqual(new KnobPicture(3, false, false), fast.Knob, "The last known position stays visible.");
        Assert.AreEqual("SonicCubePanel\nMIC 1 Send: 30%\nDevice not connected", fast.Tip);

        // Low-resource mode disconnects by itself, and the device keeps the value.
        Assert.AreEqual(TrayIconView.Create(TrayIconSource.Default, State(), false, "en"),
            TrayIconView.Create(TrayIconSource.Default, State(connected: false), false, "en"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void UnknownState_IsGrey(bool staysConnected)
    {
        var view = TrayIconView.Create(TrayIconSource.Default, null, staysConnected, "en");
        Assert.AreEqual(new KnobPicture(0, false, false), view.Knob);
        Assert.AreEqual("SonicCubePanel\nNot connected to the device yet", view.Tip);
    }

    [TestMethod]
    public void FixedIcon_NeverChanges()
    {
        var state = State(connected: false);
        state.MuteSw = [1, 1, 1, 1];
        foreach (var shown in new[] { null, State(), state })
            Assert.AreEqual(new TrayIconView(null, "SonicCubePanel"), TrayIconView.Create(TrayIconSource.Fixed, shown, true, "en"));
    }

    [TestMethod]
    public void EveryText_FitsIntoTheTooltip()
    {
        var state = State(connected: false);
        state.MuteSw = [1, 1, 1, 1];
        foreach (string language in new[] { "en", "zh" })
            foreach (var source in TrayIconSource.All)
                Assert.IsLessThan(128, TrayIconView.Create(source, state, true, language).Tip.Length);
    }

    [TestMethod]
    [DataRow("""{"trayIcon":"otgVolume"}""", "otgVolume")]
    [DataRow("""{"trayIcon":"something else"}""", "mic1Send")]
    [DataRow("""{"trayIcon":null}""", "mic1Send")]
    [DataRow("{}", "mic1Send")] // saved by an older version
    public void SavedSource_IsUsedIfItExists(string json, string expected)
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)!;
        Assert.AreEqual(expected, settings.TrayIcon.Name);
    }

    private static (int R, int G, int B, int Alpha) Split(uint pixel) =>
        ((int)(pixel >> 16 & 0xFF), (int)(pixel >> 8 & 0xFF), (int)(pixel & 0xFF), (int)(pixel >> 24));

    private static int Count(uint[] pixels, Func<(int R, int G, int B, int Alpha), bool> matches) =>
        pixels.Count(p => Split(p) is { Alpha: > 128 } pixel && matches(pixel));

    private static int Blue(uint[] pixels) => Count(pixels, p => p.B - p.R > 60);
    private static int Red(uint[] pixels) => Count(pixels, p => p.R - p.B > 60);

    [TestMethod]
    public void EveryStep_IsVisibleAtEverySize()
    {
        foreach (int size in Sizes)
        {
            int before = -1;
            for (int step = 0; step <= 10; step++)
            {
                var pixels = KnobIcon.Render(new KnobPicture(step, true, false), size);
                Assert.HasCount(size * size, pixels);
                int blue = Blue(pixels);
                Assert.IsGreaterThan(before, blue, $"{size} px, step {step}: the ring must be longer than one step before.");
                if (step == 0) Assert.AreEqual(0, blue);
                before = blue;
                Assert.AreEqual(0, Red(pixels));
                Assert.IsGreaterThan(0, Count(pixels, p => p is { R: > 200, G: > 200, B: > 200 }), $"{size} px, step {step}: the pointer must be there.");
                foreach (int corner in new[] { 0, size - 1, size * (size - 1), size * size - 1 }) Assert.AreEqual(0u, pixels[corner]);
            }
            var grey = KnobIcon.Render(new KnobPicture(6, false, false), size);
            Assert.AreEqual(0, Blue(grey) + Red(grey));
            var muted = KnobIcon.Render(new KnobPicture(6, true, true), size);
            Assert.AreEqual(0, Blue(muted));
            Assert.IsGreaterThan(size / 2, Red(muted));
        }
    }

    [TestMethod]
    public void WindowsIcon_LooksAsDrawn()
    {
        foreach (int size in Sizes)
        {
            var knob = new KnobPicture(7, true, false);
            var expected = KnobIcon.Render(knob, size);
            IntPtr icon = KnobIcon.Create(knob, size);
            Assert.AreNotEqual(IntPtr.Zero, icon);
            try
            {
                foreach (int back in new[] { 0x1C, 0xF0 })
                {
                    var actual = Draw(icon, size, (byte)back);
                    for (int i = 0; i < expected.Length; i++)
                    {
                        var (r, g, b, alpha) = Split(expected[i]);
                        var (shownR, shownG, shownB, _) = Split(actual[i]);
                        foreach (var (wanted, shown) in new[] { (r, shownR), (g, shownG), (b, shownB) })
                            Assert.AreEqual((wanted * alpha + back * (255 - alpha)) / 255.0, shown, 2, $"{size} px, pixel {i % size},{i / size}");
                    }
                }
            }
            finally { Assert.IsTrue(Win32.DestroyIcon(icon)); }
        }
    }

    [TestMethod]
    public void ManyUpdates_LeaveNothingBehind()
    {
        // Only a few handles come and go for other reasons, for example in tests that run at the same time.
        uint gdi = GetGuiResources(-1, 0), user = GetGuiResources(-1, 1);
        for (int i = 0; i < 2000; i++)
        {
            IntPtr icon = KnobIcon.Create(new KnobPicture(i % 11, true, false), 16);
            Assert.IsTrue(icon != IntPtr.Zero && Win32.DestroyIcon(icon));
        }
        Assert.IsLessThan(gdi + 100, GetGuiResources(-1, 0));
        Assert.IsLessThan(user + 100, GetGuiResources(-1, 1));
    }

    /// <summary>Lets Windows draw the icon on a plain background, and returns the pixels from the top.</summary>
    private static unsafe uint[] Draw(IntPtr icon, int size, byte back)
    {
        var header = new int[] { 40, size, -size, 1 | 32 << 16, 0, 0, 0, 0, 0, 0 };
        IntPtr screen = CreateCompatibleDC(IntPtr.Zero), bitmap;
        uint* bits;
        fixed (int* info = header) bitmap = CreateDIBSection(screen, info, 0, &bits, IntPtr.Zero, 0);
        IntPtr old = SelectObject(screen, bitmap);
        try
        {
            new Span<uint>(bits, size * size).Fill(0xFF000000u | (uint)(back << 16 | back << 8 | back));
            Assert.AreNotEqual(0, DrawIconEx(screen, 0, 0, icon, size, size, 0, IntPtr.Zero, 3));
            GdiFlush();
            var pixels = new Span<uint>(bits, size * size).ToArray();
            for (int i = 0; i < pixels.Length; i++) pixels[i] |= 0xFF000000u;
            return pixels;
        }
        finally
        {
            SelectObject(screen, old);
            DeleteObject(bitmap);
            DeleteDC(screen);
        }
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern unsafe IntPtr CreateDIBSection(IntPtr dc, int* info, uint usage, uint** bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32.dll")] private static extern int DeleteObject(IntPtr item);
    [DllImport("gdi32.dll")] private static extern int DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int GdiFlush();
    [DllImport("user32.dll")] private static extern int DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);
    [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr process, uint kind);
}
