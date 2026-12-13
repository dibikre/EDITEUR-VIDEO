using System.IO;
using VideoSplitter.Models;

namespace VideoSplitter.Services;

public sealed class ThumbnailPreloadService : IThumbnailPreloadService
{
    private const long MaxRamBudgetBytes = 320L * 1024L * 1024L;
    private const int MaxRamCachedStores = 24;
    private const int BackgroundResumeDelayMs = 300;
    private const int BackgroundBetweenVideosDelayMs = 150;

    private sealed class CacheEntry
    {
        private readonly object _progressLock = new();
        private event Action<double>? _progressChanged;

        public MediaInfo Media { get; }
        public string NormalizedPath { get; }
        public string CacheDirectory { get; }
        public ThumbnailStore Store { get; }
        public bool IsComplete { get; set; }
        public bool BackgroundFailed { get; set; }
        public double LastProgress { get; private set; }
        public long LastAccessTick { get; set; }
        public CancellationTokenSource? GenerationCts { get; set; }
        public Task? GenerationTask { get; set; }

        public CacheEntry(MediaInfo media, string normalizedPath, string cacheDirectory, ThumbnailStore store)
        {
            Media = media;
            NormalizedPath = normalizedPath;
            CacheDirectory = cacheDirectory;
            Store = store;
            LastAccessTick = Environment.TickCount64;
        }

        public void SubscribeProgress(Action<double> handler, out double currentProgress)
        {
            lock (_progressLock)
            {
                _progressChanged += handler;
                currentProgress = LastProgress;
            }
        }

        public void UnsubscribeProgress(Action<double> handler)
        {
            lock (_progressLock)
            {
                _progressChanged -= handler;
            }
        }

        public void ReportProgress(double value)
        {
            Action<double>? snapshot;
            lock (_progressLock)
            {
                LastProgress = value;
                snapshot = _progressChanged;
            }

            snapshot?.Invoke(value);
        }
    }

    private readonly IThumbnailService _thumbnailService;
    private readonly IAppLogger _logger;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _wakeSignal = new(0);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedBackgroundKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MediaInfo> _compilationQueue = [];

    private string? _activeMediaPath;
    private bool _isActiveGenerating;
    private bool _isExportInProgress;
    private string? _backgroundRunningPath;
    private CancellationTokenSource? _backgroundJobCts;
    private Task? _backgroundJobTask;
    private bool _disposed;

    public ThumbnailPreloadService(IThumbnailService thumbnailService, IAppLogger logger)
    {
        _thumbnailService = thumbnailService;
        _logger = logger;
        CancellationToken disposeToken = _disposeCts.Token;
        _ = Task.Run(() => BackgroundPreloadLoopAsync(disposeToken));
    }

    public bool TryGetReadyStore(MediaInfo media, out ThumbnailStore? store)
    {
        store = null;
        if (_disposed || string.IsNullOrWhiteSpace(media.Path))
        {
            return false;
        }

        string key = NormalizePath(media.Path);
        lock (_lock)
        {
            if (_disposed || !_entries.TryGetValue(key, out CacheEntry? entry))
            {
                return false;
            }

            if (!entry.IsComplete || !entry.Store.AreAllSheetsLoaded)
            {
                return false;
            }

            _activeMediaPath = key;
            _isActiveGenerating = false;
            entry.LastAccessTick = Environment.TickCount64;
            store = entry.Store;
        }

        SignalWorker();
        return true;
    }

    public async Task<ThumbnailStore> AcquireForActiveAsync(
        MediaInfo media,
        Action<ThumbnailStore> onStoreAvailable,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        string key = NormalizePath(media.Path);
        SpriteSet layout = await Task.Run(() => _thumbnailService.ComputeLayout(media), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        CacheEntry entry;
        Task? waitBackgroundStopTask = null;
        bool needStartNewGeneration = false;
        CancellationTokenSource? newGenCts = null;
        Task? generationTask = null;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _activeMediaPath = key;

            if (_entries.TryGetValue(key, out CacheEntry? existing)
                && !string.Equals(existing.CacheDirectory, layout.Directory, StringComparison.OrdinalIgnoreCase))
            {
                RemoveEntryLocked(key);
                existing = null;
            }

            if (existing is { IsComplete: true } && existing.Store.AreAllSheetsLoaded)
            {
                existing.BackgroundFailed = false;
                existing.LastAccessTick = Environment.TickCount64;
                _isActiveGenerating = false;
                SignalWorker();
                onStoreAvailable(existing.Store);
                progress?.Report(1.0);
                _logger.Info($"Vignettes deja en memoire (instantane) : {Path.GetFileName(media.Path)}");
                return existing.Store;
            }

            _isActiveGenerating = true;
            _failedBackgroundKeys.Remove(key);

            if (existing is { GenerationTask: { IsCompleted: false } runningTask })
            {
                // Si cette video etait en cours de prechargement en arriere-plan, on l'adopte sans relancer FFmpeg.
                if (string.Equals(_backgroundRunningPath, key, StringComparison.OrdinalIgnoreCase))
                {
                    _backgroundRunningPath = null;
                    _backgroundJobCts = null;
                    _backgroundJobTask = null;
                }

                entry = existing;
                entry.BackgroundFailed = false;
                entry.LastAccessTick = Environment.TickCount64;
                generationTask = runningTask;
                _logger.Info($"Reprise du prechargement en cours pour la video active : {Path.GetFileName(media.Path)}");
            }
            else
            {
                // Annuler une eventuelle generation en arriere-plan d'une autre video pour laisser 100% des ressources a la video active.
                if (_backgroundJobCts is not null
                    && !string.Equals(_backgroundRunningPath, key, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        _backgroundJobCts.Cancel();
                    }
                    catch
                    {
                        // Ignorer si deja annule.
                    }

                    waitBackgroundStopTask = _backgroundJobTask;
                }

                if (existing is null)
                {
                    var store = new ThumbnailStore(layout, _thumbnailService, _logger);
                    entry = new CacheEntry(media, key, layout.Directory, store);
                    _entries[key] = entry;
                }
                else
                {
                    entry = existing;
                    entry.BackgroundFailed = false;
                    entry.LastAccessTick = Environment.TickCount64;
                }

                newGenCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                entry.GenerationCts = newGenCts;
                needStartNewGeneration = true;
            }
        }

        if (waitBackgroundStopTask is not null)
        {
            try
            {
                await waitBackgroundStopTask.ConfigureAwait(false);
            }
            catch
            {
                // L'annulation d'une tache d'arriere-plan est attendue.
            }
        }

        if (ct.IsCancellationRequested)
        {
            lock (_lock)
            {
                if (needStartNewGeneration && newGenCts is not null && ReferenceEquals(entry.GenerationCts, newGenCts))
                {
                    entry.GenerationCts = null;
                    newGenCts.Dispose();
                }

                if (string.Equals(_activeMediaPath, key, StringComparison.OrdinalIgnoreCase))
                {
                    _isActiveGenerating = false;
                }
            }

            SignalWorker();
            ct.ThrowIfCancellationRequested();
        }

        onStoreAvailable(entry.Store);

        if (needStartNewGeneration && newGenCts is not null)
        {
            Task createdTask = RunEntryGenerationAsync(entry, lowPriority: false, newGenCts);
            lock (_lock)
            {
                if (ReferenceEquals(entry.GenerationCts, newGenCts))
                {
                    entry.GenerationTask = createdTask;
                }
            }

            generationTask = createdTask;
        }

        Action<double>? progressForwarder = null;
        if (progress is not null)
        {
            progressForwarder = value => progress.Report(value);
            entry.SubscribeProgress(progressForwarder, out double initialProgress);
            if (initialProgress > 0.0)
            {
                progress.Report(initialProgress);
            }
        }

        try
        {
            if (generationTask is not null)
            {
                using CancellationTokenRegistration cancelReg = ct.Register(() =>
                {
                    CancellationTokenSource? activeCts;
                    lock (_lock)
                    {
                        activeCts = entry.GenerationCts;
                    }

                    if (activeCts is not null)
                    {
                        try
                        {
                            activeCts.Cancel();
                        }
                        catch
                        {
                            // Ignorer si deja dispose.
                        }
                    }
                });

                await generationTask.WaitAsync(ct).ConfigureAwait(false);
            }

            progress?.Report(1.0);
            return entry.Store;
        }
        finally
        {
            if (progressForwarder is not null)
            {
                entry.UnsubscribeProgress(progressForwarder);
            }

            lock (_lock)
            {
                if (string.Equals(_activeMediaPath, key, StringComparison.OrdinalIgnoreCase))
                {
                    _isActiveGenerating = false;
                }

                EnforceRamBudgetLocked(excludeKey: key);
            }

            SignalWorker();
        }
    }

    public void NotifyActiveVideoDetached(string? mediaPath)
    {
        if (_disposed)
        {
            return;
        }

        string? normalized = string.IsNullOrWhiteSpace(mediaPath) ? null : NormalizePath(mediaPath);
        lock (_lock)
        {
            if (normalized is null || string.Equals(_activeMediaPath, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _activeMediaPath = null;
                _isActiveGenerating = false;
            }
        }

        SignalWorker();
    }

    public void UpdateCompilationQueue(IReadOnlyList<MediaInfo> videos, string? activeMediaPath)
    {
        if (_disposed)
        {
            return;
        }

        string? normalizedActive = string.IsNullOrWhiteSpace(activeMediaPath) ? null : NormalizePath(activeMediaPath);
        bool queueOrActiveChanged = false;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var newQueue = new List<MediaInfo>(videos.Count);
            var retainedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < videos.Count; i++)
            {
                MediaInfo info = videos[i];
                if (string.IsNullOrWhiteSpace(info.Path))
                {
                    continue;
                }

                string key = NormalizePath(info.Path);
                if (retainedKeys.Add(key))
                {
                    newQueue.Add(info);
                }
            }

            if (newQueue.Count != _compilationQueue.Count)
            {
                queueOrActiveChanged = true;
            }
            else
            {
                for (int i = 0; i < newQueue.Count; i++)
                {
                    if (!string.Equals(NormalizePath(newQueue[i].Path), NormalizePath(_compilationQueue[i].Path), StringComparison.OrdinalIgnoreCase))
                    {
                        queueOrActiveChanged = true;
                        break;
                    }
                }
            }

            _compilationQueue.Clear();
            _compilationQueue.AddRange(newQueue);

            if (normalizedActive is not null)
            {
                retainedKeys.Add(normalizedActive);
                if (!string.Equals(_activeMediaPath, normalizedActive, StringComparison.OrdinalIgnoreCase))
                {
                    _activeMediaPath = normalizedActive;
                    queueOrActiveChanged = true;
                }
            }
            else if (_activeMediaPath is not null)
            {
                _activeMediaPath = null;
                queueOrActiveChanged = true;
            }

            // Si la video actuellement en cours de prechargement a ete retiree de la liste, on l'annule.
            if (_backgroundRunningPath is not null
                && !retainedKeys.Contains(_backgroundRunningPath)
                && _backgroundJobCts is not null)
            {
                try
                {
                    _backgroundJobCts.Cancel();
                }
                catch
                {
                    // Ignorer.
                }
            }

            // Liberer de la RAM les vignettes de videos qui ne sont plus dans la liste.
            List<string>? toRemove = null;
            foreach (string existingKey in _entries.Keys)
            {
                if (!retainedKeys.Contains(existingKey))
                {
                    toRemove ??= [];
                    toRemove.Add(existingKey);
                }
            }

            if (toRemove is not null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    RemoveEntryLocked(toRemove[i]);
                }

                queueOrActiveChanged = true;
            }

            _failedBackgroundKeys.RemoveWhere(k => !retainedKeys.Contains(k));
        }

        if (queueOrActiveChanged)
        {
            SignalWorker();
        }
    }

    public void SetExportInProgress(bool isExporting)
    {
        if (_disposed)
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed || _isExportInProgress == isExporting)
            {
                return;
            }

            _isExportInProgress = isExporting;
            if (isExporting && _backgroundJobCts is not null)
            {
                try
                {
                    _backgroundJobCts.Cancel();
                }
                catch
                {
                    // Ignorer.
                }
            }
        }

        if (!isExporting)
        {
            SignalWorker();
        }
    }

    public void Invalidate(string mediaPath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mediaPath))
        {
            return;
        }

        string key = NormalizePath(mediaPath);
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _failedBackgroundKeys.Remove(key);
            RemoveEntryLocked(key);
        }

        SignalWorker();
    }

    private async Task BackgroundPreloadLoopAsync(CancellationToken disposeToken)
    {
        try
        {
            while (!disposeToken.IsCancellationRequested)
            {
                await _wakeSignal.WaitAsync(disposeToken).ConfigureAwait(false);
                while (_wakeSignal.Wait(0))
                {
                    // Vider les reveils accumules.
                }

                // Laisser un court delai apres l'ouverture/navigation pour ne pas concurrencer le rendu initial.
                await Task.Delay(BackgroundResumeDelayMs, disposeToken).ConfigureAwait(false);

                while (!disposeToken.IsCancellationRequested)
                {
                    MediaInfo? nextCandidate = TryPickNextPreloadCandidate(out bool loadIntoRam);
                    if (nextCandidate is null)
                    {
                        break;
                    }

                    await PreloadCandidateAsync(nextCandidate, loadIntoRam, disposeToken).ConfigureAwait(false);

                    if (!disposeToken.IsCancellationRequested)
                    {
                        await Task.Delay(BackgroundBetweenVideosDelayMs, disposeToken).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Arret normal a la fermeture de l'application.
        }
        catch (Exception ex)
        {
            _logger.Error("Erreur inattendue dans le prechargeur de vignettes.", ex);
        }
        finally
        {
            _wakeSignal.Dispose();
        }
    }

    private MediaInfo? TryPickNextPreloadCandidate(out bool loadIntoRam)
    {
        loadIntoRam = true;

        List<MediaInfo> orderedCandidates;
        string? activeKey;

        lock (_lock)
        {
            if (_disposed || _isActiveGenerating || _isExportInProgress || _compilationQueue.Count == 0)
            {
                return null;
            }

            activeKey = _activeMediaPath;
            orderedCandidates = BuildOrderedCandidatesLocked(activeKey);

            long ramUsage = ComputeTotalRamBytesLocked();
            int ramCount = _entries.Count;
            bool ramRoomAvailable = ramUsage < MaxRamBudgetBytes && ramCount < MaxRamCachedStores;

            for (int i = 0; i < orderedCandidates.Count; i++)
            {
                MediaInfo candidate = orderedCandidates[i];
                string key = NormalizePath(candidate.Path);

                if (string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (_entries.TryGetValue(key, out CacheEntry? entry))
                {
                    if ((entry.IsComplete && entry.Store.AreAllSheetsLoaded) || entry.BackgroundFailed)
                    {
                        continue;
                    }

                    if (entry.GenerationTask is { IsCompleted: false })
                    {
                        continue;
                    }

                    loadIntoRam = true;
                    return candidate;
                }

                if (_failedBackgroundKeys.Contains(key))
                {
                    continue;
                }

                if (ramRoomAvailable)
                {
                    loadIntoRam = true;
                    return candidate;
                }
            }
        }

        // Si le budget RAM est atteint mais qu'il reste des videos non generees sur disque,
        // pre-generer leur cache disque sans charger les Bitmaps en RAM.
        for (int i = 0; i < orderedCandidates.Count; i++)
        {
            MediaInfo candidate = orderedCandidates[i];
            string key = NormalizePath(candidate.Path);
            if (string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            lock (_lock)
            {
                if (_entries.ContainsKey(key) || _failedBackgroundKeys.Contains(key))
                {
                    continue;
                }
            }

            if (!File.Exists(candidate.Path))
            {
                continue;
            }

            if (!_thumbnailService.TryGetCachedLayout(candidate, out _))
            {
                loadIntoRam = false;
                return candidate;
            }
        }

        return null;
    }

    private List<MediaInfo> BuildOrderedCandidatesLocked(string? activeKey)
    {
        int count = _compilationQueue.Count;
        var ordered = new List<MediaInfo>(count);

        int activeIdx = -1;
        if (!string.IsNullOrEmpty(activeKey))
        {
            for (int i = 0; i < count; i++)
            {
                if (string.Equals(NormalizePath(_compilationQueue[i].Path), activeKey, StringComparison.OrdinalIgnoreCase))
                {
                    activeIdx = i;
                    break;
                }
            }
        }

        int startIdx = activeIdx >= 0 ? (activeIdx + 1) % count : 0;
        for (int offset = 0; offset < count; offset++)
        {
            ordered.Add(_compilationQueue[(startIdx + offset) % count]);
        }

        return ordered;
    }

    private async Task PreloadCandidateAsync(MediaInfo media, bool loadIntoRam, CancellationToken disposeToken)
    {
        if (!File.Exists(media.Path))
        {
            return;
        }

        string key = NormalizePath(media.Path);
        SpriteSet layout = _thumbnailService.ComputeLayout(media);

        CancellationTokenSource jobCts;
        CacheEntry? entry = null;
        Task? generationTask = null;

        lock (_lock)
        {
            if (_disposed || _isActiveGenerating || _isExportInProgress || disposeToken.IsCancellationRequested)
            {
                return;
            }

            if (string.Equals(_activeMediaPath, key, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_entries.TryGetValue(key, out CacheEntry? existing))
            {
                if (!string.Equals(existing.CacheDirectory, layout.Directory, StringComparison.OrdinalIgnoreCase))
                {
                    RemoveEntryLocked(key);
                }
                else if (existing.IsComplete && existing.Store.AreAllSheetsLoaded)
                {
                    return;
                }
                else if (existing.GenerationTask is { IsCompleted: false })
                {
                    return;
                }
                else
                {
                    entry = existing;
                }
            }

            jobCts = CancellationTokenSource.CreateLinkedTokenSource(disposeToken);
            _backgroundRunningPath = key;
            _backgroundJobCts = jobCts;

            if (loadIntoRam)
            {
                if (entry is null)
                {
                    var store = new ThumbnailStore(layout, _thumbnailService, _logger);
                    entry = new CacheEntry(media, key, layout.Directory, store);
                    _entries[key] = entry;
                }

                entry.GenerationCts = jobCts;
                generationTask = RunEntryGenerationAsync(entry, lowPriority: true, jobCts);
                entry.GenerationTask = generationTask;
            }
            else
            {
                generationTask = RunDiskOnlyPreloadAsync(media, jobCts.Token);
            }

            _backgroundJobTask = generationTask;
        }

        try
        {
            _logger.Info($"Prechargement vignettes en arriere-plan : {Path.GetFileName(media.Path)}");
            await generationTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal lorsque l'utilisateur bascule vers une video non prechargee, lance un export ou quitte l'app.
        }
        catch (Exception ex)
        {
            _logger.Warn($"Prechargement vignettes echoue pour {Path.GetFileName(media.Path)} : {ex.Message}");
            lock (_lock)
            {
                if (entry is not null)
                {
                    entry.BackgroundFailed = true;
                }
                else
                {
                    _failedBackgroundKeys.Add(key);
                }
            }
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_backgroundJobCts, jobCts))
                {
                    _backgroundJobCts = null;
                    _backgroundRunningPath = null;
                    _backgroundJobTask = null;
                }

                EnforceRamBudgetLocked(excludeKey: _activeMediaPath);
            }

            if (!loadIntoRam)
            {
                jobCts.Dispose();
            }
        }
    }

    private async Task RunEntryGenerationAsync(
        CacheEntry entry,
        bool lowPriority,
        CancellationTokenSource genCts)
    {
        CancellationToken ct = genCts.Token;
        var progressReporter = new Progress<double>(fraction => entry.ReportProgress(fraction));

        try
        {
            SpriteSet finalLayout = await _thumbnailService
                .GetOrCreateAsync(entry.Media, progressReporter, ct, lowPriority)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            await entry.Store
                .UpdateLayoutAsync(finalLayout, reloadMissingOrUpdated: true, isBackground: lowPriority, ct)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            lock (_lock)
            {
                entry.IsComplete = true;
                entry.BackgroundFailed = false;
                entry.LastAccessTick = Environment.TickCount64;
            }

            entry.ReportProgress(1.0);
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(entry.GenerationCts, genCts))
                {
                    entry.GenerationCts = null;
                    entry.GenerationTask = null;
                }

                if (ReferenceEquals(_backgroundJobCts, genCts))
                {
                    _backgroundJobCts = null;
                    _backgroundRunningPath = null;
                    _backgroundJobTask = null;
                }
            }

            genCts.Dispose();
        }
    }

    private async Task RunDiskOnlyPreloadAsync(MediaInfo media, CancellationToken ct)
    {
        await _thumbnailService.GetOrCreateAsync(media, progress: null, ct, lowPriority: true).ConfigureAwait(false);
    }

    private void EnforceRamBudgetLocked(string? excludeKey)
    {
        long totalRam = ComputeTotalRamBytesLocked();
        while ((totalRam > MaxRamBudgetBytes || _entries.Count > MaxRamCachedStores) && _entries.Count > 2)
        {
            CacheEntry? lruCandidate = null;
            foreach (CacheEntry entry in _entries.Values)
            {
                if (!string.IsNullOrEmpty(excludeKey)
                    && string.Equals(entry.NormalizedPath, excludeKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry.GenerationTask is { IsCompleted: false })
                {
                    continue;
                }

                if (lruCandidate is null || entry.LastAccessTick < lruCandidate.LastAccessTick)
                {
                    lruCandidate = entry;
                }
            }

            if (lruCandidate is null)
            {
                break;
            }

            _logger.Info($"Eviction du cache memoire vignettes (LRU) : {Path.GetFileName(lruCandidate.Media.Path)}");
            RemoveEntryLocked(lruCandidate.NormalizedPath);
            totalRam = ComputeTotalRamBytesLocked();
        }
    }

    private long ComputeTotalRamBytesLocked()
    {
        long sum = 0;
        foreach (CacheEntry entry in _entries.Values)
        {
            sum += entry.Store.EstimatedMemoryBytes;
        }

        return sum;
    }

    private void RemoveEntryLocked(string key)
    {
        if (!_entries.Remove(key, out CacheEntry? removed))
        {
            return;
        }

        if (ReferenceEquals(_backgroundJobCts, removed.GenerationCts))
        {
            _backgroundJobCts = null;
            _backgroundRunningPath = null;
            _backgroundJobTask = null;
        }

        try
        {
            removed.GenerationCts?.Cancel();
        }
        catch
        {
            // Ignorer.
        }

        removed.Store.Dispose();
    }

    private void SignalWorker()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _wakeSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Fermeture en cours.
        }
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
            // Ignorer.
        }

        lock (_lock)
        {
            _compilationQueue.Clear();
            foreach (CacheEntry entry in _entries.Values)
            {
                try
                {
                    entry.GenerationCts?.Cancel();
                }
                catch
                {
                    // Ignorer.
                }

                entry.Store.Dispose();
            }

            _entries.Clear();
            _failedBackgroundKeys.Clear();
        }

        _disposeCts.Dispose();
    }
}
