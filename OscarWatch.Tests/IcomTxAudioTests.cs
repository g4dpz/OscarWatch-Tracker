using System.Buffers.Binary;
using OscarWatch.Core.Models;
using OscarWatch.Core.Radio;

namespace OscarWatch.Tests;

public sealed class IcomTxAudioTests
{
    [Fact]
    public void RfScopeSettings_defaults_keep_lan_ptt_disabled_and_timeout_capped_at_120s()
    {
        var settings = new RfScopeSettings();

        Assert.False(settings.EnableLanPtt);
        Assert.Equal(120, settings.TxWatchdogSeconds);
        Assert.Equal(1.0, settings.TxMicGain);
        Assert.False(settings.MuteRxOnTx);

        Assert.Equal(10, RfScopeSettings.ClampTxWatchdogSeconds(-5));
        Assert.Equal(10, RfScopeSettings.ClampTxWatchdogSeconds(0));
        Assert.Equal(60, RfScopeSettings.ClampTxWatchdogSeconds(60));
        Assert.Equal(120, RfScopeSettings.ClampTxWatchdogSeconds(120));
        Assert.Equal(120, RfScopeSettings.ClampTxWatchdogSeconds(300));

        Assert.Equal(0.0, RfScopeSettings.ClampTxMicGain(-1.0));
        Assert.Equal(1.0, RfScopeSettings.ClampTxMicGain(double.NaN));
        Assert.Equal(2.0, RfScopeSettings.ClampTxMicGain(5.0));
    }

    [Fact]
    public void FrameBuilder_soft_limiter_prevents_int16_wrap_and_computes_peak()
    {
        float[] input = [0f, 0.5f, 1.5f, -3.0f, float.NaN];
        var output = new byte[input.Length * 2];

        var bytes = IcomTxAudioFrameBuilder.EncodeFloatMonoToPcm16Le(input, gain: 2.0f, output, out var peak);

        Assert.Equal(input.Length * 2, bytes);
        Assert.InRange(peak, 0.9f, 1.0f);

        short s0 = BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(0, 2));
        short s1 = BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(2, 2));
        short s2 = BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(4, 2));
        short s3 = BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(6, 2));
        short s4 = BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(8, 2));

        Assert.Equal(0, s0);
        Assert.True(s1 > 28000 && s1 <= short.MaxValue);
        Assert.True(s2 > s1 && s2 <= short.MaxValue); // Soft-limited positive without wrapping negative
        Assert.True(s3 < -30000 && s3 >= short.MinValue); // Soft-limited negative without wrapping positive
        Assert.Equal(0, s4); // NaN sanitized to silence
    }

    [Fact]
    public void FrameBuilder_resamples_44100_to_48000_hz_preserving_dc_and_length()
    {
        var input = new float[441];
        Array.Fill(input, 0.25f);
        var output = new float[512];

        var count = IcomTxAudioFrameBuilder.ResampleMonoTo48kHz(input, 44_100, output);

        Assert.Equal(480, count);
        for (var i = 0; i < count; i++)
            Assert.InRange(output[i], 0.249f, 0.251f);
    }

    [Fact]
    public void FrameBuilder_chunks_large_pcm_buffers_within_mtu_limit()
    {
        var payload = new byte[3000];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i & 0xFF);

        var chunks = new List<byte[]>();
        IcomTxAudioFrameBuilder.SliceIntoMtuChunks(payload, span => chunks.Add(span.ToArray()));

        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, c =>
        {
            Assert.True(c.Length <= IcomTxAudioFrameBuilder.MaxPayloadBytes);
            Assert.Equal(0, c.Length % 2);
        });
        Assert.Equal(payload, chunks.SelectMany(c => c).ToArray());
    }

    [Fact]
    public void FrameBuilder_builds_even_silence_tail_for_requested_duration()
    {
        var silence = IcomTxAudioFrameBuilder.BuildSilenceTailBytes(40);
        // 40 ms at 48 kHz = 1920 samples = 3840 bytes
        Assert.Equal(3840, silence.Length);
        Assert.All(silence, b => Assert.Equal(0, b));
    }
}
