using System.Globalization;

namespace OscarWatch.Core.Radio;

/// <summary>Receiver slice reported by an Icom CI-V <c>0x27 0x00</c> scope frame.</summary>
public enum IcomScopeReceiver : byte
{
    Main = 0x00,
    Sub = 0x01
}

/// <summary>Spectrum scope display mode reported in a CI-V <c>0x27 0x00</c> waveform header.</summary>
public enum IcomScopeMode : byte
{
    Center = 0x00,
    Fixed = 0x01,
    ScrollCenter = 0x02,
    ScrollFixed = 0x03
}

/// <summary>
/// One decoded spectrum sweep from an Icom CI-V <c>0x27 0x00</c> stream (IC-9700, IC-705, IC-905, IC-7300).
/// Levels are raw radio amplitude values in <c>0..160</c> (<c>0x00..0xA0</c>), empty when <see cref="OutOfRange"/>.
/// </summary>
public sealed record IcomScopeFrame(
    IcomScopeReceiver Receiver,
    IcomScopeMode Mode,
    long StartHz,
    long EndHz,
    bool OutOfRange,
    byte[] Levels,
    DateTime ReceivedUtc)
{
    public long SpanHz => Math.Max(0, EndHz - StartHz);
    public long CenterHz => StartHz + (SpanHz / 2);
}

/// <summary>
/// CI-V <c>0x27</c> spectrum scope command encoding and waveform frame decoding for modern Icom SDR rigs.
/// </summary>
public static class IcomScopeCodec
{
    public const byte CommandScope = 0x27;
    public const byte SubCommandWaveform = 0x00;
    public const byte SubCommandDisplayOnOff = 0x10;
    public const byte SubCommandDataOutputOnOff = 0x11;
    public const byte SubCommandMainSub = 0x12;
    public const byte SubCommandMode = 0x14;
    public const byte SubCommandSpan = 0x15;

    /// <summary>Standard Icom Center-mode half-spans in Hz (±2.5 kHz through ±500 kHz).</summary>
    public static readonly long[] CenterModeHalfSpansHz =
    [
        2_500,
        5_000,
        10_000,
        25_000,
        50_000,
        100_000,
        250_000,
        500_000
    ];

    public const byte MaxLevel = 0xA0; // 160 decimal
    public const int DefaultBinCount = 475;
    public const byte BroadcastAddress = 0x00;
    public const byte ControllerAddress = 0xE0;

    /// <summary>CI-V body to turn the radio's spectrum scope display on or off (<c>27 10 01/00</c>).</summary>
    public static byte[] EncodeScopeDisplayCommand(bool on) =>
        [CommandScope, SubCommandDisplayOnOff, on ? (byte)0x01 : (byte)0x00];

    /// <summary>CI-V body to enable or disable streaming scope waveform output (<c>27 11 01/00</c>).</summary>
    public static byte[] EncodeScopeDataOutputCommand(bool on) =>
        [CommandScope, SubCommandDataOutputOnOff, on ? (byte)0x01 : (byte)0x00];

    /// <summary>CI-V body to set spectrum scope mode (<c>27 14 &lt;rx&gt; &lt;mode&gt;</c>).</summary>
    public static byte[] EncodeScopeModeCommand(IcomScopeReceiver receiver, IcomScopeMode mode) =>
        [CommandScope, SubCommandMode, (byte)receiver, (byte)mode];

    /// <summary>CI-V body to set Center/Scroll-C half-span (<c>27 15 &lt;rx&gt; &lt;5-byte BCD Hz&gt;</c>).</summary>
    public static byte[] EncodeScopeSpanCommand(IcomScopeReceiver receiver, long halfSpanHz)
    {
        var bcd = EncodeBcdFrequency5(halfSpanHz);
        return [CommandScope, SubCommandSpan, (byte)receiver, bcd[0], bcd[1], bcd[2], bcd[3], bcd[4]];
    }

    /// <summary>
    /// Picks the smallest Icom Center-mode half-span whose total displayed width (<c>2 * halfSpan</c>)
    /// is strictly wider than <paramref name="passbandWidthKHz"/>, clamped to <c>±500 kHz</c>.
    /// </summary>
    public static long SelectNextHalfSpanHzForPassband(double passbandWidthKHz)
    {
        if (!double.IsFinite(passbandWidthKHz) || passbandWidthKHz <= 0)
            return CenterModeHalfSpansHz[0];

        var passbandHz = passbandWidthKHz * 1000.0;
        foreach (var halfSpan in CenterModeHalfSpansHz)
        {
            if (halfSpan * 2.0 > passbandHz)
                return halfSpan;
        }

        return CenterModeHalfSpansHz[^1];
    }

    /// <summary>
    /// Fast zero-allocation check whether a complete <c>FE FE ... FD</c> frame is an unsolicited
    /// <c>27 00</c> spectrum waveform frame from <paramref name="radioCivAddress"/>.
    /// Accepts both broadcast (<c>0x00</c>) and controller (<c>0xE0</c>) destinations.
    /// </summary>
    public static bool IsScopeWaveformFrame(ReadOnlySpan<byte> frame, int radioCivAddress)
    {
        if (!TryLocateHeader(frame, out var start, out var end))
            return false;

        // Need at least: FE FE to from 27 00 rx seq maxSeq FD (10 bytes from start to end inclusive).
        if (end - start + 1 < 10)
            return false;

        var dest = frame[start + 2];
        var src = frame[start + 3];
        if (src != (byte)radioCivAddress)
            return false;
        if (dest != BroadcastAddress && dest != ControllerAddress)
            return false;

        return frame[start + 4] == CommandScope && frame[start + 5] == SubCommandWaveform;
    }

    /// <summary>
    /// Decodes a single-packet LAN <c>27 00</c> waveform frame (<c>seq == 1, maxSeq == 1</c>) or an
    /// out-of-range header frame. For multi-chunk streams (such as 11-chunk USB), use
    /// <see cref="IcomScopeFrameAssembler"/>.
    /// </summary>
    public static bool TryDecodeSinglePacketFrame(
        ReadOnlySpan<byte> frame,
        out IcomScopeFrame? result,
        DateTime? receivedUtc = null)
    {
        var assembler = new IcomScopeFrameAssembler();
        return assembler.TryPushFrame(frame, out result, receivedUtc);
    }

    internal static bool TryLocateHeader(ReadOnlySpan<byte> frame, out int start, out int end)
    {
        start = -1;
        end = -1;
        if (frame.Length < 6)
            return false;

        for (var i = 0; i + 1 < frame.Length; i++)
        {
            if (frame[i] == 0xFE && frame[i + 1] == 0xFE)
            {
                start = i;
                break;
            }
        }

        if (start < 0)
            return false;

        while (start + 2 < frame.Length && frame[start + 2] == 0xFE)
            start++;

        for (var i = start + 2; i < frame.Length; i++)
        {
            if (frame[i] == 0xFD)
            {
                end = i;
                return true;
            }
        }

        return false;
    }

    internal static bool TryDecodeBcdByte(byte bcd, out int value)
    {
        var high = (bcd >> 4) & 0x0F;
        var low = bcd & 0x0F;
        if (high > 9 || low > 9)
        {
            value = 0;
            return false;
        }

        value = high * 10 + low;
        return true;
    }

    /// <summary>
    /// Decodes a 5-byte little-endian packed-BCD frequency (10 decimal digits, up to 9.999 GHz).
    /// </summary>
    internal static bool TryDecodeBcdFrequency5(ReadOnlySpan<byte> bytes, out long hz)
    {
        hz = 0;
        if (bytes.Length < 5)
            return false;

        long result = 0;
        for (var i = 4; i >= 0; i--)
        {
            if (!TryDecodeBcdByte(bytes[i], out var pair))
                return false;
            result = result * 100 + pair;
        }

        hz = result;
        return true;
    }

    /// <summary>Encodes a frequency in Hz into 5 little-endian packed-BCD bytes (used by tests and helpers).</summary>
    public static byte[] EncodeBcdFrequency5(long hz)
    {
        var clamped = Math.Clamp(hz, 0, 9_999_999_999L);
        var s = clamped.ToString("D10", CultureInfo.InvariantCulture);
        return
        [
            Convert.ToByte(s[8..10], 16),
            Convert.ToByte(s[6..8], 16),
            Convert.ToByte(s[4..6], 16),
            Convert.ToByte(s[2..4], 16),
            Convert.ToByte(s[0..2], 16)
        ];
    }
}

/// <summary>
/// Stateful reassembler for Icom CI-V <c>0x27 0x00</c> scope frames. Handles both single-packet LAN
/// frames (<c>seq=1, maxSeq=1</c>) and multi-chunk serial/USB frames (<c>seq=1..11</c>), maintaining
/// independent reassembly state for Main and Sub receivers.
/// </summary>
public sealed class IcomScopeFrameAssembler
{
    private const int MaxChunks = 20;
    private const int MaxBinsPerFrame = 1024;

    private readonly PendingAssembly _main = new();
    private readonly PendingAssembly _sub = new();

    public void Reset()
    {
        _main.Reset();
        _sub.Reset();
    }

    public bool TryPushFrame(ReadOnlySpan<byte> frame, out IcomScopeFrame? completed, DateTime? receivedUtc = null)
    {
        completed = null;
        if (!IcomScopeCodec.TryLocateHeader(frame, out var start, out var end))
            return false;

        // Payload starts right after FE FE <to> <from>
        var p = start + 4;
        var payloadLen = end - p;
        // Minimum: 27 00 rx seq maxSeq (5 bytes)
        if (payloadLen < 5)
            return false;

        if (frame[p] != IcomScopeCodec.CommandScope || frame[p + 1] != IcomScopeCodec.SubCommandWaveform)
            return false;

        var rxByte = frame[p + 2];
        if (rxByte > (byte)IcomScopeReceiver.Sub)
            return false;
        var receiver = (IcomScopeReceiver)rxByte;

        if (!IcomScopeCodec.TryDecodeBcdByte(frame[p + 3], out var seq)
            || !IcomScopeCodec.TryDecodeBcdByte(frame[p + 4], out var maxSeq))
            return false;

        if (seq < 1 || maxSeq < 1 || seq > maxSeq || maxSeq > MaxChunks)
            return false;

        var slot = receiver == IcomScopeReceiver.Main ? _main : _sub;
        var timestamp = receivedUtc ?? DateTime.UtcNow;

        if (seq == 1)
        {
            // Sequence 1 header: [27 00 rx seq maxSeq] mode(1) freq1(5) freq2(5) outOfRange(1) [waveform...]
            if (payloadLen < 17)
            {
                slot.Reset();
                return false;
            }

            var modeByte = frame[p + 5];
            if (modeByte > (byte)IcomScopeMode.ScrollFixed)
            {
                slot.Reset();
                return false;
            }

            var mode = (IcomScopeMode)modeByte;
            if (!IcomScopeCodec.TryDecodeBcdFrequency5(frame.Slice(p + 6, 5), out var freq1)
                || !IcomScopeCodec.TryDecodeBcdFrequency5(frame.Slice(p + 11, 5), out var freq2))
            {
                slot.Reset();
                return false;
            }

            long startHz;
            long endHz;
            if (mode is IcomScopeMode.Center or IcomScopeMode.ScrollCenter)
            {
                // Center / Scroll-C mode: freq1 = center Hz, freq2 = half-span Hz (e.g. 25,000 for ±25 kHz).
                if (freq2 <= 0)
                {
                    slot.Reset();
                    return false;
                }

                startHz = Math.Max(0, freq1 - freq2);
                endHz = freq1 + freq2;
            }
            else
            {
                // Fixed / Scroll-F mode: freq1 = lower edge Hz, freq2 = higher edge Hz.
                if (freq2 <= freq1)
                {
                    slot.Reset();
                    return false;
                }

                startHz = freq1;
                endHz = freq2;
            }

            var outOfRangeByte = frame[p + 16];
            if (outOfRangeByte > 1)
            {
                slot.Reset();
                return false;
            }

            var outOfRange = outOfRangeByte == 0x01;
            if (outOfRange)
            {
                slot.Reset();
                completed = new IcomScopeFrame(receiver, mode, startHz, endHz, OutOfRange: true, [], timestamp);
                return true;
            }

            var dataSlice = frame.Slice(p + 17, end - (p + 17));
            if (maxSeq == 1)
            {
                slot.Reset();
                if (dataSlice.Length == 0 || dataSlice.Length > MaxBinsPerFrame)
                    return false;

                completed = new IcomScopeFrame(receiver, mode, startHz, endHz, OutOfRange: false, CopyClampedLevels(dataSlice), timestamp);
                return true;
            }

            slot.Start(mode, startHz, endHz, maxSeq);
            if (!slot.Append(dataSlice))
            {
                slot.Reset();
                return false;
            }

            return false;
        }

        // Subsequent chunk (seq 2..maxSeq): [27 00 rx seq maxSeq] [waveform...]
        if (!slot.Active || slot.MaxSeq != maxSeq || seq != slot.ExpectedSeq)
        {
            slot.Reset();
            return false;
        }

        var chunkData = frame.Slice(p + 5, end - (p + 5));
        if (!slot.Append(chunkData))
        {
            slot.Reset();
            return false;
        }

        slot.ExpectedSeq++;
        if (seq < maxSeq)
            return false;

        if (slot.Buffer.Count == 0)
        {
            slot.Reset();
            return false;
        }

        completed = new IcomScopeFrame(
            receiver,
            slot.Mode,
            slot.StartHz,
            slot.EndHz,
            OutOfRange: false,
            slot.Buffer.ToArray(),
            timestamp);
        slot.Reset();
        return true;
    }

    private static byte[] CopyClampedLevels(ReadOnlySpan<byte> data)
    {
        var levels = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
            levels[i] = Math.Min(data[i], IcomScopeCodec.MaxLevel);
        return levels;
    }

    private sealed class PendingAssembly
    {
        public bool Active;
        public IcomScopeMode Mode;
        public long StartHz;
        public long EndHz;
        public int MaxSeq;
        public int ExpectedSeq;
        public readonly List<byte> Buffer = new(IcomScopeCodec.DefaultBinCount);

        public void Start(IcomScopeMode mode, long startHz, long endHz, int maxSeq)
        {
            Active = true;
            Mode = mode;
            StartHz = startHz;
            EndHz = endHz;
            MaxSeq = maxSeq;
            ExpectedSeq = 2;
            Buffer.Clear();
        }

        public bool Append(ReadOnlySpan<byte> slice)
        {
            if (Buffer.Count + slice.Length > MaxBinsPerFrame)
                return false;

            for (var i = 0; i < slice.Length; i++)
                Buffer.Add(Math.Min(slice[i], IcomScopeCodec.MaxLevel));
            return true;
        }

        public void Reset()
        {
            Active = false;
            MaxSeq = 0;
            ExpectedSeq = 0;
            Buffer.Clear();
        }
    }
}
