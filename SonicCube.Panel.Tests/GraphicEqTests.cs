using System.Windows;
using System.Windows.Media;
using SonicCube.Panel.Controls;
using static SonicCube.Panel.Tests.ControlInteractionTests;

namespace SonicCube.Panel.Tests;

[STATestClass]
public sealed class GraphicEqTests
{
    [TestMethod]
    public void Curve_CachesUnchangedStateAndHoverButRebuildsForParameterOrSize()
    {
        var eq = new GraphicEqControl();
        Invoke(eq, "EnsureCurveCache", 320.0, 180.0);
        var original = Field<StreamGeometry>(eq, "_strokeGeometry");
        eq.SetPoint(0, 100, 0);
        eq.SetQ(0.7);
        SetField(eq, "_hoverIndex", 1);
        Invoke(eq, "EnsureCurveCache", 320.0, 180.0);
        Assert.AreSame(original, Field<StreamGeometry>(eq, "_strokeGeometry"));
        eq.SetQ(2);
        Invoke(eq, "EnsureCurveCache", 320.0, 180.0);
        var changed = Field<StreamGeometry>(eq, "_strokeGeometry");
        Assert.AreNotSame(original, changed);
        Invoke(eq, "EnsureCurveCache", 640.0, 180.0);
        Assert.AreNotSame(changed, Field<StreamGeometry>(eq, "_strokeGeometry"));
    }

    [TestMethod]
    public void FlatCurve_LeavesNoFillAroundZeroGain()
    {
        var eq = new GraphicEqControl();
        for (int i = 0; i < 3; i++) eq.SetPoint(i, 100 * Math.Pow(10, i), 0);
        Invoke(eq, "EnsureCurveCache", 320.0, 180.0);
        Assert.IsLessThanOrEqualTo(1.0, Field<StreamGeometry>(eq, "_fillGeometry").Bounds.Height);
        eq.SetPoint(1, 1000, 10);
        Invoke(eq, "EnsureCurveCache", 320.0, 180.0);
        Assert.IsGreaterThan(20.0, Field<StreamGeometry>(eq, "_fillGeometry").Bounds.Height);
    }

    /// <summary>The widths in octaves at half the height, measured on the official app's formula. A step is one pixel.</summary>
    [TestMethod]
    [DataRow(0.3, 3.67)]
    [DataRow(0.7, 1.91)]
    [DataRow(2.0, 0.71)]
    [DataRow(10.0, 0.14)]
    public void Curve_PeakGetsNarrowerWithAHigherQ(double q, double expectedOctaves)
    {
        const double width = 480, height = 200;
        var eq = new GraphicEqControl();
        foreach (int other in new[] { 0, 2 }) eq.SetPoint(other, 100, 0);
        eq.SetPoint(1, 1000, 12);
        eq.SetQ(q);
        Invoke(eq, "EnsureCurveCache", width, height);
        var figure = PathGeometry.CreateFromGeometry(Field<StreamGeometry>(eq, "_strokeGeometry")).Figures.Single();
        var points = figure.Segments.Cast<PolyLineSegment>().SelectMany(s => s.Points).ToArray();
        double PeakY(double gain) => Protocol.Models.ValueMapping.EqGainToNorm(gain) * height;
        Assert.AreEqual(PeakY(12), points.Min(p => p.Y), 0.6, "Even a narrow peak reaches its full height.");
        var above = points.Where(p => p.Y <= PeakY(6)).ToArray();
        double Octaves(double pixels) => pixels / (width * 0.92) * Math.Log2(1000);
        Assert.AreEqual(expectedOctaves, Octaves(above[^1].X - above[0].X), Octaves(2));
    }

    [TestMethod]
    [DataRow("capture")]
    [DataRow("disabled")]
    [DataRow("unloaded")]
    public void InterruptedDrag_RestoresLatestPointWithoutWriting(string interruption)
    {
        var eq = new GraphicEqControl();
        int writes = 0;
        eq.ParameterCommitted += (_, _) => writes++;
        SetField(eq, "_dragIndex", 1);
        Field<double[]>(eq, "_freq")[1] = 4000;
        Field<double[]>(eq, "_gain")[1] = 12;
        eq.SetPoint(1, 1200, -3);
        Interrupt(eq, interruption);
        Assert.AreEqual(-1, Field<int>(eq, "_dragIndex"));
        Assert.AreEqual(1200, Field<double[]>(eq, "_freq")[1]);
        Assert.AreEqual(-3, Field<double[]>(eq, "_gain")[1]);
        Assert.AreEqual(0, writes);
    }

    [TestMethod]
    [DataRow(0, 0, 1)]
    [DataRow(1, 2, 4)]
    [DataRow(2, 5, 6)]
    public void CommittedPoint_IgnoresSnapshotsUntilEachValueIsAnswered(int point, int freqParameter, int gainParameter)
    {
        var eq = new GraphicEqControl();
        var sent = new List<(int, float)>();
        eq.ParameterCommitted += (parameter, value) => sent.Add((parameter, value));
        eq.SetPoint(point, 1000, 0);
        MovePoint(eq, point, 2000, 6);
        CollectionAssert.AreEqual(new[] { (freqParameter, 2000f), (gainParameter, 6f) }, sent);

        eq.SetPoint(point, 1000, 0);
        AssertPoint(eq, point, 2000, 6);
        eq.SetPoint(point, 2000, 0); // read back after the frequency write, before the gain write
        eq.CompletePendingWrite(freqParameter);
        AssertPoint(eq, point, 2000, 6);
        eq.SetPoint(point, 2000, 5.9); // the device's own rounding wins once the write is answered
        eq.CompletePendingWrite(gainParameter);
        AssertPoint(eq, point, 2000, 5.9);
        eq.SetPoint(point, 500, -3);
        AssertPoint(eq, point, 500, -3);
    }

    [TestMethod]
    public void FailedOrLostWrite_RestoresTheLastDeviceValue()
    {
        var eq = new GraphicEqControl();
        eq.SetPoint(1, 1000, 0);
        MovePoint(eq, 1, 2000, 6);
        eq.CompletePendingWrite(2);
        AssertPoint(eq, 1, 1000, 6); // only the failed value goes back
        Wheel(eq);
        eq.ResetSynchronization();
        AssertPoint(eq, 1, 1000, 0);
        Assert.AreEqual(0.7, Field<double>(eq, "_q"));
    }

    [TestMethod]
    public void LateAnswer_DoesNotMoveThePointBeingDragged()
    {
        var eq = new GraphicEqControl();
        MovePoint(eq, 1, 2000, 6);
        SetField(eq, "_dragIndex", 1);
        Field<double[]>(eq, "_gain")[1] = 9;
        eq.SetPoint(1, 2000, 6);
        eq.CompletePendingWrite(2);
        eq.CompletePendingWrite(4);
        AssertPoint(eq, 1, 2000, 9);
        Interrupt(eq, "capture");
        AssertPoint(eq, 1, 2000, 6);
    }

    [TestMethod]
    public void QWheelSteps_AreNotLostToLateSnapshots()
    {
        var eq = new GraphicEqControl();
        var sent = new List<float>();
        eq.ParameterCommitted += (_, value) => sent.Add(value);
        eq.SetQ(1);
        for (int i = 0; i < 4; i++)
        {
            Wheel(eq);
            eq.SetQ(1.05); // the answer to the first step keeps arriving
        }
        Assert.AreEqual(1.2f, sent[^1], 1e-4f);
        Assert.AreEqual(1.2, Field<double>(eq, "_q"), 1e-6);
        eq.SetQ(1.2);
        eq.CompletePendingWrite(3);
        eq.SetQ(2);
        Assert.AreEqual(2.0, Field<double>(eq, "_q"));
    }

    private static void MovePoint(GraphicEqControl eq, int point, double freq, double gain)
    {
        Field<double[]>(eq, "_freq")[point] = freq;
        Field<double[]>(eq, "_gain")[point] = gain;
        Invoke(eq, "Commit", point);
    }

    private static void AssertPoint(GraphicEqControl eq, int point, double freq, double gain)
    {
        Assert.AreEqual(freq, Field<double[]>(eq, "_freq")[point]);
        Assert.AreEqual(gain, Field<double[]>(eq, "_gain")[point]);
    }
}
