using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using SonicCube.Panel.Ipc;
using SonicCube.Protocol.Commands;
using SonicCube.Protocol.Models;
using SonicCube.Shared.Ipc;

namespace SonicCube.Panel.Tests;

public sealed partial class SimulationTests
{
    /// <summary>Plays the Tray on a private pipe: each write gets a full snapshot and then its reply.</summary>
    private sealed class FakeTray : IDisposable
    {
        private readonly NamedPipeServerStream _server;
        private readonly PipeConnection _connection;
        private readonly ConcurrentQueue<IpcMessage> _writes = new();
        private long _version;

        public FakeTray(string name, TrayClient client)
        {
            _server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var accepted = _server.WaitForConnectionAsync();
            var connecting = client.ConnectAsync();
            PumpUntil(() => accepted.IsCompleted && connecting.IsCompleted);
            _connection = new PipeConnection(_server);
            _connection.MessageReceived += msg => { if (msg.Type == IpcMessageType.SetParameter) _writes.Enqueue(msg); };
            _connection.StartReadLoop();
        }

        /// <summary>What the device currently holds.</summary>
        public DeviceStateDto State { get; } = new() { Connected = true, FxModuleEn = 31 };

        public int WaitingWrites => _writes.Count;

        public void Broadcast()
        {
            var context = IpcJsonContext.Default.DeviceStateDto;
            _connection.Post(new IpcMessage
            {
                Type = IpcMessageType.StateChanged, Version = ++_version,
                State = JsonSerializer.Deserialize(JsonSerializer.Serialize(State, context), context),
            });
        }

        /// <summary>Answers the oldest write; no error code means the device accepted it.</summary>
        public void Answer(string? errorCode = null)
        {
            PumpUntil(() => !_writes.IsEmpty);
            Assert.IsTrue(_writes.TryDequeue(out var write));
            if (errorCode == null) Apply(write);
            Broadcast();
            _connection.Post(new IpcMessage
            {
                Type = IpcMessageType.CommandResult, RequestId = write.RequestId, Success = errorCode == null, ErrorCode = errorCode,
            });
        }

        private void Apply(IpcMessage write)
        {
            float value = write.FloatValue!.Value;
            if (write.Module is { } module)
            {
                State.FxParaVal[module * PresetState.ParamsPerModule + write.ParamIndex!.Value] = value;
                return;
            }
            uint address = write.Address!.Value;
            var target = CommandAddress.TypeOf(address) switch
            {
                CommandAddress.Send => State.Send,
                CommandAddress.Phase => State.Phase,
                _ => throw new NotSupportedException($"Unexpected write to 0x{address:X}."),
            };
            target[CommandAddress.LocationOf(address)] = value;
        }

        public void Dispose()
        {
            _connection.Dispose();
            _server.Dispose();
        }
    }
}
