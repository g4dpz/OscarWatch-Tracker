using System.Buffers.Binary;

namespace OscarWatch.Core.Radio;

/// <summary>
/// Thread-safe adaptive PCM16 mono jitter buffer for live network audio streaming (default 48 kHz).
/// Absorbs UDP jitter via a short pre-fill target (~60 ms), smoothly fades to silence on underrun to
/// prevent clicks, and trims excess depth (~160 ms ceiling) so crystal clock drift between the radio
/// and PC soundcard never accumulates latency over long satellite passes.
/// </summary>
public sealed class IcomAudioJitterBuffer
{
    public const int DefaultSampleRate = 48_000;
    public const int DefaultTargetPreFillMs = 90;
    public const int DefaultMaxBufferedMs = 200;
    public const int DefaultCapacityMs = 300;
    private const int FadeSamples = 16;

    private readonly object _gate = new();
    private readonly short[] _samples;
    private readonly int _sampleRate;
    private readonly int _targetPreFillSamples;
    private readonly int _maxBufferedSamples;

    private int _read;
    private int _write;
    private int _count;
    private bool _priming = true;
    private short _lastSample;
    private float _peakLevel;
    private long _lastWriteTicks;
    private long _underrunCount;
    private long _overflowTrimCount;

    public IcomAudioJitterBuffer(
        int sampleRate = DefaultSampleRate,
        int targetPreFillMs = DefaultTargetPreFillMs,
        int maxBufferedMs = DefaultMaxBufferedMs,
        int capacityMs = DefaultCapacityMs)
    {
        if (sampleRate < 8_000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        _sampleRate = sampleRate;
        var capSamples = Math.Max(1024, sampleRate * Math.Max(capacityMs, maxBufferedMs + 20) / 1000);
        _samples = new short[capSamples];
        _targetPreFillSamples = Math.Clamp(sampleRate * targetPreFillMs / 1000, 64, capSamples / 2);
        _maxBufferedSamples = Math.Clamp(sampleRate * maxBufferedMs / 1000, _targetPreFillSamples + 64, capSamples - 64);
    }

    public int SampleRate => _sampleRate;

    public int BufferedSamples
    {
        get
        {
            lock (_gate)
                return _count;
        }
    }

    public double BufferedMs => BufferedSamples * 1000.0 / _sampleRate;

    public bool IsPriming
    {
        get
        {
            lock (_gate)
                return _priming;
        }
    }

    public long UnderrunCount => Interlocked.Read(ref _underrunCount);

    public long OverflowTrimCount => Interlocked.Read(ref _overflowTrimCount);

    /// <summary>Instantaneous normalized peak level (0..1) of recent incoming PCM audio.</summary>
    public float PeakLevel
    {
        get
        {
            var ageMs = Environment.TickCount64 - Interlocked.Read(ref _lastWriteTicks);
            if (ageMs > 250)
                return 0f;
            return Volatile.Read(ref _peakLevel);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _read = 0;
            _write = 0;
            _count = 0;
            _priming = true;
            _lastSample = 0;
        }

        Volatile.Write(ref _peakLevel, 0f);
    }

    /// <summary>Appends signed 16-bit little-endian mono PCM bytes from a UDP audio frame.</summary>
    public void WritePcm16Le(ReadOnlySpan<byte> pcmBytes)
    {
        var sampleCount = pcmBytes.Length / 2;
        if (sampleCount <= 0)
            return;

        var chunkPeak = 0;
        lock (_gate)
        {
            var cap = _samples.Length;
            for (var i = 0; i < sampleCount; i++)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i * 2, 2));
                var abs = sample == short.MinValue ? 32768 : Math.Abs((int)sample);
                if (abs > chunkPeak)
                    chunkPeak = abs;

                if (_count == cap)
                {
                    _read = (_read + 1) % cap;
                    _count--;
                }

                _samples[_write] = sample;
                _write = (_write + 1) % cap;
                _count++;
            }

            if (_count > _maxBufferedSamples)
            {
                var drop = _count - _targetPreFillSamples;
                _read = (_read + drop) % cap;
                _count -= drop;
                Interlocked.Increment(ref _overflowTrimCount);
            }

            if (_priming && _count >= _targetPreFillSamples)
                _priming = false;
        }

        var normalizedPeak = Math.Clamp(chunkPeak / 32768f, 0f, 1f);
        var prev = Volatile.Read(ref _peakLevel);
        var smoothed = normalizedPeak >= prev ? normalizedPeak : (prev * 0.75f) + (normalizedPeak * 0.25f);
        Volatile.Write(ref _peakLevel, smoothed);
        Interlocked.Exchange(ref _lastWriteTicks, Environment.TickCount64);
    }

    /// <summary>
    /// Fills <paramref name="destination"/> with mono PCM16 samples for the audio output callback.
    /// Outputs silence (with a short click-free fade-out) while priming or on underrun.
    /// Returns the number of real samples read (0 when priming).
    /// </summary>
    public int ReadSamples(Span<short> destination)
    {
        if (destination.IsEmpty)
            return 0;

        lock (_gate)
        {
            if (_priming || _count == 0)
            {
                if (!_priming)
                {
                    _priming = true;
                    Interlocked.Increment(ref _underrunCount);
                }

                FillFadeToSilence(destination, ref _lastSample);
                return 0;
            }

            var cap = _samples.Length;
            var toRead = Math.Min(destination.Length, _count);
            var first = Math.Min(toRead, cap - _read);
            _samples.AsSpan(_read, first).CopyTo(destination);
            var second = toRead - first;
            if (second > 0)
                _samples.AsSpan(0, second).CopyTo(destination.Slice(first, second));

            _read = (_read + toRead) % cap;
            _count -= toRead;
            _lastSample = destination[toRead - 1];

            if (toRead < destination.Length)
            {
                _priming = true;
                Interlocked.Increment(ref _underrunCount);
                FillFadeToSilence(destination[toRead..], ref _lastSample);
            }

            return toRead;
        }
    }

    private static void FillFadeToSilence(Span<short> tail, ref short lastSample)
    {
        if (lastSample == 0)
        {
            tail.Clear();
            return;
        }

        var fadeLen = Math.Min(FadeSamples, tail.Length);
        var start = (double)lastSample;
        for (var i = 0; i < fadeLen; i++)
        {
            var gain = 1.0 - ((i + 1) / (double)(fadeLen + 1));
            tail[i] = (short)Math.Round(start * gain);
        }

        if (fadeLen < tail.Length)
            tail[fadeLen..].Clear();

        lastSample = 0;
    }
}

/// <summary>
/// Lightweight UDP sequence reorderer and missing-packet retransmit tracker for Icom RS-BA1 audio
/// streams (~14.2 ms per 1,364-byte packet at 48 kHz). Holds out-of-order packets briefly (up to
/// ~45 ms) so single dropped Wi-Fi packets recovered via <c>TypeRetransmit</c> play seamlessly in order.
/// </summary>
public sealed class IcomAudioPacketReorderer
{
    public const int DefaultMaxGapPackets = 6;
    public const int DefaultMaxHoldMs = 45;

    private readonly int _maxGap;
    private readonly int _maxHoldMs;
    private readonly Dictionary<ushort, (ReadOnlyMemory<byte> Pcm, long ArrivedTicks)> _pending = new();
    private readonly HashSet<ushort> _requested = new();
    private bool _initialized;
    private ushort _expectedSeq;

    public IcomAudioPacketReorderer(int maxGapPackets = DefaultMaxGapPackets, int maxHoldMs = DefaultMaxHoldMs)
    {
        _maxGap = Math.Clamp(maxGapPackets, 1, 16);
        _maxHoldMs = Math.Clamp(maxHoldMs, 10, 200);
    }

    public void Reset()
    {
        _initialized = false;
        _expectedSeq = 0;
        _pending.Clear();
        _requested.Clear();
    }

    public void Process(
        ushort seq,
        ReadOnlyMemory<byte> pcm,
        long nowTicksMs,
        List<ushort> retransmitRequests,
        List<ReadOnlyMemory<byte>> readyPackets)
    {
        retransmitRequests.Clear();
        readyPackets.Clear();

        if (!_initialized)
        {
            _initialized = true;
            _expectedSeq = (ushort)(seq + 1);
            readyPackets.Add(pcm);
            return;
        }

        var diff = (ushort)(seq - _expectedSeq);
        if (diff == 0)
        {
            readyPackets.Add(pcm);
            _requested.Remove(seq);
            _expectedSeq++;
            DrainContiguous(readyPackets);
            return;
        }

        // Duplicate or late packet behind _expectedSeq
        if (diff >= 0x8000)
            return;

        // Large jump (stream reset): drop stale pending state and resync.
        if (diff > _maxGap)
        {
            _pending.Clear();
            _requested.Clear();
            readyPackets.Add(pcm);
            _expectedSeq = (ushort)(seq + 1);
            return;
        }

        // Small forward gap (1.._maxGap): buffer this packet and request missing seqs once.
        _pending.TryAdd(seq, (pcm, nowTicksMs));
        for (var k = 0; k < diff; k++)
        {
            var missing = (ushort)(_expectedSeq + k);
            if (!_pending.ContainsKey(missing) && _requested.Add(missing))
                retransmitRequests.Add(missing);
        }

        FlushExpiredIfNeeded(nowTicksMs, readyPackets);
    }

    private void FlushExpiredIfNeeded(long nowTicksMs, List<ReadOnlyMemory<byte>> readyPackets)
    {
        if (_pending.Count == 0)
            return;

        var oldestArrived = long.MaxValue;
        ushort earliestSeq = 0;
        ushort earliestDiff = ushort.MaxValue;
        foreach (var kv in _pending)
        {
            if (kv.Value.ArrivedTicks < oldestArrived)
                oldestArrived = kv.Value.ArrivedTicks;
            var d = (ushort)(kv.Key - _expectedSeq);
            if (d < earliestDiff)
            {
                earliestDiff = d;
                earliestSeq = kv.Key;
            }
        }

        if (_pending.Count < _maxGap && nowTicksMs - oldestArrived < _maxHoldMs)
            return;

        // Abandon the unrecovered gap before _expectedSeq catches up to earliestSeq.
        while (_expectedSeq != earliestSeq)
        {
            _requested.Remove(_expectedSeq);
            _expectedSeq++;
        }

        DrainContiguous(readyPackets);
    }

    private void DrainContiguous(List<ReadOnlyMemory<byte>> readyPackets)
    {
        while (_pending.Remove(_expectedSeq, out var entry))
        {
            _requested.Remove(_expectedSeq);
            readyPackets.Add(entry.Pcm);
            _expectedSeq++;
        }
    }
}
