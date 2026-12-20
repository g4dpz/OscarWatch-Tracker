using System.Buffers.Binary;
using OscarWatch.Core.Radio;
using OscarWatch.Rig;

namespace OscarWatch.Tests;

public sealed class IcomAudioJitterBufferTests
{
    [Fact]
    public void Primes_before_playback_then_delivers_exact_pcm16_samples()
    {
        var jb = new IcomAudioJitterBuffer(sampleRate: 48_000, targetPreFillMs: 20, maxBufferedMs: 80, capacityMs: 120);
        // 20 ms at 48 kHz = 960 samples. Write 10 ms (480 samples) -> still priming.
        jb.WritePcm16Le(BuildRampPcm16Le(start: 100, count: 480));
        Assert.True(jb.IsPriming);

        var outBuf = new short[256];
        Assert.Equal(0, jb.ReadSamples(outBuf));
        Assert.All(outBuf, s => Assert.Equal(0, s));

        // Write another 10 ms (480 samples) -> reaches 960 samples -> ready to play.
        jb.WritePcm16Le(BuildRampPcm16Le(start: 580, count: 480));
        Assert.False(jb.IsPriming);
        Assert.Equal(256, jb.ReadSamples(outBuf));
        Assert.Equal(100, outBuf[0]);
        Assert.Equal(355, outBuf[255]);
        Assert.True(jb.PeakLevel > 0f);
    }

    [Fact]
    public void Underrun_fades_smoothly_to_silence_and_re_primes()
    {
        var jb = new IcomAudioJitterBuffer(sampleRate: 48_000, targetPreFillMs: 10, maxBufferedMs: 60, capacityMs: 100);
        // 10 ms = 480 samples of constant +16000
        var pcm = new byte[480 * 2];
        for (var i = 0; i < 480; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), 16000);
        jb.WritePcm16Le(pcm);
        Assert.False(jb.IsPriming);

        var outBuf = new short[512]; // 32 samples past available -> triggers underrun fade
        var read = jb.ReadSamples(outBuf);
        Assert.Equal(480, read);
        Assert.Equal(1, jb.UnderrunCount);
        Assert.True(jb.IsPriming);
        Assert.Equal(16000, outBuf[479]);
        // Fade samples decrease monotonically toward 0
        Assert.True(outBuf[480] < 16000 && outBuf[480] > 0);
        Assert.True(outBuf[488] < outBuf[480]);
        Assert.Equal(0, outBuf[511]);
    }

    [Fact]
    public void Overflow_trims_excess_depth_back_to_target_prefill()
    {
        var jb = new IcomAudioJitterBuffer(sampleRate: 48_000, targetPreFillMs: 20, maxBufferedMs: 60, capacityMs: 120);
        // Write 80 ms (3840 samples), exceeding maxBufferedMs (60 ms = 2880)
        for (var chunk = 0; chunk < 4; chunk++)
            jb.WritePcm16Le(BuildRampPcm16Le(chunk * 960, 960));

        Assert.True(jb.OverflowTrimCount >= 1);
        Assert.Equal(960, jb.BufferedSamples);
    }

    [Fact]
    public void Audio_packet_roundtrips_and_status_extracts_audio_port()
    {
        var pcm = BuildRampPcm16Le(1000, 480);
        var packet = IcomLanPackets.AudioData(localSid: 0x11223344, remoteSid: 0x55667788, sendSeq: 42, pcm);

        Assert.True(IcomLanPackets.TryGetAudioPayload(packet, out var extracted));
        Assert.Equal(pcm, extracted.ToArray());

        // Reject truncated / odd-length audio packets
        Assert.False(IcomLanPackets.TryGetAudioPayload(packet[..24], out _));
        var odd = packet.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(odd.AsSpan(0x16, 2), 13);
        Assert.False(IcomLanPackets.TryGetAudioPayload(odd, out _));

        // Status packet audioPort extraction at offset 0x46
        var status = new byte[IcomLanPackets.StatusLength];
        IcomLanPackets.WriteHeader(status, IcomLanPackets.TypeData, 1, 1, 2);
        BinaryPrimitives.WriteUInt16BigEndian(status.AsSpan(0x42, 2), 50002);
        BinaryPrimitives.WriteUInt16BigEndian(status.AsSpan(0x46, 2), 50003);
        Assert.True(IcomLanPackets.TryReadAudioPortFromStatus(status, out var audioPort));
        Assert.Equal(50003, audioPort);
    }

    [Fact]
    public void Packet_reorderer_requests_missing_seq_recovers_in_order_and_expires_unrecovered_gaps()
    {
        var reorderer = new IcomAudioPacketReorderer(maxGapPackets: 6, maxHoldMs: 40);
        var retransmits = new List<ushort>();
        var ready = new List<ReadOnlyMemory<byte>>();

        // Seq 10 arrives in order
        reorderer.Process(10, new byte[] { 10 }, 1000, retransmits, ready);
        Assert.Empty(retransmits);
        Assert.Single(ready);
        Assert.Equal((byte)10, ready[0].Span[0]);

        // Seq 11 dropped; seq 12 arrives -> requests retransmit of 11, holds 12
        reorderer.Process(12, new byte[] { 12 }, 1014, retransmits, ready);
        Assert.Equal(new ushort[] { 11 }, retransmits);
        Assert.Empty(ready);

        // Retransmitted seq 11 arrives 5 ms later -> flushes 11 then 12 in exact order!
        reorderer.Process(11, new byte[] { 11 }, 1019, retransmits, ready);
        Assert.Empty(retransmits);
        Assert.Equal(2, ready.Count);
        Assert.Equal((byte)11, ready[0].Span[0]);
        Assert.Equal((byte)12, ready[1].Span[0]);

        // Duplicate seq 11 ignored
        reorderer.Process(11, new byte[] { 11 }, 1020, retransmits, ready);
        Assert.Empty(retransmits);
        Assert.Empty(ready);

        // Unrecovered gap: seq 13 lost, seq 14 arrives at t=1030, seq 15 arrives at t=1075 (>40ms hold) -> flushes 14, 15
        reorderer.Process(14, new byte[] { 14 }, 1030, retransmits, ready);
        Assert.Equal(new ushort[] { 13 }, retransmits);
        Assert.Empty(ready);

        reorderer.Process(15, new byte[] { 15 }, 1075, retransmits, ready);
        Assert.Empty(retransmits); // 13 already requested
        Assert.Equal(2, ready.Count);
        Assert.Equal((byte)14, ready[0].Span[0]);
        Assert.Equal((byte)15, ready[1].Span[0]);
    }

    private static byte[] BuildRampPcm16Le(int start, int count)
    {
        var bytes = new byte[count * 2];
        for (var i = 0; i < count; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), (short)(start + i));
        return bytes;
    }
}
