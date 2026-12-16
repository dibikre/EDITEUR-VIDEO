using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using VideoSplitter.Models;
using VideoSplitter.Services;

namespace VideoSplitter.Controls;

public partial class SeekBar : UserControl
{
    private const double HorizontalMargin = 8.0;
    private const double TrackHeight = 5.0;
    private const double TrackCornerRadius = 2.5;
    private const double ThumbRadiusNormal = 6.5;
    private const double ThumbRadiusActive = 7.5;

    private static readonly IBrush TrackBackgroundBrush = CreateBrush(0x22, 0x26, 0x2E);
    private static readonly IBrush TrackDisabledBrush = CreateBrush(0x18, 0x1B, 0x20);
    private static readonly IBrush PlayedBrush = CreateBrush(0x3B, 0x82, 0xF6);
    private static readonly IBrush ThumbFillBrush = CreateBrush(0xED, 0xF0, 0xF5);
    private static readonly IBrush ThumbDisabledBrush = CreateBrush(0x55, 0x5C, 0x69);
    private static readonly IBrush HoverTickBrush = CreateBrush(0x80, 0xED, 0xF0, 0xF5);

    private static readonly IPen TrackBorderPen = CreatePen(0x2E, 0x34, 0x40, 1.0);
    private static readonly IPen ThumbStrokePen = CreatePen(0x3B, 0x82, 0xF6, 2.0);
    private static readonly IPen ThumbDisabledStrokePen = CreatePen(0x2E, 0x34, 0x40, 1.5);

    private readonly ThumbnailHoverPopup _hoverPopup = new();
    private readonly DispatcherTimer _exactHoverTimer;

    private CancellationTokenSource? _exactHoverCts;
    private Point _pendingHoverMousePos;
    private TimeSpan _pendingHoverTime;
    private TimeSpan _inflightHoverTime;
    private long _exactHoverGeneration;
    private bool _isDragging;
    private bool _isHovering;
    private double _hoverX;
    private TimeSpan _dragPosition;

    public static readonly StyledProperty<TimeSpan> DurationProperty =
        AvaloniaProperty.Register<SeekBar, TimeSpan>(nameof(Duration), TimeSpan.Zero);

    public static readonly StyledProperty<TimeSpan> PositionProperty =
        AvaloniaProperty.Register<SeekBar, TimeSpan>(nameof(Position), TimeSpan.Zero);

    public static readonly StyledProperty<IThumbnailProvider?> ThumbnailsProperty =
        AvaloniaProperty.Register<SeekBar, IThumbnailProvider?>(nameof(Thumbnails), null);

    public static readonly StyledProperty<IRangeThumbnailProvider?> RangeThumbnailsProperty =
        AvaloniaProperty.Register<SeekBar, IRangeThumbnailProvider?>(nameof(RangeThumbnails), null);

    public static readonly StyledProperty<MediaInfo?> MediaInfoProperty =
        AvaloniaProperty.Register<SeekBar, MediaInfo?>(nameof(MediaInfo), null);

    public static readonly StyledProperty<IHoverThumbnailService?> HoverThumbnailServiceProperty =
        AvaloniaProperty.Register<SeekBar, IHoverThumbnailService?>(nameof(HoverThumbnailService), null);

    static SeekBar()
    {
        AffectsRender<SeekBar>(DurationProperty, PositionProperty, IsEnabledProperty);
        MediaInfoProperty.Changed.AddClassHandler<SeekBar>((s, _) => s.CancelPendingExactHover());
    }

    public TimeSpan Duration
    {
        get => GetValue(DurationProperty);
        set => SetValue(DurationProperty, value);
    }

    public TimeSpan Position
    {
        get => GetValue(PositionProperty);
        set => SetValue(PositionProperty, value);
    }

    public IThumbnailProvider? Thumbnails
    {
        get => GetValue(ThumbnailsProperty);
        set => SetValue(ThumbnailsProperty, value);
    }

    public IRangeThumbnailProvider? RangeThumbnails
    {
        get => GetValue(RangeThumbnailsProperty);
        set => SetValue(RangeThumbnailsProperty, value);
    }

    public MediaInfo? MediaInfo
    {
        get => GetValue(MediaInfoProperty);
        set => SetValue(MediaInfoProperty, value);
    }

    public IHoverThumbnailService? HoverThumbnailService
    {
        get => GetValue(HoverThumbnailServiceProperty);
        set => SetValue(HoverThumbnailServiceProperty, value);
    }

    public bool IsDragging => _isDragging;

    public event EventHandler<TimeSpan>? SeekRequested;
    public event EventHandler<TimeSpan>? SeekCompleted;

    public SeekBar()
    {
        InitializeComponent();
        _exactHoverTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(45)
        };
        _exactHoverTimer.Tick += OnExactHoverTick;
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        HideHoverPopup();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= HorizontalMargin * 2 || height <= 0)
        {
            return;
        }

        double trackWidth = width - (HorizontalMargin * 2);
        double trackTop = (height - TrackHeight) / 2.0;
        var trackRect = new Rect(HorizontalMargin, trackTop, trackWidth, TrackHeight);

        bool enabled = IsEnabled && Duration > TimeSpan.Zero;
        context.DrawRectangle(
            enabled ? TrackBackgroundBrush : TrackDisabledBrush,
            TrackBorderPen,
            trackRect,
            TrackCornerRadius,
            TrackCornerRadius);

        TimeSpan effectivePosition = _isDragging ? _dragPosition : Position;
        double ratio = Duration > TimeSpan.Zero
            ? Math.Clamp(effectivePosition.TotalSeconds / Duration.TotalSeconds, 0.0, 1.0)
            : 0.0;
        double thumbX = HorizontalMargin + (ratio * trackWidth);

        if (enabled && thumbX > HorizontalMargin)
        {
            var playedRect = new Rect(HorizontalMargin, trackTop, thumbX - HorizontalMargin, TrackHeight);
            context.DrawRectangle(PlayedBrush, null, playedRect, TrackCornerRadius, TrackCornerRadius);
        }

        if (enabled && _isHovering)
        {
            double clampedHoverX = Math.Clamp(_hoverX, HorizontalMargin, HorizontalMargin + trackWidth);
            context.DrawRectangle(HoverTickBrush, null, new Rect(clampedHoverX - 1.0, trackTop - 3.0, 2.0, TrackHeight + 6.0));
        }

        double radius = (_isDragging || _isHovering) && enabled ? ThumbRadiusActive : ThumbRadiusNormal;
        context.DrawEllipse(
            enabled ? ThumbFillBrush : ThumbDisabledBrush,
            enabled ? ThumbStrokePen : ThumbDisabledStrokePen,
            new Point(thumbX, height / 2.0),
            radius,
            radius);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (!IsEnabled || Duration <= TimeSpan.Zero)
        {
            return;
        }

        PointerPoint pointerPoint = e.GetCurrentPoint(this);
        if (!pointerPoint.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point pos = pointerPoint.Position;
        TimeSpan target = XToTime(pos.X);

        _isDragging = true;
        _isHovering = true;
        _hoverX = pos.X;
        _dragPosition = target;

        e.Pointer.Capture(this);
        InvalidateVisual();
        UpdatePopup(pos, target);

        SeekRequested?.Invoke(this, target);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (!IsEnabled || Duration <= TimeSpan.Zero)
        {
            HideHoverPopup();
            return;
        }

        Point pos = e.GetPosition(this);
        TimeSpan hoverTime = XToTime(pos.X);

        _isHovering = true;
        _hoverX = pos.X;

        if (_isDragging)
        {
            _dragPosition = hoverTime;
            SeekRequested?.Invoke(this, hoverTime);
        }

        UpdatePopup(pos, hoverTime);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if (!_isDragging || e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }

        Point pos = e.GetPosition(this);
        TimeSpan finalTime = XToTime(pos.X);

        _isDragging = false;
        _dragPosition = finalTime;
        if (Equals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }

        SeekCompleted?.Invoke(this, finalTime);

        if (!IsPointerOver)
        {
            _isHovering = false;
            HideHoverPopup();
        }
        else
        {
            UpdatePopup(pos, finalTime);
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        if (!_isDragging)
        {
            _isHovering = false;
            HideHoverPopup();
            InvalidateVisual();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);

        if (_isDragging)
        {
            _isDragging = false;
            if (!IsPointerOver)
            {
                _isHovering = false;
                HideHoverPopup();
            }

            InvalidateVisual();
        }
    }

    private TimeSpan XToTime(double x)
    {
        double trackWidth = Bounds.Width - (HorizontalMargin * 2);
        if (trackWidth <= 0 || Duration <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        double ratio = Math.Clamp((x - HorizontalMargin) / trackWidth, 0.0, 1.0);
        return TimeSpan.FromSeconds(ratio * Duration.TotalSeconds);
    }

    private void UpdatePopup(Point mousePosition, TimeSpan time)
    {
        _pendingHoverMousePos = mousePosition;
        _pendingHoverTime = time;

        MediaInfo? media = MediaInfo;
        IHoverThumbnailService? hoverService = HoverThumbnailService;
        if (media is not null && hoverService is not null)
        {
            Bitmap? exactCached = hoverService.TryGetCachedFrame(media, time);
            if (exactCached is not null)
            {
                CancelPendingExactHover();
                _hoverPopup.Update(this, mousePosition, time, exactCached, Duration);
                return;
            }
        }

        IRangeThumbnailProvider? rp = RangeThumbnails;
        IThumbnailProvider? baseProvider = Thumbnails;
        bool useRange = rp is { IsReady: true }
            && rp.ContainsTime(time.TotalSeconds)
            && (baseProvider is null || rp.Layout.IntervalSeconds <= baseProvider.Layout.IntervalSeconds + 1e-6);

        IImage? image = useRange
            ? rp!.GetThumbnail(time) ?? baseProvider?.GetThumbnail(time)
            : baseProvider?.GetThumbnail(time);
        _hoverPopup.Update(this, mousePosition, time, image, Duration);

        if (media is null || hoverService is null || Duration <= TimeSpan.Zero)
        {
            return;
        }

        double fps = media.Fps > 0 && double.IsFinite(media.Fps) ? Math.Clamp(media.Fps, 1.0, 240.0) : 30.0;
        double maxSpriteDelta = Math.Min(0.018, 0.45 / fps);
        bool spriteCloseEnough = false;
        if (useRange && rp!.TryGetTimestampForTime(time, out double rangeFrameSec))
        {
            spriteCloseEnough = Math.Abs(rangeFrameSec - time.TotalSeconds) <= maxSpriteDelta;
        }
        else if (baseProvider is not null && baseProvider.TryGetTimestampForTime(time, out double baseFrameSec))
        {
            spriteCloseEnough = Math.Abs(baseFrameSec - time.TotalSeconds) <= maxSpriteDelta;
        }

        if (image is null || !spriteCloseEnough)
        {
            ScheduleExactHoverFetch();
        }
        else
        {
            CancelPendingExactHover();
        }
    }

    private void HideHoverPopup()
    {
        CancelPendingExactHover();
        _hoverPopup.Hide();
    }

    private void ScheduleExactHoverFetch()
    {
        if (_exactHoverCts is not null && Math.Abs(_pendingHoverTime.TotalSeconds - _inflightHoverTime.TotalSeconds) > 0.015)
        {
            _exactHoverCts.Cancel();
            _exactHoverCts.Dispose();
            _exactHoverCts = null;
            Interlocked.Increment(ref _exactHoverGeneration);
        }

        if (!_exactHoverTimer.IsEnabled)
        {
            _exactHoverTimer.Start();
        }
    }

    private void CancelPendingExactHover()
    {
        _exactHoverTimer.Stop();
        Interlocked.Increment(ref _exactHoverGeneration);
        _exactHoverCts?.Cancel();
        _exactHoverCts?.Dispose();
        _exactHoverCts = null;
    }

    private void OnExactHoverTick(object? sender, EventArgs e)
    {
        _exactHoverTimer.Stop();
        if (!_isHovering || !IsEnabled || MediaInfo is not { } media || HoverThumbnailService is not { } hoverService)
        {
            return;
        }

        TimeSpan targetTime = _pendingHoverTime;
        if (hoverService.TryGetCachedFrame(media, targetTime) is { } cached)
        {
            _hoverPopup.Update(this, _pendingHoverMousePos, targetTime, cached, Duration);
            return;
        }

        if (_exactHoverCts is not null && Math.Abs(targetTime.TotalSeconds - _inflightHoverTime.TotalSeconds) <= 0.015)
        {
            return;
        }

        long generation = Interlocked.Increment(ref _exactHoverGeneration);

        _exactHoverCts?.Cancel();
        _exactHoverCts?.Dispose();
        var cts = new CancellationTokenSource();
        _exactHoverCts = cts;
        _inflightHoverTime = targetTime;

        _ = FetchAndApplyExactHoverAsync(media, hoverService, targetTime, generation, cts);
    }

    private async Task FetchAndApplyExactHoverAsync(
        MediaInfo media,
        IHoverThumbnailService hoverService,
        TimeSpan targetTime,
        long generation,
        CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        try
        {
            Bitmap? exactBitmap = await Task.Run(
                () => hoverService.GetExactFrameAsync(media, targetTime, token),
                token);

            if (Volatile.Read(ref _exactHoverGeneration) != generation)
            {
                return;
            }

            if (ReferenceEquals(_exactHoverCts, cts))
            {
                _exactHoverCts = null;
                cts.Dispose();
            }

            if (exactBitmap is null
                || token.IsCancellationRequested
                || !_isHovering
                || !IsEnabled
                || !ReferenceEquals(MediaInfo, media))
            {
                return;
            }

            if (Math.Abs(_pendingHoverTime.TotalSeconds - targetTime.TotalSeconds) <= 0.015)
            {
                _hoverPopup.Update(this, _pendingHoverMousePos, _pendingHoverTime, exactBitmap, Duration);
            }
            else if (!_exactHoverTimer.IsEnabled)
            {
                _exactHoverTimer.Start();
            }
        }
        catch (OperationCanceledException)
        {
            // Annulation normale lorsque le curseur se deplace.
        }
    }

    private static IImmutableBrush CreateBrush(byte r, byte g, byte b)
        => new ImmutableSolidColorBrush(Color.FromRgb(r, g, b));

    private static IImmutableBrush CreateBrush(byte a, byte r, byte g, byte b)
        => new ImmutableSolidColorBrush(Color.FromArgb(a, r, g, b));

    private static IPen CreatePen(byte r, byte g, byte b, double thickness)
        => new ImmutablePen(CreateBrush(r, g, b), thickness);
}
