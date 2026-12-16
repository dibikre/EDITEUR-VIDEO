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
