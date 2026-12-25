using System.IO.Pipes;
using System.Text;
using SonicCube.Shared.Ipc;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class PipeConnectionTests
{
    [TestMethod]
    public async Task QueuedMetersKeepOnlyLatestWithoutReorderingReliableMessages()
    {
        string name = "soniccube-pipe-test-" + Guid.NewGuid().ToString("N");
        using var serverStream = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var clientStream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = serverStream.WaitForConnectionAsync();
        await clientStream.ConnectAsync(3000);
        await accept;
        using var server = new PipeConnection(serverStream);
        using var client = new PipeConnection(clientStream);
        var messages = new List<IpcMessage>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.MessageReceived += msg =>
        {
            messages.Add(msg);
            if (msg.Type == "end") completed.TrySetResult();
        };

        var first = client.SendAsync(new IpcMessage { Type = "first" });
        for (int i = 0; i < 10000; i++)
        {
            client.Post(new IpcMessage { Type = IpcMessageType.MeterUpdate, Meters = [i] });
            if (i == 5000) client.Post(new IpcMessage { Type = "middle" });
        }
        var last = client.SendAsync(new IpcMessage { Type = "end" });
        server.StartReadLoop();
        client.StartReadLoop();
        await Task.WhenAll(first, last, completed.Task).WaitAsync(TimeSpan.FromSeconds(3));

        CollectionAssert.AreEqual(new[] { "first", IpcMessageType.MeterUpdate, "middle", "end" }, messages.Select(m => m.Type).ToArray());
        Assert.AreEqual(9999f, messages[1].Meters![0]);
    }

    [TestMethod]
    public async Task BlockedPipeDropsObsoleteMetersAndSendsFinalValue()
    {
        string name = "soniccube-pipe-test-" + Guid.NewGuid().ToString("N");
        using var serverStream = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1024, 1024);
        using var clientStream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = serverStream.WaitForConnectionAsync();
        await clientStream.ConnectAsync(3000);
        await accept;
        using var server = new PipeConnection(serverStream);
        using var client = new PipeConnection(clientStream);
        server.StartReadLoop();
        var blocked = server.SendAsync(new IpcMessage { Type = "blocked", ErrorDetail = new string('x', 60000) });
        await Task.Delay(100);
        Assert.IsFalse(blocked.IsCompleted, "The unread pipe must apply backpressure before meter updates are queued.");
        for (int i = 0; i < 10000; i++)
            server.Post(new IpcMessage { Type = IpcMessageType.MeterUpdate, Meters = [i] });
        var reliable = server.SendAsync(new IpcMessage { Type = "command" });
        server.Post(new IpcMessage { Type = IpcMessageType.MeterUpdate, Meters = [-12f] });
        var last = server.SendAsync(new IpcMessage { Type = "end" });

        var messages = new List<IpcMessage>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.MessageReceived += msg =>
        {
            messages.Add(msg);
            if (msg.Type == "end") completed.TrySetResult();
        };
        client.StartReadLoop();
        await Task.WhenAll(blocked, reliable, last, completed.Task).WaitAsync(TimeSpan.FromSeconds(3));

        CollectionAssert.AreEqual(new[] { "blocked", IpcMessageType.MeterUpdate, "command", "end" }, messages.Select(m => m.Type).ToArray());
        Assert.AreEqual(-12f, messages[1].Meters![0], "Resuming a reader must deliver the latest level, not replay the obsolete ramp.");
    }

    [TestMethod]
    public async Task CancelledQueuedMessageIsNotWritten()
    {
        string name = "soniccube-pipe-test-" + Guid.NewGuid().ToString("N");
        using var serverStream = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var clientStream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = serverStream.WaitForConnectionAsync();
        await clientStream.ConnectAsync(3000);
        await accept;
        using var server = new PipeConnection(serverStream);
        using var client = new PipeConnection(clientStream);
        using var cancel = new CancellationTokenSource();
        var discarded = client.SendAsync(new IpcMessage { Type = "discard" }, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await discarded);
        var received = new TaskCompletionSource<IpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.MessageReceived += msg => received.TrySetResult(msg);
        server.StartReadLoop();
        client.StartReadLoop();
        await client.SendAsync(new IpcMessage { Type = "keep" });
        Assert.AreEqual("keep", (await received.Task.WaitAsync(TimeSpan.FromSeconds(3))).Type);
    }

    [TestMethod]
    public async Task DisposeCompletesWritesQueuedBehindBlockedPeer()
    {
        string name = "soniccube-pipe-test-" + Guid.NewGuid().ToString("N");
        using var serverStream = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1024, 1024);
        using var clientStream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = serverStream.WaitForConnectionAsync();
        await clientStream.ConnectAsync(3000);
        await accept;
        using var client = new PipeConnection(clientStream);
        client.StartReadLoop();
        var sends = Enumerable.Range(0, 12).Select(_ => client.SendAsync(new IpcMessage { Type = "test", ErrorDetail = new string('x', 60000) })).ToArray();
        for (int i = 0; i < 10000; i++)
            client.Post(new IpcMessage { Type = IpcMessageType.MeterUpdate, Meters = [i] });
        int disconnected = 0;
        client.Disconnected += () => Interlocked.Increment(ref disconnected);
        client.Dispose();
        foreach (var send in sends)
        {
            try { await send.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            Assert.IsTrue(send.IsCompleted);
        }
        client.Post(new IpcMessage { Type = IpcMessageType.MeterUpdate, Meters = [-12f] });
        client.Dispose();
        Assert.AreEqual(1, disconnected);
    }

    [TestMethod]
    public async Task PeerThatStopsReading_IsDisconnectedOnceTheQueueIsFull()
    {
        string name = "soniccube-pipe-test-" + Guid.NewGuid().ToString("N");
        using var serverStream = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1024, 1024);
        using var clientStream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = serverStream.WaitForConnectionAsync();
        await clientStream.ConnectAsync(3000);
        await accept;
        using var server = new PipeConnection(serverStream);
        server.StartReadLoop();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Disconnected += () => disconnected.TrySetResult();
        var blocked = server.SendAsync(new IpcMessage { Type = "blocked", ErrorDetail = new string('x', 60000) });
        await Task.Delay(100);

        for (int i = 0; i < PipeConnection.MaxQueuedMessages; i++) server.Post(new IpcMessage { Type = "state" });
        // Levels are not worth a connection, and an unanswered request can simply fail.
        for (int i = 0; i < 100; i++) server.Post(new IpcMessage { Type = IpcMessageType.MeterUpdate, Meters = [i] });
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await server.SendAsync(new IpcMessage { Type = "reply" }).WaitAsync(TimeSpan.FromSeconds(3)));
        await Task.Delay(100);
        Assert.IsTrue(server.IsConnected);
        Assert.IsFalse(server.Overflowed);

        // Without this one, the other side would show an old state for good.
        int closedBy = 0;
        server.Disconnected += () => Volatile.Write(ref closedBy, Environment.CurrentManagedThreadId);
        var posting = new Thread(() =>
        {
            server.Post(new IpcMessage { Type = "state" });
            Thread.Sleep(200); // Keeps this thread and its number in use.
        });
        posting.Start();
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        posting.Join();
        Assert.AreNotEqual(posting.ManagedThreadId, Volatile.Read(ref closedBy), "The sender may hold a lock that a subscriber needs.");
        Assert.IsTrue(server.Overflowed);
        Assert.IsFalse(server.IsConnected);
        await Assert.ThrowsAsync<Exception>(async () => await blocked.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(60)]
    [DataRow(99)]
    public async Task MessagesThatFillTheReadBuffer_AllArriveInOrder(int bytesOfTheLastMessageThatDoNotFit)
    {
        const int buffer = IpcFraming.MaxMessageBytes + 1, length = 100, count = 2000;
        string Line(int number, int bytes)
        {
            string start = $$"""{"type":"m{{number}}","errorDetail":""";
            return start + '"' + new string('x', bytes - start.Length - 4) + "\"}\n";
        }
        // The longer first message moves the others to the wanted place at the end of the buffer.
        string text = Line(0, length + (buffer + bytesOfTheLastMessageThatDoNotFit) % length)
            + string.Concat(Enumerable.Range(1, count - 1).Select(i => Line(i, length)));

        var (messages, connected) = await ReceiveAsync(text, $"m{count - 1}");

        CollectionAssert.AreEqual(Enumerable.Range(0, count).Select(i => $"m{i}").ToArray(), messages);
        Assert.IsTrue(connected);
    }

    [TestMethod]
    public async Task LongestMessageArrives_LongerOneClosesTheConnection()
    {
        const string start = "{\"type\":\"long\",\"errorDetail\":\"", end = "\"}", next = "{\"type\":\"next\"}\n";
        string longest = start + new string('x', IpcFraming.MaxMessageBytes - start.Length - end.Length) + end;

        var (messages, connected) = await ReceiveAsync(longest + "\n" + next, "next");
        CollectionAssert.AreEqual(new[] { "long", "next" }, messages);
        Assert.IsTrue(connected);

        (messages, connected) = await ReceiveAsync(longest + " \n" + next, "next");
        Assert.IsEmpty(messages);
        Assert.IsFalse(connected);

        // The end of a message that is too long must not be taken for a message of its own.
        (messages, connected) = await ReceiveAsync(new string('x', IpcFraming.MaxMessageBytes + 1) + next, "next");
        Assert.IsEmpty(messages);
        Assert.IsFalse(connected);
    }

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n\n\r\n")]
    [DataRow("null\n")]
    public async Task LineWithoutAMessage_DoesNotHoldBackTheNextMessages(string line)
    {
        const string first = "{\"type\":\"first\"}\n", second = "{\"type\":\"second\"}\n";

        // Nothing follows the second message that could wake up the reader once more.
        var (messages, connected) = await ReceiveAsync(line + first + line + second, "second");

        CollectionAssert.AreEqual(new[] { "first", "second" }, messages);
        Assert.IsTrue(connected);
    }

    /// <summary>Writes the text in one piece before the other side starts to read, so its first read fills the whole buffer.</summary>
    private static async Task<(string[] Messages, bool Connected)> ReceiveAsync(string text, string last)
    {
        string name = "soniccube-pipe-test-" + Guid.NewGuid().ToString("N");
        const int size = IpcFraming.MaxMessageBytes + 2; // Like the pipe of the Tray.
        using var serverStream = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, size, size);
        using var clientStream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = serverStream.WaitForConnectionAsync();
        await clientStream.ConnectAsync(3000);
        await accept;
        using var server = new PipeConnection(serverStream);
        var messages = new List<string>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.MessageReceived += msg =>
        {
            messages.Add(msg.Type);
            if (msg.Type == last) finished.TrySetResult();
        };
        server.Disconnected += () => finished.TrySetResult();

        var writing = clientStream.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();
        server.StartReadLoop();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { await writing.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (IOException) { } // The other side has closed the connection.
        return (messages.ToArray(), server.IsConnected);
    }

    [TestMethod]
    public async Task UnserializableMessageFailsAloneAndKeepsConnectionOpen()
    {
        string name = "soniccube-pipe-test-" + Guid.NewGuid().ToString("N");
        using var serverStream = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var clientStream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = serverStream.WaitForConnectionAsync();
        await clientStream.ConnectAsync(3000);
        await accept;
        using var server = new PipeConnection(serverStream);
        using var client = new PipeConnection(clientStream);
        var received = new TaskCompletionSource<IpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.MessageReceived += msg => received.TrySetResult(msg);
        server.StartReadLoop();
        client.StartReadLoop();

        server.Post(new IpcMessage { Type = IpcMessageType.MeterUpdate, Meters = [float.NaN] });
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await server.SendAsync(new IpcMessage { Type = "bad", FloatValue = float.NegativeInfinity }).WaitAsync(TimeSpan.FromSeconds(3)));
        await server.SendAsync(new IpcMessage { Type = "good" }).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.AreEqual("good", (await received.Task.WaitAsync(TimeSpan.FromSeconds(3))).Type);
        Assert.IsTrue(server.IsConnected);
    }
}
