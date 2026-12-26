using System.Runtime.InteropServices;
using OscarWatch.Core.Radio;
using OscarWatch.Core.Services;
using PortAudioSharp;
using Serilog;

namespace OscarWatch.Recording;

/// <summary>Live microphone capture sink producing 48 kHz mono PCM16LE chunks for Icom LAN TX audio.</summary>
public interface ILivePcmAudioCapturer : IDisposable
{
    bool IsCapturing { get; }
    float Gain { get; set; }
    float PeakLevel { get; }
    IReadOnlyList<AudioInputDevice> GetInputDevices();
    void Start(string? deviceId, string? deviceDisplayName, Action<ReadOnlySpan<byte>> onPcm16Le48kHz);
    void Stop();
}

/// <summary>
/// Captures microphone audio via PortAudio Float32 input, downmixes/resamples to 48 kHz mono,
/// applies gain + soft limiting via <see cref="IcomTxAudioFrameBuilder"/>, and delivers MTU-ready
/// PCM16LE buffers to the caller with zero allocations in the real-time callback.
/// </summary>
public sealed class LivePcmAudioCapturer : ILivePcmAudioCapturer
{
    private const uint PreferredFramesPerBuffer = 480; // 10 ms at 48 kHz
    private const double MinInputLatencySeconds = 0.02;
    private const double MaxInputLatencySeconds = 0.06;

    private static readonly ILogger Log = Serilog.Log.ForContext<LivePcmAudioCapturer>();

    private readonly object _gate = new();
    private PortAudioSharp.Stream? _stream;
    private Action<ReadOnlySpan<byte>>? _onPcm;
    private float[] _inputScratch = new float[4096];
    private float[] _monoScratch = new float[2048];
    private float[] _resampledScratch = new float[4096];
    private byte[] _pcmScratch = new byte[8192];
    private int _deviceSampleRate = IcomTxAudioFrameBuilder.SampleRate;
    private int _deviceChannels = 1;
    private float _gain = 1.0f;
    private float _peakLevel;
    private long _lastAudioTicks;
    private volatile bool _capturing;
    private bool _disposed;

    public bool IsCapturing => _capturing;

    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, float.IsFinite(value) ? Math.Clamp(value, 0f, 2f) : 1f);
    }

    public float PeakLevel
    {
        get
        {
            if (!_capturing)
                return 0f;
            if (Environment.TickCount64 - Interlocked.Read(ref _lastAudioTicks) > 250)
                return 0f;
            return Volatile.Read(ref _peakLevel);
        }
    }

    public IReadOnlyList<AudioInputDevice> GetInputDevices()
    {
        if (!PortAudioRuntime.EnsureInitialized())
            return [];

        var candidates = new List<RecordingDeviceCandidate>();
        for (var i = 0; i < PortAudio.DeviceCount; i++)
        {
            var info = PortAudio.GetDeviceInfo(i);
            if (info.maxInputChannels <= 0)
                continue;
            candidates.Add(new RecordingDeviceCandidate(i, info.name, info.defaultLowInputLatency));
        }

        return RecordingDeviceListBuilder.Build(candidates);
    }

    public void Start(string? deviceId, string? deviceDisplayName, Action<ReadOnlySpan<byte>> onPcm16Le48kHz)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(onPcm16Le48kHz);

        if (!PortAudioRuntime.EnsureInitialized())
            throw new InvalidOperationException("PortAudio is not available.");

        lock (_gate)
        {
            StopLocked();
            _onPcm = onPcm16Le48kHz;

            var snapshots = EnumerateInputSnapshots();
            var index = !string.IsNullOrWhiteSpace(deviceId) || !string.IsNullOrWhiteSpace(deviceDisplayName)
                ? RecordingDeviceResolver.ResolveIndex(deviceId, deviceDisplayName, snapshots, preferLowLatencyShared: true)
                : -1;
            if (index < 0)
                index = PortAudio.DefaultInputDevice;
            if (index < 0 && snapshots.Count > 0)
                index = snapshots[0].Index;
            if (index < 0)
                throw new InvalidOperationException("No microphone input device is available.");

            var info = PortAudio.GetDeviceInfo(index);
            OpenInputStreamLocked(index, info);
            _capturing = true;
            Log.Information(
                "Live TX mic capture started on {Device} ({DeviceRate} Hz, {Channels} ch)",
                info.name,
                _deviceSampleRate,
                _deviceChannels);
        }
    }

    public void Stop()
    {
        lock (_gate)
            StopLocked();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
    }

    private void StopLocked()
    {
        _capturing = false;
        _onPcm = null;
        Volatile.Write(ref _peakLevel, 0f);
        var stream = _stream;
        _stream = null;
        if (stream is not null)
        {
            try
            {
                stream.Stop();
            }
            catch
            {
                // ignore stop failures during teardown
            }

            try
            {
                stream.Dispose();
            }
            catch
            {
                // ignore dispose failures
            }

            PortAudioRuntime.NotifyStreamClosed();
        }
    }

    private void OpenInputStreamLocked(int deviceIndex, DeviceInfo info)
    {
        var rates = BuildRateAttempts(IcomTxAudioFrameBuilder.SampleRate, (int)Math.Round(info.defaultSampleRate));
        var channelAttempts = BuildChannelAttempts(info.maxInputChannels);

        Exception? last = null;
        foreach (var rate in rates)
        {
            foreach (var channels in channelAttempts)
            {
                try
                {
                    TryOpenInputLocked(deviceIndex, info, rate, channels, PreferredFramesPerBuffer);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Log.Debug(ex, "Live TX mic open failed at {Rate} Hz / {Channels} ch; retrying", rate, channels);
                }
            }
        }

        // Host-chosen buffer fallback
        foreach (var rate in rates)
        {
            try
            {
                var channels = Math.Min(2, Math.Max(1, info.maxInputChannels));
                TryOpenInputLocked(deviceIndex, info, rate, channels, framesPerBuffer: 0);
                return;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        throw last ?? new InvalidOperationException("Could not open the microphone input device.");
    }

    private void TryOpenInputLocked(
        int deviceIndex,
        DeviceInfo info,
        int sampleRate,
        int channels,
        uint framesPerBuffer)
    {
        var latency = SelectInputLatency(info.defaultLowInputLatency, info.defaultHighInputLatency);
        var param = new StreamParameters
        {
            device = deviceIndex,
            channelCount = channels,
            sampleFormat = SampleFormat.Float32,
            suggestedLatency = latency,
            hostApiSpecificStreamInfo = IntPtr.Zero
        };

        PortAudioSharp.Stream? stream = null;
        try
        {
            _deviceSampleRate = sampleRate;
            _deviceChannels = channels;
            stream = new PortAudioSharp.Stream(
                inParams: param,
                outParams: null,
                sampleRate: sampleRate,
                framesPerBuffer: framesPerBuffer,
                streamFlags: StreamFlags.ClipOff,
                callback: OnInput,
                userData: IntPtr.Zero);
            stream.Start();
            PortAudioRuntime.NotifyStreamOpened();
            _stream = stream;
            stream = null;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private StreamCallbackResult OnInput(
        IntPtr input,
        IntPtr output,
        uint frameCount,
        ref StreamCallbackTimeInfo timeInfo,
        StreamCallbackFlags statusFlags,
        IntPtr userData)
    {
        var frames = (int)frameCount;
        var callback = _onPcm;
        if (input == IntPtr.Zero || !_capturing || callback is null || frames <= 0)
            return StreamCallbackResult.Continue;

        try
        {
            var channels = Math.Max(1, _deviceChannels);
            var totalFloats = frames * channels;
            if (_inputScratch.Length < totalFloats)
                _inputScratch = new float[totalFloats];
            if (_monoScratch.Length < frames)
                _monoScratch = new float[frames];

            Marshal.Copy(input, _inputScratch, 0, totalFloats);

            if (channels == 1)
            {
                Array.Copy(_inputScratch, _monoScratch, frames);
            }
            else
            {
                var invCh = 1f / channels;
                for (var i = 0; i < frames; i++)
                {
                    var sum = 0f;
                    var o = i * channels;
                    for (var c = 0; c < channels; c++)
                        sum += _inputScratch[o + c];
                    _monoScratch[i] = sum * invCh;
                }
            }

            ReadOnlySpan<float> mono48k;
            if (_deviceSampleRate == IcomTxAudioFrameBuilder.SampleRate)
            {
                mono48k = _monoScratch.AsSpan(0, frames);
            }
            else
            {
                var expectedOut = Math.Max(1, (int)Math.Round(frames * (double)IcomTxAudioFrameBuilder.SampleRate / _deviceSampleRate)) + 4;
                if (_resampledScratch.Length < expectedOut)
                    _resampledScratch = new float[expectedOut];
                var resampledLen = IcomTxAudioFrameBuilder.ResampleMonoTo48kHz(
                    _monoScratch.AsSpan(0, frames),
                    _deviceSampleRate,
                    _resampledScratch);
                mono48k = _resampledScratch.AsSpan(0, resampledLen);
            }

            var neededBytes = mono48k.Length * 2;
            if (_pcmScratch.Length < neededBytes)
                _pcmScratch = new byte[neededBytes];

            var written = IcomTxAudioFrameBuilder.EncodeFloatMonoToPcm16Le(
                mono48k,
                Volatile.Read(ref _gain),
                _pcmScratch,
                out var peak);

            var prev = Volatile.Read(ref _peakLevel);
            var smoothed = peak >= prev ? peak : (prev * 0.72f) + (peak * 0.28f);
            Volatile.Write(ref _peakLevel, smoothed);
            Interlocked.Exchange(ref _lastAudioTicks, Environment.TickCount64);

            if (written > 0)
                callback(_pcmScratch.AsSpan(0, written));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Live TX mic capture callback failed");
        }

        return StreamCallbackResult.Continue;
    }

    private static List<int> BuildRateAttempts(int preferredRate, int defaultRate)
    {
        var list = new List<int>(3) { preferredRate };
        if (defaultRate >= 8000 && !list.Contains(defaultRate))
            list.Add(defaultRate);
        if (!list.Contains(48_000))
            list.Add(48_000);
        return list;
    }

    private static IEnumerable<int> BuildChannelAttempts(int maxChannels)
    {
        if (maxChannels >= 1)
            yield return 1;
        if (maxChannels >= 2)
            yield return 2;
    }

    private static double SelectInputLatency(double low, double high)
    {
        var latency = low;
        if (latency < MinInputLatencySeconds)
            latency = MinInputLatencySeconds;
        if (latency > MaxInputLatencySeconds)
            latency = Math.Min(high > 0 ? high : MaxInputLatencySeconds, MaxInputLatencySeconds);
        return latency;
    }

    private static List<RecordingDeviceResolver.InputDeviceSnapshot> EnumerateInputSnapshots()
    {
        var list = new List<RecordingDeviceResolver.InputDeviceSnapshot>();
        for (var i = 0; i < PortAudio.DeviceCount; i++)
        {
            var info = PortAudio.GetDeviceInfo(i);
            if (info.maxInputChannels <= 0)
                continue;
            list.Add(new RecordingDeviceResolver.InputDeviceSnapshot(
                i,
                info.name,
                info.defaultLowInputLatency,
                info.maxInputChannels,
                PortAudioHostApi.GetTypeId(info.hostApi)));
        }

        return list;
    }
}
