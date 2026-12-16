using VideoSplitter.Models;

namespace VideoSplitter.Services;

public readonly record struct ThumbnailSheetReadyEventArgs(
    string CacheDirectory,
    int SheetIndex,
    IReadOnlyList<double>? FrameTimestamps = null);

public readonly record struct ThumbnailSheetsResetEventArgs(string CacheDirectory);

public interface IThumbnailService
{
    event EventHandler<ThumbnailSheetReadyEventArgs>? SheetReady;
    event EventHandler<ThumbnailSheetsResetEventArgs>? SheetsReset;

    SpriteSet ComputeLayout(MediaInfo media);
    bool TryGetCachedLayout(MediaInfo media, out SpriteSet? cachedLayout);
    Task<SpriteSet> GetOrCreateAsync(
        MediaInfo media,
        IProgress<double>? progress,
        CancellationToken ct,
        bool lowPriority = false);
}

