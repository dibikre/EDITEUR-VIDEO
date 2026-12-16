using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CliWrap;
using VideoSplitter.Models;

namespace VideoSplitter.Services;

public interface IRangeThumbnailProvider : IThumbnailProvider
{
    double RangeStartSeconds { get; }
    double RangeEndSeconds { get; }
    bool ContainsTime(double seconds);
    bool ContainsRange(double startSeconds, double endSeconds);
}

public interface IRangeThumbnailService
{
    Task<IRangeThumbnailProvider?> ExtractRangeAsync(
        MediaInfo media,
        double startSeconds,
        double endSeconds,
        double viewportWidth,
        CancellationToken ct);
}

public sealed class RangeThumbnailService : IRangeThumbnailService
{
    private const int ThumbWidth = 200;
    private const int GridColumns = 8;
    private const int MinTileCount = 24;
    private const int MaxTileCount = 48;

    private readonly IAppLogger _logger;
    private readonly string _ffmpegPath;

    public RangeThumbnailService(IAppLogger logger)
    {
        _logger = logger;
        _ffmpegPath = Path.Combine(AppContext.BaseDirectory, "Assets", "ffmpeg", "ffmpeg.exe");
    }

    public async Task<IRangeThumbnailProvider?> ExtractRangeAsync(
        MediaInfo media,
        double startSeconds,
        double endSeconds,
        double viewportWidth,
        CancellationToken ct)
    {
        if (!File.Exists(_ffmpegPath))
        {
            return null;
        }

        double totalSec = Math.Max(0.1, media.Duration.TotalSeconds);
        double clampedStart = Math.Clamp(startSeconds, 0.0, totalSec);
        double clampedEnd = Math.Clamp(endSeconds, clampedStart + 0.1, totalSec);
        double span = Math.Max(0.1, clampedEnd - clampedStart);

        int rawHeight = media.Width > 0 && media.Height > 0
            ? (int)Math.Round(ThumbWidth * (double)media.Height / media.Width)
            : 112;
        int thumbHeight = Math.Max(2, rawHeight % 2 == 0 ? rawHeight : rawHeight + 1);

        double approxTileWidth = 80.0 * ThumbWidth / thumbHeight;
        double fps = media.Fps > 0 && double.IsFinite(media.Fps) ? media.Fps : 30.0;
        double minFrameInterval = Math.Max(0.01, 1.0 / fps);
        int maxPossibleFrames = Math.Max(1, (int)Math.Ceiling(span / minFrameInterval));
        int desiredTiles = Math.Clamp(
            (int)Math.Ceiling(Math.Max(400.0, viewportWidth) / Math.Max(20.0, approxTileWidth)) * 3 + 4,
            MinTileCount,
            MaxTileCount);
        int tileCount = Math.Min(desiredTiles, maxPossibleFrames);

        double intervalSeconds = Math.Max(minFrameInterval, span / Math.Max(1, tileCount));
        int cols = Math.Min(GridColumns, tileCount);
        int rows = Math.Max(1, (int)Math.Ceiling(tileCount / (double)cols));
        int maxCells = cols * rows;

        double startOffsetSeconds = double.IsFinite(media.StartTime.TotalSeconds) ? media.StartTime.TotalSeconds : 0.0;

        string tempDir = Path.Combine(Path.GetTempPath(), "VideoSplitter");
        Directory.CreateDirectory(tempDir);
        string tempFile = Path.Combine(tempDir, $"range_{Guid.NewGuid():N}.jpg");

        try
        {
            double initialPreSeek = startSeconds <= 180.0 ? 0.0 : Math.Max(0.0, startSeconds - 12.0);
            (bool ok, List<double> frameTimestamps, bool hasNonMonotonic) = await RunExtractPassAsync(
                media,
                startOffsetSeconds,
                totalSec,
                clampedStart,
                clampedEnd,
                span,
                intervalSeconds,
                thumbHeight,
                cols,
                rows,
                maxCells,
                seekStartOverride: initialPreSeek,
                useCopyTs: true,
                allowSkipNoKey: true,
                tempFile,
                ct).ConfigureAwait(false);

            bool missedStart = ok
                && initialPreSeek > 0.0
                && frameTimestamps.Count > 0
                && frameTimestamps[0] > clampedStart + Math.Max(1.0, intervalSeconds * 2.5);
            bool truncatedRange = ok
                && span >= 4.0
                && frameTimestamps.Count > 0
                && frameTimestamps[^1] < clampedStart + (span * 0.5)
                && frameTimestamps.Count < tileCount * 0.5;

            if ((!ok || hasNonMonotonic || missedStart || truncatedRange) && !hasNonMonotonic && initialPreSeek > 0.0)
            {
                double widerPreSeek = Math.Max(0.0, startSeconds - 35.0);
                _logger.Warn($"Vignettes de zoom elargissement pre-seek ({clampedStart:F2}s - {clampedEnd:F2}s) : seekStart={widerPreSeek:F1}s.");
                TryDeleteFile(tempFile);
                (ok, frameTimestamps, hasNonMonotonic) = await RunExtractPassAsync(
                    media,
                    startOffsetSeconds,
                    totalSec,
                    clampedStart,
                    clampedEnd,
                    span,
                    intervalSeconds,
                    thumbHeight,
                    cols,
                    rows,
                    maxCells,
                    seekStartOverride: widerPreSeek,
                    useCopyTs: true,
                    allowSkipNoKey: false,
                    tempFile,
                    ct).ConfigureAwait(false);

                missedStart = ok
                    && widerPreSeek > 0.0
                    && frameTimestamps.Count > 0
                    && frameTimestamps[0] > clampedStart + Math.Max(1.0, intervalSeconds * 2.5);
                truncatedRange = ok
                    && span >= 4.0
                    && frameTimestamps.Count > 0
                    && frameTimestamps[^1] < clampedStart + (span * 0.5)
                    && frameTimestamps.Count < tileCount * 0.5;
            }

            if (!ok || hasNonMonotonic || missedStart || truncatedRange)
            {
                _logger.Warn($"Anomalie detectee dans RangeThumbnailService ({clampedStart:F2}s - {clampedEnd:F2}s) ; relance normalisee sans -copyts.");
                TryDeleteFile(tempFile);
                (bool repairOk, List<double> repairTimestamps, _) = await RunExtractPassAsync(
                    media,
                    startOffsetSeconds: 0.0,
                    totalSec,
                    clampedStart,
                    clampedEnd,
                    span,
                    intervalSeconds,
                    thumbHeight,
                    cols,
                    rows,
                    maxCells,
                    seekStartOverride: 0.0,
                    useCopyTs: false,
                    allowSkipNoKey: false,
                    tempFile,
                    ct).ConfigureAwait(false);

                if (repairOk && repairTimestamps.Count > 0)
                {
                    ok = true;
                    frameTimestamps = repairTimestamps;
                }
            }

            if (!ok || frameTimestamps.Count == 0)
            {
                _logger.Warn($"Vignettes de zoom ignorees ({clampedStart:F2}s - {clampedEnd:F2}s) : aucun timestamp showinfo valide.");
                return null;
            }

            byte[] imageBytes = await File.ReadAllBytesAsync(tempFile, ct).ConfigureAwait(false);
            using var ms = new MemoryStream(imageBytes, writable: false);
            var bitmap = new Bitmap(ms);

            int actualThumbWidth = Math.Max(2, bitmap.PixelSize.Width / cols);
            int actualThumbHeight = Math.Max(2, bitmap.PixelSize.Height / rows);
            int validFrames = Math.Min(frameTimestamps.Count, maxCells);
            var layout = new SpriteSet(
                Directory: string.Empty,
                IntervalSeconds: intervalSeconds,
                ThumbWidth: actualThumbWidth,
                ThumbHeight: actualThumbHeight,
                Columns: cols,
                Rows: rows,
                Count: validFrames,
                SheetCount: 1,
                ValidFrameCount: validFrames,
                FrameTimestamps: frameTimestamps);

            return new RangeThumbnailStrip(layout, bitmap, clampedStart, clampedEnd);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Vignettes de zoom indisponibles ({clampedStart:F2}s - {clampedEnd:F2}s) : {ex.Message}");
            return null;
        }
        finally
        {
            TryDeleteFile(tempFile);
        }
    }

    private async Task<(bool Ok, List<double> Timestamps, bool HasNonMonotonic)> RunExtractPassAsync(
        MediaInfo media,
        double startOffsetSeconds,
        double totalSec,
        double clampedStart,
        double clampedEnd,
        double span,
        double intervalSeconds,
        int thumbHeight,
        int cols,
        int rows,
        int maxCells,
        double seekStartOverride,
        bool useCopyTs,
        bool allowSkipNoKey,
        string tempFile,
        CancellationToken ct)
    {
        string[] args = BuildArgs(
            media,
            startOffsetSeconds,
            clampedStart,
            clampedEnd,
            span,
            intervalSeconds,
            thumbHeight,
            cols,
            rows,
            seekStartOverride,
            useCopyTs,
            allowSkipNoKey,
            tempFile);

        int decodedCount = 0;
        var frameTimestamps = new List<double>(maxCells);
        bool loggedEarly = false;
        bool loggedOutOfRange = false;
        bool loggedNonMonotonic = false;
        bool hasNonMonotonic = false;

        void HandleStderr(string line)
        {
            if (!line.Contains("Parsed_showinfo", StringComparison.Ordinal)
                || !line.Contains("mean:[", StringComparison.Ordinal))
            {
                return;
            }

            if (!TryParseShowInfoPtsTime(line, out double rawPts))
            {
                return;
            }

            int count = Interlocked.Increment(ref decodedCount);
            if (count > maxCells)
            {
                return;
            }

            double absTime = useCopyTs ? (rawPts - startOffsetSeconds) : rawPts;
            if (absTime < clampedStart - 0.5 && !loggedEarly)
            {
                loggedEarly = true;
                _logger.Warn($"Tuile de zoom recue avant le debut demande ({absTime:F3}s < {clampedStart:F3}s) ; conservee pour garder l'alignement 1:1.");
            }

            if ((absTime < -0.05 || absTime > totalSec + 0.05) && !loggedOutOfRange)
            {
                loggedOutOfRange = true;
                _logger.Warn($"PTS hors plage detecte dans RangeThumbnailService ({absTime:F3}s, duree={totalSec:F3}s).");
            }

            if (frameTimestamps.Count > 0 && absTime < frameTimestamps[^1] - 0.05)
            {
                hasNonMonotonic = true;
                if (!loggedNonMonotonic)
                {
                    loggedNonMonotonic = true;
                    _logger.Warn($"PTS non monotone detecte dans RangeThumbnailService ({absTime:F3}s < {frameTimestamps[^1]:F3}s).");
                }
            }

            frameTimestamps.Add(absTime);
        }

        CommandResult result = await Cli.Wrap(_ffmpegPath)
            .WithArguments(args)
            .WithValidation(CommandResultValidation.None)
            .WithStandardErrorPipe(PipeTarget.ToDelegate(HandleStderr))
            .ExecuteAsync(ct, CancellationToken.None)
            .ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        if (result.ExitCode != 0 || !File.Exists(tempFile))
        {
            return (false, frameTimestamps, hasNonMonotonic);
        }

        var fi = new FileInfo(tempFile);
        return (fi.Length > 0 && frameTimestamps.Count > 0, frameTimestamps, hasNonMonotonic);
    }

    private static string[] BuildArgs(
        MediaInfo media,
        double mediaStartOffsetSeconds,
        double startSeconds,
        double endSeconds,
        double spanSeconds,
        double intervalSeconds,
        int thumbHeight,
        int cols,
        int rows,
        double seekStart,
        bool useCopyTs,
        bool allowSkipNoKey,
        string outputPath)
    {
        var args = new List<string>(28)
        {
            "-hide_banner",
            "-y",
            "-fflags", "+genpts+discardcorrupt",
            "-err_detect", "ignore_err",
            "-threads", "2"
        };

        if (allowSkipNoKey && spanSeconds > 1800.0 && intervalSeconds >= 10.0)
        {
            args.Add("-skip_frame");
            args.Add("nokey");
        }

        double readMargin = Math.Min(1.0, intervalSeconds * 0.5);
        double readDuration = (startSeconds - seekStart) + spanSeconds + readMargin;
        double effectiveFps = media.Fps > 0 && double.IsFinite(media.Fps) ? Math.Clamp(media.Fps, 1.0, 240.0) : 25.0;
        double halfTol = Math.Min(0.5 * intervalSeconds, 0.5 / effectiveFps);
        string halfTolExpr = halfTol.ToString("0.######", CultureInfo.InvariantCulture);
        string intervalExpr = intervalSeconds.ToString("0.######", CultureInfo.InvariantCulture);
        double shiftBase = useCopyTs ? (mediaStartOffsetSeconds + startSeconds) : startSeconds;
        string shiftedT = ThumbnailService.FormatShiftedTimeExpr(shiftBase);
        string maxSpanExpr = (spanSeconds + readMargin).ToString("0.######", CultureInfo.InvariantCulture);
        string selectExpr = $"if(isnan(t)\\,0\\,if(gte({shiftedT}\\,-0.05)*lte({shiftedT}\\,{maxSpanExpr})*gte(max(0\\,floor(({shiftedT}+{halfTolExpr})/{intervalExpr}))\\,ld(0))\\,st(0\\,max(0\\,floor(({shiftedT}+{halfTolExpr})/{intervalExpr}))+1)*0+1\\,0))";

        if (useCopyTs)
        {
            if (seekStart > 0.0)
            {
                args.Add("-ss");
                args.Add(seekStart.ToString("0.###", CultureInfo.InvariantCulture));
            }

            args.Add("-t");
            args.Add(readDuration.ToString("0.###", CultureInfo.InvariantCulture));
            args.Add("-copyts");
            args.Add("-i");
            args.Add(media.Path);
        }
        else
        {
            args.Add("-i");
            args.Add(media.Path);
            args.Add("-to");
            args.Add((endSeconds + readMargin).ToString("0.###", CultureInfo.InvariantCulture));
        }

        args.Add("-an");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-vf");
        args.Add($"select='{selectExpr}',scale={ThumbWidth}:{thumbHeight},showinfo,tile={cols}x{rows}:color=0x22262E");
        args.Add("-frames:v");
        args.Add("1");
        args.Add("-q:v");
        args.Add("4");
        args.Add(outputPath);

        return args.ToArray();
    }

    private static bool TryParseShowInfoPtsTime(string line, out double ptsTime)
    {
        ptsTime = 0.0;
        int ptsIdx = line.IndexOf("pts_time:", StringComparison.Ordinal);
        if (ptsIdx < 0)
        {
            return false;
        }

        ReadOnlySpan<char> ptsSpan = line.AsSpan(ptsIdx + "pts_time:".Length).TrimStart();
        int endIdx = ptsSpan.IndexOf(' ');
        if (endIdx > 0)
        {
            ptsSpan = ptsSpan[..endIdx];
        }

        if (double.TryParse(ptsSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedPts)
            && double.IsFinite(parsedPts))
        {
            ptsTime = parsedPts;
            return true;
        }

        return false;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignorer si le fichier temporaire est deja supprime.
        }
    }
}

public sealed class RangeThumbnailStrip : IRangeThumbnailProvider
{
    private Bitmap? _sheet;
    private int _lastIndex = -1;
    private CroppedBitmap? _lastCrop;
    private readonly bool _timestampsMonotonic;
    private bool _disposed;

    public SpriteSet Layout { get; }
    public double RangeStartSeconds { get; }
    public double RangeEndSeconds { get; }
    public bool IsReady => !_disposed && _sheet is not null;

    public event EventHandler? ThumbnailsChanged
    {
        add { }
        remove { }
    }

    public RangeThumbnailStrip(SpriteSet layout, Bitmap sheet, double rangeStartSeconds, double rangeEndSeconds)
    {
        Layout = layout;
        _sheet = sheet;
        RangeStartSeconds = rangeStartSeconds;
        RangeEndSeconds = rangeEndSeconds;
        int limit = layout.FrameTimestamps is { Count: > 0 } ts
            ? Math.Min(Math.Max(1, Math.Min(layout.ValidFrameCount, layout.Count)), ts.Count)
            : 0;
        _timestampsMonotonic = ThumbnailStore.IsMonotonicNonDecreasing(layout.FrameTimestamps, limit);
    }

    public bool ContainsTime(double seconds)
        => !_disposed && seconds >= RangeStartSeconds - 0.05 && seconds <= RangeEndSeconds + 0.05;

    public bool ContainsRange(double startSeconds, double endSeconds)
        => !_disposed && startSeconds >= RangeStartSeconds - 0.05 && endSeconds <= RangeEndSeconds + 0.05;

    public int IndexForTime(TimeSpan time)
    {
        if (Layout.FrameTimestamps is not { Count: > 0 } timestamps)
        {
            return 0;
        }

        int limit = Math.Min(Math.Max(1, Math.Min(Layout.ValidFrameCount, Layout.Count)), timestamps.Count);
        return limit > 0 ? ThumbnailStore.FindNearestFrameIndex(timestamps, limit, time.TotalSeconds, _timestampsMonotonic) : 0;
    }

    public bool TryGetTimestampForTime(TimeSpan time, out double frameSeconds)
    {
        frameSeconds = 0.0;
        if (_disposed || Layout.FrameTimestamps is not { Count: > 0 } timestamps)
        {
            return false;
        }

        int limit = Math.Min(Math.Max(1, Math.Min(Layout.ValidFrameCount, Layout.Count)), timestamps.Count);
        if (limit <= 0)
        {
            return false;
        }

        int index = ThumbnailStore.FindNearestFrameIndex(timestamps, limit, time.TotalSeconds, _timestampsMonotonic);
        frameSeconds = timestamps[Math.Clamp(index, 0, limit - 1)];
        return true;
    }

    public IImage? GetThumbnail(TimeSpan time)
    {
        if (_disposed || _sheet is null || Layout.FrameTimestamps is not { Count: > 0 })
        {
            return null;
        }

        int index = IndexForTime(time);
        if (index == _lastIndex && _lastCrop is not null)
        {
            return _lastCrop;
        }

        if (!TryGetTilePixelRect(index, _sheet, out PixelRect pixelRect))
        {
            return null;
        }

        _lastCrop = new CroppedBitmap(_sheet, pixelRect);
        _lastIndex = index;
        return _lastCrop;
    }

    public bool TryGetThumbnailTile(int index, out IImage? sheet, out Rect sourceRect)
    {
        sheet = null;
        sourceRect = default;

        if (_disposed || _sheet is null || Layout.FrameTimestamps is not { Count: > 0 } timestamps)
        {
            return false;
        }

        int validLimit = Math.Min(Math.Max(1, Math.Min(Layout.ValidFrameCount, Layout.Count)), timestamps.Count);
        if (validLimit <= 0 || index < 0 || index >= validLimit)
        {
            return false;
        }

        if (!TryGetTilePixelRect(index, _sheet, out PixelRect rect))
        {
            return false;
        }

        sheet = _sheet;
        sourceRect = new Rect(rect.X, rect.Y, rect.Width, rect.Height);
        return true;
    }

    private bool TryGetTilePixelRect(int index, Bitmap sheet, out PixelRect rect)
    {
        rect = default;
        if (Layout.Columns <= 0 || Layout.Rows <= 0)
        {
            return false;
        }

        int col = index % Layout.Columns;
        int row = index / Layout.Columns;
        int x = col * Layout.ThumbWidth;
        int y = row * Layout.ThumbHeight;
        if (x + Layout.ThumbWidth > sheet.PixelSize.Width || y + Layout.ThumbHeight > sheet.PixelSize.Height)
        {
            return false;
        }

        rect = new PixelRect(x, y, Layout.ThumbWidth, Layout.ThumbHeight);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lastCrop = null;
        Bitmap? sheet = Interlocked.Exchange(ref _sheet, null);
        if (sheet is null)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            sheet.Dispose();
        }
        else
        {
            Dispatcher.UIThread.Post(sheet.Dispose);
        }
    }
}
