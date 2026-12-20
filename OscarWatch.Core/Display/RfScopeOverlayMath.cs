using System.Globalization;

namespace OscarWatch.Core.Display;

/// <summary>A beacon or digital watering hole projected onto the Doppler-shifted RF scope axis.</summary>
public sealed record RfScopeSpotOverlay(
    string Label,
    long RfFrequencyHz,
    long? RfSpanHz,
    bool IsBeacon);

/// <summary>
/// Active satellite linear transponder passband, beacons/spots, and tuned cursor projected into
/// radio RF frequencies (Hz) for overlay on an RF spectrum/waterfall display.
/// </summary>
public sealed record RfScopePassbandOverlay(
    long DownlinkMinRfHz,
    long DownlinkMaxRfHz,
    long? TunedRfHz,
    double DopplerDeltaKHz,
    bool IsInverting,
    PassbandZone Zone,
    IReadOnlyList<RfScopeSpotOverlay> Spots);

/// <summary>One labelled frequency tick on the RF scope horizontal axis.</summary>
public sealed record RfScopeTick(long FrequencyHz, double NormalizedX, string Label);

/// <summary>
/// Pure coordinate mapping between RF spectrum pixels, radio frequencies, and Doppler-shifted
/// satellite passband overlays.
/// </summary>
public static class RfScopeOverlayMath
{
    private const double DigitalSpotWidthKHz = 2.5;

    private static readonly long[] TickStepCandidatesHz =
    [
        500,
        1_000,
        2_000,
        5_000,
        10_000,
        20_000,
        25_000,
        50_000,
        100_000,
        200_000,
        250_000,
        500_000,
        1_000_000
    ];

    public static bool TryFrequencyToNormalizedX(long frequencyHz, long startHz, long endHz, out double normalizedX)
    {
        var span = endHz - startHz;
        if (span <= 0)
        {
            normalizedX = 0;
            return false;
        }

        normalizedX = (frequencyHz - startHz) / (double)span;
        return true;
    }

    public static bool TryNormalizedXToFrequencyHz(double normalizedX, long startHz, long endHz, out long frequencyHz)
    {
        var span = endHz - startHz;
        if (span <= 0 || !double.IsFinite(normalizedX))
        {
            frequencyHz = 0;
            return false;
        }

        var clamped = Math.Clamp(normalizedX, 0.0, 1.0);
        frequencyHz = startHz + (long)Math.Round(clamped * span);
        return true;
    }

    /// <summary>
    /// Projects a satellite-frame <see cref="PassbandIndicatorState"/> (passband edges, CW/TLM beacons,
    /// and digital watering holes) onto radio RF frequencies using the current downlink Doppler shift.
    /// </summary>
    public static RfScopePassbandOverlay? ProjectPassbandToRf(
        PassbandIndicatorState? state,
        double downlinkDopplerKHz,
        double? radioReceiveKHz)
    {
        if (state is null || state.WidthKHz <= 0)
            return null;

        // Prefer the exact difference between the displayed Doppler-corrected RF receive frequency and
        // the satellite-frame downlink frequency so markers align to the Hz with the passband bar.
        var dopplerKHz = radioReceiveKHz is { } rx && double.IsFinite(rx) && rx > 0 && state.SatelliteDownlinkKHz > 0
            ? rx - state.SatelliteDownlinkKHz
            : (double.IsFinite(downlinkDopplerKHz) ? downlinkDopplerKHz : 0.0);

        var minRfHz = (long)Math.Round((state.DownlinkMinKHz + dopplerKHz) * 1000.0);
        var maxRfHz = (long)Math.Round((state.DownlinkMaxKHz + dopplerKHz) * 1000.0);
        if (maxRfHz <= minRfHz)
            return null;

        long? tunedRfHz = radioReceiveKHz is { } rxValid && double.IsFinite(rxValid) && rxValid > 0
            ? (long)Math.Round(rxValid * 1000.0)
            : (state.SatelliteDownlinkKHz > 0
                ? (long)Math.Round((state.SatelliteDownlinkKHz + dopplerKHz) * 1000.0)
                : null);

        var spots = new List<RfScopeSpotOverlay>(state.Spots.Count);
        foreach (var spot in state.Spots)
        {
            var rfHz = (long)Math.Round((spot.DownlinkKHz + dopplerKHz) * 1000.0);
            long? spanHz = spot.SpanNormalized is not null
                ? (long)Math.Round(DigitalSpotWidthKHz * 1000.0)
                : null;
            spots.Add(new RfScopeSpotOverlay(spot.Label, rfHz, spanHz, spot.IsBeacon));
        }

        return new RfScopePassbandOverlay(
            minRfHz,
            maxRfHz,
            tunedRfHz,
            dopplerKHz,
            state.IsInverting,
            state.Zone,
            spots);
    }

    /// <summary>
    /// Converts a clicked radio RF frequency (Hz) back into a satellite-frame downlink frequency (kHz)
    /// suitable for <c>IRigController.SetPassbandSatelliteDownlinkKHz</c>.
    /// </summary>
    public static bool TryMapClickedRfHzToSatelliteDownlinkKHz(
        long clickedRfHz,
        RfScopePassbandOverlay? overlay,
        out double targetSatelliteDownlinkKHz)
    {
        targetSatelliteDownlinkKHz = 0;
        if (overlay is null || clickedRfHz <= 0)
            return false;

        targetSatelliteDownlinkKHz = (clickedRfHz / 1000.0) - overlay.DopplerDeltaKHz;
        return targetSatelliteDownlinkKHz > 0;
    }

    /// <summary>
    /// Computes horizontal pixel shift when a scope stays at the same span width but moves its center
    /// (for example IC-9700 Center mode stepping with Doppler). Returns 0 when the span width changed
    /// or the shift exceeds the full width.
    /// </summary>
    public static int ComputeCenterModePixelShift(
        long previousStartHz,
        long previousEndHz,
        long currentStartHz,
        long currentEndHz,
        int columns)
    {
        var prevSpan = previousEndHz - previousStartHz;
        var currSpan = currentEndHz - currentStartHz;
        if (columns <= 0 || prevSpan <= 0 || prevSpan != currSpan)
            return 0;

        var deltaHz = currentStartHz - previousStartHz;
        if (deltaHz == 0)
            return 0;

        var shift = (int)Math.Round(deltaHz / (double)currSpan * columns);
        return Math.Abs(shift) >= columns ? 0 : shift;
    }

    /// <summary>Computes clean frequency axis ticks for the current RF span.</summary>
    public static IReadOnlyList<RfScopeTick> ComputeFrequencyTicks(long startHz, long endHz, int maxTicks = 7)
    {
        var span = endHz - startHz;
        if (span <= 0 || maxTicks < 2)
            return [];

        var step = TickStepCandidatesHz[^1];
        foreach (var candidate in TickStepCandidatesHz)
        {
            if (span / candidate <= maxTicks)
            {
                step = candidate;
                break;
            }
        }

        var first = ((startHz + step - 1) / step) * step;
        var ticks = new List<RfScopeTick>(maxTicks + 2);
        var format = step < 1_000 ? "0.0000" : "0.000";

        for (var hz = first; hz <= endHz; hz += step)
        {
            var normX = (hz - startHz) / (double)span;
            if (normX < 0.02 || normX > 0.98)
                continue;

            var label = (hz / 1_000_000.0).ToString(format, CultureInfo.InvariantCulture);
            ticks.Add(new RfScopeTick(hz, normX, label));
        }

        return ticks;
    }
}
