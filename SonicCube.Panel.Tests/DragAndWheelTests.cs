using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SonicCube.Panel.Controls;
using static SonicCube.Panel.Tests.ControlInteractionTests;

namespace SonicCube.Panel.Tests;

/// <summary>What the controls send while they are being dragged, clicked or scrolled over.</summary>
[STATestClass]
public sealed class DragAndWheelTests
{
    private const double Height = 281; // as in the main window

    // ── Wheel ───────────────────────────────────────────────

    [TestMethod]
    [DataRow(new[] { 120 }, 1)]
    [DataRow(new[] { -120 }, -1)]
    [DataRow(new[] { 240 }, 2)]
    [DataRow(new[] { -360 }, -3)]
    [DataRow(new[] { 119 }, 0)]
    [DataRow(new[] { 60, 60 }, 1)]
    [DataRow(new[] { -40, -40, -40 }, -1)]
    [DataRow(new[] { 100, 100, 100 }, 2)]
    [DataRow(new[] { 100, -119 }, 0)]
    [DataRow(new[] { 100, -120 }, -1)] // The other direction starts afresh.
    [DataRow(new[] { 0, 0 }, 0)]
    public void WheelSteps_OnlyWholeOnesCount(int[] movements, int expected)
    {
        var wheel = new WheelSteps();
        Assert.AreEqual(expected, movements.Sum(wheel.Add));
    }

    [TestMethod]
    [DataRow("volume", 1.0)]
    [DataRow("knob", 1.0)]
    [DataRow("pan", 1.0)]
    [DataRow("linear", 1.0)]
    [DataRow("eq", 0.05)]
    public void Touchpad_ManySmallMovementsAreOneStep(string kind, double step)
    {
        var sent = new List<double>();
        var control = Create(kind, sent);
        double start = Read(control);
        for (int i = 0; i < 29; i++)
        {
            var args = Scroll(control, 4);
            Assert.IsTrue(args.Handled, "What comes next must still be part of the same step.");
        }
        Assert.AreEqual(start, Read(control));
        Assert.IsEmpty(sent);
        Scroll(control, 4);
        Assert.AreEqual(start + step, Read(control), 1e-9);
        Assert.HasCount(1, sent);
        Scroll(control, -240);
        Assert.AreEqual(start - step, Read(control), 1e-9);
        Assert.HasCount(2, sent);
    }

    private static MouseWheelEventArgs Scroll(FrameworkElement control, int delta)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.MouseWheelEvent };
        Invoke(control, "OnMouseWheel", args);
        return args;
    }

    // ── Dragging ────────────────────────────────────────────

    [TestMethod]
    [DataRow("knob")]
    [DataRow("pan")]
    [DataRow("linear")]
    public void Drag_IsSentWhileItLastsAndOnceMoreAtTheEnd(string kind)
    {
        var sent = new List<double>();
        var control = Create(kind, sent);
        SetField(control, "_dragging", true);
        for (int i = 1; i <= 5; i++) MoveMouse(control, i);
        Assert.IsEmpty(sent, "Not for every movement.");
        PumpUntil(() => sent.Count > 0);
        double first = Read(control);
        CollectionAssert.AreEqual(new[] { first }, sent, "Only the latest value.");
        Pump(120);
        Assert.HasCount(1, sent, "Without a movement there is nothing new to send.");

        MoveMouse(control, 6);
        double second = Read(control);
        Assert.AreNotEqual(first, second);
        PumpUntil(() => sent.Count > 1);
        MoveMouse(control, 7);
        Invoke(control, "OnMouseLeftButtonUp", Release());
        CollectionAssert.AreEqual(new[] { first, second, Read(control) }, sent, "The last value does not wait.");
        Pump(120);
        Assert.HasCount(3, sent, "And it is not sent twice.");
    }

    [TestMethod]
    [DataRow("volume")]
    [DataRow("knob")]
    [DataRow("pan")]
    [DataRow("linear")]
    public void Drag_WithoutAPauseIsSentAsWell(string kind)
    {
        var sent = new List<double>();
        var control = Create(kind, sent);
        SetField(control, "_dragging", true);
        int moves = 0;
        PumpUntil(() =>
        {
            if (control is VolumeFaderControl) Invoke(control, "UpdateFromY", 20.0 + 10 * (++moves % 8));
            else MoveMouse(control, ++moves % 8);
            return sent.Count >= 3;
        });
        Assert.IsGreaterThan(sent.Count, moves, "But not for every movement.");
    }

    [TestMethod]
    [DataRow("knob", "capture")]
    [DataRow("knob", "disabled")]
    [DataRow("pan", "capture")]
    [DataRow("pan", "unloaded")]
    [DataRow("linear", "capture")]
    [DataRow("linear", "disabled")]
    public void InterruptedDrag_KeepsWhatWasSentAndDropsTheRest(string kind, string interruption)
    {
        var sent = new List<double>();
        var control = Create(kind, sent);
        double before = Read(control);
        SetField(control, "_dragging", true);
        MoveMouse(control, 1);
        PumpUntil(() => sent.Count == 1);
        MoveMouse(control, 6);
        Interrupt(control, interruption);
        Assert.AreEqual(sent[0], Read(control), "The device has been told this value.");
        Pump(120);
        Assert.HasCount(1, sent);

        Invoke(control, "SetValueSilently", before);
        Assert.AreEqual(sent[0], Read(control), "An older snapshot must not replace it.");
        Invoke(control, "CompletePendingWrite");
        Assert.AreEqual(before, Read(control), "The answer does.");
    }

    [TestMethod]
    [DataRow("knob")]
    [DataRow("pan")]
    [DataRow("linear")]
    public void AnswerDuringTheDrag_DoesNotMoveTheControl(string kind)
    {
        var sent = new List<double>();
        var control = Create(kind, sent);
        double before = Read(control);
        SetField(control, "_dragging", true);
        MoveMouse(control, 1);
        PumpUntil(() => sent.Count == 1);
        MoveMouse(control, 6);
        double held = Read(control);
        Invoke(control, "SetValueSilently", sent[0]);
        Invoke(control, "CompletePendingWrite");
        Assert.AreEqual(held, Read(control));
        Interrupt(control, "capture");
        Assert.AreEqual(sent[0], Read(control), "Nothing is waiting anymore, so the device's value counts.");
        Assert.AreNotEqual(before, sent[0]);
    }

    // ── Volume faders ───────────────────────────────────────

    [TestMethod]
    [DataRow(-7.0)]
    [DataRow(-3.0)]
    [DataRow(0.0)]
    [DataRow(7.0)]
    public void VolumeCap_StaysUnderTheMouseWhereItWasGrabbed(double offset)
    {
        foreach (double db in new[] { 10, 0, -8.3, -20, -40, -51 })
        {
            var sent = new List<double>();
            var fader = Volume(sent, db);
            double cap = CapY(fader);
            Press(fader, cap + offset);
            Invoke(fader, "UpdateFromY", cap + offset); // WPF reports the position again after a press.
            Assert.AreEqual(db, fader.Db, "Taking hold of the cap must not change the volume.");
            Invoke(fader, "OnMouseLeftButtonUp", Release());
            Pump(80);
            Assert.IsEmpty(sent);

            int direction = db > -20 ? 1 : -1;
            Press(fader, cap + offset);
            Invoke(fader, "UpdateFromY", cap + offset + 12 * direction);
            Assert.AreEqual(cap + 12 * direction, CapY(fader), 1e-6);
            Invoke(fader, "OnMouseLeftButtonUp", Release());
            CollectionAssert.AreEqual(new[] { fader.Db }, sent);
        }
    }

    [TestMethod]
    public void VolumeTrack_DoubleClickSendsOnlyZero()
    {
        var sent = new List<double>();
        var fader = Volume(sent, -20);
        Press(fader, YOf(fader, 8));
        Assert.AreEqual(8, fader.Db, 1e-6, "The cap follows the click at once.");
        Invoke(fader, "UpdateFromY", YOf(fader, 8) + 2); // The hand is not perfectly still.
        Assert.AreEqual(8, fader.Db, 1e-6);
        Invoke(fader, "OnMouseLeftButtonUp", Release());
        fader.SetDbSilently(-20);
        Assert.AreEqual(8, fader.Db, 1e-6, "A snapshot must not move it back in the meantime.");
        Assert.IsEmpty(sent);

        var second = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
        typeof(MouseButtonEventArgs).GetField("_count", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(second, 2);
        Assert.AreEqual(2, second.ClickCount);
        Invoke(fader, "OnMouseLeftButtonDown", second);
        Invoke(fader, "OnMouseLeftButtonUp", Release());
        CollectionAssert.AreEqual(new[] { 0.0 }, sent);
        Pump(SystemDoubleClickTime() + 100);
        CollectionAssert.AreEqual(new[] { 0.0 }, sent, "The clicked position must not follow later.");
        Assert.AreEqual(0.0, fader.Db);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void VolumeTrack_SingleClickIsSentAfterTheDoubleClickTime(bool released)
    {
        var sent = new List<double>();
        var fader = Volume(sent, -20);
        Press(fader, YOf(fader, -5));
        if (released) Invoke(fader, "OnMouseLeftButtonUp", Release());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PumpUntil(() => sent.Count > 0);
        Assert.IsGreaterThan(SystemDoubleClickTime() - 50, watch.ElapsedMilliseconds);
        Assert.HasCount(1, sent);
        Assert.AreEqual(-5, sent[0], 1e-6);
        if (!released) Invoke(fader, "OnMouseLeftButtonUp", Release());
        Assert.HasCount(1, sent);
    }

    [TestMethod]
    public void VolumeTrack_DraggingOnIsSentWithoutThatDelay()
    {
        var sent = new List<double>();
        var fader = Volume(sent, -20);
        double y = YOf(fader, -5);
        Press(fader, y);
        Invoke(fader, "UpdateFromY", y - 10);
        Assert.AreEqual(y - 10, CapY(fader), 1e-6, "The cap is held in its middle now.");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PumpUntil(() => sent.Count > 0);
        Assert.IsLessThan(SystemDoubleClickTime() - 100, watch.ElapsedMilliseconds);
        Assert.AreEqual(fader.Db, sent[0]);
        Invoke(fader, "UpdateFromY", y); // Back where it was clicked, which is a normal position by now.
        Invoke(fader, "OnMouseLeftButtonUp", Release());
        Assert.HasCount(2, sent);
        Assert.AreEqual(-5, sent[1], 1e-6);
    }

    [TestMethod]
    [DataRow("wheel")]
    [DataRow("disabled")]
    [DataRow("second click")]
    public void VolumeTrack_WhatFollowsAClickReplacesIt(string next)
    {
        var sent = new List<double>();
        var fader = Volume(sent, -20);
        Press(fader, YOf(fader, 5));
        Invoke(fader, "OnMouseLeftButtonUp", Release());
        double[] expected;
        switch (next)
        {
            case "wheel":
                Scroll(fader, -120);
                expected = [4];
                break;
            case "disabled": // for example because the device was unplugged
                fader.IsEnabled = false;
                Assert.AreEqual(-20, fader.Db);
                expected = [];
                break;
            default: // Too far away for a double-click, so it is another first click.
                Pump(SystemDoubleClickTime() / 5);
                Press(fader, YOf(fader, -30));
                Invoke(fader, "OnMouseLeftButtonUp", Release());
                var watch = System.Diagnostics.Stopwatch.StartNew();
                PumpUntil(() => sent.Count > 0);
                Assert.IsGreaterThan(SystemDoubleClickTime() - 50, watch.ElapsedMilliseconds, "The time starts again with it.");
                expected = [-30];
                break;
        }
        Pump(SystemDoubleClickTime() + 100);
        Assert.HasCount(expected.Length, sent);
        for (int i = 0; i < expected.Length; i++) Assert.AreEqual(expected[i], sent[i], 1e-6);
    }

    private static VolumeFaderControl Volume(List<double> sent, double db)
    {
        var fader = (VolumeFaderControl)Create("volume", sent);
        fader.SetDbSilently(db);
        return fader;
    }

    private static double YOf(VolumeFaderControl fader, double db) => (double)Invoke(fader, "DbToY", db)!;
    private static double CapY(VolumeFaderControl fader) => YOf(fader, fader.Db);

    /// <summary>The first half of OnMouseLeftButtonDown needs a real mouse, so this starts where it knows the position.</summary>
    private static void Press(VolumeFaderControl fader, double y)
    {
        SetField(fader, "_dragging", true);
        Invoke(fader, "Grab", y);
    }

    private static int SystemDoubleClickTime() =>
        (int)(uint)typeof(VolumeFaderControl).GetMethod("GetDoubleClickTime", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!;

    // ── Helpers ─────────────────────────────────────────────

    private static FrameworkElement Create(string kind, List<double> sent)
    {
        FrameworkElement control;
        switch (kind)
        {
            case "volume":
                var volume = new VolumeFaderControl();
                volume.SetDbSilently(-20);
                volume.ValueCommitted += sent.Add;
                control = volume;
                break;
            case "knob":
                var knob = new KnobControl();
                knob.SetValueSilently(20);
                knob.ValueCommitted += sent.Add;
                control = knob;
                break;
            case "pan":
                var pan = new PanSliderControl();
                pan.SetValueSilently(20);
                pan.ValueCommitted += sent.Add;
                control = pan;
                break;
            case "linear":
                var linear = new LinearFaderControl();
                linear.SetValueSilently(20);
                linear.ValueCommitted += sent.Add;
                control = linear;
                break;
            default:
                var eq = new GraphicEqControl();
                eq.ParameterCommitted += (_, value) => sent.Add(value);
                control = eq;
                break;
        }
        control.RenderSize = new Size(200, Height); // Arranging it would also draw it, which needs the theme of the app.
        return control;
    }

    private static double Read(FrameworkElement control) => control switch
    {
        VolumeFaderControl volume => volume.Db,
        GraphicEqControl eq => Field<double>(eq, "_q"),
        _ => (double)control.GetType().GetProperty("Value")!.GetValue(control)!,
    };

    /// <summary>Moves the mouse to one of several places, each of which stands for another value.</summary>
    private static void MoveMouse(FrameworkElement control, int place)
    {
        switch (control)
        {
            case KnobControl knob: // Its value depends on how far the mouse is away from where it was pressed.
                var args = new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseMoveEvent };
                SetField(knob, "_dragStartValue", 20.0);
                SetField(knob, "_dragStartY", args.GetPosition(knob).Y + 5 * place);
                Invoke(knob, "OnMouseMove", args);
                break;
            case PanSliderControl pan: Invoke(pan, "ApplyX", 20.0 + 10 * place); break;
            default: Invoke(control, "Apply", 20.0 + 10 * place); break;
        }
    }

    private static MouseButtonEventArgs Release() => new(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent };

    private static void Pump(int milliseconds)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PumpUntil(() => watch.ElapsedMilliseconds >= milliseconds);
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.IsLessThan(deadline, DateTime.UtcNow, "Nothing happened.");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(1);
        }
    }
}
