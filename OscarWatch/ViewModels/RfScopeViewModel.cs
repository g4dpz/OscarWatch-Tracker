using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OscarWatch.Core.Display;
using OscarWatch.Core.Models;
using OscarWatch.Core.Radio;
using OscarWatch.Core.Services;
using OscarWatch.Localization;

namespace OscarWatch.ViewModels;

/// <summary>
/// ViewModel for the detachable Icom LAN RF Spectrum &amp; Waterfall window.
/// Mirrors the radio's front-panel scope stream (<c>0x27 0x00</c>), projects OscarWatch's active
/// linear satellite passband and beacon markers into Doppler-shifted RF coordinates, and routes
/// click/wheel tuning to passband trim (when tracking) or direct Main VFO tuning.
/// </summary>
public sealed partial class RfScopeViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan UiRefreshInterval = TimeSpan.FromMilliseconds(50);

    private readonly IRigController _rig;
    private readonly ISettingsService _settings;
    private readonly FrequencyOverlayViewModel? _frequencies;
    private readonly ILocalizationService _l;
    private readonly Func<PassbandIndicatorState?> _getPassbandState;
    private readonly Func<double> _getDownlinkDopplerKHz;
    private readonly Func<double?> _getRadioReceiveKHz;
    private readonly Func<string?> _getSatelliteName;
    private readonly Func<string?> _getTransponderSummary;
    private readonly Action<int>? _nudgePassbandHz;

    private IcomScopeFrame? _pendingFrame;
    private DispatcherTimer? _refreshTimer;
    private string? _lastAutoSpanKey;
    private bool _isOpen;
    private bool _disposed;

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

    public RfScopeViewModel(
        IRigController rig,
        ISettingsService settings,
        FrequencyOverlayViewModel frequencies,
        ILocalizationService localization)
        : this(
            rig,
            settings,
            localization,
            frequencies,
            () => frequencies.PassbandState,
            () => frequencies.DownlinkDopplerKHz ?? 0.0,
            () => frequencies.RadioReceiveKHz,
            deltaHz => frequencies.NudgePassbandHz(deltaHz),
            () => frequencies.SatelliteName,
            () => !string.IsNullOrWhiteSpace(frequencies.PassbandBadgeText)
                ? frequencies.PassbandBadgeText
                : frequencies.SelectedMode?.DisplayLabel)
    {
    }

    internal RfScopeViewModel(
        IRigController rig,
        ISettingsService settings,
        ILocalizationService localization,
        FrequencyOverlayViewModel? frequencies,
        Func<PassbandIndicatorState?> getPassbandState,
        Func<double> getDownlinkDopplerKHz,
        Func<double?> getRadioReceiveKHz,
        Action<int>? nudgePassbandHz,
        Func<string?>? getSatelliteName = null,
        Func<string?>? getTransponderSummary = null)
    {
        _rig = rig;
        _settings = settings;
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

    public void OnWindowOpened(bool startDispatcherTimer = true)
    {
        if (_disposed || _isOpen)
            return;

        _isOpen = true;
        Interlocked.Exchange(ref _pendingFrame, null);
        _rig.ScopeFrameReceived += OnRigScopeFrameReceived;
        _rig.SetSpectrumScopeEnabled(true);
        RefreshStatusAndOverlays();

        if (startDispatcherTimer)
        {
            _refreshTimer = new DispatcherTimer { Interval = UiRefreshInterval };
            _refreshTimer.Tick += (_, _) => ProcessPendingTick();
            _refreshTimer.Start();
        }
    }

    public void OnWindowClosed()
    {
        if (!_isOpen)
            return;

        _isOpen = false;
        _lastAutoSpanKey = null;
        if (_refreshTimer is not null)
        {
            _refreshTimer.Stop();
            _refreshTimer = null;
        }

        _rig.ScopeFrameReceived -= OnRigScopeFrameReceived;
        _rig.SetSpectrumScopeEnabled(false);
        Interlocked.Exchange(ref _pendingFrame, null);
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
