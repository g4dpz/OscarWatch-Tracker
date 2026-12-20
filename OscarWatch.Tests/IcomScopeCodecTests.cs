using OscarWatch.Core.Radio;

namespace OscarWatch.Tests;

public sealed class IcomScopeCodecTests
{
    private const byte Ic9700 = 0xA2;

    [Fact]
    public void Decodes_single_packet_lan_center_mode_frame()
    {
        var levels = Enumerable.Range(0, 475).Select(i => (byte)(i % 161)).ToArray();
        var frame = BuildSinglePacketFrame(
            dest: 0x00,
            src: Ic9700,
            receiver: IcomScopeReceiver.Main,
            mode: IcomScopeMode.Center,
            freq1Hz: 145_925_000,
            freq2Hz: 25_000, // ±25 kHz half-span
            outOfRange: false,
            levels: levels);

        Assert.True(IcomScopeCodec.IsScopeWaveformFrame(frame, Ic9700));
        Assert.False(IcomScopeCodec.IsScopeWaveformFrame(frame, 0x94));

        var ok = IcomScopeCodec.TryDecodeSinglePacketFrame(frame, out var decoded, DateTime.UnixEpoch);

        Assert.True(ok);
        Assert.NotNull(decoded);
        Assert.Equal(IcomScopeReceiver.Main, decoded!.Receiver);
        Assert.Equal(IcomScopeMode.Center, decoded.Mode);
        Assert.Equal(145_900_000, decoded.StartHz);
        Assert.Equal(145_950_000, decoded.EndHz);
        Assert.Equal(50_000, decoded.SpanHz);
        Assert.Equal(145_925_000, decoded.CenterHz);
        Assert.False(decoded.OutOfRange);
        Assert.Equal(475, decoded.Levels.Length);
        Assert.Equal(levels, decoded.Levels);
    }

    [Fact]
    public void Decodes_fixed_and_scroll_modes_and_controller_destination()
    {
        var levels = Enumerable.Repeat((byte)80, 475).ToArray();
        foreach (var mode in new[] { IcomScopeMode.Fixed, IcomScopeMode.ScrollFixed })
        {
            var frame = BuildSinglePacketFrame(
                dest: 0xE0,
                src: Ic9700,
                receiver: IcomScopeReceiver.Sub,
                mode: mode,
                freq1Hz: 435_000_000,
                freq2Hz: 435_500_000,
                outOfRange: false,
                levels: levels);

            Assert.True(IcomScopeCodec.IsScopeWaveformFrame(frame, Ic9700));
            Assert.True(IcomScopeCodec.TryDecodeSinglePacketFrame(frame, out var decoded));
            Assert.Equal(IcomScopeReceiver.Sub, decoded!.Receiver);
            Assert.Equal(mode, decoded.Mode);
            Assert.Equal(435_000_000, decoded.StartHz);
            Assert.Equal(435_500_000, decoded.EndHz);
            Assert.Equal(500_000, decoded.SpanHz);
        }
    }

    [Fact]
    public void Decodes_out_of_range_frame_with_empty_levels()
    {
        var frame = BuildSinglePacketFrame(
            dest: 0x00,
            src: Ic9700,
            receiver: IcomScopeReceiver.Main,
            mode: IcomScopeMode.Fixed,
            freq1Hz: 145_800_000,
            freq2Hz: 146_000_000,
            outOfRange: true,
            levels: []);

        Assert.True(IcomScopeCodec.TryDecodeSinglePacketFrame(frame, out var decoded));
        Assert.NotNull(decoded);
        Assert.True(decoded!.OutOfRange);
        Assert.Empty(decoded.Levels);
    }

    [Fact]
    public void Clamps_amplitude_values_above_max_level()
    {
        var frame = BuildSinglePacketFrame(
            dest: 0x00,
            src: Ic9700,
            receiver: IcomScopeReceiver.Main,
            mode: IcomScopeMode.Center,
            freq1Hz: 145_900_000,
            freq2Hz: 10_000,
            outOfRange: false,
            levels: [0x00, 0x50, 0xA0, 0xCC, 0xFC]);

        Assert.True(IcomScopeCodec.TryDecodeSinglePacketFrame(frame, out var decoded));
        Assert.Equal(new byte[] { 0x00, 0x50, 0xA0, 0xA0, 0xA0 }, decoded!.Levels);
    }

    [Fact]
    public void Reassembles_11_chunk_bcd_sequence_stream_with_interleaved_main_and_sub()
    {
        var assembler = new IcomScopeFrameAssembler();
        var mainLevels = Enumerable.Range(0, 475).Select(i => (byte)((i * 3) % 161)).ToArray();
        var subLevels = Enumerable.Range(0, 475).Select(i => (byte)((i * 7) % 161)).ToArray();

        // Sequence 1 (header only, maxSeq = 0x11 = BCD 11)
        var mainHeader = BuildMultiChunkHeader(Ic9700, IcomScopeReceiver.Main, maxSeqBcd: 0x11, IcomScopeMode.Center, 145_925_000, 25_000);
        var subHeader = BuildMultiChunkHeader(Ic9700, IcomScopeReceiver.Sub, maxSeqBcd: 0x11, IcomScopeMode.Fixed, 435_100_000, 435_200_000);
        Assert.False(assembler.TryPushFrame(mainHeader, out _));
        Assert.False(assembler.TryPushFrame(subHeader, out _));

        // Sequences 2..11 (BCD: 0x02..0x09, 0x10, 0x11)
        IcomScopeFrame? mainResult = null;
        IcomScopeFrame? subResult = null;
        var offset = 0;
        for (var chunk = 2; chunk <= 11; chunk++)
        {
            var count = chunk == 11 ? 25 : 50; // 9 * 50 + 25 = 475
            var seqBcd = (byte)(((chunk / 10) << 4) | (chunk % 10));

            var mainChunk = BuildMultiChunkData(Ic9700, IcomScopeReceiver.Main, seqBcd, 0x11, mainLevels.AsSpan(offset, count));
            var subChunk = BuildMultiChunkData(Ic9700, IcomScopeReceiver.Sub, seqBcd, 0x11, subLevels.AsSpan(offset, count));
            offset += count;

            var mainDone = assembler.TryPushFrame(mainChunk, out var m);
            var subDone = assembler.TryPushFrame(subChunk, out var s);
            if (chunk < 11)
            {
                Assert.False(mainDone);
                Assert.False(subDone);
            }
            else
            {
                Assert.True(mainDone);
                Assert.True(subDone);
                mainResult = m;
                subResult = s;
            }
        }

        Assert.NotNull(mainResult);
        Assert.NotNull(subResult);
        Assert.Equal(mainLevels, mainResult!.Levels);
        Assert.Equal(subLevels, subResult!.Levels);
        Assert.Equal(145_900_000, mainResult.StartHz);
        Assert.Equal(435_100_000, subResult.StartHz);
    }

    [Fact]
    public void Rejects_malformed_or_non_scope_frames_without_throwing()
    {
        var assembler = new IcomScopeFrameAssembler();
        Assert.False(assembler.TryPushFrame([], out _));
        Assert.False(assembler.TryPushFrame([0xFE, 0xFE, 0xE0, Ic9700, 0xFB, 0xFD], out _));
        Assert.False(assembler.TryPushFrame([0xFE, 0xFE, 0x00, Ic9700, 0x27, 0x00, 0x00, 0x01, 0x01, 0xFD], out _));
        Assert.False(IcomScopeCodec.IsScopeWaveformFrame([0xFE, 0xFE, 0xE0, Ic9700, 0x03, 0x00, 0x00, 0x90, 0x45, 0x01, 0xFD], Ic9700));
    }

    [Fact]
    public void Encodes_scope_display_and_output_commands()
    {
        Assert.Equal(new byte[] { 0x27, 0x10, 0x01 }, IcomScopeCodec.EncodeScopeDisplayCommand(true));
        Assert.Equal(new byte[] { 0x27, 0x10, 0x00 }, IcomScopeCodec.EncodeScopeDisplayCommand(false));
        Assert.Equal(new byte[] { 0x27, 0x11, 0x01 }, IcomScopeCodec.EncodeScopeDataOutputCommand(true));
        Assert.Equal(new byte[] { 0x27, 0x11, 0x00 }, IcomScopeCodec.EncodeScopeDataOutputCommand(false));
        Assert.Equal(new byte[] { 0x27, 0x14, 0x00, 0x00 }, IcomScopeCodec.EncodeScopeModeCommand(IcomScopeReceiver.Main, IcomScopeMode.Center));
        Assert.Equal(new byte[] { 0x27, 0x14, 0x01, 0x01 }, IcomScopeCodec.EncodeScopeModeCommand(IcomScopeReceiver.Sub, IcomScopeMode.Fixed));
        Assert.Equal(
            new byte[] { 0x27, 0x15, 0x00, 0x00, 0x00, 0x05, 0x00, 0x00 },
            IcomScopeCodec.EncodeScopeSpanCommand(IcomScopeReceiver.Main, 50_000));
    }

    [Theory]
    [InlineData(20.0, 25_000)]    // 20 kHz -> ±25 kHz (50 kHz total)
    [InlineData(30.0, 25_000)]    // 30 kHz -> ±25 kHz (50 kHz total)
    [InlineData(50.0, 50_000)]    // 50 kHz -> next strictly wider is ±50 kHz (100 kHz total)
    [InlineData(60.0, 50_000)]    // 60 kHz (RS-44) -> ±50 kHz (100 kHz total)
    [InlineData(100.0, 100_000)]  // 100 kHz (FO-29) -> ±100 kHz (200 kHz total)
    [InlineData(250.0, 250_000)]  // 250 kHz -> ±250 kHz (500 kHz total)
    [InlineData(500.0, 500_000)]  // 500 kHz (QO-100 NB) -> ±500 kHz (1 MHz total)
    [InlineData(1500.0, 500_000)] // > 1 MHz clamps at max ±500 kHz
    public void Selects_next_center_half_span_wider_than_passband(double passbandWidthKHz, long expectedHalfSpanHz)
    {
        Assert.Equal(expectedHalfSpanHz, IcomScopeCodec.SelectNextHalfSpanHzForPassband(passbandWidthKHz));
    }

    internal static byte[] BuildSinglePacketFrame(
        byte dest,
        byte src,
        IcomScopeReceiver receiver,
        IcomScopeMode mode,
        long freq1Hz,
        long freq2Hz,
        bool outOfRange,
        ReadOnlySpan<byte> levels)
    {
        var f1 = IcomScopeCodec.EncodeBcdFrequency5(freq1Hz);
        var f2 = IcomScopeCodec.EncodeBcdFrequency5(freq2Hz);
        var bytes = new List<byte>(22 + levels.Length)
        {
            0xFE, 0xFE, dest, src,
            0x27, 0x00, (byte)receiver, 0x01, 0x01,
            (byte)mode
        };
        bytes.AddRange(f1);
        bytes.AddRange(f2);
        bytes.Add(outOfRange ? (byte)0x01 : (byte)0x00);
        foreach (var b in levels)
            bytes.Add(b);
        bytes.Add(0xFD);
        return bytes.ToArray();
    }

    private static byte[] BuildMultiChunkHeader(
        byte src,
        IcomScopeReceiver receiver,
        byte maxSeqBcd,
        IcomScopeMode mode,
        long freq1Hz,
        long freq2Hz)
    {
        var bytes = new List<byte>(22)
        {
            0xFE, 0xFE, 0x00, src,
            0x27, 0x00, (byte)receiver, 0x01, maxSeqBcd,
            (byte)mode
        };
        bytes.AddRange(IcomScopeCodec.EncodeBcdFrequency5(freq1Hz));
        bytes.AddRange(IcomScopeCodec.EncodeBcdFrequency5(freq2Hz));
        bytes.Add(0x00);
        bytes.Add(0xFD);
        return bytes.ToArray();
    }

    private static byte[] BuildMultiChunkData(
        byte src,
        IcomScopeReceiver receiver,
        byte seqBcd,
        byte maxSeqBcd,
        ReadOnlySpan<byte> levels)
    {
        var bytes = new List<byte>(10 + levels.Length)
        {
            0xFE, 0xFE, 0x00, src,
            0x27, 0x00, (byte)receiver, seqBcd, maxSeqBcd
        };
        foreach (var b in levels)
            bytes.Add(b);
        bytes.Add(0xFD);
        return bytes.ToArray();
    }
}
