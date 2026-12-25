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
            _connection.MessageReceived += msg => { if (msg.Type is IpcMessageType.SetParameter or IpcMessageType.ToggleSwitch) _writes.Enqueue(msg); };
            _connection.StartReadLoop();
        }

        /// <summary>What the device currently holds.</summary>
        public DeviceStateDto State { get; } = new() { Connected = true, FxModuleEn = 31 };

        public int WaitingWrites => _writes.Count;

        /// <summary>The on/off values that were asked for, oldest first; null means "toggle".</summary>
        public int?[] WaitingValues => _writes.Select(write => write.IntValue).ToArray();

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
            if (write.Type == IpcMessageType.ToggleSwitch) { ApplySwitch(write.Switch!, write.IntValue); return; }
            if (write.IntValue is { } intValue) { ApplyInt(write.Address!.Value, intValue); return; }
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

        // Like the real Tray: a value sets the switch, no value toggles it.
        private void ApplySwitch(string name, int? value)
        {
            switch (name)
            {
                case "Phantom48V": State.Phantom48V = value ?? 1 - State.Phantom48V; break;
                case "Efx": State.Efx = value ?? 1 - State.Efx; break;
                case "Monitor": State.Monitor = value ?? 1 - State.Monitor; break;
                case "OnAir": State.OnAir = value ?? 1 - State.OnAir; break;
                case "MasterMute": State.MasterMute = value ?? 1 - State.MasterMute; break;
                case "Mono": State.MonoSw = value ?? 1 - State.MonoSw; break;
                default: throw new NotSupportedException($"Unexpected switch {name}.");
            }
        }

        private void ApplyInt(uint address, int value)
        {
            int location = CommandAddress.LocationOf(address);
            switch (CommandAddress.TypeOf(address))
            {
                case CommandAddress.Inverse: State.InverseSw[location] = value; break;
                case CommandAddress.HpfSwitch: State.HpfSw[location] = value; break;
                case CommandAddress.LowCut: State.LowCut[location] = value; break;
                case CommandAddress.Loopback: State.LoopbackSw[location] = value; break;
                case CommandAddress.DspRecSwitch: State.DspRecSw = value; break;
                case CommandAddress.FxAlgorithm: State.FxAlg[location] = value; break; // The values stay until they are written.
                case CommandAddress.FxModuleEnable:
                    State.FxModuleEn = value == 1 ? State.FxModuleEn | 1 << location : State.FxModuleEn & ~(1 << location);
                    break;
                // The device turns off the other one of these two by itself.
                case CommandAddress.MuteSwitch:
                    State.MuteSw[location] = value;
                    if (value == 1 && location < 2) State.SoloSw[location] = 0;
                    break;
                case CommandAddress.SoloSwitch:
                    State.SoloSw[location] = value;
                    if (value == 1) State.MuteSw[location] = 0;
                    break;
                default: throw new NotSupportedException($"Unexpected write to 0x{address:X}.");
            }
        }

        public void Dispose()
        {
            _connection.Dispose();
            _server.Dispose();
        }
    }
}
