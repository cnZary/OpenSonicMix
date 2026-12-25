using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using SonicCube.Panel.Ipc;
using SonicCube.Shared.Ipc;

namespace SonicCube.Panel.Tests;

[TestClass]
public sealed class TrayClientTests
{
    /// <summary>The Windows RPC service's pipe: it exists on every PC, anyone may connect, and a service account owns it.</summary>
    private const string ForeignPipe = "epmapper";

    [TestMethod]
    public async Task PipeOfAnotherAccount_IsRefused()
    {
        using (var plain = new NamedPipeClientStream(".", ForeignPipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous))
        {
            await plain.ConnectAsync(3000); // Without the check, connecting works.
            Assert.IsFalse(TrayPipe.IsOwnedByCurrentUser(plain));
        }
        using var client = new TrayClient(ForeignPipe);
        Assert.IsFalse(await client.ConnectAsync());
        Assert.IsFalse(client.IsConnected);
        Assert.IsFalse(await client.EnsureConnectedAsync(trayExePath: null));
    }

    [TestMethod]
    public async Task TraysOwnPipe_IsAcceptedAndOnlyOpenToTheCurrentUser()
    {
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        var user = WindowsIdentity.GetCurrent().User!;
        using var client = new TrayClient(name);
        for (int pass = 0; pass < 2; pass++) // The Tray creates the pipe again after each Panel.
        {
            using var server = TrayPipe.CreateServer(name);
            var security = server.GetAccessControl();
            Assert.AreEqual(user, security.GetOwner(typeof(SecurityIdentifier)), "also when running elevated");
            var rule = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().Single();
            Assert.AreEqual(user, rule.IdentityReference);
            Assert.ThrowsExactly<IOException>(() => TrayPipe.CreateServer(name).Dispose(), "Nobody can add a second pipe.");
            var accepted = server.WaitForConnectionAsync();
            Assert.IsTrue(await client.ConnectAsync());
            await accepted;
        }
    }

    [TestMethod]
    public async Task ProgramAtTheOtherEnd_CannotActAsTheUser()
    {
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var server = TrayPipe.CreateServer(name);
        var accepted = server.WaitForConnectionAsync();
        using var client = new TrayClient(name);
        Assert.IsTrue(await client.ConnectAsync());
        await accepted;
        _ = client.GetStateDirectAsync();
        Assert.AreEqual(1, await server.ReadAsync(new byte[1])); // Windows asks for a read before impersonating.
        string? actingAs = null;
        try { actingAs = server.GetImpersonationUserName(); } catch (IOException) { }
        Assert.AreNotEqual(Environment.UserName, actingAs, ignoreCase: true);
    }

    [TestMethod]
    public async Task TrayThatCannotBeStarted_IsTriedAFewTimesAndThenOnlyAwaited()
    {
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        string program = Path.Combine(Path.GetTempPath(), name + ".exe");
        int starts = 0;
        using var client = new TrayClient(name);
        client.StartProgram = path => { Assert.AreEqual(program, path); starts++; throw new System.ComponentModel.Win32Exception(5); };
        try
        {
            Assert.IsFalse(await client.EnsureConnectedAsync(program));
            Assert.AreEqual(0, starts, "The file does not exist yet.");
            File.WriteAllText(program, "");
            // The app and its window ask at the same time, and get the same answer.
            Assert.IsTrue((await Task.WhenAll(client.EnsureConnectedAsync(program), client.EnsureConnectedAsync(program))).All(ok => !ok));
            Assert.AreEqual(1, starts);
            for (int i = 0; i < 4; i++) Assert.IsFalse(await client.EnsureConnectedAsync(program));
            Assert.AreEqual(3, starts);

            using var server = TrayPipe.CreateServer(name);
            var accepted = server.WaitForConnectionAsync();
            Assert.IsTrue(await client.EnsureConnectedAsync(program), "Someone else started the Tray.");
            await accepted;
            Assert.AreEqual(3, starts);
        }
        finally { File.Delete(program); }
    }

    [TestMethod]
    public async Task TrayThatIsNotRunning_IsStartedAndConnected()
    {
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        string program = typeof(TrayClientTests).Assembly.Location; // any file that exists
        NamedPipeServerStream? server = null;
        Task? accepted = null;
        using var client = new TrayClient(name);
        client.StartProgram = async _ =>
        {
            await Task.Delay(300);
            server = TrayPipe.CreateServer(name);
            accepted = server.WaitForConnectionAsync();
        };
        try
        {
            Assert.IsTrue(await client.EnsureConnectedAsync(program));
            await accepted!;
        }
        finally { server?.Dispose(); }
    }

    [TestMethod]
    public void PipeName_DiffersPerUserAndSession()
    {
        using var process = Process.GetCurrentProcess();
        Assert.AreEqual($"SonicCubePanel.IPC.{WindowsIdentity.GetCurrent().User}.{process.SessionId}", TrayPipe.Name);
    }

    [TestMethod]
    public async Task DisconnectCompletesPendingRequestPromptly()
    {
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connected = server.WaitForConnectionAsync();
        using var client = new TrayClient(name);
        Assert.IsTrue(await client.ConnectAsync());
        await connected;
        using var connection = new PipeConnection(server);
        var requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.MessageReceived += _ => requestSeen.TrySetResult();
        connection.StartReadLoop();
        var request = client.SetFloatAsync(123, 0.5f);
        await requestSeen.Task.WaitAsync(TimeSpan.FromSeconds(3));
        connection.Dispose();
        var result = await request.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsFalse(result?.Success);
        Assert.AreEqual("disconnected", result?.ErrorCode);
    }

    [TestMethod]
    public async Task OlderRequestSnapshotCannotOverwriteNewerBroadcast()
    {
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connected = server.WaitForConnectionAsync();
        using var client = new TrayClient(name);
        Assert.IsTrue(await client.ConnectAsync());
        await connected;
        using var connection = new PipeConnection(server);
        connection.MessageReceived += msg =>
        {
            connection.Post(new IpcMessage { Type = IpcMessageType.StateChanged, Version = 8, State = new DeviceStateDto { Connected = true, Efx = 1 } });
            connection.Post(new IpcMessage { Type = IpcMessageType.CommandResult, RequestId = msg.RequestId, Version = 7, State = new DeviceStateDto { Connected = true, Efx = 0 } });
        };
        connection.StartReadLoop();
        var state = await client.GetStateDirectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(1, state?.Efx);
        Assert.AreEqual(8L, client.StateVersion);
    }

    [TestMethod]
    public async Task OlderStatusCannotReenableDisconnectedDevice()
    {
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connected = server.WaitForConnectionAsync();
        using var client = new TrayClient(name);
        Assert.IsTrue(await client.ConnectAsync());
        await connected;
        using var connection = new PipeConnection(server);
        var statuses = new List<bool>();
        client.ConnectionChanged += statuses.Add;
        connection.MessageReceived += msg =>
        {
            connection.Post(new IpcMessage { Type = IpcMessageType.DeviceStatusChanged, Version = 9,
                State = new DeviceStateDto { Connected = false }, DeviceStatus = "disconnected" });
            connection.Post(new IpcMessage { Type = IpcMessageType.DeviceStatusChanged, Version = 8,
                State = new DeviceStateDto { Connected = true }, DeviceStatus = "connected" });
            connection.Post(new IpcMessage { Type = IpcMessageType.CommandResult, RequestId = msg.RequestId,
                Version = 7, State = new DeviceStateDto { Connected = true } });
        };
        connection.StartReadLoop();
        var state = await client.GetStateDirectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsFalse(state?.Connected);
        Assert.AreEqual(9L, client.StateVersion);
        CollectionAssert.AreEqual(new[] { false }, statuses);
    }

    [TestMethod]
    public async Task ReconnectAcceptsFreshSessionVersionAndClearsOldState()
    {
        string name = "soniccube-test-" + Guid.NewGuid().ToString("N");
        using var client = new TrayClient(name);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.TrayDisconnected += () => disconnected.TrySetResult();
        for (int pass = 0; pass < 2; pass++)
        {
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var accepted = server.WaitForConnectionAsync();
            Assert.IsTrue(await client.ConnectAsync());
            await accepted;
            Assert.IsNull(client.State);
            using var connection = new PipeConnection(server);
            long version = pass == 0 ? 50 : 1;
            int efx = pass;
            connection.MessageReceived += msg => connection.Post(new IpcMessage
            {
                Type = IpcMessageType.CommandResult, RequestId = msg.RequestId, Version = version,
                State = new DeviceStateDto { Connected = true, Efx = efx }, Success = true,
            });
            connection.StartReadLoop();
            var state = await client.GetStateDirectAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual(efx, state?.Efx);
            Assert.AreEqual(version, client.StateVersion);
            connection.Dispose();
            if (pass == 0) await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }
}
