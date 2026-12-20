using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OscarWatch.Core.Display;
using OscarWatch.Core.Models;
using OscarWatch.Core.Radio;

namespace OscarWatch.Controls;

/// <summary>
/// Combined live RF spectrum trace and scrolling waterfall driven by CI-V <c>0x27 0x00</c> sweeps
/// (475 amplitude bins, 0..160). Overlays active linear satellite passband edges, beacon/digital
/// spots, and the tuned-frequency cursor in radio RF frequency coordinates.
/// </summary>
public sealed class RfScopeControl : Control
{
    private const int Columns = IcomScopeCodec.DefaultBinCount;
    private const int HistoryRows = 240;
    private const double ScaleHeight = 20;
    private const double SpectrumHeightFraction = 0.36;

    private static readonly Typeface MonoTypeface = new("Consolas");
    private static readonly IBrush PanelBackground = new SolidColorBrush(Color.FromRgb(10, 14, 23));
    private static readonly IBrush ScaleBackground = new SolidColorBrush(Color.FromRgb(18, 24, 38));
    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.FromArgb(48, 130, 160, 200)), 1);
    private static readonly IPen ScaleBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(90, 130, 160, 200)), 1);
    private static readonly IPen TracePen = new Pen(new SolidColorBrush(Color.FromRgb(90, 210, 255)), 1.4);
    private static readonly IBrush TraceFill = new SolidColorBrush(Color.FromArgb(52, 90, 210, 255));

    private static readonly IBrush PassbandFill = new SolidColorBrush(Color.FromArgb(34, 46, 204, 138));
    private static readonly IPen PassbandEdgePen = new Pen(new SolidColorBrush(Color.FromArgb(185, 68, 224, 160)), 1.2);
    private static readonly IPen PassbandEdgeWaterfallPen = new Pen(new SolidColorBrush(Color.FromArgb(115, 68, 224, 160)), 1);

    private static readonly IPen BeaconPen = new Pen(new SolidColorBrush(Color.FromArgb(220, 255, 188, 66)), 1.2, new DashStyle([4, 3], 0));
    private static readonly IPen BeaconWaterfallPen = new Pen(new SolidColorBrush(Color.FromArgb(120, 255, 188, 66)), 1, new DashStyle([3, 3], 0));
    private static readonly IBrush BeaconLabelBrush = new SolidColorBrush(Color.FromRgb(255, 208, 102));

    private static readonly IBrush DigitalSpotFill = new SolidColorBrush(Color.FromArgb(42, 168, 120, 255));
    private static readonly IPen DigitalSpotEdgePen = new Pen(new SolidColorBrush(Color.FromArgb(165, 188, 150, 255)), 1);
    private static readonly IBrush DigitalLabelBrush = new SolidColorBrush(Color.FromRgb(206, 178, 255));

    private static readonly IPen TunedCursorPen = new Pen(new SolidColorBrush(Color.FromRgb(255, 235, 59)), 1.6);
    private static readonly IPen TunedCursorWaterfallPen = new Pen(new SolidColorBrush(Color.FromArgb(185, 255, 235, 59)), 1.2);
    private static readonly IPen HoverPen = new Pen(new SolidColorBrush(Color.FromArgb(150, 235, 240, 250)), 1, new DashStyle([3, 3], 0));
    private static readonly IBrush HoverBadgeFill = new SolidColorBrush(Color.FromArgb(215, 12, 18, 30));
    private static readonly IPen HoverBadgeBorder = new Pen(new SolidColorBrush(Color.FromArgb(140, 140, 175, 220)), 1);

    private static readonly IBrush AxisLabelBrush = new SolidColorBrush(Color.FromRgb(205, 215, 230));
    private static readonly IBrush OverlayMessageFill = new SolidColorBrush(Color.FromArgb(190, 10, 14, 23));
    private static readonly IBrush OverlayMessageText = new SolidColorBrush(Color.FromRgb(220, 228, 240));

    private readonly float[] _rowScratch = new float[Columns];
    private WriteableBitmap? _bitmap;
    private int _headRow;
    private int _filledRows;
    private long _lastStartHz;
    private long _lastEndHz;
    private double? _hoverX;

    private IcomScopeFrame? _currentFrame;
    private RfScopePassbandOverlay? _passbandOverlay;
    private long? _tunedRfHz;
    private int _floorLevel = RfScopeSettings.DefaultFloorLevel;
    private int _rangeLevel = RfScopeSettings.DefaultRangeLevel;
    private bool _showSatelliteOverlay = true;
    private string _statusOverlayText = "";

    public static readonly DirectProperty<RfScopeControl, IcomScopeFrame?> CurrentFrameProperty =
        AvaloniaProperty.RegisterDirect<RfScopeControl, IcomScopeFrame?>(
            nameof(CurrentFrame),
            o => o._currentFrame,
            (o, v) => o.CurrentFrame = v);

    public static readonly DirectProperty<RfScopeControl, RfScopePassbandOverlay?> PassbandOverlayProperty =
        AvaloniaProperty.RegisterDirect<RfScopeControl, RfScopePassbandOverlay?>(
            nameof(PassbandOverlay),
            o => o._passbandOverlay,
            (o, v) => o.PassbandOverlay = v);

    public static readonly DirectProperty<RfScopeControl, long?> TunedRfHzProperty =
        AvaloniaProperty.RegisterDirect<RfScopeControl, long?>(
            nameof(TunedRfHz),
            o => o._tunedRfHz,
            (o, v) => o.TunedRfHz = v);

    public static readonly DirectProperty<RfScopeControl, int> FloorLevelProperty =
        AvaloniaProperty.RegisterDirect<RfScopeControl, int>(
            nameof(FloorLevel),
            o => o._floorLevel,
            (o, v) => o.FloorLevel = v);

    public static readonly DirectProperty<RfScopeControl, int> RangeLevelProperty =
        AvaloniaProperty.RegisterDirect<RfScopeControl, int>(
            nameof(RangeLevel),
            o => o._rangeLevel,
            (o, v) => o.RangeLevel = v);

    public static readonly DirectProperty<RfScopeControl, bool> ShowSatelliteOverlayProperty =
        AvaloniaProperty.RegisterDirect<RfScopeControl, bool>(
            nameof(ShowSatelliteOverlay),
            o => o._showSatelliteOverlay,
            (o, v) => o.ShowSatelliteOverlay = v);

    public static readonly DirectProperty<RfScopeControl, string> StatusOverlayTextProperty =
        AvaloniaProperty.RegisterDirect<RfScopeControl, string>(
            nameof(StatusOverlayText),
            o => o._statusOverlayText,
            (o, v) => o.StatusOverlayText = v);

    public RfScopeControl()
    {
        MinWidth = 420;
        MinHeight = 240;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Cross);
    }

    /// <summary>Raised when the operator left-clicks an RF frequency (Hz) on the spectrum or waterfall.</summary>
    public event EventHandler<long>? FrequencyClicked;

    /// <summary>Raised when the operator scrolls the mouse wheel to step frequency by a signed Hz delta.</summary>
    public event EventHandler<int>? FrequencyNudged;

    public IcomScopeFrame? CurrentFrame
    {
        get => _currentFrame;
        set
        {
            SetAndRaise(CurrentFrameProperty, ref _currentFrame, value);
            if (value is not null)
                IngestFrame(value);
            else
                ResetWaterfall();
            InvalidateVisual();
        }
    }

    public RfScopePassbandOverlay? PassbandOverlay
    {
        get => _passbandOverlay;
        set
        {
            if (SetAndRaise(PassbandOverlayProperty, ref _passbandOverlay, value))
                InvalidateVisual();
        }
    }

    public long? TunedRfHz
    {
        get => _tunedRfHz;
        set
        {
            if (SetAndRaise(TunedRfHzProperty, ref _tunedRfHz, value))
                InvalidateVisual();
        }
    }

    public int FloorLevel
    {
        get => _floorLevel;
        set
        {
            var clamped = RfScopeSettings.ClampFloor(value);
            if (SetAndRaise(FloorLevelProperty, ref _floorLevel, clamped))
                InvalidateVisual();
        }
    }

    public int RangeLevel
    {
        get => _rangeLevel;
        set
        {
            var clamped = RfScopeSettings.ClampRange(value);
            if (SetAndRaise(RangeLevelProperty, ref _rangeLevel, clamped))
                InvalidateVisual();
        }
    }

    public bool ShowSatelliteOverlay
    {
        get => _showSatelliteOverlay;
        set
        {
            if (SetAndRaise(ShowSatelliteOverlayProperty, ref _showSatelliteOverlay, value))
                InvalidateVisual();
        }
    }

    public string StatusOverlayText
    {
        get => _statusOverlayText;
        set
        {
            if (SetAndRaise(StatusOverlayTextProperty, ref _statusOverlayText, value ?? ""))
                InvalidateVisual();
        }
    }

    public void ClearHistory()
    {
        ResetWaterfall();
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _bitmap?.Dispose();
        _bitmap = null;
        ResetWaterfall();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        _hoverX = Math.Clamp(pos.X, 0, Bounds.Width);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverX is not null)
        {
            _hoverX = null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || Bounds.Width < 2)
            return;

        var frame = _currentFrame;
        if (frame is null || frame.SpanHz <= 0)
            return;

        var normX = point.Position.X / Bounds.Width;
        if (RfScopeOverlayMath.TryNormalizedXToFrequencyHz(normX, frame.StartHz, frame.EndHz, out var rfHz))
        {
            FrequencyClicked?.Invoke(this, rfHz);
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.Delta.Y == 0)
            return;

        var stepHz = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            ? 1000
            : e.KeyModifiers.HasFlag(KeyModifiers.Control)
                ? 10
                : 100;
        var deltaHz = Math.Sign(e.Delta.Y) * stepHz;
        FrequencyNudged?.Invoke(this, deltaHz);
        e.Handled = true;
    }

    private void ResetWaterfall()
    {
        _headRow = 0;
        _filledRows = 0;
        _lastStartHz = 0;
        _lastEndHz = 0;
    }

    private unsafe void IngestFrame(IcomScopeFrame frame)
    {
        if (frame.OutOfRange || frame.Levels.Length == 0 || frame.SpanHz <= 0)
            return;

        if (_lastEndHz > _lastStartHz
            && (_lastStartHz != frame.StartHz || _lastEndHz != frame.EndHz))
        {
            var prevSpan = _lastEndHz - _lastStartHz;
            var currSpan = frame.SpanHz;
            if (prevSpan != currSpan)
            {
                ResetWaterfall();
            }
            else
            {
                var shiftPx = RfScopeOverlayMath.ComputeCenterModePixelShift(
                    _lastStartHz, _lastEndHz, frame.StartHz, frame.EndHz, Columns);
                if (shiftPx != 0)
                    ShiftBitmapHorizontally(shiftPx);
                else if (Math.Abs(frame.StartHz - _lastStartHz) >= currSpan)
                    ResetWaterfall();
            }
        }

        _lastStartHz = frame.StartHz;
        _lastEndHz = frame.EndHz;

        ResampleLevelsToColumns(frame.Levels, _rowScratch);

        _bitmap ??= new WriteableBitmap(
            new PixelSize(Columns, HistoryRows),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        WaterfallRenderHelper.AdvanceRingHead(ref _headRow, ref _filledRows, HistoryRows);

        using var fb = _bitmap.Lock();
        var ptr = (byte*)fb.Address.ToPointer();
        var stride = fb.RowBytes;
        var invRange = 1.0 / Math.Max(1.0, _rangeLevel);
        WaterfallRenderHelper.WriteRow(
            new Span<byte>(ptr + (_headRow * stride), Columns * 4),
            Columns,
            WaterfallRenderHelper.Ft4BgraLut,
            _rowScratch,
            _floorLevel,
            invRange);
    }

    private unsafe void ShiftBitmapHorizontally(int shiftPx)
    {
        if (_bitmap is null || _filledRows <= 0 || shiftPx == 0 || Math.Abs(shiftPx) >= Columns)
        {
            ResetWaterfall();
            return;
        }

        var bgPixel = WaterfallRenderHelper.Ft4BgraLut[0];
        using var fb = _bitmap.Lock();
        var basePtr = (byte*)fb.Address.ToPointer();
        var stride = fb.RowBytes;
        var absShift = Math.Abs(shiftPx);
        var copyBytes = (Columns - absShift) * 4;

        for (var age = 0; age < _filledRows; age++)
        {
            var rowIdx = WaterfallRenderHelper.PhysicalRow(_headRow, age, HistoryRows);
            var rowPtr = basePtr + (rowIdx * stride);
            var pixels = (uint*)rowPtr;
            if (shiftPx > 0)
            {
                // Window shifted higher in frequency: move history left by shiftPx.
                Buffer.MemoryCopy(rowPtr + (absShift * 4), rowPtr, Columns * 4, copyBytes);
                for (var x = Columns - absShift; x < Columns; x++)
                    pixels[x] = bgPixel;
            }
            else
            {
                // Window shifted lower in frequency: move history right by absShift.
                Buffer.MemoryCopy(rowPtr, rowPtr + (absShift * 4), (Columns - absShift) * 4, copyBytes);
                for (var x = 0; x < absShift; x++)
                    pixels[x] = bgPixel;
            }
        }
    }

    private static void ResampleLevelsToColumns(byte[] levels, float[] dest)
    {
        if (levels.Length == dest.Length)
        {
            for (var i = 0; i < dest.Length; i++)
                dest[i] = levels[i];
            return;
        }

        var scale = (levels.Length - 1) / (double)Math.Max(1, dest.Length - 1);
        for (var i = 0; i < dest.Length; i++)
        {
            var idx = (int)Math.Round(i * scale);
            dest[i] = levels[Math.Clamp(idx, 0, levels.Length - 1)];
        }
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 4 || h < 40)
            return;

        var usableH = Math.Max(20, h - ScaleHeight);
        var spectrumH = Math.Max(48, Math.Round(usableH * SpectrumHeightFraction));
        var spectrumRect = new Rect(0, 0, w, spectrumH);
        var scaleRect = new Rect(0, spectrumH, w, ScaleHeight);
        var waterfallRect = new Rect(0, spectrumH + ScaleHeight, w, Math.Max(1, h - spectrumH - ScaleHeight));

        context.FillRectangle(PanelBackground, spectrumRect);
        context.FillRectangle(ScaleBackground, scaleRect);
        context.FillRectangle(PanelBackground, waterfallRect);

        // Horizontal reference grid in spectrum area
        for (var row = 1; row <= 3; row++)
        {
            var y = spectrumRect.Y + (spectrumRect.Height * row / 4.0);
            context.DrawLine(GridPen, new Point(0, y), new Point(w, y));
        }

        // Waterfall ring buffer
        if (_bitmap is not null && _filledRows > 0)
        {
            WaterfallRenderHelper.DrawRingBitmap(
                context,
                _bitmap,
                Columns,
                HistoryRows,
                _headRow,
                _filledRows,
                waterfallRect);
        }

        var frame = _currentFrame;
        if (frame is not null && frame.SpanHz > 0)
        {
            DrawFrequencyAxisAndGrid(context, frame, spectrumRect, scaleRect, waterfallRect);

            if (_showSatelliteOverlay && _passbandOverlay is { } overlay)
                DrawPassbandOverlay(context, frame, overlay, spectrumRect, waterfallRect);

            if (!frame.OutOfRange && frame.Levels.Length > 1)
                DrawSpectrumTrace(context, frame.Levels, spectrumRect);

            var activeTunedHz = (_showSatelliteOverlay ? _passbandOverlay?.TunedRfHz : null) ?? _tunedRfHz;
            if (activeTunedHz is { } tunedHz)
                DrawTunedCursor(context, frame, tunedHz, spectrumRect, waterfallRect);

            if (_hoverX is { } hx)
                DrawHoverCrosshair(context, frame, hx, spectrumRect, waterfallRect);
        }

        context.DrawLine(ScaleBorderPen, new Point(0, scaleRect.Y), new Point(w, scaleRect.Y));
        context.DrawLine(ScaleBorderPen, new Point(0, scaleRect.Bottom), new Point(w, scaleRect.Bottom));

        if (!string.IsNullOrWhiteSpace(_statusOverlayText) && (frame is null || frame.OutOfRange))
            DrawCenteredOverlayMessage(context, _statusOverlayText, new Rect(0, 0, w, h));
    }

    private static void DrawFrequencyAxisAndGrid(
        DrawingContext context,
        IcomScopeFrame frame,
        Rect spectrumRect,
        Rect scaleRect,
        Rect waterfallRect)
    {
        var maxTicks = Math.Clamp((int)(scaleRect.Width / 95), 3, 9);
        var ticks = RfScopeOverlayMath.ComputeFrequencyTicks(frame.StartHz, frame.EndHz, maxTicks);
        foreach (var tick in ticks)
        {
            var x = tick.NormalizedX * scaleRect.Width;
            context.DrawLine(GridPen, new Point(x, spectrumRect.Y), new Point(x, spectrumRect.Bottom));
            context.DrawLine(ScaleBorderPen, new Point(x, scaleRect.Y), new Point(x, scaleRect.Y + 4));

            var text = new FormattedText(
                tick.Label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                11,
                AxisLabelBrush);
            var tx = Math.Clamp(x - (text.Width / 2.0), 2, Math.Max(2, scaleRect.Width - text.Width - 2));
            var ty = scaleRect.Y + Math.Max(0, (scaleRect.Height - text.Height) / 2.0);
            context.DrawText(text, new Point(tx, ty));
        }

        _ = waterfallRect;
    }

    private static void DrawPassbandOverlay(
        DrawingContext context,
        IcomScopeFrame frame,
        RfScopePassbandOverlay overlay,
        Rect spectrumRect,
        Rect waterfallRect)
    {
        var w = spectrumRect.Width;
        if (!RfScopeOverlayMath.TryFrequencyToNormalizedX(overlay.DownlinkMinRfHz, frame.StartHz, frame.EndHz, out var minNorm)
            || !RfScopeOverlayMath.TryFrequencyToNormalizedX(overlay.DownlinkMaxRfHz, frame.StartHz, frame.EndHz, out var maxNorm))
        {
            return;
        }

        var leftX = Math.Clamp(minNorm, 0, 1) * w;
        var rightX = Math.Clamp(maxNorm, 0, 1) * w;
        if (maxNorm >= 0 && minNorm <= 1 && rightX > leftX)
        {
            context.FillRectangle(PassbandFill, new Rect(leftX, spectrumRect.Y, rightX - leftX, spectrumRect.Height));
        }

        if (minNorm is >= 0 and <= 1)
        {
            var x = minNorm * w;
            context.DrawLine(PassbandEdgePen, new Point(x, spectrumRect.Y), new Point(x, spectrumRect.Bottom));
            context.DrawLine(PassbandEdgeWaterfallPen, new Point(x, waterfallRect.Y), new Point(x, waterfallRect.Bottom));
        }

        if (maxNorm is >= 0 and <= 1)
        {
            var x = maxNorm * w;
            context.DrawLine(PassbandEdgePen, new Point(x, spectrumRect.Y), new Point(x, spectrumRect.Bottom));
            context.DrawLine(PassbandEdgeWaterfallPen, new Point(x, waterfallRect.Y), new Point(x, waterfallRect.Bottom));
        }

        foreach (var spot in overlay.Spots)
        {
            if (!RfScopeOverlayMath.TryFrequencyToNormalizedX(spot.RfFrequencyHz, frame.StartHz, frame.EndHz, out var spotNorm))
                continue;
            if (spotNorm is < -0.05 or > 1.05)
                continue;

            var x = spotNorm * w;
            if (spot.IsBeacon)
            {
                if (spotNorm is >= 0 and <= 1)
                {
                    context.DrawLine(BeaconPen, new Point(x, spectrumRect.Y), new Point(x, spectrumRect.Bottom));
                    context.DrawLine(BeaconWaterfallPen, new Point(x, waterfallRect.Y), new Point(x, waterfallRect.Bottom));
                }

                DrawSpotTag(context, spot.Label, x, spectrumRect.Y + 4, w, BeaconLabelBrush);
            }
            else if (spot.RfSpanHz is { } spanHz && spanHz > 0)
            {
                var halfHz = spanHz / 2;
                RfScopeOverlayMath.TryFrequencyToNormalizedX(spot.RfFrequencyHz - halfHz, frame.StartHz, frame.EndHz, out var sLeft);
                RfScopeOverlayMath.TryFrequencyToNormalizedX(spot.RfFrequencyHz + halfHz, frame.StartHz, frame.EndHz, out var sRight);
                var sx0 = Math.Clamp(sLeft, 0, 1) * w;
                var sx1 = Math.Clamp(sRight, 0, 1) * w;
                if (sx1 > sx0)
                {
                    context.FillRectangle(DigitalSpotFill, new Rect(sx0, spectrumRect.Y, sx1 - sx0, spectrumRect.Height));
                    context.DrawLine(DigitalSpotEdgePen, new Point(sx0, spectrumRect.Y), new Point(sx0, spectrumRect.Bottom));
                    context.DrawLine(DigitalSpotEdgePen, new Point(sx1, spectrumRect.Y), new Point(sx1, spectrumRect.Bottom));
                }

                DrawSpotTag(context, spot.Label, x, spectrumRect.Y + 18, w, DigitalLabelBrush);
            }
        }
    }

    private static void DrawSpotTag(
        DrawingContext context,
        string label,
        double anchorX,
        double topY,
        double totalWidth,
        IBrush brush)
    {
        if (string.IsNullOrWhiteSpace(label))
            return;

        var compact = label.Length > 18 ? label[..18] : label;
        var text = new FormattedText(
            compact,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoTypeface,
            10,
            brush);
        var tx = Math.Clamp(anchorX + 3, 4, Math.Max(4, totalWidth - text.Width - 4));
        context.DrawText(text, new Point(tx, topY));
    }

    private void DrawSpectrumTrace(DrawingContext context, byte[] levels, Rect spectrumRect)
    {
        var count = levels.Length;
        var invRange = 1.0 / Math.Max(1.0, _rangeLevel);
        var topPad = 4.0;
        var bottomY = spectrumRect.Bottom - 1.0;
        var usableH = Math.Max(4.0, spectrumRect.Height - topPad - 2.0);
        var xStep = spectrumRect.Width / Math.Max(1, count - 1);

        var fillGeometry = new StreamGeometry();
        var strokeGeometry = new StreamGeometry();

        using (var fillCtx = fillGeometry.Open())
        using (var strokeCtx = strokeGeometry.Open())
        {
            var y0 = LevelToY(levels[0], _floorLevel, invRange, bottomY, usableH);
            var p0 = new Point(spectrumRect.X, y0);
            fillCtx.BeginFigure(new Point(spectrumRect.X, bottomY), isFilled: true);
            fillCtx.LineTo(p0);
            strokeCtx.BeginFigure(p0, isFilled: false);

            for (var i = 1; i < count; i++)
            {
                var x = spectrumRect.X + (i * xStep);
                var y = LevelToY(levels[i], _floorLevel, invRange, bottomY, usableH);
                var pt = new Point(x, y);
                fillCtx.LineTo(pt);
                strokeCtx.LineTo(pt);
            }

            fillCtx.LineTo(new Point(spectrumRect.Right, bottomY));
            fillCtx.EndFigure(isClosed: true);
            strokeCtx.EndFigure(isClosed: false);
        }

        context.DrawGeometry(TraceFill, null, fillGeometry);
        context.DrawGeometry(null, TracePen, strokeGeometry);
    }

    private static double LevelToY(byte level, int floorLevel, double invRange, double bottomY, double usableH)
    {
        var norm = Math.Clamp((level - floorLevel) * invRange, 0.0, 1.0);
        return bottomY - (norm * usableH);
    }

    private static void DrawTunedCursor(
        DrawingContext context,
        IcomScopeFrame frame,
        long tunedHz,
        Rect spectrumRect,
        Rect waterfallRect)
    {
        if (!RfScopeOverlayMath.TryFrequencyToNormalizedX(tunedHz, frame.StartHz, frame.EndHz, out var normX))
            return;
        if (normX is < 0 or > 1)
            return;

        var x = normX * spectrumRect.Width;
        context.DrawLine(TunedCursorPen, new Point(x, spectrumRect.Y), new Point(x, spectrumRect.Bottom));
        context.DrawLine(TunedCursorWaterfallPen, new Point(x, waterfallRect.Y), new Point(x, waterfallRect.Bottom));
    }

    private void DrawHoverCrosshair(
        DrawingContext context,
        IcomScopeFrame frame,
        double hoverX,
        Rect spectrumRect,
        Rect waterfallRect)
    {
        var w = spectrumRect.Width;
        context.DrawLine(HoverPen, new Point(hoverX, spectrumRect.Y), new Point(hoverX, spectrumRect.Bottom));
        context.DrawLine(HoverPen, new Point(hoverX, waterfallRect.Y), new Point(hoverX, waterfallRect.Bottom));

        if (!RfScopeOverlayMath.TryNormalizedXToFrequencyHz(hoverX / w, frame.StartHz, frame.EndHz, out var rfHz))
            return;

        var label = $"{rfHz / 1_000_000.0:0.0000} MHz";
        if (_showSatelliteOverlay
            && _passbandOverlay is { } overlay
            && RfScopeOverlayMath.TryMapClickedRfHzToSatelliteDownlinkKHz(rfHz, overlay, out var satKHz))
        {
            label += $"  (Sat {satKHz / 1000.0:0.0000})";
        }

        var text = new FormattedText(
            label,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoTypeface,
            11,
            AxisLabelBrush);
        var padX = 6.0;
        var padY = 3.0;
        var boxW = text.Width + (padX * 2);
        var boxH = text.Height + (padY * 2);
        var boxX = hoverX + 10 + boxW <= w ? hoverX + 10 : Math.Max(4, hoverX - boxW - 10);
        var boxY = spectrumRect.Bottom - boxH - 6;
        var box = new Rect(boxX, boxY, boxW, boxH);
        context.DrawRectangle(HoverBadgeFill, HoverBadgeBorder, box, 3, 3);
        context.DrawText(text, new Point(boxX + padX, boxY + padY));
    }

    private static void DrawCenteredOverlayMessage(DrawingContext context, string message, Rect bounds)
    {
        var text = new FormattedText(
            message,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoTypeface,
            13,
            OverlayMessageText);
        var padX = 14.0;
        var padY = 8.0;
        var boxW = text.Width + (padX * 2);
        var boxH = text.Height + (padY * 2);
        var box = new Rect(
            bounds.X + Math.Max(8, (bounds.Width - boxW) / 2.0),
            bounds.Y + Math.Max(8, (bounds.Height - boxH) / 2.0),
            boxW,
            boxH);
        context.DrawRectangle(OverlayMessageFill, HoverBadgeBorder, box, 5, 5);
        context.DrawText(text, new Point(box.X + padX, box.Y + padY));
    }
}
