using VideoSplitter.Models;

namespace VideoSplitter.Services;

public interface IThumbnailPreloadService : IDisposable
{
    bool TryGetReadyStore(MediaInfo media, out ThumbnailStore? store);

    Task<ThumbnailStore> AcquireForActiveAsync(
        MediaInfo media,
        Action<ThumbnailStore> onStoreAvailable,
        IProgress<double>? progress,
        CancellationToken ct);

    void NotifyActiveVideoDetached(string? mediaPath);

    void UpdateCompilationQueue(IReadOnlyList<MediaInfo> videos, string? activeMediaPath);

    void SetExportInProgress(bool isExporting);

    void Invalidate(string mediaPath);
}
