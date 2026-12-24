using SonicCube.Tray.Device;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class ReconnectBackoffTests
{
    [TestMethod]
    public void FirstAttemptIsImmediate() => Assert.IsTrue(new ReconnectBackoff().CanAttempt(0));

    [TestMethod]
    public void ConsecutiveFailuresIncreaseDelayUpToCap()
    {
        var backoff = new ReconnectBackoff();
        long now = 1_000;
        foreach (long expected in new long[] { 2_000, 4_000, 8_000, 16_000, 30_000, 30_000 })
        {
            Assert.AreEqual(expected, backoff.RecordFailure(now));
            Assert.IsFalse(backoff.CanAttempt(now + expected - 1));
            now += expected;
            Assert.IsTrue(backoff.CanAttempt(now));
        }
    }

    [TestMethod]
    public void ResetAllowsImmediateAttemptAndRestartsDelay()
    {
        var backoff = new ReconnectBackoff();
        backoff.RecordFailure(0);
        backoff.RecordFailure(0);
        backoff.Reset();
        Assert.IsTrue(backoff.CanAttempt(0));
        Assert.AreEqual(2_000L, backoff.RecordFailure(0));
    }
}
