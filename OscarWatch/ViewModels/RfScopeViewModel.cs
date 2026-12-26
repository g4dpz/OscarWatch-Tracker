using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OscarWatch.Core.Display;
using OscarWatch.Core.Hardware;
using OscarWatch.Core.Models;
using OscarWatch.Core.Radio;
using OscarWatch.Core.Services;
using OscarWatch.Hardware;
using OscarWatch.Localization;
using OscarWatch.Recording;

namespace OscarWatch.ViewModels;

public sealed record RfScopeAudioDeviceOption(string Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// ViewModel for the detachable Icom LAN RF Spectrum &amp; Waterfall window.
/// Mirrors the radio's front-panel scope stream (<c>0x27 0x00</c>), projects OscarWatch's active
/// linear satellite passband and beacon markers into Doppler-shifted RF coordinates, and routes
/// click/wheel tuning to passband trim (when tracking) or direct Main VFO tuning.
/// </summary>
public sealed partial class RfScopeViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan UiRefreshInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan RxRfGainDebounceInterval = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan RxRfGainPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RxRfGainEchoSuppressInterval = TimeSpan.FromMilliseconds(500);

    private readonly IRigController _rig;
    private readonly ISettingsService _settings;
    private readonly ILivePcmAudioPlayer _audioPlayer;
    private readonly ILivePcmAudioCapturer? _audioCapturer;
    private readonly Func<DateTime> _utcNow;
    private readonly PttSessionMarker? _pttMarker;
    private readonly FrequencyOverlayViewModel? _frequencies;
    private readonly ILocalizationService _l;
    private readonly Func<PassbandIndicatorState?> _getPassbandState;
    private readonly Func<double> _getDownlinkDopplerKHz;
    private readonly Func<double?> _getRadioReceiveKHz;
    private readonly Func<string?> _getSatelliteName;
    private readonly Func<string?> _getTransponderSummary;
    private readonly Action<int>? _nudgePassbandHz;
    private readonly object _txGate = new();

    private IcomScopeFrame? _pendingFrame;
    private DispatcherTimer? _refreshTimer;
    private string? _lastAutoSpanKey;
    private bool _audioDevicesLoaded;
    private bool _suppressOutputDeviceApply;
    private bool _suppressInputDeviceApply;
    private bool _suppressRxRfGainWrite;
    private bool _rxRfGainDirty;
    private int _pendingRxRfGainLevel255;
    private DateTime _rxRfGainLastEditUtc;
    private DateTime _rxRfGainLastWriteSentUtc;
    private DateTime _rxRfGainLastPollUtc;
    private bool _wasRxRfGainAvailable;
    private bool _isOpen;
    private bool _disposed;
    private bool _txActive;
    private bool _momentaryHeld;
    private DateTime _txStartedUtc;
    private TimeSpan _txWatchdogLimit;
    private Timer? _txWatchdogTimer;

    [ObservableProperty]
    private IcomScopeFrame? _currentFrame;

    [ObservableProperty]
    private RfScopePassbandOverlay? _passbandOverlay;

    [ObservableProperty]
    private long? _tunedRfHz;

    [ObservableProperty]
    private string _windowTitle = "";

    [ObservableProperty]
    private string _satelliteBadgeText = "";

    [ObservableProperty]
    private bool _hasSatelliteBadge;

    [ObservableProperty]
    private string _headerSummaryText = "";

    [ObservableProperty]
    private string _statusOverlayText = "";

    [ObservableProperty]
    private int _floorLevel;

    [ObservableProperty]
    private int _rangeLevel;

    [ObservableProperty]
    private bool _showSatelliteOverlay;

    [ObservableProperty]
    private bool _autoSpan;

    [ObservableProperty]
    private bool _isRxAudioAvailable;

    [ObservableProperty]
    private bool _isRxAudioEnabled;

    [ObservableProperty]
    private double _rxAudioVolumePercent;

    [ObservableProperty]
    private double _rxAudioLevelPercent;

    [ObservableProperty]
    private string _rxAudioErrorText = "";

    [ObservableProperty]
    private RfScopeAudioDeviceOption? _selectedOutputDevice;

    [ObservableProperty]
    private bool _isLanPttSettingEnabled;

    [ObservableProperty]
    private bool _isTxPttAvailable;

    [ObservableProperty]
    private bool _isTransmitting;

    [ObservableProperty]
    private string _pttButtonText = "";

    [ObservableProperty]
    private double _txMicGainPercent;

    [ObservableProperty]
    private double _txAudioLevelPercent;

    [ObservableProperty]
    private bool _muteRxOnTx;

    [ObservableProperty]
    private string _txAudioErrorText = "";

    [ObservableProperty]
    private RfScopeAudioDeviceOption? _selectedInputDevice;

    [ObservableProperty]
    private bool _isRxRfGainAvailable;

    [ObservableProperty]
    private double _rxRfGainPercent = 100.0;

    [ObservableProperty]
    private string _rxRfGainPercentText = "100%";

    public ObservableCollection<RfScopeAudioDeviceOption> OutputDevices { get; } = [];

    public ObservableCollection<RfScopeAudioDeviceOption> InputDevices { get; } = [];

    public RfScopeViewModel(
        IRigController rig,
        ISettingsService settings,
        ILivePcmAudioPlayer audioPlayer,
        ILivePcmAudioCapturer audioCapturer,
        FrequencyOverlayViewModel frequencies,
        ILocalizationService localization)
        : this(
            rig,
            settings,
            audioPlayer,
            localization,
            frequencies,
            () => frequencies.PassbandState,
            () => frequencies.DownlinkDopplerKHz ?? 0.0,
            () => frequencies.RadioReceiveKHz,
            deltaHz => frequencies.NudgePassbandHz(deltaHz),
            () => frequencies.SatelliteName,
            () => !string.IsNullOrWhiteSpace(frequencies.PassbandBadgeText)
                ? frequencies.PassbandBadgeText
                : frequencies.SelectedMode?.DisplayLabel,
            audioCapturer,
            () => DateTime.UtcNow,
            PttSessionMarker.ForRfScope(settings.SettingsPath))
    {
    }

    internal RfScopeViewModel(
        IRigController rig,
        ISettingsService settings,
        ILivePcmAudioPlayer audioPlayer,
        ILocalizationService localization,
        FrequencyOverlayViewModel? frequencies,
        Func<PassbandIndicatorState?> getPassbandState,
        Func<double> getDownlinkDopplerKHz,
        Func<double?> getRadioReceiveKHz,
        Action<int>? nudgePassbandHz,
        Func<string?>? getSatelliteName = null,
        Func<string?>? getTransponderSummary = null,
        ILivePcmAudioCapturer? audioCapturer = null,
        Func<DateTime>? utcNow = null,
        PttSessionMarker? pttMarker = null)
    {
        _rig = rig;
        _settings = settings;
        _audioPlayer = audioPlayer;
        _audioCapturer = audioCapturer;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _pttMarker = pttMarker;
        _frequencies = frequencies;
        _l = localization;
        _getPassbandState = getPassbandState;
        _getDownlinkDopplerKHz = getDownlinkDopplerKHz;
        _getRadioReceiveKHz = getRadioReceiveKHz;
        _getSatelliteName = getSatelliteName ?? (() => null);
        _getTransponderSummary = getTransponderSummary ?? (() => null);
        _nudgePassbandHz = nudgePassbandHz;

        var scopeSettings = _settings.Current.RfScope;
        _floorLevel = RfScopeSettings.ClampFloor(scopeSettings.FloorLevel);
        _rangeLevel = RfScopeSettings.ClampRange(scopeSettings.RangeLevel);
        _showSatelliteOverlay = scopeSettings.ShowSatelliteOverlay;
        _autoSpan = scopeSettings.AutoSpan;
        var clampedVol = RfScopeSettings.ClampRxAudioVolume(scopeSettings.RxAudioVolume);
        _rxAudioVolumePercent = Math.Round(clampedVol * 100.0);
        _audioPlayer.Volume = (float)clampedVol;

        var clampedMicGain = RfScopeSettings.ClampTxMicGain(scopeSettings.TxMicGain);
        _txMicGainPercent = Math.Round(clampedMicGain * 100.0);
        if (_audioCapturer is not null)
            _audioCapturer.Gain = (float)clampedMicGain;
        _muteRxOnTx = scopeSettings.MuteRxOnTx;
        _pttButtonText = _l.Get("RfScope.Ptt");

        var defaultOption = new RfScopeAudioDeviceOption("", _l.Get("RfScope.AudioSystemDefault"));
        OutputDevices.Add(defaultOption);
        _suppressOutputDeviceApply = true;
        _selectedOutputDevice = defaultOption;
        _suppressOutputDeviceApply = false;

        InputDevices.Add(defaultOption);
        _suppressInputDeviceApply = true;
        _selectedInputDevice = defaultOption;
        _suppressInputDeviceApply = false;

        RefreshStatusAndOverlays();
    }

    public RfScopeSettings ScopeSettings => _settings.Current.RfScope;

    /// <summary>
    /// Positive-direction reference slider (dragging right lifts weak signals / lowers cutoff floor).
    /// </summary>
    public int RefSliderValue
    {
        get => RfScopeSettings.MaxFloorLevel - FloorLevel;
        set => FloorLevel = RfScopeSettings.ClampFloor(RfScopeSettings.MaxFloorLevel - value);
    }

    /// <summary>
    /// Positive-direction gain/contrast slider (dragging right expands peaks / narrows dynamic range).
    /// </summary>
    public int GainSliderValue
    {
        get => (RfScopeSettings.MaxRangeLevel + RfScopeSettings.MinRangeLevel) - RangeLevel;
        set => RangeLevel = RfScopeSettings.ClampRange((RfScopeSettings.MaxRangeLevel + RfScopeSettings.MinRangeLevel) - value);
    }

    partial void OnFloorLevelChanged(int value)
    {
        var clamped = RfScopeSettings.ClampFloor(value);
        if (clamped != value)
        {
            FloorLevel = clamped;
            return;
        }

        _settings.Current.RfScope.FloorLevel = clamped;
        _settings.RequestSave();
        OnPropertyChanged(nameof(RefSliderValue));
    }

    partial void OnRangeLevelChanged(int value)
    {
        var clamped = RfScopeSettings.ClampRange(value);
        if (clamped != value)
        {
            RangeLevel = clamped;
            return;
        }

        _settings.Current.RfScope.RangeLevel = clamped;
        _settings.RequestSave();
        OnPropertyChanged(nameof(GainSliderValue));
    }

    partial void OnShowSatelliteOverlayChanged(bool value)
    {
        _settings.Current.RfScope.ShowSatelliteOverlay = value;
        _settings.RequestSave();
        RefreshStatusAndOverlays();
    }

    partial void OnAutoSpanChanged(bool value)
    {
        _settings.Current.RfScope.AutoSpan = value;
        _settings.RequestSave();
        _lastAutoSpanKey = null;
        if (value)
            RefreshStatusAndOverlays();
    }

    partial void OnRxAudioVolumePercentChanged(double value)
    {
        var clamped = RfScopeSettings.ClampRxAudioVolume(value / 100.0);
        if (!(Volatile.Read(ref _txActive) && MuteRxOnTx))
            _audioPlayer.Volume = (float)clamped;
        _settings.Current.RfScope.RxAudioVolume = clamped;
        _settings.RequestSave();
    }

    partial void OnTxMicGainPercentChanged(double value)
    {
        var clamped = RfScopeSettings.ClampTxMicGain(value / 100.0);
        if (_audioCapturer is not null)
            _audioCapturer.Gain = (float)clamped;
        _settings.Current.RfScope.TxMicGain = clamped;
        _settings.RequestSave();
    }

    partial void OnRxRfGainPercentChanged(double value)
    {
        var clamped = double.IsFinite(value) ? Math.Clamp(value, 0.0, 100.0) : 100.0;
        RxRfGainPercentText = $"{Math.Round(clamped):0}%";
        if (_suppressRxRfGainWrite || !_rig.IsRxRfGainAvailable)
            return;

        _pendingRxRfGainLevel255 = IcomCivCodec.RfGainPercentToLevel255(clamped);
        _rxRfGainDirty = true;
        _rxRfGainLastEditUtc = _utcNow();
    }

    partial void OnMuteRxOnTxChanged(bool value)
    {
        _settings.Current.RfScope.MuteRxOnTx = value;
        _settings.RequestSave();

        if (Volatile.Read(ref _txActive))
        {
            _audioPlayer.Volume = value
                ? 0f
                : (float)RfScopeSettings.ClampRxAudioVolume(_settings.Current.RfScope.RxAudioVolume);
        }
    }

    partial void OnSelectedInputDeviceChanged(RfScopeAudioDeviceOption? value)
    {
        if (_suppressInputDeviceApply)
            return;

        var s = _settings.Current.RfScope;
        s.TxAudioInputDeviceId = value?.Id ?? "";
        s.TxAudioInputDeviceName = string.IsNullOrEmpty(value?.Id) ? "" : value!.DisplayName;
        _settings.RequestSave();

        if (Volatile.Read(ref _txActive) && _audioCapturer is not null)
        {
            try
            {
                _audioCapturer.Gain = (float)RfScopeSettings.ClampTxMicGain(s.TxMicGain);
                _audioCapturer.Start(s.TxAudioInputDeviceId, s.TxAudioInputDeviceName, OnTxMicPcm);
            }
            catch (Exception ex)
            {
                EndTransmit(watchdogTriggered: false, errorMessage: _l.Get("RfScope.TxAudioFailed", ex.Message));
            }
        }
    }

    partial void OnSelectedOutputDeviceChanged(RfScopeAudioDeviceOption? value)
    {
        if (_suppressOutputDeviceApply)
            return;

        var s = _settings.Current.RfScope;
        s.RxAudioOutputDeviceId = value?.Id ?? "";
        s.RxAudioOutputDeviceName = string.IsNullOrEmpty(value?.Id) ? "" : value!.DisplayName;
        _settings.RequestSave();

        if (IsRxAudioEnabled)
            RestartRxAudioPlayer();
    }

    partial void OnIsRxAudioEnabledChanged(bool value)
    {
        if (value)
            StartRxAudio();
        else
            StopRxAudio();
    }

    public void OnWindowOpened(bool startDispatcherTimer = true)
    {
        if (_disposed || _isOpen)
            return;

        _isOpen = true;
        _wasRxRfGainAvailable = false;
        _rxRfGainDirty = false;
        Interlocked.Exchange(ref _pendingFrame, null);
        _rig.ScopeFrameReceived += OnRigScopeFrameReceived;
        _rig.SetSpectrumScopeEnabled(true);
        RefreshStatusAndOverlays();

        if (startDispatcherTimer)
        {
            _refreshTimer = new DispatcherTimer { Interval = UiRefreshInterval };
            _refreshTimer.Tick += (_, _) => ProcessPendingTick();
            _refreshTimer.Start();
            LoadAudioDevicesAsync();
        }
    }

    public void OnWindowClosed()
    {
        ForceUnkey();
        if (!_isOpen)
            return;

        _isOpen = false;
        _lastAutoSpanKey = null;
        if (_refreshTimer is not null)
        {
            _refreshTimer.Stop();
            _refreshTimer = null;
        }

        if (IsRxAudioEnabled)
            IsRxAudioEnabled = false;
        else
            StopRxAudio();

        _rig.ScopeFrameReceived -= OnRigScopeFrameReceived;
        _rig.SetSpectrumScopeEnabled(false);
        Interlocked.Exchange(ref _pendingFrame, null);
    }

    private void LoadAudioDevicesAsync()
    {
        if (_audioDevicesLoaded)
            return;

        _audioDevicesLoaded = true;
        _ = Task.Run(() =>
        {
            IReadOnlyList<AudioInputDevice> outputs = [];
            IReadOnlyList<AudioInputDevice> inputs = [];
            try
            {
                outputs = _audioPlayer.GetOutputDevices();
            }
            catch
            {
            }

            try
            {
                if (_audioCapturer is not null)
                    inputs = _audioCapturer.GetInputDevices();
            }
            catch
            {
            }

            Dispatcher.UIThread.Post(() =>
            {
                ApplyOutputDevices(outputs);
                ApplyInputDevices(inputs);
            });
        });
    }

    internal void ApplyInputDevices(IReadOnlyList<AudioInputDevice> devices)
    {
        var savedId = _settings.Current.RfScope.TxAudioInputDeviceId ?? "";
        var savedName = _settings.Current.RfScope.TxAudioInputDeviceName ?? "";

        _suppressInputDeviceApply = true;
        try
        {
            InputDevices.Clear();
            var defaultOption = new RfScopeAudioDeviceOption("", _l.Get("RfScope.AudioSystemDefault"));
            InputDevices.Add(defaultOption);
            RfScopeAudioDeviceOption? match = null;

            foreach (var d in devices)
            {
                var option = new RfScopeAudioDeviceOption(d.Id, d.DisplayName);
                InputDevices.Add(option);
                if (match is null
                    && ((!string.IsNullOrEmpty(savedId) && string.Equals(d.Id, savedId, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(savedName) && string.Equals(d.DisplayName, savedName, StringComparison.OrdinalIgnoreCase))))
                {
                    match = option;
                }
            }

            SelectedInputDevice = match ?? defaultOption;
        }
        finally
        {
            _suppressInputDeviceApply = false;
        }
    }

    internal void ApplyOutputDevices(IReadOnlyList<AudioInputDevice> devices)
    {
        var savedId = _settings.Current.RfScope.RxAudioOutputDeviceId ?? "";
        var savedName = _settings.Current.RfScope.RxAudioOutputDeviceName ?? "";

        _suppressOutputDeviceApply = true;
        try
        {
            OutputDevices.Clear();
            var defaultOption = new RfScopeAudioDeviceOption("", _l.Get("RfScope.AudioSystemDefault"));
            OutputDevices.Add(defaultOption);
            RfScopeAudioDeviceOption? match = null;

            foreach (var d in devices)
            {
                var option = new RfScopeAudioDeviceOption(d.Id, d.DisplayName);
                OutputDevices.Add(option);
                if (match is null
                    && ((!string.IsNullOrEmpty(savedId) && string.Equals(d.Id, savedId, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(savedName) && string.Equals(d.DisplayName, savedName, StringComparison.OrdinalIgnoreCase))))
                {
                    match = option;
                }
            }

            SelectedOutputDevice = match ?? defaultOption;
        }
        finally
        {
            _suppressOutputDeviceApply = false;
        }
    }

    private void StartRxAudio()
    {
        RxAudioErrorText = "";
        if (!_rig.IsRxAudioAvailable)
        {
            IsRxAudioEnabled = false;
            return;
        }

        try
        {
            var s = _settings.Current.RfScope;
            _audioPlayer.Volume = (Volatile.Read(ref _txActive) && MuteRxOnTx)
                ? 0f
                : (float)RfScopeSettings.ClampRxAudioVolume(s.RxAudioVolume);
            _audioPlayer.Start(s.RxAudioOutputDeviceId, s.RxAudioOutputDeviceName, IcomAudioJitterBuffer.DefaultSampleRate);
            _rig.RxAudioPcmReceived -= OnRigRxAudioPcm;
            _rig.RxAudioPcmReceived += OnRigRxAudioPcm;
            _rig.SetRxAudioEnabled(true);
        }
        catch (Exception ex)
        {
            StopRxAudio();
            RxAudioErrorText = _l.Get("RfScope.AudioFailed", ex.Message);
            IsRxAudioEnabled = false;
        }
    }

    private void RestartRxAudioPlayer()
    {
        RxAudioErrorText = "";
        try
        {
            var s = _settings.Current.RfScope;
            _audioPlayer.Volume = (Volatile.Read(ref _txActive) && MuteRxOnTx)
                ? 0f
                : (float)RfScopeSettings.ClampRxAudioVolume(s.RxAudioVolume);
            _audioPlayer.Start(s.RxAudioOutputDeviceId, s.RxAudioOutputDeviceName, IcomAudioJitterBuffer.DefaultSampleRate);
        }
        catch (Exception ex)
        {
            StopRxAudio();
            RxAudioErrorText = _l.Get("RfScope.AudioFailed", ex.Message);
            IsRxAudioEnabled = false;
        }
    }

    private void StopRxAudio()
    {
        _rig.RxAudioPcmReceived -= OnRigRxAudioPcm;
        _rig.SetRxAudioEnabled(false);
        _audioPlayer.Stop();
        RxAudioLevelPercent = 0;
    }

    private void OnRigRxAudioPcm(ReadOnlyMemory<byte> pcmBytes) =>
        _audioPlayer.WritePcm16Le(pcmBytes.Span);

    [RelayCommand]
    private void TogglePtt()
    {
        if (Volatile.Read(ref _txActive))
            EndTransmit(watchdogTriggered: false);
        else
            BeginTransmit(momentary: false);
    }

    public void StartMomentaryPtt()
    {
        if (Volatile.Read(ref _txActive))
            return;

        BeginTransmit(momentary: true);
    }

    public void StopMomentaryPtt()
    {
        lock (_txGate)
        {
            if (!_txActive || !_momentaryHeld)
                return;
        }

        EndTransmit(watchdogTriggered: false);
    }

    /// <summary>Immediately unkeys TX if active (window close, shutdown, or disposal).</summary>
    public void ForceUnkey() => EndTransmit(watchdogTriggered: false);

    private void BeginTransmit(bool momentary)
    {
        if (_disposed || !_isOpen)
            return;

        var s = _settings.Current.RfScope;
        if (!s.EnableLanPtt || !_rig.IsTxAudioAvailable || _audioCapturer is null)
            return;

        var limit = TimeSpan.FromSeconds(RfScopeSettings.ClampTxWatchdogSeconds(s.TxWatchdogSeconds));

        lock (_txGate)
        {
            if (_txActive)
                return;

            _txActive = true;
            _momentaryHeld = momentary;
            _txStartedUtc = _utcNow();
            _txWatchdogLimit = limit;
        }

        TxAudioErrorText = "";

        try
        {
            _pttMarker?.MarkKeyed("RfScopeLan", PttMethod.Cat);
            _rig.SetTxAudioEnabled(true);
            _audioCapturer.Gain = (float)RfScopeSettings.ClampTxMicGain(s.TxMicGain);
            _audioCapturer.Start(s.TxAudioInputDeviceId, s.TxAudioInputDeviceName, OnTxMicPcm);
            if (MuteRxOnTx)
                _audioPlayer.Volume = 0f;
            _rig.SetPtt(true);

            lock (_txGate)
            {
                if (_txActive)
                {
                    _txWatchdogTimer?.Dispose();
                    _txWatchdogTimer = new Timer(OnWatchdogTimerElapsed, null, limit, Timeout.InfiniteTimeSpan);
                }
            }

            IsTransmitting = true;
            UpdatePttButtonText(TimeSpan.Zero, limit);
        }
        catch (Exception ex)
        {
            EndTransmit(watchdogTriggered: false, errorMessage: _l.Get("RfScope.TxAudioFailed", ex.Message));
        }
    }

    private void OnTxMicPcm(ReadOnlySpan<byte> pcmBytes)
    {
        if (Volatile.Read(ref _txActive))
            _rig.TrySendTxAudioPcm(pcmBytes);
    }

    private void OnWatchdogTimerElapsed(object? state) =>
        EndTransmit(watchdogTriggered: true);

    private void EndTransmit(bool watchdogTriggered, string? errorMessage = null)
    {
        TimeSpan limit;
        Timer? timerToDispose;
        lock (_txGate)
        {
            if (!_txActive)
                return;

            _txActive = false;
            _momentaryHeld = false;
            limit = _txWatchdogLimit;
            timerToDispose = _txWatchdogTimer;
            _txWatchdogTimer = null;
        }

        try { timerToDispose?.Dispose(); } catch { }
        try { _audioCapturer?.Stop(); } catch { }
        try { _rig.TrySendTxAudioPcm(IcomTxAudioFrameBuilder.BuildSilenceTailBytes(40)); } catch { }
        try { _rig.SetPtt(false); } catch { }
        try { _rig.SetTxAudioEnabled(false); } catch { }
        try { _audioPlayer.Volume = (float)RfScopeSettings.ClampRxAudioVolume(_settings.Current.RfScope.RxAudioVolume); } catch { }
        try { _pttMarker?.Clear(); } catch { }

        var message = watchdogTriggered
            ? _l.Get("RfScope.TxWatchdogTriggered", (int)Math.Round(limit.TotalSeconds))
            : errorMessage;

        PostUiUpdate(() =>
        {
            IsTransmitting = false;
            TxAudioLevelPercent = 0;
            PttButtonText = _l.Get("RfScope.Ptt");
            if (!string.IsNullOrEmpty(message))
                TxAudioErrorText = message;
        });
    }

    private static void PostUiUpdate(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private void UpdatePttButtonText(TimeSpan elapsed, TimeSpan limit)
    {
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        if (elapsed > limit)
            elapsed = limit;

        PttButtonText = $"TX {FormatMinuteSeconds(elapsed)} / {FormatMinuteSeconds(limit)}";
    }

    private static string FormatMinuteSeconds(TimeSpan duration)
    {
        var totalSeconds = Math.Max(0, (int)Math.Floor(duration.TotalSeconds));
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return $"{minutes}:{seconds:D2}";
    }

    [RelayCommand]
    private void ResetDisplayLevels()
    {
        FloorLevel = RfScopeSettings.DefaultFloorLevel;
        RangeLevel = RfScopeSettings.DefaultRangeLevel;
    }

    /// <summary>Routes a left-click on the RF waterfall to passband trim (when tracking) or direct VFO tune.</summary>
    public void HandleFrequencyClicked(long clickedRfHz)
    {
        if (clickedRfHz <= 0)
            return;

        if (PassbandOverlay is { } overlay
            && RfScopeOverlayMath.TryMapClickedRfHzToSatelliteDownlinkKHz(clickedRfHz, overlay, out var targetSatKHz))
        {
            _rig.SetPassbandSatelliteDownlinkKHz(targetSatKHz);
            return;
        }

        _rig.SetMainFrequencyHz(clickedRfHz);
    }

    /// <summary>Routes a mouse-wheel frequency step to passband trim (when tracking) or direct VFO nudge.</summary>
    public void HandleFrequencyNudged(int deltaHz)
    {
        if (deltaHz == 0)
            return;

        if (PassbandOverlay is not null)
        {
            if (_nudgePassbandHz is not null)
                _nudgePassbandHz(deltaHz);
            else
                _rig.NudgePassbandTrimKHz(deltaHz / 1000.0);
            return;
        }

        _rig.NudgeMainFrequencyHz(deltaHz);
    }

    public void PersistWindowBounds(int width, int height, int x, int y)
    {
        var s = _settings.Current.RfScope;
        s.WindowWidth = width;
        s.WindowHeight = height;
        s.WindowX = x;
        s.WindowY = y;
        _settings.RequestSave();
    }

    internal void ProcessPendingTick()
    {
        var frame = Interlocked.Exchange(ref _pendingFrame, null);
        if (frame is not null)
            CurrentFrame = frame;

        RefreshStatusAndOverlays();
    }

    private void OnRigScopeFrameReceived(IcomScopeFrame frame)
    {
        Interlocked.Exchange(ref _pendingFrame, frame);
    }

    private void RefreshStatusAndOverlays()
    {
        var status = _rig.GetStatus();
        var passband = _getPassbandState();
        var dopplerKHz = _getDownlinkDopplerKHz();
        var radioRxKHz = _getRadioReceiveKHz();

        PassbandOverlay = ShowSatelliteOverlay
            ? RfScopeOverlayMath.ProjectPassbandToRf(passband, dopplerKHz, radioRxKHz)
            : null;

        TunedRfHz = status.LastReceiveHz is > 0
            ? status.LastReceiveHz
            : (radioRxKHz is { } rx && rx > 0 ? (long)Math.Round(rx * 1000.0) : null);

        UpdateSatelliteIndicators();

        IsRxAudioAvailable = _rig.IsRxAudioAvailable;
        if (!IsRxAudioAvailable && IsRxAudioEnabled)
            IsRxAudioEnabled = false;
        RxAudioLevelPercent = IsRxAudioEnabled ? Math.Clamp(_audioPlayer.PeakLevel * 100.0, 0.0, 100.0) : 0.0;

        RefreshRxRfGain();

        var lanPttAllowed = _settings.Current.RfScope.EnableLanPtt;
        IsLanPttSettingEnabled = lanPttAllowed;
        IsTxPttAvailable = lanPttAllowed && _rig.IsTxAudioAvailable && _audioCapturer is not null;

        if (Volatile.Read(ref _txActive))
        {
            if (!lanPttAllowed || !_rig.IsTxAudioAvailable)
            {
                EndTransmit(watchdogTriggered: false);
            }
            else
            {
                TimeSpan elapsed;
                TimeSpan limit;
                lock (_txGate)
                {
                    elapsed = _utcNow() - _txStartedUtc;
                    limit = _txWatchdogLimit;
                }

                if (elapsed >= limit)
                {
                    EndTransmit(watchdogTriggered: true);
                }
                else
                {
                    UpdatePttButtonText(elapsed, limit);
                    TxAudioLevelPercent = Math.Clamp((_audioCapturer?.PeakLevel ?? 0f) * 100.0, 0.0, 100.0);
                }
            }
        }
        else
        {
            TxAudioLevelPercent = 0;
            if (IsTransmitting)
                IsTransmitting = false;
            var idleText = _l.Get("RfScope.Ptt");
            if (!string.Equals(PttButtonText, idleText, StringComparison.Ordinal))
                PttButtonText = idleText;
        }

        var frame = CurrentFrame;
        if (!_rig.IsSpectrumScopeAvailable)
        {
            _lastAutoSpanKey = null;
            if (frame is not null)
                CurrentFrame = null;

            HeaderSummaryText = _l.Get("RfScope.Status.DisconnectedHeader");
            StatusOverlayText = _l.Get("RfScope.Status.ConnectHint");
            return;
        }

        MaybeApplyAutoSpan(passband);

        if (frame is null)
        {
            HeaderSummaryText = _l.Get("RfScope.Status.WaitingHeader");
            StatusOverlayText = _l.Get("RfScope.Status.Waiting");
            return;
        }

        HeaderSummaryText = FormatHeaderSummary(frame);
        StatusOverlayText = frame.OutOfRange ? _l.Get("RfScope.Status.OutOfRange") : "";
    }

    private void RefreshRxRfGain()
    {
        var available = _rig.IsRxRfGainAvailable;
        IsRxRfGainAvailable = available;
        if (!available)
        {
            _wasRxRfGainAvailable = false;
            _rxRfGainDirty = false;
            return;
        }

        var now = _utcNow();
        if (!_wasRxRfGainAvailable)
        {
            _wasRxRfGainAvailable = true;
            if (_isOpen)
            {
                _rxRfGainLastPollUtc = now;
                _rig.RequestRxRfGainRefresh();
            }
        }

        if (_rxRfGainDirty && (now - _rxRfGainLastEditUtc) >= RxRfGainDebounceInterval)
        {
            _rxRfGainDirty = false;
            _rxRfGainLastWriteSentUtc = now;
            _rig.SetRxRfGainLevel(_pendingRxRfGainLevel255);
            return;
        }

        if (!_rxRfGainDirty && (now - _rxRfGainLastWriteSentUtc) >= RxRfGainEchoSuppressInterval)
        {
            if (_rig.RxRfGainLevel is { } radioLevel)
            {
                var pct = IcomCivCodec.Level255ToRfGainPercent(radioLevel);
                if (Math.Abs(RxRfGainPercent - pct) >= 0.5)
                {
                    _suppressRxRfGainWrite = true;
                    try
                    {
                        RxRfGainPercent = pct;
                    }
                    finally
                    {
                        _suppressRxRfGainWrite = false;
                    }
                }
            }

            if (_isOpen && (now - _rxRfGainLastPollUtc) >= RxRfGainPollInterval)
            {
                _rxRfGainLastPollUtc = now;
                _rig.RequestRxRfGainRefresh();
            }
        }
    }

    private void MaybeApplyAutoSpan(PassbandIndicatorState? passband)
    {
        if (!_isOpen || !AutoSpan || !_rig.IsSpectrumScopeAvailable)
            return;

        if (passband is null || passband.WidthKHz <= 0)
        {
            _lastAutoSpanKey = null;
            return;
        }

        var receiver = CurrentFrame?.Receiver ?? IcomScopeReceiver.Main;
        var key = $"{receiver}:{passband.DownlinkMinKHz:F1}:{passband.DownlinkMaxKHz:F1}";
        if (string.Equals(_lastAutoSpanKey, key, StringComparison.Ordinal))
            return;

        _lastAutoSpanKey = key;
        var halfSpanHz = IcomScopeCodec.SelectNextHalfSpanHzForPassband(passband.WidthKHz);
        if (CurrentFrame is { Mode: IcomScopeMode.Center } current
            && current.Receiver == receiver
            && current.SpanHz == halfSpanHz * 2)
        {
            return;
        }

        _rig.SetSpectrumScopeCenterSpanHz(receiver, halfSpanHz);
    }

    private void UpdateSatelliteIndicators()
    {
        var baseTitle = _l.Get("Window.RfScope.Title");
        var satName = _getSatelliteName()?.Trim();
        if (string.IsNullOrWhiteSpace(satName) || satName is "—" or "-")
        {
            WindowTitle = baseTitle;
            SatelliteBadgeText = "";
            HasSatelliteBadge = false;
            return;
        }

        WindowTitle = $"{baseTitle} — {satName}";
        var detail = _getTransponderSummary()?.Trim();
        SatelliteBadgeText = string.IsNullOrWhiteSpace(detail)
            ? satName
            : $"{satName} · {detail}";
        HasSatelliteBadge = true;
    }

    private string FormatHeaderSummary(IcomScopeFrame frame)
    {
        var rxLabel = frame.Receiver == IcomScopeReceiver.Main
            ? _l.Get("RfScope.Receiver.Main")
            : _l.Get("RfScope.Receiver.Sub");
        var modeLabel = frame.Mode switch
        {
            IcomScopeMode.Center => _l.Get("RfScope.Mode.Center"),
            IcomScopeMode.Fixed => _l.Get("RfScope.Mode.Fixed"),
            IcomScopeMode.ScrollCenter => _l.Get("RfScope.Mode.ScrollCenter"),
            IcomScopeMode.ScrollFixed => _l.Get("RfScope.Mode.ScrollFixed"),
            _ => frame.Mode.ToString()
        };

        var spanText = FormatSpan(frame.Mode, frame.SpanHz);
        var startMHz = (frame.StartHz / 1_000_000.0).ToString("0.000", CultureInfo.InvariantCulture);
        var endMHz = (frame.EndHz / 1_000_000.0).ToString("0.000", CultureInfo.InvariantCulture);
        return $"{rxLabel} · {modeLabel} · {spanText} · {startMHz}–{endMHz} MHz";
    }

    private static string FormatSpan(IcomScopeMode mode, long spanHz)
    {
        var isCenter = mode is IcomScopeMode.Center or IcomScopeMode.ScrollCenter;
        var valueHz = isCenter ? spanHz / 2.0 : spanHz;
        var prefix = isCenter ? "±" : "";
        if (valueHz >= 1_000_000)
            return $"{prefix}{valueHz / 1_000_000.0:0.##} MHz";
        return $"{prefix}{valueHz / 1_000.0:0.#} kHz";
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        OnWindowClosed();
    }
}
