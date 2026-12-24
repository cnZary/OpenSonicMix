using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SonicCube.Panel.Controls;

namespace SonicCube.Panel.Tests;

[STATestClass]
public sealed class ControlInteractionTests
{
    [TestMethod]
    public void Volume_ExternalChangeAllowsPreviouslySentValueAndFailedWriteCanRetry()
    {
        var fader = new VolumeFaderControl();
        var sent = new List<double>();
        fader.ValueCommitted += sent.Add;
        fader.SetDbSilently(-12);
        Submit(fader, -6);
        fader.SetDbSilently(-6);
        fader.SetDbSilently(-12);
        Submit(fader, -6);
        CollectionAssert.AreEqual(new double[] { -6, -6 }, sent);
        fader.CompletePendingWrite(-6, false);
        fader.SetDbSilently(-12);
        Assert.AreEqual(-12, fader.Db);
        Submit(fader, -6);
        Assert.HasCount(3, sent);
    }

    [TestMethod]
    public void Volume_StaleCompletionDoesNotReleaseNewerTargetAndResetAcceptsAuthority()
    {
        var fader = new VolumeFaderControl();
        fader.SetDbSilently(-12);
        Submit(fader, -6);
        Submit(fader, -3);
        fader.CompletePendingWrite(-6, false);
        fader.SetDbSilently(-12);
        Assert.AreEqual(-3, fader.Db);
        fader.ResetSynchronization();
        fader.SetDbSilently(-18);
        Assert.AreEqual(-18, fader.Db);
        fader.CompletePendingWrite(-3, true);
        Assert.AreEqual(-18, fader.Db);
    }

    [TestMethod]
    public void Volume_QuantizedSuccessfulReadbackDoesNotRemainBlocked()
    {
        var fader = new VolumeFaderControl();
        fader.SetDbSilently(-12);
        Submit(fader, -3.2);
        fader.SetDbSilently(-3);
        fader.CompletePendingWrite(-3.2, true);
        fader.SetDbSilently(-3);
        Assert.AreEqual(-3, fader.Db);
    }

    [TestMethod]
    public void Volume_CompletionWhileNewerValueIsQueuedDoesNotReplacePreview()
    {
        var fader = new VolumeFaderControl();
        fader.SetDbSilently(-12);
        Submit(fader, -6);
        fader.Db = -3;
        Invoke(fader, "QueueSend", -3.0);
        fader.CompletePendingWrite(-6, false);
        fader.SetDbSilently(-12);
        Assert.AreEqual(-3, fader.Db);
        Invoke(fader, "FlushPending");
        Assert.AreEqual(-3, Field<double>(fader, "_awaitingConfirmDb"));
    }

    [TestMethod]
    public void Volume_InterruptedDragKeepsAlreadySentValueAndNormalReleaseCommitsOnce()
    {
        var fader = new VolumeFaderControl();
        var sent = new List<double>();
        fader.ValueCommitted += sent.Add;
        fader.SetDbSilently(-12);
        Submit(fader, -6);
        SetField(fader, "_dragging", true);
        fader.Db = -3;
        Invoke(fader, "QueueSend", -3.0);
        Interrupt(fader, "capture");
        Assert.AreEqual(-6, fader.Db);
        Assert.HasCount(1, sent);
        fader.CompletePendingWrite(-6, true);
        SetField(fader, "_dragging", true);
        fader.Db = -3;
        Invoke(fader, "QueueSend", -3.0);
        Invoke(fader, "OnMouseLeftButtonUp", new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Interrupt(fader, "capture");
        Invoke(fader, "FlushPending");
        CollectionAssert.AreEqual(new double[] { -6, -3 }, sent);
    }

    [TestMethod]
    public void Volume_AllValuePathsNotifyTheSameReadoutAndStaleSnapshotDoesNot()
    {
        var fader = new VolumeFaderControl();
        double readout = double.NaN;
        fader.ValueChanging += value => readout = value;
        fader.SetDbSilently(-12);
        Submit(fader, -6);
        Assert.AreEqual(-6, readout);
        fader.SetDbSilently(-12);
        Assert.AreEqual(fader.Db, readout);
        Invoke(fader, "OnMouseWheel", new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = Mouse.MouseWheelEvent });
        Assert.AreEqual(-5, readout);
        fader.CompletePendingWrite(-5, false);
        Assert.AreEqual(-12, readout);
    }

    [TestMethod]
    [DataRow(Key.Up, -11.0)]
    [DataRow(Key.Down, -13.0)]
    [DataRow(Key.PageUp, -7.0)]
    [DataRow(Key.PageDown, -17.0)]
    [DataRow(Key.Home, 10.0)]
    [DataRow(Key.End, -51.0)]
    public void Volume_KeyboardUpdatesThumbReadoutAndFinalWriteTogether(Key key, double expected)
    {
        var fader = new VolumeFaderControl();
        fader.SetDbSilently(-12);
        double readout = -12;
        var sent = new List<double>();
        fader.ValueChanging += value => readout = value;
        fader.ValueCommitted += sent.Add;
        fader.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new TestPresentationSource(), 0, key)
        {
            RoutedEvent = Keyboard.KeyDownEvent
        });
        Assert.AreEqual(expected, fader.Db);
        Assert.AreEqual(expected, readout);
        CollectionAssert.AreEqual(new[] { expected }, sent);
        fader.SetDbSilently(-12);
        Assert.AreEqual(expected, fader.Db, "An earlier snapshot must not replace the keyboard preview.");
        Assert.AreEqual(expected, readout);
        fader.CompletePendingWrite(expected, false);
        Assert.AreEqual(-12, fader.Db);
        Assert.AreEqual(-12, readout);
    }

    [TestMethod]
    [DataRow("capture")]
    [DataRow("disabled")]
    [DataRow("unloaded")]
    public void Volume_InterruptedDragDropsUnsentBatchAndStopsItsTimer(string interruption)
    {
        var fader = new VolumeFaderControl();
        int sent = 0;
        fader.ValueCommitted += _ => sent++;
        fader.SetDbSilently(-12);
        SetField(fader, "_dragging", true);
        fader.Db = -3;
        Invoke(fader, "QueueSend", -3.0);
        Interrupt(fader, interruption);
        Invoke(fader, "FlushPending");
        Assert.AreEqual(0, sent);
        Assert.AreEqual(-12, fader.Db);
        Assert.IsFalse(Field<DispatcherTimer>(fader, "_sendTimer").IsEnabled);
        fader.SetDbSilently(-18);
        Assert.AreEqual(-18, fader.Db);
    }

    [TestMethod]
    [DataRow("capture")]
    [DataRow("disabled")]
    [DataRow("unloaded")]
    public void OtherControls_InterruptedDragRestoresLatestSnapshotWithoutCommit(string interruption)
    {
        var knob = new KnobControl();
        knob.Configure(0, 100, 1, 0, "Send");
        var linear = new LinearFaderControl();
        var pan = new PanSliderControl();
        int sent = 0;
        knob.ValueCommitted += _ => sent++;
        linear.ValueCommitted += _ => sent++;
        pan.ValueCommitted += _ => sent++;
        foreach (var control in new FrameworkElement[] { knob, linear, pan })
        {
            Invoke(control, "SetValueSilently", 10.0);
            SetField(control, "_dragging", true);
            control.SetValue(control is KnobControl ? KnobControl.ValueProperty : control is LinearFaderControl ? LinearFaderControl.ValueProperty : PanSliderControl.ValueProperty, 30.0);
            Invoke(control, "SetValueSilently", 20.0);
            Interrupt(control, interruption);
            Assert.IsFalse(Field<bool>(control, "_dragging"));
            Assert.AreEqual(20.0, (double)control.GetType().GetProperty("Value")!.GetValue(control)!);
        }
        Assert.AreEqual(0, sent);
    }

    [TestMethod]
    public void Knob_DisableCancelsUncommittedText()
    {
        var knob = new KnobControl();
        knob.Configure(0, 100, 1, 10, "Send");
        int sent = 0;
        knob.ValueCommitted += _ => sent++;
        var editor = Field<TextBox>(knob, "_editor");
        editor.Text = "90";
        editor.Visibility = Visibility.Visible;
        knob.IsEnabled = false;
        Invoke(knob, "CommitEditor");
        Assert.AreEqual(10, knob.Value);
        Assert.AreEqual(0, sent);
        Assert.AreEqual(Visibility.Collapsed, editor.Visibility);
    }

    private static void Submit(VolumeFaderControl fader, double value)
    {
        fader.Db = value;
        Invoke(fader, "QueueSend", value);
        Invoke(fader, "FlushPending");
    }

    [TestMethod]
    [DataRow("knob")]
    [DataRow("pan")]
    [DataRow("linear")]
    public void AnsweredContinuousWrite_ShowsTheRetainedSnapshotAndAllowsRetry(string kind)
    {
        var control = CreateContinuousControl(kind);
        Invoke(control, "SetValueSilently", 10.0);
        Wheel(control);
        Assert.AreEqual(11.0, ContinuousValue(control));
        Invoke(control, "SetValueSilently", 12.0);
        Assert.AreEqual(11.0, ContinuousValue(control), "The snapshot is retained until the write is answered.");
        Invoke(control, "CompletePendingWrite");
        Assert.AreEqual(12.0, ContinuousValue(control), "The answer must show the retained snapshot immediately.");
        Wheel(control);
        Assert.AreEqual(13.0, ContinuousValue(control));
        Invoke(control, "SetValueSilently", 12.0);
        Invoke(control, "CompletePendingWrite");
        Assert.AreEqual(12.0, ContinuousValue(control));
    }

    [TestMethod]
    [DataRow("knob")]
    [DataRow("pan")]
    [DataRow("linear")]
    public void ContinuousAnswer_DoesNotMoveANewDrag(string kind)
    {
        var control = CreateContinuousControl(kind);
        Invoke(control, "SetValueSilently", 10.0);
        Wheel(control);
        Invoke(control, "SetValueSilently", 10.0);
        // A new drag may initially still have the previous committed value.
        SetField(control, "_dragging", true);
        Invoke(control, "CompletePendingWrite");
        Assert.AreEqual(11.0, ContinuousValue(control));
        Interrupt(control, "capture");
        Assert.AreEqual(10.0, ContinuousValue(control));
    }

    [TestMethod]
    [DataRow("knob", "disabled")]
    [DataRow("knob", "unloaded")]
    [DataRow("pan", "disabled")]
    [DataRow("pan", "unloaded")]
    [DataRow("linear", "disabled")]
    [DataRow("linear", "unloaded")]
    public void ContinuousWrite_InterruptedAfterWheelRestoresAuthorityWithoutDrag(string kind, string interruption)
    {
        var control = CreateContinuousControl(kind);
        Invoke(control, "SetValueSilently", 10.0);
        Wheel(control);
        Invoke(control, "SetValueSilently", 12.0);
        Interrupt(control, interruption);
        Assert.AreEqual(12.0, ContinuousValue(control));
        Invoke(control, "SetValueSilently", 14.0);
        Assert.AreEqual(14.0, ContinuousValue(control), "Interruption must stop waiting for the answer too.");
    }

    [TestMethod]
    public void Knob_FastTextAnswerShowsAuthorityAndEarlierAnswerPreservesTypedText()
    {
        var knob = new KnobControl();
        knob.Configure(0, 100, 1, 10, "Send");
        var editor = Field<TextBox>(knob, "_editor");
        knob.ValueCommitted += _ =>
        {
            knob.SetValueSilently(12);
            knob.CompletePendingWrite();
        };
        editor.Text = "30";
        editor.Visibility = Visibility.Visible;
        Invoke(knob, "CommitEditor");
        Assert.AreEqual(12, knob.Value);
        knob.Value = 30;
        editor.Text = "40";
        editor.Visibility = Visibility.Visible;
        knob.CompletePendingWrite();
        Assert.AreEqual(12, knob.Value);
        Assert.AreEqual("40", editor.Text);
        Assert.AreEqual(Visibility.Visible, editor.Visibility);
    }

    [TestMethod]
    [DataRow(1.0, 29.4, "29", "35", 35.0)]
    [DataRow(0.01, 1.2345, "1.23", "1.5", 1.5)]
    public void Knob_LeavingTheNumberUntouchedKeepsAndSendsNothing(double step, double value, string shown, string typed, double expected)
    {
        var knob = new KnobControl();
        knob.Configure(0, 100, step, 0, "Send");
        _ = new Grid { Children = { knob } }; // The editor opens inside the knob's parent.
        var sent = new List<double>();
        knob.ValueCommitted += sent.Add;
        var editor = Field<TextBox>(knob, "_editor");
        void Open()
        {
            Invoke(knob, "BeginEdit", new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            Assert.AreEqual(Visibility.Visible, editor.Visibility);
        }
        void PressEnter() => editor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new TestPresentationSource(), 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });

        knob.SetValueSilently(value);
        foreach (var leave in new Action[] { () => editor.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent)), PressEnter })
        {
            Open();
            Assert.AreEqual(shown, editor.Text);
            leave();
            Assert.AreEqual(Visibility.Collapsed, editor.Visibility);
            Assert.AreEqual(value, knob.Value);
            Assert.IsEmpty(sent);
        }

        // A snapshot that arrives while the number is open must survive as well.
        Open();
        knob.SetValueSilently(value + 1);
        PressEnter();
        Assert.AreEqual(value + 1, knob.Value);
        Assert.IsEmpty(sent);

        Open();
        editor.Text = typed;
        PressEnter();
        Assert.HasCount(1, sent);
        Assert.AreEqual(expected, sent[0], 1e-9);
        Assert.AreEqual(expected, knob.Value, 1e-9);
    }

    [TestMethod]
    [DataRow("29.4", 29.4)]
    [DataRow("29,4", 29.4)]
    [DataRow(" 7 ", 7.0)]
    [DataRow("-3", 0.0)]
    [DataRow("250", 100.0)]
    [DataRow("nan", null)]
    [DataRow("NaN", null)]
    [DataRow("Infinity", null)]
    [DataRow("-\u221E", null)]
    [DataRow("1e999", null)]
    [DataRow("1,2,3", null)]
    [DataRow("abc", null)]
    [DataRow("", null)]
    public void Knob_TypedTextIsReadAsANumberOrIgnored(string typed, double? expected)
    {
        var knob = new KnobControl();
        knob.Configure(0, 100, 0.1, 0, "Send");
        knob.SetValueSilently(10);
        var sent = new List<double>();
        knob.ValueCommitted += sent.Add;
        var editor = Field<TextBox>(knob, "_editor");
        editor.Text = typed;
        editor.Visibility = Visibility.Visible;
        Invoke(knob, "CommitEditor");
        Assert.AreEqual(Visibility.Collapsed, editor.Visibility);
        Assert.AreEqual(expected ?? 10, knob.Value, 1e-9);
        Assert.HasCount(expected is null ? 0 : 1, sent);
        if (expected is not null) Assert.AreEqual(expected.Value, sent[0], 1e-9);
    }

    private static FrameworkElement CreateContinuousControl(string kind) => kind switch
    {
        "knob" => new KnobControl(),
        "pan" => new PanSliderControl(),
        _ => new LinearFaderControl(),
    };

    private static double ContinuousValue(FrameworkElement control) => (double)control.GetType().GetProperty("Value")!.GetValue(control)!;

    internal static void Wheel(FrameworkElement control) => Invoke(control, "OnMouseWheel",
        new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = Mouse.MouseWheelEvent });

    internal static void Interrupt(FrameworkElement control, string interruption)
    {
        if (interruption == "disabled") control.IsEnabled = false;
        else if (interruption == "unloaded") control.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        else control.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
    }

    internal static object? Invoke(object owner, string name, params object[] args) => owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(owner, args);
    internal static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    internal static void SetField(object owner, string name, object value) => owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(owner, value);

    private sealed class TestPresentationSource : PresentationSource
    {
        public override Visual RootVisual { get; set; } = null!;
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null!;
    }
}
