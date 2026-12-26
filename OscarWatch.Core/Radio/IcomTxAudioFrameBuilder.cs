using System.Buffers.Binary;

namespace OscarWatch.Core.Radio;

/// <summary>
/// Pure TX microphone audio conditioning and RS-BA1 MTU chunking for 48 kHz mono 16-bit PCM.
/// Applies gain, gentle soft-limiting above 0.9 full-scale to prevent wrap/splatter, and slices
/// buffers into even-length chunks (&lt;= 1,364 bytes) matching the IC-9700 UDP audio payload ceiling.
/// </summary>
public static class IcomTxAudioFrameBuilder
{
    public const int SampleRate = 48_000;
    public const int MaxPayloadBytes = 1364; // 682 samples (~14.2 ms), stays under 1500 B Ethernet MTU
    public const int PreferredChunkBytes = 960; // 480 samples (10 ms at 48 kHz)

    /// <summary>
    /// Converts normalized mono Float32 samples (<c>-1..+1</c>) to signed 16-bit little-endian PCM
    /// with gain and gentle soft limiting, returning the number of PCM bytes written.
    /// </summary>
    public static int EncodeFloatMonoToPcm16Le(
        ReadOnlySpan<float> inputSamples,
        float gain,
        Span<byte> destination,
        out float peakLevel)
    {
        var count = Math.Min(inputSamples.Length, destination.Length / 2);
        var clampedGain = float.IsFinite(gain) ? Math.Clamp(gain, 0f, 2f) : 1f;
        var peak = 0f;

        for (var i = 0; i < count; i++)
        {
            var raw = inputSamples[i];
            if (!float.IsFinite(raw))
                raw = 0f;

            var scaled = raw * clampedGain;
            var limited = SoftLimit(scaled);
            var abs = Math.Abs(limited);
            if (abs > peak)
                peak = abs;

            var sample = (short)Math.Clamp((int)Math.Round(limited * 32767f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(i * 2, 2), sample);
        }

        peakLevel = Math.Clamp(peak, 0f, 1f);
        return count * 2;
    }

    /// <summary>
    /// Linearly resamples mono Float32 audio from <paramref name="inputSampleRate"/> to 48 kHz.
    /// </summary>
    public static int ResampleMonoTo48kHz(
        ReadOnlySpan<float> inputSamples,
        int inputSampleRate,
        Span<float> destination)
    {
        if (inputSamples.IsEmpty || inputSampleRate <= 0 || destination.IsEmpty)
            return 0;

        if (inputSampleRate == SampleRate)
        {
            var n = Math.Min(inputSamples.Length, destination.Length);
            inputSamples[..n].CopyTo(destination);
            return n;
        }

        var expectedOut = Math.Max(1, (int)Math.Round(inputSamples.Length * (double)SampleRate / inputSampleRate));
        var count = Math.Min(expectedOut, destination.Length);
        var ratio = (inputSamples.Length - 1) / (double)Math.Max(1, count - 1);

        for (var i = 0; i < count; i++)
        {
            var pos = i * ratio;
            var i0 = Math.Min((int)pos, inputSamples.Length - 1);
            var i1 = Math.Min(i0 + 1, inputSamples.Length - 1);
            var frac = (float)(pos - i0);
            destination[i] = inputSamples[i0] + ((inputSamples[i1] - inputSamples[i0]) * frac);
        }

        return count;
    }

    /// <summary>
    /// Slices an even-length PCM16LE buffer into MTU-safe chunks (&lt;= <see cref="MaxPayloadBytes"/>).
    /// </summary>
    public static void SliceIntoMtuChunks(ReadOnlySpan<byte> pcmBytes, Action<ReadOnlySpan<byte>> emitChunk)
    {
        var total = pcmBytes.Length & ~1;
        var offset = 0;
        while (offset < total)
        {
            var len = Math.Min(MaxPayloadBytes, total - offset);
            len &= ~1;
            if (len <= 0)
                break;

            emitChunk(pcmBytes.Slice(offset, len));
            offset += len;
        }
    }

    /// <summary>Builds a zero-filled PCM16LE silence tail buffer for clean TX unkey drain.</summary>
    public static byte[] BuildSilenceTailBytes(int durationMs = 40)
    {
        var samples = Math.Max(0, SampleRate * Math.Clamp(durationMs, 0, 200) / 1000);
        return new byte[samples * 2];
    }

    private static float SoftLimit(float value)
    {
        var abs = Math.Abs(value);
        if (abs <= 0.9f)
            return value;

        // Smoothly compress peaks above 0.9 into [0.9, 1.0) via tanh knee.
        var excess = (abs - 0.9f) / 0.1f;
        var compressed = 0.9f + (0.1f * MathF.Tanh(excess));
        return MathF.CopySign(MathF.Min(compressed, 0.9999f), value);
    }
}
