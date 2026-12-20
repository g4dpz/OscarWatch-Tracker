namespace OscarWatch.Core.Models;

/// <summary>
/// Persisted display preferences and window bounds for the detachable Icom LAN RF spectrum/waterfall window.
/// Display settings only affect local rendering and never alter radio front-panel scope settings.
/// </summary>
public sealed class RfScopeSettings
{
    public const int DefaultFloorLevel = 15;
    public const int MinFloorLevel = 0;
    public const int MaxFloorLevel = 120;

    public const int DefaultRangeLevel = 120;
    public const int MinRangeLevel = 30;
    public const int MaxRangeLevel = 160;

    public const double DefaultRxAudioVolume = 0.8;
    public const double MinRxAudioVolume = 0.0;
    public const double MaxRxAudioVolume = 1.5;

    public int? WindowWidth { get; set; }
    public int? WindowHeight { get; set; }
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }

    /// <summary>Local display floor in raw IC-9700 amplitude units (0..160).</summary>
    public int FloorLevel { get; set; } = DefaultFloorLevel;

    /// <summary>Local display dynamic range in raw IC-9700 amplitude units (30..160).</summary>
    public int RangeLevel { get; set; } = DefaultRangeLevel;

    /// <summary>Overlay active satellite passband edges, beacons, and tuned cursor on the RF axis.</summary>
    public bool ShowSatelliteOverlay { get; set; } = true;

    /// <summary>Automatically switch to Center mode and pick the next Icom span wider than the active satellite passband.</summary>
    public bool AutoSpan { get; set; } = true;

    /// <summary>Playback gain for Icom LAN receive audio (0.0..1.5).</summary>
    public double RxAudioVolume { get; set; } = DefaultRxAudioVolume;

    /// <summary>Durable PortAudio output device id for Icom LAN receive audio. Empty = system default.</summary>
    public string RxAudioOutputDeviceId { get; set; } = "";

    /// <summary>Durable PortAudio output device display name for Icom LAN receive audio.</summary>
    public string RxAudioOutputDeviceName { get; set; } = "";

    public static int ClampFloor(int value) => Math.Clamp(value, MinFloorLevel, MaxFloorLevel);
    public static int ClampRange(int value) => Math.Clamp(value, MinRangeLevel, MaxRangeLevel);
    public static double ClampRxAudioVolume(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, MinRxAudioVolume, MaxRxAudioVolume) : DefaultRxAudioVolume;
}
