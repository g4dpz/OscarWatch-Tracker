using System.Runtime.InteropServices;
using OscarWatch.Core.Radio;
using OscarWatch.Core.Services;
using PortAudioSharp;
using Serilog;

namespace OscarWatch.Recording;

/// <summary>Live PCM16LE mono audio output sink (used for Icom LAN RX audio playback).</summary>
public interface ILivePcmAudioPlayer : IDisposable
{
    bool IsPlaying { get; }
    float Volume { get; set; }
    float PeakLevel { get; }
    IReadOnlyList<AudioInputDevice> GetOutputDevices();
    void Start(string? deviceId, string? deviceDisplayName, int sourceSampleRate = IcomAudioJitterBuffer.DefaultSampleRate);
    void WritePcm16Le(ReadOnlySpan<byte> pcmBytes);
    void Stop();
}

/// <summary>
/// Streams live mono PCM16LE chunks (e.g. 48 kHz Icom RS-BA1 RX audio) through an adaptive
/// <see cref="IcomAudioJitterBuffer"/> to a PortAudio Float32 output device.
/// </summary>
public sealed class LivePcmAudioPlayer : ILivePcmAudioPlayer
{
    private const uint PreferredFramesPerBuffer = 512;
    private const double MinOutputLatencySeconds = 0.04;
    private const double MaxOutputLatencySeconds = 0.09;
    private const double SharedRetryLatencySeconds = 0.03;

    private static readonly ILogger Log = Serilog.Log.ForContext<LivePcmAudioPlayer>();

    private readonly object _gate = new();
    private IcomAudioJitterBuffer _jitter = new();
    private PortAudioSharp.Stream? _stream;
    private short[] _monoScratch = new short[4096];
    private float[] _outputScratch = new float[8192];
    private int _sourceSampleRate = IcomAudioJitterBuffer.DefaultSampleRate;
    private int _deviceSampleRate = IcomAudioJitterBuffer.DefaultSampleRate;
    private int _deviceChannels = 2;
    private float _volume = 0.8f;
    private volatile bool _playing;
    private bool _disposed;

    public bool IsPlaying => _playing;

    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set => Volatile.Write(ref _volume, Math.Clamp(value, 0f, 1.5f));
    }

    public float PeakLevel => _playing ? _jitter.PeakLevel : 0f;

    public IReadOnlyList<AudioInputDevice> GetOutputDevices()
    {
        if (!PortAudioRuntime.EnsureInitialized())
            return [];

        var candidates = new List<RecordingDeviceCandidate>();
        for (var i = 0; i < PortAudio.DeviceCount; i++)
        {
            var info = PortAudio.GetDeviceInfo(i);
            if (info.maxOutputChannels <= 0)
                continue;
            candidates.Add(new RecordingDeviceCandidate(i, info.name, info.defaultLowOutputLatency));
        }

        return RecordingDeviceListBuilder.Build(candidates);
    }

    public void Start(
        string? deviceId,
        string? deviceDisplayName,
        int sourceSampleRate = IcomAudioJitterBuffer.DefaultSampleRate)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!PortAudioRuntime.EnsureInitialized())
            throw new InvalidOperationException("PortAudio is not available.");

        lock (_gate)
        {
            StopLocked();
            _sourceSampleRate = sourceSampleRate > 0 ? sourceSampleRate : IcomAudioJitterBuffer.DefaultSampleRate;
            _jitter = new IcomAudioJitterBuffer(_sourceSampleRate);

            var snapshots = EnumerateOutputSnapshots();
            var index = !string.IsNullOrWhiteSpace(deviceId) || !string.IsNullOrWhiteSpace(deviceDisplayName)
                ? RecordingDeviceResolver.ResolveIndex(deviceId, deviceDisplayName, snapshots, preferLowLatencyShared: true)
                : -1;
            if (index < 0)
                index = PortAudio.DefaultOutputDevice;
            if (index < 0 && snapshots.Count > 0)
                index = snapshots[0].Index;
            if (index < 0)
                throw new InvalidOperationException("No audio output device is available.");

            var info = PortAudio.GetDeviceInfo(index);
            OpenOutputStreamLocked(index, info);
            _playing = true;
            Log.Information(
                "Live RX audio output started on {Device} ({DeviceRate} Hz, {Channels} ch, source {SourceRate} Hz)",
                info.name,
                _deviceSampleRate,
                _deviceChannels,
                _sourceSampleRate);
        }
    }

    public void WritePcm16Le(ReadOnlySpan<byte> pcmBytes)
    {
        if (!_playing || pcmBytes.IsEmpty)
            return;

        _jitter.WritePcm16Le(pcmBytes);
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
        _playing = false;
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

        _jitter.Reset();
    }

    private void OpenOutputStreamLocked(int deviceIndex, DeviceInfo info)
    {
        var rates = BuildRateAttempts(_sourceSampleRate, (int)Math.Round(info.defaultSampleRate));
        var channelAttempts = BuildChannelAttempts(info.maxOutputChannels);

        Exception? last = null;
        foreach (var rate in rates)
        {
            foreach (var channels in channelAttempts)
            {
                try
                {
                    TryOpenOutputLocked(deviceIndex, info, rate, channels, PreferredFramesPerBuffer, latencyOverride: null);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Log.Debug(ex, "Live RX audio open failed at {Rate} Hz / {Channels} ch; retrying", rate, channels);
                }
            }
        }

        // Shared / host-chosen buffer fallback
        foreach (var rate in rates)
        {
            try
            {
                var channels = Math.Min(2, Math.Max(1, info.maxOutputChannels));
                TryOpenOutputLocked(deviceIndex, info, rate, channels, framesPerBuffer: 0, latencyOverride: SharedRetryLatencySeconds);
                return;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        throw last ?? new InvalidOperationException("Could not open the audio output device.");
    }

    private void TryOpenOutputLocked(
        int deviceIndex,
        DeviceInfo info,
        int sampleRate,
        int channels,
        uint framesPerBuffer,
        double? latencyOverride)
    {
        var latency = latencyOverride ?? SelectOutputLatency(info.defaultLowOutputLatency, info.defaultHighOutputLatency);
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
                inParams: null,
                outParams: param,
                sampleRate: sampleRate,
                framesPerBuffer: framesPerBuffer,
                streamFlags: StreamFlags.ClipOff,
                callback: OnOutput,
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

    private StreamCallbackResult OnOutput(
        IntPtr input,
        IntPtr output,
        uint frameCount,
        ref StreamCallbackTimeInfo timeInfo,
        StreamCallbackFlags statusFlags,
        IntPtr userData)
    {
        var frames = (int)frameCount;
        var channels = _deviceChannels;
        var totalFloats = frames * channels;
        if (output == IntPtr.Zero || !_playing || totalFloats <= 0)
        {
            WriteSilence(output, totalFloats);
            return StreamCallbackResult.Continue;
        }

        try
        {
            if (_outputScratch.Length < totalFloats)
                _outputScratch = new float[totalFloats];

            var sourceRate = _sourceSampleRate;
            var deviceRate = _deviceSampleRate;
            var gain = Volatile.Read(ref _volume) / 32768f;

            if (sourceRate == deviceRate)
            {
                if (_monoScratch.Length < frames)
                    _monoScratch = new short[frames];

                var mono = _monoScratch.AsSpan(0, frames);
                _jitter.ReadSamples(mono);

                if (channels == 1)
                {
                    for (var i = 0; i < frames; i++)
                        _outputScratch[i] = Math.Clamp(mono[i] * gain, -1f, 1f);
                }
                else
                {
                    for (var i = 0; i < frames; i++)
                    {
                        var v = Math.Clamp(mono[i] * gain, -1f, 1f);
                        var o = i * channels;
                        for (var c = 0; c < channels; c++)
                            _outputScratch[o + c] = v;
                    }
                }
            }
            else
            {
                var sourceFramesNeeded = Math.Max(2, (int)Math.Ceiling(frames * (double)sourceRate / deviceRate) + 1);
                if (_monoScratch.Length < sourceFramesNeeded)
                    _monoScratch = new short[sourceFramesNeeded];

                var mono = _monoScratch.AsSpan(0, sourceFramesNeeded);
                _jitter.ReadSamples(mono);
                var ratio = (sourceFramesNeeded - 1) / (double)Math.Max(1, frames);

                for (var i = 0; i < frames; i++)
                {
                    var pos = i * ratio;
                    var i0 = Math.Min((int)pos, sourceFramesNeeded - 1);
                    var i1 = Math.Min(i0 + 1, sourceFramesNeeded - 1);
                    var frac = (float)(pos - i0);
                    var sample = mono[i0] + ((mono[i1] - mono[i0]) * frac);
                    var v = Math.Clamp(sample * gain, -1f, 1f);
                    var o = i * channels;
                    for (var c = 0; c < channels; c++)
                        _outputScratch[o + c] = v;
                }
            }

            Marshal.Copy(_outputScratch, 0, output, totalFloats);
            return StreamCallbackResult.Continue;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Live RX audio output callback failed");
            WriteSilence(output, totalFloats);
            return StreamCallbackResult.Continue;
        }
    }

    private static void WriteSilence(IntPtr output, int floatCount)
    {
        if (output == IntPtr.Zero || floatCount <= 0)
            return;

        unsafe
        {
            new Span<float>(output.ToPointer(), floatCount).Clear();
        }
    }

    private static List<int> BuildRateAttempts(int sourceRate, int defaultRate)
    {
        var list = new List<int>(3) { sourceRate };
        if (defaultRate >= 8000 && !list.Contains(defaultRate))
            list.Add(defaultRate);
        if (!list.Contains(48_000))
            list.Add(48_000);
        return list;
    }

    private static IEnumerable<int> BuildChannelAttempts(int maxChannels)
    {
        if (maxChannels >= 2)
        {
            yield return 2;
            yield return 1;
        }
        else if (maxChannels >= 1)
        {
            yield return 1;
        }
    }

    private static double SelectOutputLatency(double low, double high)
    {
        var latency = low;
        if (latency < MinOutputLatencySeconds)
            latency = MinOutputLatencySeconds;
        if (latency > MaxOutputLatencySeconds)
            latency = Math.Min(high > 0 ? high : MaxOutputLatencySeconds, MaxOutputLatencySeconds);
        return latency;
    }

    private static List<RecordingDeviceResolver.InputDeviceSnapshot> EnumerateOutputSnapshots()
    {
        var list = new List<RecordingDeviceResolver.InputDeviceSnapshot>();
        for (var i = 0; i < PortAudio.DeviceCount; i++)
        {
            var info = PortAudio.GetDeviceInfo(i);
            if (info.maxOutputChannels <= 0)
                continue;
            list.Add(new RecordingDeviceResolver.InputDeviceSnapshot(
                i,
                info.name,
                info.defaultLowOutputLatency,
                info.maxOutputChannels,
                PortAudioHostApi.GetTypeId(info.hostApi)));
        }

        return list;
    }
}
