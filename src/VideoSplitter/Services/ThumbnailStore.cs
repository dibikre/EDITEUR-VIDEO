using System.IO;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using VideoSplitter.Models;

namespace VideoSplitter.Services;

public sealed class ThumbnailStore : IThumbnailProvider
{
    private readonly IThumbnailService _thumbnailService;
    private readonly IAppLogger _logger;
    private readonly object _sheetsLock = new();
    private readonly SemaphoreSlim _decodeSemaphore = new(1, 1);

    private SpriteSet _layout;
    private Bitmap?[] _sheets;
    private long[] _sheetBytes;
    private int _loadedSheetCount;
    private long _totalMemoryBytes;
    private int _sheetGeneration;
    private int _lastIndex = -1;
    private CroppedBitmap? _lastCrop;
    private bool _timestampsMonotonic = true;
    private bool _disposed;

    public SpriteSet Layout => Volatile.Read(ref _layout);
    public bool IsReady => Volatile.Read(ref _loadedSheetCount) > 0;
    public int LoadedSheetCount => Volatile.Read(ref _loadedSheetCount);
    public long EstimatedMemoryBytes => Volatile.Read(ref _totalMemoryBytes);

    public bool AreAllSheetsLoaded
    {
        get
        {
            SpriteSet layout = Layout;
            return !_disposed && layout.SheetCount > 0 && Volatile.Read(ref _loadedSheetCount) >= layout.SheetCount;
        }
    }

    public event EventHandler? ThumbnailsChanged;

    public ThumbnailStore(SpriteSet layout, IThumbnailService thumbnailService, IAppLogger logger)
    {
        _layout = layout;
        _timestampsMonotonic = IsMonotonicNonDecreasing(layout.FrameTimestamps, GetValidLimit(layout));
        _thumbnailService = thumbnailService;
        _logger = logger;
        int initialCount = Math.Max(1, layout.SheetCount);
        _sheets = new Bitmap?[initialCount];
        _sheetBytes = new long[initialCount];

        _thumbnailService.SheetReady += OnSheetReady;
        _thumbnailService.SheetsReset += OnSheetsReset;
    }

    public void UpdateLayout(SpriteSet finalLayout, bool reloadMissingOrUpdated = true)
    {
        _ = UpdateLayoutAsync(finalLayout, reloadMissingOrUpdated, isBackground: false, CancellationToken.None);
    }

    public async Task UpdateLayoutAsync(
        SpriteSet finalLayout,
        bool reloadMissingOrUpdated = true,
        bool isBackground = false,
        CancellationToken ct = default)
    {
        if (_disposed || ct.IsCancellationRequested)
        {
            return;
        }

        int newLength = Math.Max(1, finalLayout.SheetCount);
        List<Bitmap>? toDispose = null;
        int gen;

        lock (_sheetsLock)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _layout, finalLayout);
            _timestampsMonotonic = IsMonotonicNonDecreasing(finalLayout.FrameTimestamps, GetValidLimit(finalLayout));

            if (_sheets.Length != newLength)
            {
                var resized = new Bitmap?[newLength];
                var resizedBytes = new long[newLength];
                int copyLen = Math.Min(_sheets.Length, newLength);
                for (int i = 0; i < copyLen; i++)
                {
                    resized[i] = _sheets[i];
                    resizedBytes[i] = _sheetBytes[i];
                }

                for (int i = newLength; i < _sheets.Length; i++)
                {
                    if (_sheets[i] is { } extra)
                    {
                        toDispose ??= [];
                        toDispose.Add(extra);
                    }
                }

                _sheets = resized;
                _sheetBytes = resizedBytes;

                int loaded = 0;
                long totalBytes = 0;
                for (int i = 0; i < _sheets.Length; i++)
                {
                    if (_sheets[i] is not null)
                    {
                        loaded++;
                        totalBytes += _sheetBytes[i];
                    }
                }

                Volatile.Write(ref _loadedSheetCount, loaded);
                Volatile.Write(ref _totalMemoryBytes, totalBytes);
            }

            _lastIndex = -1;
            _lastCrop = null;
            gen = Volatile.Read(ref _sheetGeneration);
        }

        DisposeOnUiThread(toDispose);
        RaiseThumbnailsChanged();

        if (reloadMissingOrUpdated)
        {
            for (int i = 0; i < newLength; i++)
            {
                if (_disposed || ct.IsCancellationRequested)
                {
                    break;
                }

                int idx = i;
                await LoadSheetAsync(idx, forceReload: false, expectedGeneration: gen, ct).ConfigureAwait(false);
                if (isBackground && i + 1 < newLength)
                {
                    await Task.Yield();
                }
            }
        }
    }

    private void OnSheetsReset(object? sender, ThumbnailSheetsResetEventArgs e)
    {
        if (_disposed || !string.Equals(e.CacheDirectory, Layout.Directory, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        List<Bitmap>? toDispose = null;
        lock (_sheetsLock)
        {
            if (_disposed)
            {
                return;
            }

            Interlocked.Increment(ref _sheetGeneration);

            for (int i = 0; i < _sheets.Length; i++)
            {
                if (_sheets[i] is { } existing)
                {
                    toDispose ??= [];
                    toDispose.Add(existing);
                    _sheets[i] = null;
                }

                _sheetBytes[i] = 0;
            }

            Volatile.Write(ref _loadedSheetCount, 0);
            Volatile.Write(ref _totalMemoryBytes, 0);
            _lastIndex = -1;
            _lastCrop = null;
        }

        DisposeOnUiThread(toDispose);
        RaiseThumbnailsChanged();
    }

    private void OnSheetReady(object? sender, ThumbnailSheetReadyEventArgs e)
    {
        if (_disposed || !string.Equals(e.CacheDirectory, Layout.Directory, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (e.FrameTimestamps is { Count: > 0 } liveTimestamps)
        {
            lock (_sheetsLock)
            {
                if (!_disposed)
                {
                    SpriteSet current = _layout;
                    int newCount = Math.Max(current.Count, liveTimestamps.Count);
                    SpriteSet updatedLayout = current with
                    {
                        Count = newCount,
                        ValidFrameCount = liveTimestamps.Count,
                        FrameTimestamps = liveTimestamps
                    };
                    Volatile.Write(ref _layout, updatedLayout);
                    _timestampsMonotonic = IsMonotonicNonDecreasing(liveTimestamps, Math.Min(GetValidLimit(updatedLayout), liveTimestamps.Count));
                }
            }
        }

        int gen = Volatile.Read(ref _sheetGeneration);
        int sheetIndex = e.SheetIndex;
        _ = Task.Run(() => LoadSheetAsync(sheetIndex, forceReload: false, expectedGeneration: gen, CancellationToken.None));
    }

    private async Task LoadSheetAsync(int sheetIndex, bool forceReload, int expectedGeneration, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested)
        {
            return;
        }

        await _decodeSemaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SpriteSet layout = Layout;
            lock (_sheetsLock)
            {
                if (_disposed
                    || ct.IsCancellationRequested
                    || expectedGeneration != Volatile.Read(ref _sheetGeneration)
                    || sheetIndex < 0
                    || sheetIndex >= _sheets.Length)
                {
                    return;
                }

                if (!forceReload && _sheets[sheetIndex] is not null)
                {
                    return;
                }
            }

            string path = Path.Combine(layout.Directory, $"sprite_{sheetIndex:D3}.jpg");
            if (!File.Exists(path))
            {
                return;
            }

            Bitmap? bitmap = null;
            Bitmap? previous = null;

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                bitmap = new Bitmap(stream);
                long estimatedBytes = Math.Max(0L, (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4L);

                lock (_sheetsLock)
                {
                    if (_disposed
                        || ct.IsCancellationRequested
                        || expectedGeneration != Volatile.Read(ref _sheetGeneration)
                        || sheetIndex < 0
                        || sheetIndex >= _sheets.Length)
                    {
                        bitmap.Dispose();
                        return;
                    }

                    previous = _sheets[sheetIndex];
                    long prevBytes = _sheetBytes[sheetIndex];
                    _sheets[sheetIndex] = bitmap;
                    _sheetBytes[sheetIndex] = estimatedBytes;

                    if (previous is null)
                    {
                        Interlocked.Increment(ref _loadedSheetCount);
                    }

                    Interlocked.Add(ref _totalMemoryBytes, estimatedBytes - prevBytes);
                    _lastIndex = -1;
                    _lastCrop = null;
                }

                if (previous is not null)
                {
                    DisposeOnUiThread([previous]);
                }

                RaiseThumbnailsChanged();
            }
            catch (Exception ex)
            {
                bitmap?.Dispose();
                _logger.Warn($"Impossible de charger la feuille de vignettes {path} : {ex.Message}");
            }
        }
        finally
        {
            _decodeSemaphore.Release();
        }
    }

    private void RaiseThumbnailsChanged()
    {
        if (_disposed || ThumbnailsChanged is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                ThumbnailsChanged?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    public int IndexForTime(TimeSpan time)
    {
        SpriteSet layout = Layout;
        if (layout.FrameTimestamps is not { Count: > 0 } timestamps)
        {
            return 0;
        }

        int validLimit = Math.Min(GetValidLimit(layout), timestamps.Count);
        if (validLimit <= 0)
        {
            return 0;
        }

        double targetSeconds = Math.Max(0.0, time.TotalSeconds);
        return FindNearestFrameIndex(timestamps, validLimit, targetSeconds, Volatile.Read(ref _timestampsMonotonic));
    }

    public bool TryGetTimestampForTime(TimeSpan time, out double frameSeconds)
    {
        frameSeconds = 0.0;
        SpriteSet layout = Layout;
        if (layout.FrameTimestamps is not { Count: > 0 } timestamps)
        {
            return false;
        }

        int validLimit = Math.Min(GetValidLimit(layout), timestamps.Count);
        if (validLimit <= 0)
        {
            return false;
        }

        int index = FindNearestFrameIndex(timestamps, validLimit, Math.Max(0.0, time.TotalSeconds), Volatile.Read(ref _timestampsMonotonic));
        frameSeconds = timestamps[Math.Clamp(index, 0, validLimit - 1)];
        return true;
    }

    internal static bool IsMonotonicNonDecreasing(IReadOnlyList<double>? timestamps, int count)
    {
        if (timestamps is null || count <= 1)
        {
            return true;
        }

        int limit = Math.Min(count, timestamps.Count);
        double prev = timestamps[0];
        for (int i = 1; i < limit; i++)
        {
            double cur = timestamps[i];
            if (cur < prev - 1e-6)
            {
                return false;
            }

            prev = cur;
        }

        return true;
    }

    internal static int FindNearestFrameIndex(IReadOnlyList<double> timestamps, int count, double targetSeconds)
        => FindNearestFrameIndex(timestamps, count, targetSeconds, IsMonotonicNonDecreasing(timestamps, count));

    internal static int FindNearestFrameIndex(IReadOnlyList<double> timestamps, int count, double targetSeconds, bool isMonotonic)
    {
        if (count <= 1)
        {
            return 0;
        }

        int limit = Math.Min(count, timestamps.Count);
        if (limit <= 1)
        {
            return 0;
        }

        if (!isMonotonic)
        {
            int bestIndex = 0;
            double bestDiff = Math.Abs(timestamps[0] - targetSeconds);
            for (int i = 1; i < limit; i++)
            {
                double diff = Math.Abs(timestamps[i] - targetSeconds);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIndex = i;
                }
            }

            return bestIndex;
        }

        if (targetSeconds <= timestamps[0])
        {
            return 0;
        }

        int last = limit - 1;
        if (targetSeconds >= timestamps[last])
        {
            return last;
        }

        int lo = 0;
        int hi = last;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            double midVal = timestamps[mid];
            if (midVal < targetSeconds)
            {
                lo = mid + 1;
            }
            else if (midVal > targetSeconds)
            {
                hi = mid - 1;
            }
            else
            {
                return mid;
            }
        }

        // lo > hi : timestamps[hi] < targetSeconds < timestamps[lo]
        int upper = Math.Clamp(lo, 0, last);
        int lower = Math.Clamp(hi, 0, last);
        return Math.Abs(targetSeconds - timestamps[lower]) <= Math.Abs(timestamps[upper] - targetSeconds)
            ? lower
            : upper;
    }

    public IImage? GetThumbnail(TimeSpan time)
    {
        SpriteSet layout = Layout;
        if (_disposed || layout.FrameTimestamps is not { Count: > 0 } timestamps)
        {
            return null;
        }

        int validLimit = Math.Min(GetValidLimit(layout), timestamps.Count);
        if (validLimit <= 0)
        {
            return null;
        }

        int index = Math.Clamp(
            FindNearestFrameIndex(timestamps, validLimit, Math.Max(0.0, time.TotalSeconds), Volatile.Read(ref _timestampsMonotonic)),
            0,
            validLimit - 1);

        if (index == _lastIndex && _lastCrop is not null)
        {
            return _lastCrop;
        }

        int perSheet = layout.Columns * layout.Rows;
        if (perSheet <= 0)
        {
            return null;
        }

        int sheetIndex = index / perSheet;
        Bitmap? sheet = GetSheetSnapshot(sheetIndex);
        if (sheet is null)
        {
            return null;
        }

        int cell = index % perSheet;
        int col = cell % layout.Columns;
        int row = cell / layout.Columns;

        int x = col * layout.ThumbWidth;
        int y = row * layout.ThumbHeight;
        if (x + layout.ThumbWidth > sheet.PixelSize.Width || y + layout.ThumbHeight > sheet.PixelSize.Height)
        {
            return null;
        }

        var crop = new CroppedBitmap(sheet, new PixelRect(x, y, layout.ThumbWidth, layout.ThumbHeight));
        _lastIndex = index;
        _lastCrop = crop;
        return crop;
    }

    public bool TryGetThumbnailTile(int index, out IImage? sheet, out Rect sourceRect)
    {
        sheet = null;
        sourceRect = default;

        SpriteSet layout = Layout;
        if (_disposed
            || layout.FrameTimestamps is not { Count: > 0 } timestamps
            || layout.Columns <= 0
            || layout.Rows <= 0)
        {
            return false;
        }

        int validLimit = Math.Min(GetValidLimit(layout), timestamps.Count);
        if (validLimit <= 0 || index < 0 || index >= validLimit)
        {
            return false;
        }

        int perSheet = layout.Columns * layout.Rows;
        int sheetIndex = index / perSheet;
        Bitmap? bitmap = GetSheetSnapshot(sheetIndex);
        if (bitmap is null)
        {
            return false;
        }

        int cell = index % perSheet;
        int col = cell % layout.Columns;
        int row = cell / layout.Columns;

        int x = col * layout.ThumbWidth;
        int y = row * layout.ThumbHeight;
        if (x + layout.ThumbWidth > bitmap.PixelSize.Width || y + layout.ThumbHeight > bitmap.PixelSize.Height)
        {
            return false;
        }

        sheet = bitmap;
        sourceRect = new Rect(x, y, layout.ThumbWidth, layout.ThumbHeight);
        return true;
    }

    private Bitmap? GetSheetSnapshot(int sheetIndex)
    {
        lock (_sheetsLock)
        {
            if (_disposed || sheetIndex < 0 || sheetIndex >= _sheets.Length)
            {
                return null;
            }

            return _sheets[sheetIndex];
        }
    }

    private static int GetValidLimit(SpriteSet layout)
        => layout.ValidFrameCount > 0 ? Math.Min(layout.ValidFrameCount, layout.Count) : layout.Count;

    private static void DisposeOnUiThread(List<Bitmap>? bitmaps)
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
        _thumbnailService.SheetReady -= OnSheetReady;
        _thumbnailService.SheetsReset -= OnSheetsReset;

        List<Bitmap>? toDispose = null;
        lock (_sheetsLock)
        {
            _lastCrop = null;
            for (int i = 0; i < _sheets.Length; i++)
            {
                if (_sheets[i] is { } sheet)
                {
                    toDispose ??= [];
                    toDispose.Add(sheet);
                    _sheets[i] = null;
                }

                _sheetBytes[i] = 0;
            }

            Volatile.Write(ref _loadedSheetCount, 0);
            Volatile.Write(ref _totalMemoryBytes, 0);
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
                DisposeOnUiThread(toDispose);
            }
        }
    }
}
