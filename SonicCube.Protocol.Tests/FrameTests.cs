using SonicCube.Protocol.Commands;
using SonicCube.Protocol.Frames;
using SonicCube.Protocol.Models;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class FrameTests
{
    // PROTOCOL.md 8.5 工作示例:请求 0x00010013、空载荷、flag=0x11 的线上帧。
    [TestMethod]
    public void Encode_SoftwareStateRequest_MatchesKnownBytes()
    {
        var frames = SysExFrame.Encode(0x00010013, FrameFlag.Request, []);
        Assert.AreEqual(1, frames.Length);
        byte[] expected =
        [
            0xF0, 0x21, 0x25, 0x7E, 0x4A, 0x55, 0x53, 0x48,
            0x11,
            0x08, 0x00,
            0x00, 0x00,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x01, 0x03,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0xF7,
        ];
        CollectionAssert.AreEqual(expected, frames[0]);
    }

    [TestMethod]
    public void EncodeDecode_RoundTrip_Int32()
    {
        var frames = SysExFrame.Encode(0x00020011, FrameFlag.Set, Payload.Int32(1));
        var parser = new SysExFrame.Parser();
        var done = new List<(uint, byte[])>();
        foreach (var f in frames) parser.Feed(f, done);
        Assert.AreEqual(1, done.Count);
        Assert.AreEqual(0x00020011u, done[0].Item1);
        Assert.AreEqual(1, Payload.ReadInt32(done[0].Item2));
    }

    [TestMethod]
    public void Encode_MultiFrame_WhenPayloadExceedsChunk()
    {
        // 载荷 > 183 字节 → 多片。fxParaVal 大小的数据足以触发。
        var data = new byte[400];
        new Random(42).NextBytes(data);
        var frames = SysExFrame.Encode(0x00000010, FrameFlag.Set, data);
        // 总载荷 = 8 + 400 = 408 → 3 片(183+183+42)
        Assert.AreEqual(3, frames.Length);

        var parser = new SysExFrame.Parser();
        var done = new List<(uint, byte[])>();
        foreach (var f in frames) parser.Feed(f, done);
        Assert.AreEqual(1, done.Count);
        CollectionAssert.AreEqual(data, done[0].Item2);
    }

    [TestMethod]
    public void Parser_HandlesSplitDelivery_AcrossFeeds()
    {
        var frames = SysExFrame.Encode(0x00070011, FrameFlag.Set, Payload.Int32(0));
        var parser = new SysExFrame.Parser();
        var done = new List<(uint, byte[])>();
        // 逐字节喂入,模拟流式到达
        foreach (var f in frames)
            foreach (byte b in f)
                parser.Feed([b], done);
        Assert.AreEqual(1, done.Count);
        Assert.AreEqual(0x00070011u, done[0].Item1);
    }

    [TestMethod]
    public void Parser_ReassemblesInterleavedChunks_WhenSplitMidFrame()
    {
        var data = new byte[300];
        new Random(7).NextBytes(data);
        var frames = SysExFrame.Encode(0x00000010, FrameFlag.Request, data);
        var parser = new SysExFrame.Parser();
        var done = new List<(uint, byte[])>();
        // 把所有帧拼接后切成任意小块喂入
        var all = frames.SelectMany(f => f).ToArray();
        for (int i = 0; i < all.Length; i += 50)
            parser.Feed(all.AsSpan(i, Math.Min(50, all.Length - i)), done);
        Assert.AreEqual(1, done.Count);
        CollectionAssert.AreEqual(data, done[0].Item2);
    }

    [TestMethod]
    public void Parser_IgnoresNonJushFrames()
    {
        // IUSH 帧(magic 不同)应被忽略,不应产出消息。
        byte[] iush = [0xF0, 0x21, 0x25, 0x7E, 0x49, 0x55, 0x53, 0x48, 0x11, 0x08, 0x00, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xF7];
        var parser = new SysExFrame.Parser();
        var done = new List<(uint, byte[])>();
        parser.Feed(iush, done);
        Assert.AreEqual(0, done.Count);
    }

    [TestMethod]
    public void Payload_FxParameter_Is12BytesLittleEndian()
    {
        var b = Payload.FxParameter(3, 5, 0.5f);
        Assert.AreEqual(12, b.Length);
        Assert.AreEqual(3, BitConverter.ToInt32(b, 0));
        Assert.AreEqual(5, BitConverter.ToInt32(b, 4));
        Assert.AreEqual(0.5f, BitConverter.ToSingle(b, 8));
    }

    [TestMethod]
    public void CommandAddress_Location_RoundTrip()
    {
        uint full = CommandAddress.WithLocation(CommandAddress.MuteSwitch, 3);
        Assert.AreEqual(0x03090010u, full);
        Assert.AreEqual(3, CommandAddress.LocationOf(full));
        Assert.AreEqual(CommandAddress.MuteSwitch, CommandAddress.TypeOf(full));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public void Parser_LostChunk_DropsMessageAndRecovers(int lost)
    {
        var stale = SysExFrame.Encode(0x10, FrameFlag.Set, Enumerable.Repeat((byte)0x11, 468).ToArray());
        var data = Enumerable.Repeat((byte)0x22, 468).ToArray();
        var frames = SysExFrame.Encode(0x10, FrameFlag.Set, data);
        Assert.HasCount(3, frames);
        var parser = new SysExFrame.Parser();
        var done = new List<(uint, byte[])>();
        foreach (var f in stale) parser.Feed(f, done);
        done.Clear();

        for (int i = 0; i < frames.Length; i++)
            if (i != lost) parser.Feed(frames[i], done);
        Assert.IsEmpty(done);

        foreach (var f in frames) parser.Feed(f, done);
        Assert.HasCount(1, done);
        CollectionAssert.AreEqual(data, done[0].Item2);
    }

    [TestMethod]
    public void Parser_CutOffFrame_KeepsTheNextMessage()
    {
        var cutOff = SysExFrame.Encode(CommandAddress.Efx, FrameFlag.Set, Payload.Int32(1))[0];
        var next = SysExFrame.Encode(CommandAddress.Monitor, FrameFlag.Set, Payload.Int32(7))[0];
        for (int kept = 1; kept < cutOff.Length; kept++)
        {
            var parser = new SysExFrame.Parser();
            var done = new List<(uint, byte[])>();
            parser.Feed(cutOff.AsSpan(0, kept), done);
            parser.Feed(next, done);
            Assert.HasCount(1, done, $"Cut off after {kept} bytes.");
            Assert.AreEqual(CommandAddress.Monitor, done[0].Item1);
            Assert.AreEqual(7, Payload.ReadInt32(done[0].Item2));
        }
    }

    [TestMethod]
    public void Parser_CutOffFirstChunk_DoesNotJoinTheRestToAnOlderMessage()
    {
        var older = SysExFrame.Encode(CommandAddress.Preset, FrameFlag.Set, Enumerable.Repeat((byte)0x11, 468).ToArray());
        var data = Enumerable.Repeat((byte)0x22, 468).ToArray();
        var newer = SysExFrame.Encode(CommandAddress.Preset, FrameFlag.Set, data);
        for (int kept = 1; kept < newer[0].Length; kept++)
        {
            var parser = new SysExFrame.Parser();
            var done = new List<(uint, byte[])>();
            // Only the first chunk of the older message arrives, then the newer one loses the end of its own.
            parser.Feed(older[0], done);
            parser.Feed(newer[0].AsSpan(0, kept), done);
            parser.Feed(newer[1], done);
            parser.Feed(newer[2], done);
            Assert.IsEmpty(done, $"Cut off after {kept} bytes.");

            foreach (var f in newer) parser.Feed(f, done);
            Assert.HasCount(1, done);
            CollectionAssert.AreEqual(data, done[0].Item2);
        }
    }

    [TestMethod]
    [DataRow(int.MaxValue)]
    [DataRow(int.MaxValue - 7)]
    [DataRow(int.MaxValue - 8)]
    [DataRow(5)]
    [DataRow(-1)]
    [DataRow(int.MinValue)]
    public void Parser_WrongDataLength_DropsOnlyThatMessage(int claimedLength)
    {
        var payload = SysExFrame.BuildMessagePayload(CommandAddress.Efx, Payload.Int32(1));
        BitConverter.GetBytes(claimedLength).CopyTo(payload, 4);
        var wrong = SysExFrame.EncodeSingleFrame(FrameFlag.Set, payload.Length, 0, payload);
        byte[] buffer =
        [
            .. SysExFrame.Encode(CommandAddress.OnAir, FrameFlag.Set, Payload.Int32(1))[0],
            .. wrong,
            .. SysExFrame.Encode(CommandAddress.Monitor, FrameFlag.Set, Payload.Int32(1))[0],
        ];
        var parser = new SysExFrame.Parser();
        var done = new List<(uint, byte[])>();
        parser.Feed(buffer, done);
        CollectionAssert.AreEqual(new[] { CommandAddress.OnAir, CommandAddress.Monitor }, done.Select(m => m.Item1).ToArray());
    }

    [TestMethod]
    public void Parser_DamagedInput_NeverThrowsAndKeepsTheNextMessage()
    {
        var random = new Random(15);
        var preset = new byte[468];
        random.NextBytes(preset);
        byte[] source = [.. SysExFrame.Encode(CommandAddress.Preset, FrameFlag.Set, preset).SelectMany(f => f),
            .. SysExFrame.Encode(CommandAddress.Efx, FrameFlag.Set, Payload.Int32(1))[0]];
        var next = SysExFrame.Encode(CommandAddress.Monitor, FrameFlag.Set, Payload.Int32(7))[0];
        var parser = new SysExFrame.Parser();
        var done = new List<(uint, byte[])>();
        for (int run = 0; run < 5000; run++)
        {
            int start = random.Next(source.Length);
            var damaged = source.AsSpan(start, random.Next(source.Length - start) + 1).ToArray();
            for (int i = random.Next(6); i > 0; i--) damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
            parser.Feed(damaged, done);
            done.Clear();
            parser.Feed(next, done);
            Assert.HasCount(1, done, $"Run {run}.");
            Assert.AreEqual(CommandAddress.Monitor, done[0].Item1);
            Assert.AreEqual(7, Payload.ReadInt32(done[0].Item2));
        }
    }
}
