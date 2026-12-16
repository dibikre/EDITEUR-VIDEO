using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using CliWrap;
using CliWrap.EventStream;
using VideoSplitter.Models;

namespace VideoSplitter.Services;

public sealed class ThumbnailService : IThumbnailService
{
    private const int ThumbWidth = 160;
    private const int GridColumns = 10;
    private const int GridRows = 10;
    private const int CellsPerSheet = GridColumns * GridRows;
    private const int MaxStderrLines = 20;
    private const int CurrentMetaVersion = 10;
    private const double SkipFrameNoKeyThresholdSeconds = 600.0;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly record struct FfmpegPassStats(
        int ExitCode,
        int SheetsProduced,
        int DecodedFrames,
        int NonBlackFrames,
        int TrailingBlackFrames,
        double FirstPtsSeconds,
        double LastPtsSeconds,
        bool HasNonMonotonicPts,
        IReadOnlyList<double> FrameTimestamps,
        string StderrTail);

    private readonly ICacheService _cacheService;
    private readonly IAppLogger _logger;
    private readonly string _ffmpegPath;

    public event EventHandler<ThumbnailSheetReadyEventArgs>? SheetReady;
    public event EventHandler<ThumbnailSheetsResetEventArgs>? SheetsReset;

    public ThumbnailService(ICacheService cacheService, IAppLogger logger)
    {
        _cacheService = cacheService;
        _logger = logger;
        _ffmpegPath = Path.Combine(AppContext.BaseDirectory, "Assets", "ffmpeg", "ffmpeg.exe");
    }

    public SpriteSet ComputeLayout(MediaInfo media)
    {
        double durationSeconds = Math.Max(0.1, media.Duration.TotalSeconds);
        double intervalSeconds = durationSeconds switch
        {
            <= 60.0 => 0.2,
            <= 150.0 => 0.25,
            <= 300.0 => 0.5,
            _ => Math.Max(1.0, Math.Ceiling(durationSeconds / 600.0))
        };

        int rawHeight = media.Width > 0 && media.Height > 0
            ? (int)Math.Round(ThumbWidth * (double)media.Height / media.Width)
            : 90;
        int thumbHeight = Math.Max(2, rawHeight % 2 == 0 ? rawHeight : rawHeight + 1);

        int count = Math.Max(1, (int)Math.Round(durationSeconds / intervalSeconds, MidpointRounding.AwayFromZero));
        int sheetCount = Math.Max(1, (int)Math.Ceiling(count / (double)CellsPerSheet));
        string directory = _cacheService.GetCacheDirectory(media.Path);

        return new SpriteSet(
            Directory: directory,
            IntervalSeconds: intervalSeconds,
            ThumbWidth: ThumbWidth,
            ThumbHeight: thumbHeight,
            Columns: GridColumns,
            Rows: GridRows,
            Count: count,
            SheetCount: sheetCount,
            ValidFrameCount: count);
    }

    public bool TryGetCachedLayout(MediaInfo media, out SpriteSet? cachedLayout)
    {
        SpriteSet layout = ComputeLayout(media);
        return TryLoadValidCache(layout, out cachedLayout);
    }

    public async Task<SpriteSet> GetOrCreateAsync(
        MediaInfo media,
        IProgress<double>? progress,
        CancellationToken ct,
        bool lowPriority = false)
    {
        SpriteSet layout = ComputeLayout(media);

        if (TryLoadValidCache(layout, out SpriteSet? cachedLayout) && cachedLayout is not null)
        {
            _logger.Info($"Cache hit pour les vignettes ({cachedLayout.SheetCount} feuille(s)) : {cachedLayout.Directory}");
            progress?.Report(1.0);
            return cachedLayout;
        }

        _logger.Info($"Cache miss pour les vignettes{(lowPriority ? " [arriere-plan]" : string.Empty)} : {layout.Directory}");

        if (!File.Exists(_ffmpegPath))
        {
            throw new FileNotFoundException($"ffmpeg.exe est introuvable : {_ffmpegPath}", _ffmpegPath);
        }

        var stopwatch = Stopwatch.StartNew();

        try
        {
            FfmpegPassStats stats = await GenerateSpritesWithFallbackAsync(media, layout, lowPriority, progress, ct).ConfigureAwait(false);
            if (stats.FrameTimestamps.Count == 0)
            {
                throw new InvalidOperationException("Aucun horodatage d'image n'a ete recupere depuis FFmpeg.");
            }

            int validFrames = stats.DecodedFrames > 0 ? stats.DecodedFrames : stats.FrameTimestamps.Count;
            SpriteSet finalLayout = layout with
            {
                Count = validFrames,
                SheetCount = stats.SheetsProduced,
                ValidFrameCount = validFrames,
                FrameTimestamps = stats.FrameTimestamps
            };

            await WriteMetadataAsync(media, finalLayout, ct).ConfigureAwait(false);
            progress?.Report(1.0);

            stopwatch.Stop();
            _logger.Info(
                $"Vignettes generees en {stopwatch.Elapsed.TotalSeconds:F2} s ({finalLayout.SheetCount} feuille(s), {finalLayout.ValidFrameCount}/{finalLayout.Count} image(s), intervalle {finalLayout.IntervalSeconds:0.##} s) : {finalLayout.Directory}");

            return finalLayout;
        }
        catch (OperationCanceledException)
        {
            _logger.Info($"Generation des vignettes annulee : {layout.Directory}");
            CleanupSpriteFiles(layout.Directory);
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error($"Echec de generation des vignettes ({media.Path})", ex);
            CleanupSpriteFiles(layout.Directory);
            throw;
        }
    }

    private bool TryLoadValidCache(SpriteSet expectedLayout, out SpriteSet? cachedLayout)
    {
        cachedLayout = null;
        string metaPath = Path.Combine(expectedLayout.Directory, "meta.json");
        if (!File.Exists(metaPath))
        {
            return false;
        }

        try
        {
            string json = File.ReadAllText(metaPath);
            SpriteMetaJson? meta = JsonSerializer.Deserialize<SpriteMetaJson>(json, JsonOptions);
            if (meta is null
                || meta.Version < CurrentMetaVersion
                || !meta.Complete
                || meta.Count <= 0
                || meta.Cols <= 0
                || meta.Rows <= 0
                || meta.ThumbWidth != expectedLayout.ThumbWidth
                || meta.ThumbHeight != expectedLayout.ThumbHeight
                || meta.FrameTimestamps is null
                || meta.FrameTimestamps.Count == 0)
            {
                return false;
            }

            int validFrames = meta.ValidFrameCount > 0 ? meta.ValidFrameCount : meta.Count;
            int requiredFrameCells = Math.Min(meta.Count, validFrames);
            int expectedSheets = meta.SheetCount > 0
                ? meta.SheetCount
                : Math.Max(1, (int)Math.Ceiling(requiredFrameCells / (double)(meta.Cols * meta.Rows)));

            for (int i = 0; i < expectedSheets; i++)
            {
                string sheetPath = GetSheetPath(expectedLayout.Directory, i);
                var fileInfo = new FileInfo(sheetPath);
                if (!fileInfo.Exists || fileInfo.Length == 0)
                {
                    return false;
                }
            }

            cachedLayout = new SpriteSet(
                Directory: expectedLayout.Directory,
                IntervalSeconds: meta.Interval > 0 ? meta.Interval : expectedLayout.IntervalSeconds,
                ThumbWidth: meta.ThumbWidth,
                ThumbHeight: meta.ThumbHeight,
                Columns: meta.Cols,
                Rows: meta.Rows,
                Count: meta.Count,
                SheetCount: expectedSheets,
                ValidFrameCount: validFrames,
                FrameTimestamps: meta.FrameTimestamps);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn($"meta.json invalide dans {expectedLayout.Directory} : {ex.Message}");
            return false;
        }
    }

    private Task<FfmpegPassStats> GenerateSpritesWithFallbackAsync(
        MediaInfo media,
        SpriteSet layout,
        bool lowPriority,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        return RunSpritesPassAsync(media, layout, lowPriority, progress, ct);
    }

    private async Task<FfmpegPassStats> RunSpritesPassAsync(
        MediaInfo media,
        SpriteSet layout,
        bool lowPriority,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        SheetsReset?.Invoke(this, new ThumbnailSheetsResetEventArgs(layout.Directory));

        bool usedSkipNoKey = media.Duration.TotalSeconds > SkipFrameNoKeyThresholdSeconds;
        FfmpegPassStats pass1 = await RunFfmpegPassAsync(
            media, layout, lowPriority, useCopyTs: false, allowSkipNoKey: true, progress, ct).ConfigureAwait(false);

        if (ShouldRunRepairPass(media, layout, pass1, usedSkipNoKey, out string reason))
        {
            string fallbackDesc = usedSkipNoKey ? "sans -skip_frame nokey" : "avec -copyts";
            _logger.Warn(
                $"Anomalie detectee lors de l'extraction des vignettes ({Path.GetFileName(media.Path)}) : {reason}. Relance {fallbackDesc}.");
            SheetsReset?.Invoke(this, new ThumbnailSheetsResetEventArgs(layout.Directory));

            FfmpegPassStats pass2 = await RunFfmpegPassAsync(
                media,
                layout,
                lowPriority,
                useCopyTs: !usedSkipNoKey,
                allowSkipNoKey: false,
                progress,
                ct).ConfigureAwait(false);

            if (pass2.ExitCode == 0 && pass2.SheetsProduced > 0 && pass2.DecodedFrames > 0)
            {
                return pass2;
            }

            if (pass1.ExitCode == 0 && pass1.SheetsProduced > 0 && pass1.DecodedFrames > 0 && !pass1.HasNonMonotonicPts)
            {
                return pass1;
            }

            string tail = !string.IsNullOrWhiteSpace(pass2.StderrTail) ? pass2.StderrTail : pass1.StderrTail;
            throw new InvalidOperationException(
                $"FFmpeg a echoue lors de la passe de correction (code {pass2.ExitCode}) pour les vignettes. Dernieres lignes stderr : {tail}");
        }

        return pass1;
    }

    private static bool ShouldRunRepairPass(
        MediaInfo media,
        SpriteSet layout,
        FfmpegPassStats pass,
        bool usedSkipNoKey,
        out string reason)
    {
        if (pass.ExitCode != 0 || pass.SheetsProduced == 0 || pass.DecodedFrames == 0)
        {
            reason = $"echec FFmpeg (code {pass.ExitCode}, {pass.SheetsProduced} feuille(s), {pass.DecodedFrames} image(s))";
            return true;
        }

        if (pass.HasNonMonotonicPts)
        {
            reason = "horodatages PTS non monotones (reinitialisation ou coupure)";
            return true;
        }

        if (double.IsFinite(pass.FirstPtsSeconds) && pass.FirstPtsSeconds < -0.25)
        {
            reason = $"premier PTS negatif ({pass.FirstPtsSeconds:F2}s)";
            return true;
        }

        double totalSeconds = Math.Max(0.1, media.Duration.TotalSeconds);
        double effectiveVideoDuration = media.VideoDuration > TimeSpan.Zero
            ? Math.Min(totalSeconds, media.VideoDuration.TotalSeconds)
            : totalSeconds;

        if (!media.HasAudio
            && effectiveVideoDuration >= 4.0
            && double.IsFinite(pass.FirstPtsSeconds)
            && pass.FirstPtsSeconds > Math.Max(1.0, effectiveVideoDuration * 0.08))
        {
            reason = $"decalage initial sans piste audio ({pass.FirstPtsSeconds:F2}s)";
            return true;
        }

        if (!usedSkipNoKey
            && effectiveVideoDuration >= 4.0
            && pass.LastPtsSeconds < effectiveVideoDuration * 0.78
            && pass.DecodedFrames < layout.Count * 0.75)
        {
            reason = $"couverture incomplete ({pass.LastPtsSeconds:F1}s / {effectiveVideoDuration:F1}s)";
            return true;
        }

        if (usedSkipNoKey
            && effectiveVideoDuration >= 10.0
            && pass.DecodedFrames < 3
            && pass.LastPtsSeconds < effectiveVideoDuration * 0.45)
        {
            reason = $"extraction nokey interrompue ({pass.DecodedFrames} keyframe(s), {pass.LastPtsSeconds:F1}s / {effectiveVideoDuration:F1}s)";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private async Task<FfmpegPassStats> RunFfmpegPassAsync(
        MediaInfo media,
        SpriteSet layout,
        bool lowPriority,
        bool useCopyTs,
        bool allowSkipNoKey,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        PrepareEmptyDirectory(layout.Directory);

        string[] args = BuildFfmpegArguments(media, layout, lowPriority, useCopyTs, allowSkipNoKey);
        var stderrLines = new Queue<string>(MaxStderrLines + 1);
        object stderrLock = new();
        double totalSeconds = Math.Max(0.1, media.Duration.TotalSeconds);
        double totalMicros = totalSeconds * 1_000_000.0;
        double startOffsetSeconds = useCopyTs && double.IsFinite(media.StartTime.TotalSeconds)
            ? media.StartTime.TotalSeconds
            : 0.0;
        long startOffsetMicros = (long)Math.Round(startOffsetSeconds * 1_000_000.0);

        int decodedFrames = 0;
        int nonBlackFrames = 0;
        int trailingBlackFrames = 0;
        double firstPtsSeconds = double.NaN;
        double lastPtsSeconds = 0.0;
        bool hasNonMonotonicPts = false;
        var frameTimestamps = new List<double>(layout.Count + 8);
        object timestampsLock = new();
        bool loggedNonMonotonic = false;

        double[] SnapshotTimestamps()
        {
            lock (timestampsLock)
            {
                return frameTimestamps.ToArray();
            }
        }

        int emittedSheets = 0;
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task pollingTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
            try
            {
                while (await timer.WaitForNextTickAsync(pollCts.Token).ConfigureAwait(false))
                {
                    while (!ct.IsCancellationRequested && File.Exists(GetSheetPath(layout.Directory, emittedSheets + 1)))
                    {
                        SheetReady?.Invoke(this, new ThumbnailSheetReadyEventArgs(layout.Directory, emittedSheets, SnapshotTimestamps()));
                        emittedSheets++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Fin normale du sondage a l'arret du processus FFmpeg.
            }
        }, CancellationToken.None);

        void HandleStdoutLine(string line)
        {
            if (!line.StartsWith("out_time_us=", StringComparison.Ordinal))
            {
                return;
            }

            string raw = line.Substring("out_time_us=".Length).Trim();
            if (raw.Equals("N/A", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us))
            {
                // Ignorer les valeurs gonflees du filtre tile tant qu'aucune progression showinfo n'a besoin de bornage.
                if (decodedFrames == 0)
                {
                    long normalizedUs = Math.Max(0L, us - startOffsetMicros);
                    double fraction = Math.Clamp(normalizedUs / totalMicros, 0.0, 0.99);
                    progress?.Report(fraction);
                }
            }
        }

        bool loggedOutOfRange = false;

        void HandleStderrLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            if (line.Contains("Parsed_showinfo", StringComparison.Ordinal))
            {
                if (TryParseShowInfoFrame(line, out double ptsTime, out bool isSolidBlack))
                {
                    int currentCount = Interlocked.Increment(ref decodedFrames);
                    double relativePts = ptsTime - startOffsetSeconds;

                    if ((relativePts < -0.05 || relativePts > totalSeconds + 0.05) && !loggedOutOfRange)
                    {
                        loggedOutOfRange = true;
                        _logger.Warn($"PTS hors plage detecte lors de la generation des vignettes ({Path.GetFileName(media.Path)} : {relativePts:F3}s, duree={totalSeconds:F3}s).");
                    }

                    lock (timestampsLock)
                    {
                        if (frameTimestamps.Count == 0)
                        {
                            firstPtsSeconds = relativePts;
                        }
                        else
                        {
                            double prevPts = frameTimestamps[^1];
                            if (relativePts < prevPts - 0.05)
                            {
                                hasNonMonotonicPts = true;
                            }

                            if (relativePts < prevPts && !loggedNonMonotonic)
                            {
                                loggedNonMonotonic = true;
                                _logger.Warn($"PTS non monotone detecte lors de la generation des vignettes ({Path.GetFileName(media.Path)} : {relativePts:F3}s < {prevPts:F3}s).");
                            }
                        }

                        frameTimestamps.Add(relativePts);
                        lastPtsSeconds = relativePts;
                    }

                    if (isSolidBlack)
                    {
                        Interlocked.Increment(ref trailingBlackFrames);
                    }
                    else
                    {
                        Interlocked.Increment(ref nonBlackFrames);
                        Interlocked.Exchange(ref trailingBlackFrames, 0);
                    }

                    double frameFraction = layout.Count > 0 ? currentCount / (double)layout.Count : 0.0;
                    double clampedProgressPts = Math.Clamp(relativePts, 0.0, totalSeconds);
                    double timeFraction = clampedProgressPts > 0 ? clampedProgressPts / totalSeconds : frameFraction;
                    double fraction = Math.Clamp(Math.Max(frameFraction, timeFraction), 0.0, 0.99);
                    progress?.Report(fraction);
                }

                return;
            }

            lock (stderrLock)
            {
                if (stderrLines.Count >= MaxStderrLines)
                {
                    stderrLines.Dequeue();
                }

                stderrLines.Enqueue(line);
            }
        }

        int exitCode = -1;
        try
        {
            Command command = Cli.Wrap(_ffmpegPath)
                .WithArguments(args)
                .WithValidation(CommandResultValidation.None);

            await foreach (CommandEvent cmdEvent in command.ListenAsync(
                Encoding.UTF8,
                Encoding.UTF8,
                ct,
                CancellationToken.None).ConfigureAwait(false))
            {
                switch (cmdEvent)
                {
                    case StartedCommandEvent started:
                        if (lowPriority)
                        {
                            ExportService.TrySetBelowNormalPriority(started.ProcessId);
                        }
                        break;

                    case StandardOutputCommandEvent stdOut:
                        HandleStdoutLine(stdOut.Text);
                        break;

                    case StandardErrorCommandEvent stdErr:
                        HandleStderrLine(stdErr.Text);
                        break;

                    case ExitedCommandEvent exited:
                        exitCode = exited.ExitCode;
                        break;
                }
            }
        }
        finally
        {
            await pollCts.CancelAsync().ConfigureAwait(false);
            await pollingTask.ConfigureAwait(false);
        }

        int finalSheetCount = 0;
        while (File.Exists(GetSheetPath(layout.Directory, finalSheetCount)))
        {
            finalSheetCount++;
        }

        double[] finalTimestampsSnapshot = SnapshotTimestamps();

        if (exitCode == 0 && !ct.IsCancellationRequested)
        {
            for (int i = emittedSheets; i < finalSheetCount; i++)
            {
                SheetReady?.Invoke(this, new ThumbnailSheetReadyEventArgs(layout.Directory, i, finalTimestampsSnapshot));
            }
        }

        string stderrTail;
        lock (stderrLock)
        {
            stderrTail = string.Join(" | ", stderrLines);
        }

        double finalFirstPts;
        double finalLastPts;
        bool finalNonMonotonic;
        lock (timestampsLock)
        {
            finalFirstPts = firstPtsSeconds;
            finalLastPts = lastPtsSeconds;
            finalNonMonotonic = hasNonMonotonicPts;
        }

        return new FfmpegPassStats(
            ExitCode: exitCode,
            SheetsProduced: finalSheetCount,
            DecodedFrames: Volatile.Read(ref decodedFrames),
            NonBlackFrames: Volatile.Read(ref nonBlackFrames),
            TrailingBlackFrames: Volatile.Read(ref trailingBlackFrames),
            FirstPtsSeconds: finalFirstPts,
            LastPtsSeconds: finalLastPts,
            HasNonMonotonicPts: finalNonMonotonic,
            FrameTimestamps: finalTimestampsSnapshot,
            StderrTail: stderrTail);
    }

    private static bool TryParseShowInfoFrame(string line, out double ptsTime, out bool isSolidBlack)
    {
        ptsTime = 0.0;
        isSolidBlack = false;

        int meanMarkerIndex = line.IndexOf("mean:[", StringComparison.Ordinal);
        if (meanMarkerIndex < 0)
        {
            return false;
        }

        int ptsIdx = line.IndexOf("pts_time:", StringComparison.Ordinal);
        if (ptsIdx >= 0)
        {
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
            }
        }

        if (!TryParseFirstBracketFloat(line.AsSpan(meanMarkerIndex + "mean:[".Length), out double meanY))
        {
            return false;
        }

        int stdevMarkerIndex = line.IndexOf("stdev:[", meanMarkerIndex, StringComparison.Ordinal);
        if (stdevMarkerIndex < 0)
        {
            return false;
        }

        if (!TryParseFirstBracketFloat(line.AsSpan(stdevMarkerIndex + "stdev:[".Length), out double stdevY))
        {
            return false;
        }

        isSolidBlack = meanY <= 18.0 && stdevY <= 2.0;
        return true;
    }

    private static bool TryParseFirstBracketFloat(ReadOnlySpan<char> span, out double value)
    {
        value = 0.0;
        span = span.TrimStart();
        int sepIdx = span.IndexOfAny(' ', ']', '\t');
        if (sepIdx <= 0)
        {
            return false;
        }

        return double.TryParse(span[..sepIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);
    }

    private static string[] BuildFfmpegArguments(
        MediaInfo media,
        SpriteSet layout,
        bool lowPriority,
        bool useCopyTs,
        bool allowSkipNoKey)
    {
        var args = new List<string>(24)
        {
            "-hide_banner",
            "-y",
            "-fflags",
            "+genpts+discardcorrupt",
            "-err_detect",
            "ignore_err"
        };

        if (allowSkipNoKey && media.Duration.TotalSeconds > SkipFrameNoKeyThresholdSeconds)
        {
            args.Add("-skip_frame");
            args.Add("nokey");
        }

        args.Add("-threads");
        args.Add(lowPriority ? "1" : "0");

        double startOffset = useCopyTs && double.IsFinite(media.StartTime.TotalSeconds)
            ? media.StartTime.TotalSeconds
            : 0.0;
        double effectiveFps = media.Fps > 0 && double.IsFinite(media.Fps) ? Math.Clamp(media.Fps, 1.0, 240.0) : 25.0;
        double halfTol = Math.Min(0.5 * layout.IntervalSeconds, 0.5 / effectiveFps);
        string halfTolExpr = halfTol.ToString("0.######", CultureInfo.InvariantCulture);
        string shiftedT = FormatShiftedTimeExpr(startOffset);
        string intervalExpr = layout.IntervalSeconds.ToString("0.######", CultureInfo.InvariantCulture);
        string selectExpr = $"if(isnan(t)\\,0\\,if(gte({shiftedT}\\,-0.05)*gte(max(0\\,floor(({shiftedT}+{halfTolExpr})/{intervalExpr}))\\,ld(0))\\,st(0\\,max(0\\,floor(({shiftedT}+{halfTolExpr})/{intervalExpr}))+1)*0+1\\,0))";
        string outputPattern = Path.Combine(layout.Directory, "sprite_%03d.jpg");

        if (useCopyTs)
        {
            args.Add("-copyts");
        }

        args.Add("-i");
        args.Add(media.Path);
        args.Add("-an");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-vf");
        args.Add($"select='{selectExpr}',scale={layout.ThumbWidth}:{layout.ThumbHeight},showinfo,tile={layout.Columns}x{layout.Rows}:color=0x22262E");
        args.Add("-q:v");
        args.Add("5");
        args.Add("-start_number");
        args.Add("0");
        args.Add("-progress");
        args.Add("pipe:1");
        args.Add("-nostats");
        args.Add(outputPattern);

        return args.ToArray();
    }

    internal static string FormatShiftedTimeExpr(double offsetSeconds)
    {
        if (Math.Abs(offsetSeconds) < 1e-6)
        {
            return "t";
        }

        string mag = Math.Abs(offsetSeconds).ToString("0.######", CultureInfo.InvariantCulture);
        return offsetSeconds > 0 ? $"(t-{mag})" : $"(t+{mag})";
    }

    private void PrepareEmptyDirectory(string directory)
    {
        CleanupSpriteFiles(directory);
        _cacheService.TouchCacheDirectory(directory);
    }

    private static async Task WriteMetadataAsync(MediaInfo media, SpriteSet layout, CancellationToken ct)
    {
        var meta = new SpriteMetaJson
        {
            Version = CurrentMetaVersion,
            Interval = layout.IntervalSeconds,
            ThumbWidth = layout.ThumbWidth,
            ThumbHeight = layout.ThumbHeight,
            Cols = layout.Columns,
            Rows = layout.Rows,
            Count = layout.Count,
            SheetCount = layout.SheetCount,
            ValidFrameCount = layout.ValidFrameCount > 0 ? layout.ValidFrameCount : layout.Count,
            Duration = media.Duration.TotalSeconds,
            Complete = true,
            FrameTimestamps = layout.FrameTimestamps?.ToList()
        };

        string metaPath = Path.Combine(layout.Directory, "meta.json");
        string json = JsonSerializer.Serialize(meta, JsonOptions);
        await File.WriteAllTextAsync(metaPath, json, ct).ConfigureAwait(false);
    }

    private static string GetSheetPath(string directory, int index)
        => Path.Combine(directory, $"sprite_{index:D3}.jpg");

    private void CleanupSpriteFiles(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(directory, "sprite_*.jpg"))
            {
                File.Delete(file);
            }

            string metaPath = Path.Combine(directory, "meta.json");
            if (File.Exists(metaPath))
            {
                File.Delete(metaPath);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"Impossible de nettoyer les vignettes incompletes dans {directory} : {ex.Message}");
        }
    }
}
