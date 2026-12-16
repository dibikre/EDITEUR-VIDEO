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
    private const int MaxCacheEntries = 256;
    private static readonly TimeSpan ExtractTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct HoverCacheKey(string NormalizedPath, long FrameBucket);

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

        double fps = GetEffectiveFps(media);
        double totalSeconds = Math.Max(0.0, media.Duration.TotalSeconds);
        double clampedTarget = Math.Clamp(time.TotalSeconds, 0.0, totalSeconds);
        double halfFrame = 0.5 / fps;
        double seekSec = Math.Max(0.0, clampedTarget - halfFrame);

        if (totalSeconds > 0.35 && seekSec > totalSeconds - 0.12)
        {
            seekSec = Math.Max(0.0, totalSeconds - 0.12);
        }

        string[] args = BuildSingleFrameArgs(media, seekSec, halfFrame);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ExtractTimeout);

            using var outputStream = new MemoryStream(8192);
            CommandResult result = await Cli.Wrap(_ffmpegPath)
                .WithArguments(args)
                .WithValidation(CommandResultValidation.None)
                .WithStandardOutputPipe(PipeTarget.ToStream(outputStream))
                .ExecuteAsync(timeoutCts.Token, CancellationToken.None)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            if (result.ExitCode != 0 || outputStream.Length < 4)
            {
                return null;
            }

            byte[] bytes = outputStream.ToArray();
            if (bytes[0] != 0xFF || bytes[1] != 0xD8)
            {
                return null;
            }

            using var decodeStream = new MemoryStream(bytes, writable: false);
            var bitmap = new Bitmap(decodeStream);
            return StoreInCache(BuildKey(media, time), bitmap);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Image exacte au survol indisponible ({Path.GetFileName(media.Path)} @ {clampedTarget:F2}s) : {ex.Message}");
            return null;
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
        double totalSeconds = Math.Max(0.0, media.Duration.TotalSeconds);
        long maxSafeFrame = totalSeconds > 0.0
            ? Math.Max(0L, (long)Math.Floor(Math.Max(0.0, totalSeconds - (1.5 / fps)) * fps))
            : 0L;

        var uniqueByKey = new Dictionary<HoverCacheKey, (TimeSpan Time, double ClampedSec, long FrameIndex)>();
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
                double clampedSec = Math.Clamp(t.TotalSeconds, 0.0, totalSeconds);
                long rawFrame = (long)Math.Round(clampedSec * fps);
                long frameIdx = Math.Clamp(rawFrame, 0L, maxSafeFrame);
                uniqueByKey[key] = (t, clampedSec, frameIdx);
            }
        }

        if (uniqueByKey.Count == 0)
        {
            return;
        }

        var ordered = new List<(HoverCacheKey Key, TimeSpan Time, double ClampedSec, long FrameIndex)>(uniqueByKey.Count);
        foreach (KeyValuePair<HoverCacheKey, (TimeSpan Time, double ClampedSec, long FrameIndex)> kv in uniqueByKey)
        {
            ordered.Add((kv.Key, kv.Value.Time, kv.Value.ClampedSec, kv.Value.FrameIndex));
        }

        ordered.Sort((a, b) => a.ClampedSec.CompareTo(b.ClampedSec));

        // Regrouper les cibles partageant exactement la meme frame decodee en mode CFR.
        var groupedTargets = new List<SequentialFrameTarget>(ordered.Count);
        if (!media.IsVariableFrameRate)
        {
            for (int i = 0; i < ordered.Count; i++)
            {
                var item = ordered[i];
                if (groupedTargets.Count > 0 && groupedTargets[^1].FrameIndex == item.FrameIndex)
                {
                    groupedTargets[^1].Keys.Add((item.Key, item.Time));
                }
                else
                {
                    groupedTargets.Add(new SequentialFrameTarget(
                        item.ClampedSec,
                        item.FrameIndex,
                        [(item.Key, item.Time)]));
                }
            }
        }
        else
        {
            for (int i = 0; i < ordered.Count; i++)
            {
                var item = ordered[i];
                groupedTargets.Add(new SequentialFrameTarget(
                    item.ClampedSec,
                    item.FrameIndex,
                    [(item.Key, item.Time)]));
            }
        }

        int maxBatchSize = media.IsVariableFrameRate ? 32 : 96;
        for (int offset = 0; offset < groupedTargets.Count; offset += maxBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(maxBatchSize, groupedTargets.Count - offset);
            List<SequentialFrameTarget> batch = groupedTargets.GetRange(offset, count);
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

        double minTarget = batch[0].ClampedSec;
        double maxTarget = batch[^1].ClampedSec;
        bool sequentialFromStart = maxTarget <= 900.0 || (minTarget <= 120.0 && maxTarget <= 1200.0);
        double preSeek = sequentialFromStart ? 0.0 : Math.Max(0.0, minTarget - 12.0);
        double spanEstimate = Math.Max(1.0, maxTarget - preSeek);
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(15.0 + (spanEstimate * 0.25), 25.0, 180.0));

        string[] args = BuildSequentialBatchArgs(media, batch, preSeek, fps);
        int frameOrdinal = 0;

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
                .ExecuteAsync(timeoutCts.Token, CancellationToken.None)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            if (result.ExitCode != 0 && frameOrdinal == 0)
            {
                _logger.Warn($"Capture sequentielle timeline code {result.ExitCode} ({Path.GetFileName(media.Path)})");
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

    private Bitmap StoreInCache(HoverCacheKey key, Bitmap bitmap)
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
                _lruList.AddFirst(existing);
                bitmap.Dispose();
                return existing.Value.Bitmap;
            }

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

        DisposeBitmapsOnUiThread(evicted);
        return bitmap;
    }

    private static HoverCacheKey BuildKey(MediaInfo media, TimeSpan time)
    {
        double fps = GetEffectiveFps(media);
        double bucketRate = Math.Clamp(fps, 1.0, 60.0);
        double clampedSec = Math.Clamp(time.TotalSeconds, 0.0, Math.Max(0.0, media.Duration.TotalSeconds));
        long bucket = (long)Math.Round(clampedSec * bucketRate);
        return new HoverCacheKey(NormalizePath(media.Path), bucket);
    }

    private static double GetEffectiveFps(MediaInfo media)
        => media.Fps > 0 && double.IsFinite(media.Fps) ? Math.Clamp(media.Fps, 1.0, 240.0) : 30.0;

    private static string[] BuildSingleFrameArgs(MediaInfo media, double seekSec, double halfFrame)
    {
        bool isMpegStream = IsMpegTransportOrProgramStream(media.Path);
        int rawHeight = media.Width > 0 && media.Height > 0
            ? (int)Math.Round(HoverThumbWidth * (double)media.Height / media.Width)
            : 135;
        int thumbHeight = Math.Max(2, rawHeight % 2 == 0 ? rawHeight : rawHeight + 1);

        var args = new List<string>(24)
        {
            "-hide_banner",
            "-y",
            "-fflags", "+genpts+discardcorrupt",
            "-err_detect", "ignore_err",
            "-threads", "2"
        };

        if (isMpegStream)
        {
            double preSeek = Math.Max(0.0, seekSec - 3.0);
            double startOffset = double.IsFinite(media.StartTime.TotalSeconds) ? media.StartTime.TotalSeconds : 0.0;
            double absTarget = startOffset + seekSec;
            string preSeekText = preSeek.ToString("0.###", CultureInfo.InvariantCulture);
            string absTargetText = absTarget.ToString("0.####", CultureInfo.InvariantCulture);

            args.Add("-ss");
            args.Add(preSeekText);
            args.Add("-copyts");
            args.Add("-i");
            args.Add(media.Path);
            args.Add("-an");
            args.Add("-sn");
            args.Add("-dn");
            args.Add("-vf");
            args.Add($"select='gte(t\\,{absTargetText})',scale={HoverThumbWidth}:{thumbHeight}");
        }
        else
        {
            string ssText = seekSec.ToString("0.###", CultureInfo.InvariantCulture);
            args.Add("-ss");
            args.Add(ssText);
            args.Add("-copyts");
            args.Add("-i");
            args.Add(media.Path);
            args.Add("-an");
            args.Add("-sn");
            args.Add("-dn");
            args.Add("-vf");
            args.Add($"scale={HoverThumbWidth}:{thumbHeight}");
        }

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

    private static string[] BuildSequentialBatchArgs(
        MediaInfo media,
        List<SequentialFrameTarget> batch,
        double preSeek,
        double fps)
    {
        int rawHeight = media.Width > 0 && media.Height > 0
            ? (int)Math.Round(HoverThumbWidth * (double)media.Height / media.Width)
            : 135;
        int thumbHeight = Math.Max(2, rawHeight % 2 == 0 ? rawHeight : rawHeight + 1);

        var args = new List<string>(24)
        {
            "-hide_banner",
            "-y",
            "-fflags", "+genpts+discardcorrupt",
            "-err_detect", "ignore_err",
            "-threads", "2"
        };

        string selectExpr;
        if (preSeek <= 0.0 && !media.IsVariableFrameRate)
        {
            selectExpr = string.Join('+', batch.Select(t => $"eq(n\\,{t.FrameIndex})"));
        }
        else
        {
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

            selectExpr = $"if(isnan(t)\\,0\\,{expr})";
        }

        if (preSeek > 0.0)
        {
            args.Add("-ss");
            args.Add(preSeek.ToString("0.###", CultureInfo.InvariantCulture));
            args.Add("-copyts");
        }

        args.Add("-i");
        args.Add(media.Path);
        args.Add("-an");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-vf");
        args.Add($"select='{selectExpr}',scale={HoverThumbWidth}:{thumbHeight}");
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

    private sealed class SequentialFrameTarget
    {
        public double ClampedSec { get; }
        public long FrameIndex { get; }
        public List<(HoverCacheKey Key, TimeSpan Time)> Keys { get; }

        public SequentialFrameTarget(double clampedSec, long frameIndex, List<(HoverCacheKey Key, TimeSpan Time)> keys)
        {
            ClampedSec = clampedSec;
            FrameIndex = frameIndex;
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
