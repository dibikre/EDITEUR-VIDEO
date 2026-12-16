using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CliWrap;
using VideoSplitter.Models;

namespace VideoSplitter.Services;

public interface IHoverThumbnailService : IDisposable
{
    Bitmap? TryGetCachedFrame(MediaInfo media, TimeSpan time);
    Task<Bitmap?> GetExactFrameAsync(MediaInfo media, TimeSpan time, CancellationToken ct);
    Task ExtractExactFramesSequentialAsync(
        MediaInfo media,
        IReadOnlyList<TimeSpan> times,
        Action<TimeSpan, Bitmap>? onFrameReady,
        CancellationToken ct);
    void Invalidate(string? mediaPath);
}

public sealed class HoverThumbnailService : IHoverThumbnailService
{
    private const int HoverThumbWidth = 240;
    private const int MaxCacheEntries = 512;
    private const double DefaultPreSeekSeconds = 15.0;
    private const double WidePreSeekSeconds = 35.0;
    private static readonly TimeSpan ExtractTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct HoverCacheKey(string NormalizedPath, long FrameBucket);

    private sealed class VideoSeekProfile
    {
        public readonly object Sync = new();
        public bool NeedWidePreSeek;
        public bool UseNormalizedOutputSeek;
        public double CustomPreSeekSeconds = DefaultPreSeekSeconds;
        public bool LoggedAnomaly;
    }

    private sealed class CacheNode
    {
        public HoverCacheKey Key { get; }
        public Bitmap Bitmap { get; }

        public CacheNode(HoverCacheKey key, Bitmap bitmap)
        {
            Key = key;
            Bitmap = bitmap;
        }
    }

    private readonly IAppLogger _logger;
    private readonly string _ffmpegPath;
    private readonly object _cacheLock = new();
    private readonly Dictionary<HoverCacheKey, LinkedListNode<CacheNode>> _cacheMap = new(MaxCacheEntries);
    private readonly LinkedList<CacheNode> _lruList = new();
    private readonly ConcurrentDictionary<string, VideoSeekProfile> _seekProfiles = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public HoverThumbnailService(IAppLogger logger)
    {
        _logger = logger;
        _ffmpegPath = Path.Combine(AppContext.BaseDirectory, "Assets", "ffmpeg", "ffmpeg.exe");
    }

    public Bitmap? TryGetCachedFrame(MediaInfo media, TimeSpan time)
    {
        if (_disposed || string.IsNullOrWhiteSpace(media.Path))
        {
            return null;
        }

        HoverCacheKey key = BuildKey(media, time);
        lock (_cacheLock)
        {
            if (_disposed || !_cacheMap.TryGetValue(key, out LinkedListNode<CacheNode>? node))
            {
                return null;
            }

            _lruList.Remove(node);
            _lruList.AddFirst(node);
            return node.Value.Bitmap;
        }
    }

    public async Task<Bitmap?> GetExactFrameAsync(MediaInfo media, TimeSpan time, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested || string.IsNullOrWhiteSpace(media.Path) || !File.Exists(_ffmpegPath))
        {
            return null;
        }

        if (TryGetCachedFrame(media, time) is { } cached)
        {
            return cached;
        }

        return await ExtractAndCacheFrameAsync(media, time, overwriteCache: false, ct).ConfigureAwait(false);
    }

    private async Task<Bitmap?> ExtractAndCacheFrameAsync(
        MediaInfo media,
        TimeSpan time,
        bool overwriteCache,
        CancellationToken ct)
    {
        double fps = GetEffectiveFps(media);
        double frameStep = 1.0 / fps;
        double halfFrame = 0.5 * frameStep;
        double frameTolerance = Math.Max(0.22, 2.5 * frameStep);

        double requestedSec = Math.Max(0.0, time.TotalSeconds);
        double baseDuration = Math.Max(0.0, media.Duration.TotalSeconds);
        double effectiveMaxSec = media.VideoDuration > TimeSpan.Zero
            && media.VideoDuration.TotalSeconds < baseDuration - 0.25
            && requestedSec <= baseDuration + 0.25
            ? Math.Max(0.0, media.VideoDuration.TotalSeconds)
            : Math.Max(requestedSec, baseDuration);

        double clampedTarget = Math.Clamp(requestedSec, 0.0, effectiveMaxSec);
        double safeTarget = effectiveMaxSec > 0.35 && clampedTarget > effectiveMaxSec - 0.12
            ? Math.Max(0.0, effectiveMaxSec - 0.12)
            : clampedTarget;

        double startOffset = double.IsFinite(media.StartTime.TotalSeconds) ? media.StartTime.TotalSeconds : 0.0;
        double videoStartOffset = media.VideoStartTime != default && double.IsFinite(media.VideoStartTime.TotalSeconds)
            ? media.VideoStartTime.TotalSeconds
            : startOffset;
        double videoStartRel = Math.Max(0.0, videoStartOffset - startOffset);
        double effectiveTarget = videoStartRel > 0.05 && safeTarget < videoStartRel
            ? videoStartRel
            : safeTarget;

        double targetInMedia = Math.Max(0.0, effectiveTarget - halfFrame);
        int thumbHeight = ComputeHoverThumbHeight(media);

        string normalizedPath = NormalizePath(media.Path);
        VideoSeekProfile profile = _seekProfiles.GetOrAdd(normalizedPath, _ => new VideoSeekProfile());
        bool needWidePreSeek;
        bool useNormalizedOutputSeek;
        double preSeekMargin;
        lock (profile.Sync)
        {
            needWidePreSeek = profile.NeedWidePreSeek;
            useNormalizedOutputSeek = profile.UseNormalizedOutputSeek;
            preSeekMargin = profile.CustomPreSeekSeconds;
        }

        bool isMpegStream = IsMpegTransportOrProgramStream(media.Path);
        byte[]? fallbackBytes = null;
        double fallbackError = double.MaxValue;

        void ConsiderFallback(byte[]? bytes, double? pts)
        {
            if (bytes is null)
            {
                return;
            }

            double err = pts.HasValue ? Math.Abs(pts.Value - effectiveTarget) : double.MaxValue - 1.0;
            if (fallbackBytes is null || err < fallbackError)
            {
                fallbackBytes = bytes;
                fallbackError = err;
            }
        }

        try
        {
            // Passe 0 : seek direct rapide avec -copyts (sauf flux MPEG-TS/PS ou profil deja marque).
            if (!useNormalizedOutputSeek && !needWidePreSeek && !isMpegStream)
            {
                string[] tier0Args = BuildDirectSingleFrameArgs(media.Path, targetInMedia, thumbHeight);
                (byte[]? bytes0, double? pts0) = await TryCaptureSingleFrameAsync(
                    tier0Args, startOffset, subtractStartOffset: true, ExtractTimeout, ct).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                ConsiderFallback(bytes0, pts0);

                if (bytes0 is not null && pts0.HasValue && Math.Abs(pts0.Value - effectiveTarget) <= frameTolerance)
                {
                    return DecodeAndStore(media, time, bytes0, overwriteCache);
                }
            }

            // Passe 1 : pre-seek elargi (-ss target - marge) + select='gte(t, absTarget)' avec -copyts.
            if (!useNormalizedOutputSeek)
            {
                double preSeek = Math.Max(0.0, effectiveTarget - preSeekMargin);
                double absTarget = startOffset + targetInMedia;
                string[] tier1Args = BuildWidePreSeekSingleFrameArgs(media.Path, preSeek, absTarget, thumbHeight);
                (byte[]? bytes1, double? pts1) = await TryCaptureSingleFrameAsync(
                    tier1Args, startOffset, subtractStartOffset: true, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                ConsiderFallback(bytes1, pts1);

                if (bytes1 is not null && pts1.HasValue && Math.Abs(pts1.Value - effectiveTarget) <= frameTolerance)
                {
                    MarkWidePreSeek(profile, media.Path, preSeekMargin);
                    return DecodeAndStore(media, time, bytes1, overwriteCache);
                }

                // Si le GOP depasse 15s (la premiere frame retournee est apres la cible), elargir encore le pre-seek.
                if (preSeek > 0.0
                    && preSeekMargin < WidePreSeekSeconds
                    && (!pts1.HasValue || pts1.Value > effectiveTarget + frameTolerance))
                {
                    double widerPreSeek = Math.Max(0.0, effectiveTarget - WidePreSeekSeconds);
                    string[] tier1WideArgs = BuildWidePreSeekSingleFrameArgs(media.Path, widerPreSeek, absTarget, thumbHeight);
                    (byte[]? bytes1Wide, double? pts1Wide) = await TryCaptureSingleFrameAsync(
                        tier1WideArgs, startOffset, subtractStartOffset: true, TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);

                    ct.ThrowIfCancellationRequested();
                    ConsiderFallback(bytes1Wide, pts1Wide);

                    if (bytes1Wide is not null && pts1Wide.HasValue && Math.Abs(pts1Wide.Value - effectiveTarget) <= frameTolerance)
                    {
                        MarkWidePreSeek(profile, media.Path, WidePreSeekSeconds);
                        return DecodeAndStore(media, time, bytes1Wide, overwriteCache);
                    }
                }
            }

            // Passe 2 : mode normalise sans -copyts (corrige resets PTS, index casses, durees tronquees).
            string[] tier2Args = BuildNormalizedSingleFrameArgs(media.Path, targetInMedia, thumbHeight);
            TimeSpan tier2Timeout = TimeSpan.FromSeconds(Math.Clamp(12.0 + (effectiveTarget * 0.15), 15.0, 30.0));
            (byte[]? bytes2, double? pts2) = await TryCaptureSingleFrameAsync(
                tier2Args, startOffset: 0.0, subtractStartOffset: false, tier2Timeout, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            ConsiderFallback(bytes2, pts2);

            if (bytes2 is not null)
            {
                if (!useNormalizedOutputSeek && pts2.HasValue && Math.Abs(pts2.Value - effectiveTarget) <= Math.Max(0.5, frameTolerance))
                {
                    MarkNormalizedMode(profile, media.Path, effectiveTarget);
                }

                return DecodeAndStore(media, time, bytes2, overwriteCache);
            }

            if (fallbackBytes is not null)
            {
                return DecodeAndStore(media, time, fallbackBytes, overwriteCache);
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return fallbackBytes is not null ? DecodeAndStore(media, time, fallbackBytes, overwriteCache) : null;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Image exacte au survol indisponible ({Path.GetFileName(media.Path)} @ {clampedTarget:F2}s) : {ex.Message}");
            return fallbackBytes is not null ? DecodeAndStore(media, time, fallbackBytes, overwriteCache) : null;
        }
    }

    private Bitmap? DecodeAndStore(MediaInfo media, TimeSpan time, byte[] jpegBytes, bool overwriteCache)
    {
        try
        {
            using var decodeStream = new MemoryStream(jpegBytes, writable: false);
            var bitmap = new Bitmap(decodeStream);
            return StoreInCache(BuildKey(media, time), bitmap, overwriteCache);
        }
        catch
        {
            return null;
        }
    }

    private async Task<(byte[]? JpegBytes, double? RelativePts)> TryCaptureSingleFrameAsync(
        string[] args,
        double startOffset,
        bool subtractStartOffset,
        TimeSpan timeout,
        CancellationToken ct)
    {
        double? capturedPts = null;
        object ptsLock = new();

        void HandleStderr(string line)
        {
            if (!line.Contains("Parsed_showinfo", StringComparison.Ordinal)
                || !line.Contains("mean:[", StringComparison.Ordinal))
            {
                return;
            }

            if (TryParseShowInfoPtsTime(line, out double rawPts))
            {
                double relPts = subtractStartOffset ? (rawPts - startOffset) : rawPts;
                lock (ptsLock)
                {
                    if (!capturedPts.HasValue)
                    {
                        capturedPts = relPts;
                    }
                }
            }
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            using var outputStream = new MemoryStream(8192);
            CommandResult result = await Cli.Wrap(_ffmpegPath)
                .WithArguments(args)
                .WithValidation(CommandResultValidation.None)
                .WithStandardOutputPipe(PipeTarget.ToStream(outputStream))
                .WithStandardErrorPipe(PipeTarget.ToDelegate(HandleStderr))
                .ExecuteAsync(timeoutCts.Token, CancellationToken.None)
                .ConfigureAwait(false);

            if (result.ExitCode != 0 || outputStream.Length < 4)
            {
                return (null, null);
            }

            byte[] bytes = outputStream.ToArray();
            if (bytes[0] != 0xFF || bytes[1] != 0xD8)
            {
                return (null, null);
            }

            double? ptsSnapshot;
            lock (ptsLock)
            {
                ptsSnapshot = capturedPts;
            }

            return (bytes, ptsSnapshot);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    private void MarkWidePreSeek(VideoSeekProfile profile, string mediaPath, double marginSeconds)
    {
        bool shouldLog = false;
        lock (profile.Sync)
        {
            if (!profile.NeedWidePreSeek || marginSeconds > profile.CustomPreSeekSeconds)
            {
                profile.NeedWidePreSeek = true;
                profile.CustomPreSeekSeconds = Math.Max(profile.CustomPreSeekSeconds, marginSeconds);
                if (!profile.LoggedAnomaly)
                {
                    profile.LoggedAnomaly = true;
                    shouldLog = true;
                }
            }
        }

        if (shouldLog)
        {
            _logger.Warn($"Profil survol adapte pour {Path.GetFileName(mediaPath)} : pre-seek elargi ({marginSeconds:F0}s) active.");
        }
    }

    private void MarkNormalizedMode(VideoSeekProfile profile, string mediaPath, double targetSeconds)
    {
        bool shouldLog = false;
        lock (profile.Sync)
        {
            if (!profile.UseNormalizedOutputSeek)
            {
                profile.UseNormalizedOutputSeek = true;
                shouldLog = true;
            }
        }

        if (shouldLog)
        {
            _logger.Warn($"Anomalie de seek detectee pour {Path.GetFileName(mediaPath)} @ {targetSeconds:F2}s : bascule en mode normalise sans -copyts.");
        }
    }

    public async Task ExtractExactFramesSequentialAsync(
        MediaInfo media,
        IReadOnlyList<TimeSpan> times,
        Action<TimeSpan, Bitmap>? onFrameReady,
        CancellationToken ct)
    {
        if (_disposed
            || ct.IsCancellationRequested
            || times.Count == 0
            || string.IsNullOrWhiteSpace(media.Path)
            || !File.Exists(_ffmpegPath))
        {
            return;
        }

        double fps = GetEffectiveFps(media);
        double baseDuration = Math.Max(0.0, media.Duration.TotalSeconds);
        double maxRequestedSec = baseDuration;
        for (int i = 0; i < times.Count; i++)
        {
            if (times[i].TotalSeconds > maxRequestedSec)
            {
                maxRequestedSec = times[i].TotalSeconds;
            }
        }

        double effectiveMaxSec = media.VideoDuration > TimeSpan.Zero
            && media.VideoDuration.TotalSeconds < baseDuration - 0.25
            && maxRequestedSec <= baseDuration + 0.25
            ? Math.Max(0.0, media.VideoDuration.TotalSeconds)
            : maxRequestedSec;
        double maxSafeSec = effectiveMaxSec > 0.35 ? Math.Max(0.0, effectiveMaxSec - 0.12) : effectiveMaxSec;

        var uniqueByKey = new Dictionary<HoverCacheKey, (TimeSpan Time, double ClampedSec)>();
        for (int i = 0; i < times.Count; i++)
        {
            TimeSpan t = times[i];
            if (TryGetCachedFrame(media, t) is not null)
            {
                continue;
            }

            HoverCacheKey key = BuildKey(media, t);
            if (!uniqueByKey.ContainsKey(key))
            {
                double clampedSec = Math.Clamp(t.TotalSeconds, 0.0, maxSafeSec);
                uniqueByKey[key] = (t, clampedSec);
            }
        }

        if (uniqueByKey.Count == 0)
        {
            return;
        }

        var ordered = new List<SequentialFrameTarget>(uniqueByKey.Count);
        foreach (KeyValuePair<HoverCacheKey, (TimeSpan Time, double ClampedSec)> kv in uniqueByKey)
        {
            ordered.Add(new SequentialFrameTarget(kv.Value.ClampedSec, [(kv.Key, kv.Value.Time)]));
        }

        ordered.Sort((a, b) => a.ClampedSec.CompareTo(b.ClampedSec));

        string normalizedPath = NormalizePath(media.Path);
        bool useNormalizedMode = false;
        if (_seekProfiles.TryGetValue(normalizedPath, out VideoSeekProfile? profile))
        {
            lock (profile.Sync)
            {
                useNormalizedMode = profile.UseNormalizedOutputSeek;
            }
        }

        double totalSpan = ordered[^1].ClampedSec - ordered[0].ClampedSec;
        double avgSpacing = ordered.Count > 1 ? totalSpan / (ordered.Count - 1) : totalSpan;
        if (useNormalizedMode || totalSpan > 12.0 || avgSpacing >= 1.5 || ordered.Count <= 3)
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = useNormalizedMode ? 2 : 4,
                CancellationToken = ct
            };

            await Parallel.ForEachAsync(ordered, parallelOptions, async (target, token) =>
            {
                if (_disposed || token.IsCancellationRequested || target.Keys.Count == 0)
                {
                    return;
                }

                TimeSpan reqTime = target.Keys[0].Time;
                Bitmap? bmp = await GetExactFrameAsync(media, reqTime, token).ConfigureAwait(false);
                if (bmp is not null && onFrameReady is not null && !token.IsCancellationRequested && !_disposed)
                {
                    onFrameReady(reqTime, bmp);
                }
            }).ConfigureAwait(false);

            return;
        }

        const int maxBatchSize = 64;
        for (int offset = 0; offset < ordered.Count; offset += maxBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(maxBatchSize, ordered.Count - offset);
            List<SequentialFrameTarget> batch = ordered.GetRange(offset, count);
            await RunSequentialBatchAsync(media, batch, fps, onFrameReady, ct).ConfigureAwait(false);
        }
    }

    private async Task RunSequentialBatchAsync(
        MediaInfo media,
        List<SequentialFrameTarget> batch,
        double fps,
        Action<TimeSpan, Bitmap>? onFrameReady,
        CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested || batch.Count == 0)
        {
            return;
        }

        string normalizedPath = NormalizePath(media.Path);
        VideoSeekProfile profile = _seekProfiles.GetOrAdd(normalizedPath, _ => new VideoSeekProfile());
        double preSeekMargin;
        lock (profile.Sync)
        {
            preSeekMargin = Math.Max(DefaultPreSeekSeconds, profile.CustomPreSeekSeconds);
        }

        double minTarget = batch[0].ClampedSec;
        double maxTarget = batch[^1].ClampedSec;
        double preSeek = minTarget <= preSeekMargin ? 0.0 : Math.Max(0.0, minTarget - preSeekMargin);
        double spanEstimate = Math.Max(1.0, maxTarget - preSeek);
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(15.0 + (spanEstimate * 0.25), 25.0, 180.0));

        double startOffset = double.IsFinite(media.StartTime.TotalSeconds) ? media.StartTime.TotalSeconds : 0.0;
        string[] args = BuildSequentialBatchArgs(media, batch, preSeek, fps);
        int frameOrdinal = 0;

        var showInfoPts = new List<double>(batch.Count);
        object ptsLock = new();
        bool hasNonMonotonic = false;

        void HandleStderr(string line)
        {
            if (!line.Contains("Parsed_showinfo", StringComparison.Ordinal)
                || !line.Contains("mean:[", StringComparison.Ordinal))
            {
                return;
            }

            if (TryParseShowInfoPtsTime(line, out double rawPts))
            {
                double relPts = rawPts - startOffset;
                lock (ptsLock)
                {
                    if (showInfoPts.Count > 0 && relPts < showInfoPts[^1] - 0.05)
                    {
                        hasNonMonotonic = true;
                    }

                    showInfoPts.Add(relPts);
                }
            }
        }

        using var mjpegPipe = new MjpegPipeStream(jpegBytes =>
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                return;
            }

            int idx = Interlocked.Increment(ref frameOrdinal) - 1;
            if (idx < 0 || idx >= batch.Count)
            {
                return;
            }

            SequentialFrameTarget target = batch[idx];
            Bitmap? primaryStored = null;
            for (int k = 0; k < target.Keys.Count; k++)
            {
                try
                {
                    using var decodeStream = new MemoryStream(jpegBytes, writable: false);
                    var bmp = new Bitmap(decodeStream);
                    Bitmap stored = StoreInCache(target.Keys[k].Key, bmp);
                    if (k == 0)
                    {
                        primaryStored = stored;
                    }
                }
                catch
                {
                    // Ignorer une image invalide.
                }
            }

            if (primaryStored is not null && onFrameReady is not null && !ct.IsCancellationRequested)
            {
                onFrameReady(target.Keys[0].Time, primaryStored);
            }
        });

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            CommandResult result = await Cli.Wrap(_ffmpegPath)
                .WithArguments(args)
                .WithValidation(CommandResultValidation.None)
                .WithStandardOutputPipe(PipeTarget.ToStream(mjpegPipe))
                .WithStandardErrorPipe(PipeTarget.ToDelegate(HandleStderr))
                .ExecuteAsync(timeoutCts.Token, CancellationToken.None)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            int receivedCount = Volatile.Read(ref frameOrdinal);
            if (result.ExitCode != 0 && receivedCount == 0)
            {
                _logger.Warn($"Capture sequentielle timeline code {result.ExitCode} ({Path.GetFileName(media.Path)})");
            }

            double[] ptsSnapshot;
            bool ptsNonMonotonic;
            lock (ptsLock)
            {
                ptsSnapshot = showInfoPts.ToArray();
                ptsNonMonotonic = hasNonMonotonic;
            }

            double batchTolerance = Math.Max(0.45, 3.0 / fps);
            var repairTargets = new List<TimeSpan>();
            bool ptsMismatch = receivedCount < batch.Count || ptsSnapshot.Length < receivedCount || ptsNonMonotonic;

            for (int i = 0; i < batch.Count; i++)
            {
                bool missing = i >= receivedCount;
                bool drifted = !missing && (i >= ptsSnapshot.Length || Math.Abs(ptsSnapshot[i] - batch[i].ClampedSec) > batchTolerance);
                if (missing || drifted || ptsNonMonotonic)
                {
                    if (batch[i].Keys.Count > 0)
                    {
                        repairTargets.Add(batch[i].Keys[0].Time);
                    }
                }
            }

            if (repairTargets.Count > 0)
            {
                if (ptsNonMonotonic || repairTargets.Count >= Math.Max(2, batch.Count / 2))
                {
                    MarkNormalizedMode(profile, media.Path, minTarget);
                }
                else if (ptsMismatch)
                {
                    _logger.Warn($"Reparation de {repairTargets.Count}/{batch.Count} vignette(s) exacte(s) desynchronisee(s) ({Path.GetFileName(media.Path)}).");
                }

                var repairOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = 2,
                    CancellationToken = ct
                };

                await Parallel.ForEachAsync(repairTargets, repairOptions, async (reqTime, token) =>
                {
                    if (_disposed || token.IsCancellationRequested)
                    {
                        return;
                    }

                    Bitmap? repaired = await ExtractAndCacheFrameAsync(media, reqTime, overwriteCache: true, token).ConfigureAwait(false);
                    if (repaired is not null && onFrameReady is not null && !token.IsCancellationRequested && !_disposed)
                    {
                        onFrameReady(reqTime, repaired);
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.Warn($"Delai depasse lors de la capture sequentielle ({Path.GetFileName(media.Path)})");
        }
        catch (Exception ex)
        {
            _logger.Warn($"Echec de capture sequentielle ({Path.GetFileName(media.Path)}) : {ex.Message}");
        }
    }

    public void Invalidate(string? mediaPath)
    {
        if (_disposed)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            _seekProfiles.Clear();
        }
        else
        {
            _seekProfiles.TryRemove(NormalizePath(mediaPath), out _);
        }

        List<Bitmap>? toDispose = null;
        lock (_cacheLock)
        {
            if (_disposed || _cacheMap.Count == 0)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                toDispose = new List<Bitmap>(_lruList.Count);
                foreach (CacheNode node in _lruList)
                {
                    toDispose.Add(node.Bitmap);
                }

                _lruList.Clear();
                _cacheMap.Clear();
            }
            else
            {
                string normalized = NormalizePath(mediaPath);
                LinkedListNode<CacheNode>? current = _lruList.First;
                while (current is not null)
                {
                    LinkedListNode<CacheNode>? next = current.Next;
                    if (string.Equals(current.Value.Key.NormalizedPath, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        _lruList.Remove(current);
                        _cacheMap.Remove(current.Value.Key);
                        toDispose ??= [];
                        toDispose.Add(current.Value.Bitmap);
                    }

                    current = next;
                }
            }
        }

        DisposeBitmapsOnUiThread(toDispose);
    }

    private Bitmap StoreInCache(HoverCacheKey key, Bitmap bitmap, bool overwrite = false)
    {
        List<Bitmap>? evicted = null;
        lock (_cacheLock)
        {
            if (_disposed)
            {
                bitmap.Dispose();
                return bitmap;
            }

            if (_cacheMap.TryGetValue(key, out LinkedListNode<CacheNode>? existing))
            {
                _lruList.Remove(existing);
                if (overwrite)
                {
                    evicted ??= [];
                    evicted.Add(existing.Value.Bitmap);
                    var replacement = new LinkedListNode<CacheNode>(new CacheNode(key, bitmap));
                    _lruList.AddFirst(replacement);
                    _cacheMap[key] = replacement;
                }
                else
                {
                    _lruList.AddFirst(existing);
                    bitmap.Dispose();
                    return existing.Value.Bitmap;
                }
            }
            else
            {
                var node = new LinkedListNode<CacheNode>(new CacheNode(key, bitmap));
                _lruList.AddFirst(node);
                _cacheMap[key] = node;

                while (_lruList.Count > MaxCacheEntries && _lruList.Last is { } last)
                {
                    _lruList.RemoveLast();
                    _cacheMap.Remove(last.Value.Key);
                    evicted ??= [];
                    evicted.Add(last.Value.Bitmap);
                }
            }
        }

        DisposeBitmapsOnUiThread(evicted);
        return bitmap;
    }

    private static HoverCacheKey BuildKey(MediaInfo media, TimeSpan time)
    {
        double fps = GetEffectiveFps(media);
        double bucketRate = Math.Clamp(fps, 1.0, 60.0);
        double safeSec = Math.Max(0.0, time.TotalSeconds);
        long bucket = (long)Math.Round(safeSec * bucketRate);
        return new HoverCacheKey(NormalizePath(media.Path), bucket);
    }

    private static double GetEffectiveFps(MediaInfo media)
        => media.Fps > 0 && double.IsFinite(media.Fps) ? Math.Clamp(media.Fps, 1.0, 240.0) : 30.0;

    private static int ComputeHoverThumbHeight(MediaInfo media)
    {
        int rawHeight = media.Width > 0 && media.Height > 0
            ? (int)Math.Round(HoverThumbWidth * (double)media.Height / media.Width)
            : 135;
        return Math.Max(2, rawHeight % 2 == 0 ? rawHeight : rawHeight + 1);
    }

    private static string[] BuildDirectSingleFrameArgs(string mediaPath, double seekSec, int thumbHeight)
    {
        string ssText = seekSec.ToString("0.###", CultureInfo.InvariantCulture);
        return
        [
            "-hide_banner",
            "-y",
            "-fflags", "+genpts+discardcorrupt",
            "-err_detect", "ignore_err",
            "-threads", "2",
            "-ss", ssText,
            "-copyts",
            "-i", mediaPath,
            "-an",
            "-sn",
            "-dn",
            "-vf", $"scale={HoverThumbWidth}:{thumbHeight},showinfo",
            "-vsync", "0",
            "-frames:v", "1",
            "-q:v", "3",
            "-f", "image2pipe",
            "-vcodec", "mjpeg",
            "pipe:1"
        ];
    }

    private static string[] BuildWidePreSeekSingleFrameArgs(
        string mediaPath,
        double preSeekSec,
        double absTargetSec,
        int thumbHeight)
    {
        var args = new List<string>(28)
        {
            "-hide_banner",
            "-y",
            "-fflags", "+genpts+discardcorrupt",
            "-err_detect", "ignore_err",
            "-threads", "2"
        };

        if (preSeekSec > 0.0)
        {
            args.Add("-ss");
            args.Add(preSeekSec.ToString("0.###", CultureInfo.InvariantCulture));
        }

        string absTargetText = absTargetSec.ToString("0.####", CultureInfo.InvariantCulture);
        args.Add("-copyts");
        args.Add("-i");
        args.Add(mediaPath);
        args.Add("-an");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-vf");
        args.Add($"select='gte(t\\,{absTargetText})',scale={HoverThumbWidth}:{thumbHeight},showinfo");
        args.Add("-vsync");
        args.Add("0");
        args.Add("-frames:v");
        args.Add("1");
        args.Add("-q:v");
        args.Add("3");
        args.Add("-f");
        args.Add("image2pipe");
        args.Add("-vcodec");
        args.Add("mjpeg");
        args.Add("pipe:1");

        return args.ToArray();
    }

    private static string[] BuildNormalizedSingleFrameArgs(string mediaPath, double targetSec, int thumbHeight)
    {
        string targetText = Math.Max(0.0, targetSec).ToString("0.####", CultureInfo.InvariantCulture);
        return
        [
            "-hide_banner",
            "-y",
            "-fflags", "+genpts+discardcorrupt",
            "-err_detect", "ignore_err",
            "-threads", "2",
            "-i", mediaPath,
            "-an",
            "-sn",
            "-dn",
            "-vf", $"select='gte(t\\,{targetText})',scale={HoverThumbWidth}:{thumbHeight},showinfo",
            "-vsync", "0",
            "-frames:v", "1",
            "-q:v", "3",
            "-f", "image2pipe",
            "-vcodec", "mjpeg",
            "pipe:1"
        ];
    }

    private static string[] BuildSequentialBatchArgs(
        MediaInfo media,
        List<SequentialFrameTarget> batch,
        double preSeek,
        double fps)
    {
        int thumbHeight = ComputeHoverThumbHeight(media);

        var args = new List<string>(24)
        {
            "-hide_banner",
            "-y",
            "-fflags", "+genpts+discardcorrupt",
            "-err_detect", "ignore_err",
            "-threads", "2"
        };

        double halfFrame = 0.5 / fps;
        double startOffset = double.IsFinite(media.StartTime.TotalSeconds) ? media.StartTime.TotalSeconds : 0.0;
        string shiftedT = ThumbnailService.FormatShiftedTimeExpr(startOffset);
        string expr = "0";
        for (int i = batch.Count - 1; i >= 0; i--)
        {
            double tVal = Math.Max(0.0, batch[i].ClampedSec - halfFrame);
            string tText = tVal.ToString("0.####", CultureInfo.InvariantCulture);
            expr = $"if(eq(ld(0)\\,{i})\\,if(gte({shiftedT}\\,{tText})\\,st(0\\,{i + 1})*0+1\\,0)\\,{expr})";
        }

        string selectExpr = $"if(isnan(t)\\,0\\,{expr})";

        if (preSeek > 0.0)
        {
            args.Add("-ss");
            args.Add(preSeek.ToString("0.###", CultureInfo.InvariantCulture));
        }

        args.Add("-copyts");
        args.Add("-i");
        args.Add(media.Path);
        args.Add("-an");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-vf");
        args.Add($"select='{selectExpr}',scale={HoverThumbWidth}:{thumbHeight},showinfo");
        args.Add("-vsync");
        args.Add("0");
        args.Add("-frames:v");
        args.Add(batch.Count.ToString(CultureInfo.InvariantCulture));
        args.Add("-q:v");
        args.Add("3");
        args.Add("-f");
        args.Add("image2pipe");
        args.Add("-vcodec");
        args.Add("mjpeg");
        args.Add("pipe:1");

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

        return double.TryParse(ptsSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out ptsTime)
            && double.IsFinite(ptsTime);
    }

    private sealed class SequentialFrameTarget
    {
        public double ClampedSec { get; }
        public List<(HoverCacheKey Key, TimeSpan Time)> Keys { get; }

        public SequentialFrameTarget(double clampedSec, List<(HoverCacheKey Key, TimeSpan Time)> keys)
        {
            ClampedSec = clampedSec;
            Keys = keys;
        }
    }

    private sealed class MjpegPipeStream : Stream
    {
        private readonly Action<byte[]> _onFrame;
        private byte[] _buffer = new byte[65536];
        private int _length;
        private int _soiIndex = -1;

        public MjpegPipeStream(Action<byte[]> onFrame)
        {
            _onFrame = onFrame;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
            {
                return;
            }

            EnsureCapacity(_length + count);
            Buffer.BlockCopy(buffer, offset, _buffer, _length, count);
            _length += count;
            ExtractCompleteFrames();
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled(cancellationToken);
            }

            if (buffer.Length > 0)
            {
                EnsureCapacity(_length + buffer.Length);
                buffer.Span.CopyTo(_buffer.AsSpan(_length));
                _length += buffer.Length;
                ExtractCompleteFrames();
            }

            return ValueTask.CompletedTask;
        }

        private void EnsureCapacity(int required)
        {
            if (required <= _buffer.Length)
            {
                return;
            }

            int nextSize = _buffer.Length * 2;
            while (nextSize < required)
            {
                nextSize *= 2;
            }

            Array.Resize(ref _buffer, nextSize);
        }

        private void ExtractCompleteFrames()
        {
            while (true)
            {
                if (_soiIndex < 0)
                {
                    _soiIndex = FindMarker(_buffer, 0, _length, 0xD8);
                    if (_soiIndex < 0)
                    {
                        if (_length > 1)
                        {
                            _buffer[0] = _buffer[_length - 1];
                            _length = 1;
                        }

                        return;
                    }

                    if (_soiIndex > 0)
                    {
                        int remaining = _length - _soiIndex;
                        Buffer.BlockCopy(_buffer, _soiIndex, _buffer, 0, remaining);
                        _length = remaining;
                        _soiIndex = 0;
                    }
                }

                int eoiIndex = FindMarker(_buffer, _soiIndex + 2, _length, 0xD9);
                if (eoiIndex < 0)
                {
                    return;
                }

                int frameLen = eoiIndex + 2 - _soiIndex;
                var frameBytes = new byte[frameLen];
                Buffer.BlockCopy(_buffer, _soiIndex, frameBytes, 0, frameLen);

                int tailStart = eoiIndex + 2;
                int tailLen = _length - tailStart;
                if (tailLen > 0)
                {
                    Buffer.BlockCopy(_buffer, tailStart, _buffer, 0, tailLen);
                }

                _length = tailLen;
                _soiIndex = -1;

                _onFrame(frameBytes);
            }
        }

        private static int FindMarker(byte[] data, int start, int length, byte secondByte)
        {
            int limit = length - 1;
            for (int i = start; i < limit; i++)
            {
                if (data[i] == 0xFF && data[i + 1] == secondByte)
                {
                    return i;
                }
            }

            return -1;
        }
    }

    private static bool IsMpegTransportOrProgramStream(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".ts", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m2ts", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mts", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".vob", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static void DisposeBitmapsOnUiThread(List<Bitmap>? bitmaps)
    {
        if (bitmaps is null || bitmaps.Count == 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            foreach (Bitmap bmp in bitmaps)
            {
                bmp.Dispose();
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _seekProfiles.Clear();
        List<Bitmap>? toDispose = null;
        lock (_cacheLock)
        {
            if (_lruList.Count > 0)
            {
                toDispose = new List<Bitmap>(_lruList.Count);
                foreach (CacheNode node in _lruList)
                {
                    toDispose.Add(node.Bitmap);
                }

                _lruList.Clear();
                _cacheMap.Clear();
            }
        }

        if (toDispose is not null)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                foreach (Bitmap bmp in toDispose)
                {
                    bmp.Dispose();
                }
            }
            else
            {
                DisposeBitmapsOnUiThread(toDispose);
            }
        }
    }
}
