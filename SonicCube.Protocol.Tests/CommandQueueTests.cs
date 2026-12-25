using SonicCube.Shared.Ipc;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class CommandQueueTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static SerialCommandQueue<string, Func<CancellationToken, Task<string>>, string> CreateQueue() => CreateQueue<string>();
    /// <summary>The value of a continuous write is what it does. Writes made together run one after the other.</summary>
    private static SerialCommandQueue<TKey, Func<CancellationToken, Task<string>>, string> CreateQueue<TKey>() where TKey : notnull =>
        new((code, _) => code, async (writes, ct) =>
        {
            var results = new string[writes.Count];
            for (int i = 0; i < results.Length; i++) results[i] = await writes[i].Value(ct);
            return results;
        });

    [TestMethod]
    [DataRow(100)]
    [DataRow(200)]
    [DataRow(300)]
    public async Task SlowDevice_DragKeepsInFlightAndLatestOnly(int deviceLatencyMs)
    {
        var queue = CreateQueue();
        var started = Gate();
        var release = Gate();
        var writes = new List<int>();
        int active = 0, maximumActive = 0;
        async Task<string> Write(int value, CancellationToken ct)
        {
            maximumActive = Math.Max(maximumActive, ++active);
            try
            {
                writes.Add(value);
                if (value == 0) { started.SetResult(); await release.Task.WaitAsync(ct); }
                await Task.Delay(deviceLatencyMs, ct); // Device write + readback latency.
                return "ok";
            }
            finally { active--; }
        }
        try
        {
            var first = queue.EnqueueLatest("volume:0", ct => Write(0, ct), Budget);
            await started.Task.WaitAsync(Budget);
            var requests = Enumerable.Range(1, 100)
                .Select(value => queue.EnqueueLatest("volume:0", ct => Write(value, ct), Budget)).ToArray();
            Assert.AreEqual(1, queue.PendingCount);
            foreach (var superseded in requests[..^1]) Assert.AreEqual("superseded", await superseded.WaitAsync(Budget));
            release.SetResult();
            Assert.AreEqual("ok", await first.WaitAsync(Budget));
            Assert.AreEqual("ok", await requests[^1].WaitAsync(Budget));
            CollectionAssert.AreEqual(new[] { 0, 100 }, writes);
            Assert.AreEqual(1, maximumActive);
        }
        finally { queue.Stop(); await queue.Completion.WaitAsync(Budget); }
    }

    [TestMethod]
    public async Task DistinctFullAddressesAndFxKeys_RetainTheirOwnLatestValues()
    {
        var queue = CreateQueue<(uint Address, int Module, int Parameter)>();
        var started = Gate();
        var release = Gate();
        var writes = new List<string>();
        try
        {
            var blocker = queue.Enqueue(async ct => { started.SetResult(); await release.Task.WaitAsync(ct); return "ok"; }, Budget);
            await started.Task.WaitAsync(Budget);
            var old = queue.EnqueueLatest((0x00010010, -1, -1), _ => { writes.Add("old"); return Task.FromResult("ok"); }, Budget);
            var a = queue.EnqueueLatest((0x00010010, -1, -1), _ => { writes.Add("ch0"); return Task.FromResult("ok"); }, Budget);
            var b = queue.EnqueueLatest((0x00010110, -1, -1), _ => { writes.Add("ch1"); return Task.FromResult("ok"); }, Budget);
            var c = queue.EnqueueLatest((0, 1, 3), _ => { writes.Add("fx1:3"); return Task.FromResult("ok"); }, Budget);
            var d = queue.EnqueueLatest((0, 2, 3), _ => { writes.Add("fx2:3"); return Task.FromResult("ok"); }, Budget);
            var e = queue.EnqueueLatest((0, 2, 4), _ => { writes.Add("fx2:4"); return Task.FromResult("ok"); }, Budget);
            Assert.AreEqual(5, queue.PendingCount);
            Assert.AreEqual("superseded", await old.WaitAsync(Budget));
            release.SetResult();
            await Task.WhenAll(blocker, a, b, c, d, e).WaitAsync(Budget);
            CollectionAssert.AreEqual(new[] { "ch0", "ch1", "fx1:3", "fx2:3", "fx2:4" }, writes);
        }
        finally { queue.Stop(); await queue.Completion.WaitAsync(Budget); }
    }

    [TestMethod]
    public async Task ResetAndAlgorithm_AreOrderingBarriersForContinuousWrites()
    {
        var queue = CreateQueue();
        var started = Gate();
        var release = Gate();
        var writes = new List<string>();
        Task<string> Write(string value, CancellationToken _) { writes.Add(value); return Task.FromResult("ok"); }
        try
        {
            var blocker = queue.Enqueue(async ct => { started.SetResult(); await release.Task.WaitAsync(ct); return "ok"; }, Budget);
            await started.Task.WaitAsync(Budget);
            var old = queue.EnqueueLatest("fx:0:1", ct => Write("old", ct), Budget);
            var before = queue.EnqueueLatest("fx:0:1", ct => Write("before-reset", ct), Budget);
            var reset = queue.Enqueue(ct => Write("reset", ct), Budget);
            var after = queue.EnqueueLatest("fx:0:1", ct => Write("after-reset", ct), Budget);
            var algorithm = queue.Enqueue(ct => Write("algorithm", ct), Budget);
            var defaults = queue.EnqueueLatest("fx:0:1", ct => Write("default", ct), Budget);
            var final = queue.EnqueueLatest("fx:0:1", ct => Write("final", ct), Budget);
            Assert.AreEqual("superseded", await old.WaitAsync(Budget));
            Assert.AreEqual("superseded", await defaults.WaitAsync(Budget));
            release.SetResult();
            await Task.WhenAll(blocker, before, reset, after, algorithm, final).WaitAsync(Budget);
            CollectionAssert.AreEqual(new[] { "before-reset", "reset", "after-reset", "algorithm", "final" }, writes);
        }
        finally { queue.Stop(); await queue.Completion.WaitAsync(Budget); }
    }

    [TestMethod]
    public async Task ContinuousWritesInARow_RunTogetherButNeverPastACommand()
    {
        var started = Gate();
        var release = Gate();
        var groups = new List<string>();
        SerialCommandQueue<string, int, string> queue = null!;
        queue = new((code, _) => code, (writes, _) =>
        {
            groups.Add(string.Join(" ", writes.Select(w => $"{w.Key}={w.Value}")));
            return Task.FromResult(writes.Select(w => queue.HasNewer(w.Key) ? "newer" : $"{w.Key} done").ToArray());
        });
        try
        {
            var blocker = queue.Enqueue(async ct => { started.SetResult(); await release.Task.WaitAsync(ct); return "ok"; }, Budget);
            await started.Task.WaitAsync(Budget);
            Assert.IsFalse(queue.HasNewer("a"));
            var a1 = queue.EnqueueLatest("a", 1, Budget);
            Assert.IsTrue(queue.HasNewer("a"));
            var b1 = queue.EnqueueLatest("b", 1, Budget);
            var command = queue.Enqueue(_ => { groups.Add("command"); return Task.FromResult("ok"); }, Budget);
            var a2 = queue.EnqueueLatest("a", 2, Budget);
            using var gone = new CancellationTokenSource();
            var b2 = queue.EnqueueLatest("b", 2, Budget, gone.Token);
            gone.Cancel(); // This caller gave up, so the value will never be written.
            var a3 = queue.EnqueueLatest("a", 3, Budget);
            release.SetResult();
            await Task.WhenAll(blocker, a1, b1, command, a2, b2, a3).WaitAsync(Budget);

            CollectionAssert.AreEqual(new[] { "a=1 b=1", "command", "a=3" }, groups);
            Assert.AreEqual("newer", await a1);
            Assert.AreEqual("b done", await b1);
            Assert.AreEqual("superseded", await a2);
            Assert.AreEqual("cancelled", await b2);
            Assert.AreEqual("a done", await a3);
        }
        finally { queue.Stop(); await queue.Completion.WaitAsync(Budget); }
    }

    [TestMethod]
    public async Task ExpiredCommandBetweenTwoValues_LeavesOnlyTheLaterOne()
    {
        var queue = CreateQueue();
        var started = Gate();
        var release = Gate();
        var writes = new List<string>();
        Task<string> Write(string value) { writes.Add(value); return Task.FromResult("ok"); }
        try
        {
            var blocker = queue.Enqueue(async ct => { started.SetResult(); await release.Task.WaitAsync(ct); return "ok"; }, Budget);
            await started.Task.WaitAsync(Budget);
            var first = queue.EnqueueLatest("a", _ => Write("first"), Budget);
            Assert.AreEqual("timeout", await queue.Enqueue(_ => Write("never"), TimeSpan.Zero));
            var second = queue.EnqueueLatest("a", _ => Write("second"), Budget);
            release.SetResult();
            await Task.WhenAll(blocker, first, second).WaitAsync(Budget);
            Assert.AreEqual("superseded", await first);
            Assert.AreEqual("ok", await second);
            CollectionAssert.AreEqual(new[] { "second" }, writes);
        }
        finally { queue.Stop(); await queue.Completion.WaitAsync(Budget); }
    }

    [TestMethod]
    public async Task FailedGroup_FailsEveryWriteInIt()
    {
        var release = Gate();
        var queue = new SerialCommandQueue<string, int, string>((code, ex) => $"{code} {ex?.Message}", (_, _) => throw new InvalidOperationException("broken"));
        try
        {
            var blocker = queue.Enqueue(async ct => { await release.Task.WaitAsync(ct); return "ok"; }, Budget);
            var writes = new[] { queue.EnqueueLatest("a", 1, Budget), queue.EnqueueLatest("b", 1, Budget) };
            release.SetResult();
            foreach (var result in await Task.WhenAll(writes).WaitAsync(Budget)) Assert.AreEqual("error broken", result);
            Assert.AreEqual("ok", await queue.Enqueue(_ => Task.FromResult("ok"), Budget).WaitAsync(Budget));
        }
        finally { queue.Stop(); await queue.Completion.WaitAsync(Budget); }
    }

    [TestMethod]
    public async Task FullQueue_RefusesNewCommandsUntilThereIsRoom()
    {
        var queue = CreateQueue();
        int max = SerialCommandQueue<string, Func<CancellationToken, Task<string>>, string>.MaxPending;
        var started = Gate();
        var release = Gate();
        using var gone = new CancellationTokenSource();
        int ran = 0;
        Task<string> Run(CancellationToken _) { ran++; return Task.FromResult("ok"); }
        try
        {
            var blocker = queue.Enqueue(async ct => { started.SetResult(); await release.Task.WaitAsync(ct); return "ok"; }, Budget);
            await started.Task.WaitAsync(Budget);
            var value = queue.EnqueueLatest("a", Run, Budget);
            var kept = Enumerable.Range(0, max - 11).Select(_ => queue.Enqueue(Run, Budget)).ToArray();
            var abandoned = Enumerable.Range(0, 9).Select(_ => queue.Enqueue(Run, Budget, gone.Token)).ToArray();
            var last = queue.EnqueueLatest("b", Run, Budget);
            Assert.AreEqual(max, queue.PendingCount);

            Assert.AreEqual("busy", await queue.Enqueue(Run, Budget).WaitAsync(Budget));
            Assert.AreEqual("busy", await queue.EnqueueLatest("c", Run, Budget).WaitAsync(Budget));
            Assert.AreEqual(max, queue.PendingCount);

            gone.Cancel(); // For example, the Panel has been closed.
            var fits = queue.Enqueue(Run, Budget);
            Assert.AreEqual(max - 8, queue.PendingCount);
            release.SetResult();
            var results = await Task.WhenAll([value, .. kept, last, fits]).WaitAsync(Budget);
            Assert.IsTrue(results.All(r => r == "ok"));
            Assert.AreEqual(max - 11 + 3, ran);
            foreach (var command in abandoned) Assert.AreEqual("cancelled", await command);
        }
        finally { queue.Stop(); await queue.Completion.WaitAsync(Budget); }
    }

    [TestMethod]
    public async Task PendingExpiryAndConnectionCancellation_NeverExecuteLater()
    {
        var queue = CreateQueue();
        var started = Gate();
        var release = Gate();
        using var connection = new CancellationTokenSource();
        int writes = 0;
        try
        {
            var blocker = queue.Enqueue(async ct => { started.SetResult(); await release.Task.WaitAsync(ct); return "ok"; }, Budget);
            await started.Task.WaitAsync(Budget);
            var expired = queue.EnqueueLatest("a", _ => { writes++; return Task.FromResult("ok"); }, TimeSpan.FromMilliseconds(40));
            var cancelled = queue.EnqueueLatest("b", _ => { writes++; return Task.FromResult("ok"); }, Budget, connection.Token);
            connection.Cancel();
            Assert.AreEqual("timeout", await expired.WaitAsync(Budget));
            Assert.AreEqual("cancelled", await cancelled.WaitAsync(Budget));
            Assert.AreEqual("timeout", await queue.Enqueue(_ => { writes++; return Task.FromResult("ok"); }, TimeSpan.Zero));
            release.SetResult();
            await blocker.WaitAsync(Budget);
            await queue.Enqueue(_ => Task.FromResult("drained"), Budget).WaitAsync(Budget);
            Assert.AreEqual(0, writes);
        }
        finally { queue.Stop(); await queue.Completion.WaitAsync(Budget); }
    }

    [TestMethod]
    public async Task InFlightTimeout_CancelsBeforeNextCommandRuns()
    {
        var queue = CreateQueue();
        var started = Gate();
        bool active = false, laterWrite = false;
        try
        {
            var expired = queue.Enqueue(async ct =>
            {
                active = true;
                started.SetResult();
                try { await Task.Delay(300, ct); laterWrite = true; return "ok"; }
                finally { active = false; }
            }, TimeSpan.FromMilliseconds(100));
            await started.Task.WaitAsync(Budget);
            var next = queue.Enqueue(_ => Task.FromResult(active ? "overlap" : "ok"), Budget);
            Assert.AreEqual("timeout", await expired.WaitAsync(Budget));
            Assert.AreEqual("ok", await next.WaitAsync(Budget));
            Assert.IsFalse(laterWrite);
        }
        finally { queue.Stop(); await queue.Completion.WaitAsync(Budget); }
    }

    [TestMethod]
    public async Task Shutdown_CompletesQueuedAndInFlightRequestsAndRejectsNewWork()
    {
        var queue = CreateQueue();
        var started = Gate();
        int writes = 0;
        var running = queue.Enqueue(async ct => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); return "ok"; }, Budget);
        await started.Task.WaitAsync(Budget);
        var pending = queue.EnqueueLatest("a", _ => { writes++; return Task.FromResult("ok"); }, Budget);
        queue.Stop();
        Assert.AreEqual("shutdown", await running.WaitAsync(Budget));
        Assert.AreEqual("shutdown", await pending.WaitAsync(Budget));
        Assert.AreEqual("shutdown", await queue.Enqueue(_ => Task.FromResult("ok"), Budget));
        await queue.Completion.WaitAsync(Budget);
        Assert.AreEqual(0, queue.PendingCount);
        Assert.AreEqual(0, writes);
        Assert.IsFalse(queue.HasPendingWork);
    }
}
