using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VideoSplitter.Models;
using VideoSplitter.Services;

namespace VideoSplitter.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IFfmpegService _ffmpegService;
    private readonly IThumbnailPreloadService _thumbnailPreloadService;
    private readonly IAppLogger _logger;
    private bool _isReloadingAfterOverwrite;
    private bool _isSwappingCompilationMedia;
    private bool _isRestoringCompilationSegments;

    public PlayerViewModel Player { get; }
    public TimelineViewModel Timeline { get; }
    public EditViewModel Edit { get; }
    public ExportViewModel Export { get; }
    public SettingsViewModel Settings { get; }

    public ObservableCollection<CompilationVideoItemViewModel> CompilationVideos { get; } = [];

    public Func<Task<bool>>? ConfirmAbortExportForOpenAsync { get; set; }
    public Func<Task<IReadOnlyList<string>>>? PickVideoFilesAsync { get; set; }
    public Func<string, Task>? ShowMessageAsync { get; set; }

    [ObservableProperty]
    private string _title = "VideoSplitter";

    [ObservableProperty]
    private CompilationVideoItemViewModel? _selectedCompilationVideo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCompileVideos))]
    private bool _isProbingCompilationVideos;

    public bool HasCompilationVideos => CompilationVideos.Count > 0;

    public bool CanCompileVideos
    {
        get
        {
            if (Export.IsExporting || IsProbingCompilationVideos)
            {
                return false;
            }

            for (int i = 0; i < CompilationVideos.Count; i++)
            {
                CompilationVideoItemViewModel item = CompilationVideos[i];
                if (!item.IsIncluded)
                {
                    continue;
                }

                IReadOnlyList<Segment>? segments = item.IsActive && Edit.HasMedia
                    ? Edit.Segments
                    : item.SavedSegments;
                (int clipCount, _, _) = item.AnalyzeSegments(segments);
                if (clipCount > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public string CompileButtonText
    {
        get
        {
            if (!Settings.SeparateCompilationsByFormat)
            {
                return "Compiler en 1 vidéo";
            }

            (int distinctFormatCount, _, _, _) = GetIncludedCompilationStats();
            return distinctFormatCount > 1
                ? $"Compiler par format ({distinctFormatCount} vidéos)"
                : "Compiler en 1 vidéo (par format)";
        }
    }

    public string CompilationSummaryText
    {
        get
        {
            if (CompilationVideos.Count == 0)
            {
                return "Aucune vidéo dans la compilation";
            }

            (int distinctFormatCount, int includedCount, int totalClips, TimeSpan duration) = GetIncludedCompilationStats();
            string baseSummary = $"{includedCount} / {CompilationVideos.Count} vidéo(s) · {totalClips} plan(s) · {FormatDuration(duration)}";
            return Settings.SeparateCompilationsByFormat && distinctFormatCount > 1
                ? $"{baseSummary} · {distinctFormatCount} formats"
                : baseSummary;
        }
    }

    public string CompilationTotalSizeText
    {
        get
        {
            if (CompilationVideos.Count == 0)
            {
                return string.Empty;
            }

            long totalBytes = 0;
            for (int i = 0; i < CompilationVideos.Count; i++)
            {
                totalBytes += CompilationVideos[i].FileSizeBytes;
            }

            return $"Total : {FormatTotalSize(totalBytes)}";
        }
    }

    public string CompilationTotalDurationText
    {
        get
        {
            if (CompilationVideos.Count == 0)
            {
                return string.Empty;
            }

            long totalTicks = 0;
            for (int i = 0; i < CompilationVideos.Count; i++)
            {
                TimeSpan duration = CompilationVideos[i].Duration;
                if (duration > TimeSpan.Zero)
                {
                    totalTicks += duration.Ticks;
                }
            }

            return $"Durée : {FormatDuration(TimeSpan.FromTicks(totalTicks))}";
        }
    }

    public MainViewModel(
        PlayerViewModel player,
        TimelineViewModel timeline,
        EditViewModel edit,
        ExportViewModel export,
        SettingsViewModel settings,
        IFfmpegService ffmpegService,
        IThumbnailPreloadService thumbnailPreloadService,
        IAppLogger logger)
    {
        Player = player;
        Timeline = timeline;
        Edit = edit;
        Export = export;
        Settings = settings;
        _ffmpegService = ffmpegService;
        _thumbnailPreloadService = thumbnailPreloadService;
        _logger = logger;

        Export.Mode = Settings.ExportMode;
        Export.Crf = Settings.Crf;
        Export.SetInitialEncoder(Settings.SelectedEncoder);
        Export.FileNamePattern = Settings.FileNamePattern;
        Export.ConfigureOutputLocation(Settings.OutputFolderMode, Settings.CustomOutputFolder, Settings.OutputSubfolderName);
        Export.ConfigureOverwriteHooks(
            prepareOverwriteReleaseAsync: () => Player.ReleaseMediaForOverwriteAsync(),
            reloadAfterOverwriteAsync: async path =>
            {
                _isReloadingAfterOverwrite = true;
                try
                {
                    await Player.ReloadAfterOverwriteAsync(path);
                }
                finally
                {
                    _isReloadingAfterOverwrite = false;
                }
            });

        Edit.SnapToKeyframes = Settings.SnapToKeyframes;
        Timeline.FollowPlayback = Settings.FollowPlayback;
        Player.Volume = Settings.Volume;
        Player.IsMuted = Settings.IsMuted;
        Player.Speed = Settings.PlaybackSpeed;

        Edit.ConfigurePlaybackBridge(
            () => (Player.Position, Timeline.PixelsPerSecond),
            target => Player.SeekTo(target));

        Player.BeforeOpenConfirmAsync = ConfirmAndAbortExportBeforeOpenAsync;
        Player.PropertyChanged += OnPlayerPropertyChanged;
        Edit.PropertyChanged += OnEditPropertyChanged;
        Timeline.PropertyChanged += OnTimelinePropertyChanged;
        Export.PropertyChanged += OnExportPropertyChanged;
        Settings.PropertyChanged += OnSettingsPropertyChanged;

        _logger.Info("MainViewModel initialise.");
    }

    [RelayCommand]
    private async Task OpenVideosAsync()
    {
        if (PickVideoFilesAsync is null)
        {
            return;
        }

        IReadOnlyList<string> paths = await PickVideoFilesAsync.Invoke();
        if (paths.Count > 0)
        {
            await OpenVideoPathsAsync(paths);
        }
    }

    [RelayCommand]
    private async Task AddCompilationVideosAsync()
    {
        if (PickVideoFilesAsync is null)
        {
            return;
        }

        IReadOnlyList<string> paths = await PickVideoFilesAsync.Invoke();
        if (paths.Count > 0)
        {
            await AddCompilationVideoPathsAsync(paths);
        }
    }

    public async Task OpenVideoPathsAsync(IReadOnlyList<string> rawPaths)
    {
        if (rawPaths.Count == 0)
        {
            return;
        }

        if (!await ConfirmAndAbortExportBeforeOpenAsync())
        {
            return;
        }

        List<MediaInfo> probed = await ProbeSelectedFilesAsync(rawPaths, skipExistingInList: false);
        if (probed.Count == 0)
        {
            return;
        }

        CompilationVideos.Clear();
        for (int i = 0; i < probed.Count; i++)
        {
            CompilationVideos.Add(new CompilationVideoItemViewModel(probed[i], i + 1, NotifyCompilationStateChanged));
        }

        if (Settings.SeparateCompilationsByFormat)
        {
            GroupCompilationVideosByFormat();
        }

        NotifyCompilationStateChanged();
        await ActivateCompilationVideoCoreAsync(CompilationVideos[0], confirmBeforeOpen: false);
    }

    public async Task AddCompilationVideoPathsAsync(IReadOnlyList<string> rawPaths)
    {
        if (rawPaths.Count == 0)
        {
            return;
        }

        List<MediaInfo> probed = await ProbeSelectedFilesAsync(rawPaths, skipExistingInList: true);
        if (probed.Count == 0)
        {
            return;
        }

        bool shouldOpenFirst = !Player.IsMediaLoaded;
        int startIndex = CompilationVideos.Count;
        for (int i = 0; i < probed.Count; i++)
        {
            CompilationVideos.Add(new CompilationVideoItemViewModel(probed[i], startIndex + i + 1, NotifyCompilationStateChanged));
        }

        if (Settings.SeparateCompilationsByFormat)
        {
            GroupCompilationVideosByFormat();
        }

        NotifyCompilationStateChanged();

        if (shouldOpenFirst && CompilationVideos.Count > 0)
        {
            await ActivateCompilationVideoCoreAsync(CompilationVideos[0], confirmBeforeOpen: false);
        }
    }

    public Task ActivateCompilationVideoAsync(CompilationVideoItemViewModel? item)
    {
        return item is null
            ? Task.CompletedTask
            : ActivateCompilationVideoCoreAsync(item, confirmBeforeOpen: true);
    }

    private async Task ActivateCompilationVideoCoreAsync(CompilationVideoItemViewModel item, bool confirmBeforeOpen)
    {
        if (item.IsActive
            && Player.IsMediaLoaded
            && string.Equals(Player.MediaInfo?.Path, item.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (confirmBeforeOpen && !await ConfirmAndAbortExportBeforeOpenAsync())
        {
            return;
        }

        SaveActiveSegmentsToCompilationItem();

        _isSwappingCompilationMedia = true;
        try
        {
            await Player.OpenPreProbedAsync(item.Media, confirmBeforeOpen: false);
        }
        finally
        {
            _isSwappingCompilationMedia = false;
        }
    }

    public void MoveCompilationVideo(int oldIndex, int newIndex)
    {
        if (oldIndex < 0
            || oldIndex >= CompilationVideos.Count
            || newIndex < 0
            || newIndex >= CompilationVideos.Count
            || oldIndex == newIndex)
        {
            return;
        }

        CompilationVideoItemViewModel moving = CompilationVideos[oldIndex];
        CompilationVideos.Move(oldIndex, newIndex);
        ReindexCompilationVideos();
        SelectedCompilationVideo = moving;
        NotifyCompilationStateChanged();
    }

    [RelayCommand]
    private void MoveCompilationVideoUp(CompilationVideoItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        int idx = CompilationVideos.IndexOf(item);
        if (idx > 0)
        {
            MoveCompilationVideo(idx, idx - 1);
        }
    }

    [RelayCommand]
    private void MoveCompilationVideoDown(CompilationVideoItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        int idx = CompilationVideos.IndexOf(item);
        if (idx >= 0 && idx < CompilationVideos.Count - 1)
        {
            MoveCompilationVideo(idx, idx + 1);
        }
    }

    [RelayCommand]
    private async Task RemoveCompilationVideoAsync(CompilationVideoItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        bool wasActive = item.IsActive;
        if (wasActive && !await ConfirmAndAbortExportBeforeOpenAsync())
        {
            return;
        }

        CompilationVideos.Remove(item);
        ReindexCompilationVideos();
        NotifyCompilationStateChanged();

        if (!wasActive)
        {
            return;
        }

        if (CompilationVideos.Count > 0)
        {
            await ActivateCompilationVideoCoreAsync(CompilationVideos[0], confirmBeforeOpen: false);
        }
        else
        {
            await Player.ReleaseMediaForOverwriteAsync();
            Edit.Reset();
            Timeline.ResetForNewMedia();
            Export.Reset();
            Title = "VideoSplitter";
            Settings.UpdateMediaSample(null);
        }
    }

    [RelayCommand(CanExecute = nameof(HasCompilationVideos))]
    private async Task ClearCompilationVideosAsync()
    {
        if (!await ConfirmAndAbortExportBeforeOpenAsync())
        {
            return;
        }

        CompilationVideos.Clear();
        SelectedCompilationVideo = null;
        await Player.ReleaseMediaForOverwriteAsync();
        Edit.Reset();
        Timeline.ResetForNewMedia();
        Export.Reset();
        Title = "VideoSplitter";
        Settings.UpdateMediaSample(null);
        NotifyCompilationStateChanged();
    }

    [RelayCommand(CanExecute = nameof(CanCompileVideos))]
    private async Task CompileVideosAsync()
    {
        if (!CanCompileVideos)
        {
            return;
        }

        SaveActiveSegmentsToCompilationItem();

        var clips = new List<CompilationClip>();
        var groupedBuckets = new Dictionary<(int Width, int Height), List<CompilationClip>>();
        var orderedGroupKeys = new List<(int Width, int Height)>();
        var pathsWithoutExtractedSegments = new List<string>();
        var missingFiles = new List<string>();

        for (int i = 0; i < CompilationVideos.Count; i++)
        {
            CompilationVideoItemViewModel item = CompilationVideos[i];
            IReadOnlyList<Segment>? sourceSegments = item.IsActive && Edit.HasMedia
                ? Edit.Segments
                : item.SavedSegments;

            (int clipCount, _, _) = item.AnalyzeSegments(sourceSegments);
            if (clipCount == 0)
            {
                if (!string.IsNullOrWhiteSpace(item.FilePath))
                {
                    pathsWithoutExtractedSegments.Add(item.FilePath);
                }
                continue;
            }

            if (!item.IsIncluded)
            {
                continue;
            }

            if (!File.Exists(item.FilePath))
            {
                missingFiles.Add(Path.GetFileName(item.FilePath));
                continue;
            }

            if (sourceSegments is { Count: > 0 })
            {
                (int Width, int Height) formatKey = item.FormatKey;
                for (int s = 0; s < sourceSegments.Count; s++)
                {
                    Segment seg = sourceSegments[s];
                    if (!seg.Enabled || seg.Duration <= TimeSpan.Zero)
                    {
                        continue;
                    }

                    TimeSpan start = seg.Start < TimeSpan.Zero ? TimeSpan.Zero : seg.Start;
                    TimeSpan end = seg.End;
                    if (item.Media.Duration > TimeSpan.Zero && end > item.Media.Duration)
                    {
                        end = item.Media.Duration;
                    }

                    if (end - start < TimeSpan.FromMilliseconds(40))
                    {
                        continue;
                    }

                    var clip = new CompilationClip(item.Media, start, end);
                    clips.Add(clip);

                    if (!groupedBuckets.TryGetValue(formatKey, out List<CompilationClip>? bucket))
                    {
                        bucket = new List<CompilationClip>();
                        groupedBuckets[formatKey] = bucket;
                        orderedGroupKeys.Add(formatKey);
                    }

                    bucket.Add(clip);
                }
            }
        }

        if (missingFiles.Count > 0)
        {
            if (ShowMessageAsync is not null)
            {
                await ShowMessageAsync.Invoke(
                    $"Impossible de lancer la compilation car un ou plusieurs fichiers sources sont introuvables :\n{string.Join("\n", missingFiles)}");
            }
            return;
        }

        if (clips.Count == 0)
        {
            if (ShowMessageAsync is not null)
            {
                await ShowMessageAsync.Invoke("Aucun segment extrait inclus à compiler dans les vidéos sélectionnées.");
            }
            return;
        }

        var groups = new List<(string FormatLabel, IReadOnlyList<CompilationClip> Clips)>();
        if (Settings.SeparateCompilationsByFormat)
        {
            for (int g = 0; g < orderedGroupKeys.Count; g++)
            {
                (int Width, int Height) key = orderedGroupKeys[g];
                string label = key.Width > 0 && key.Height > 0
                    ? $"{key.Width}x{key.Height}"
                    : "Format inconnu";
                groups.Add((label, groupedBuckets[key]));
            }
        }
        else
        {
            groups.Add((string.Empty, clips));
        }

        await Export.CompileVideoGroupsAsync(
            groups,
            Settings.DeleteCompilationVideosAfterSave,
            prepareDeleteSourcesAsync: async pathsToDelete =>
            {
                string? activePath = Player.MediaInfo?.Path;
                if (!string.IsNullOrWhiteSpace(activePath)
                    && pathsToDelete.Any(p => string.Equals(p, activePath, StringComparison.OrdinalIgnoreCase)))
                {
                    await Player.ReleaseMediaForOverwriteAsync();
                    Edit.Reset();
                    Timeline.ResetForNewMedia();
                    Title = "VideoSplitter";
                    Settings.UpdateMediaSample(null);
                }
            },
            onSourcesDeletedAsync: (deletedPaths, _) =>
            {
                var deletedSet = new HashSet<string>(deletedPaths, StringComparer.OrdinalIgnoreCase);
                for (int i = CompilationVideos.Count - 1; i >= 0; i--)
                {
                    if (deletedSet.Contains(CompilationVideos[i].FilePath))
                    {
                        CompilationVideos.RemoveAt(i);
                    }
                }

                ReindexCompilationVideos();
                NotifyCompilationStateChanged();
                return Task.CompletedTask;
            },
            onCompilationSucceededAsync: RemoveVideosWithoutExtractedSegmentsAsync,
            extraSourcePathsToDelete: pathsWithoutExtractedSegments);
    }

    private async Task RemoveVideosWithoutExtractedSegmentsAsync()
    {
        bool removedActive = false;
        for (int i = CompilationVideos.Count - 1; i >= 0; i--)
        {
            CompilationVideoItemViewModel item = CompilationVideos[i];
            IReadOnlyList<Segment>? segments = item.IsActive && Edit.HasMedia
                ? Edit.Segments
                : item.SavedSegments;
            (int clipCount, _, _) = item.AnalyzeSegments(segments);
            if (clipCount == 0)
            {
                if (Settings.DeleteCompilationVideosAfterSave && File.Exists(item.FilePath))
                {
                    continue;
                }

                if (item.IsActive)
                {
                    removedActive = true;
                }

                CompilationVideos.RemoveAt(i);
            }
        }

        ReindexCompilationVideos();
        NotifyCompilationStateChanged();

        if (removedActive || !Player.IsMediaLoaded)
        {
            if (CompilationVideos.Count > 0)
            {
                await ActivateCompilationVideoCoreAsync(CompilationVideos[0], confirmBeforeOpen: false);
            }
            else if (removedActive || Player.IsMediaLoaded)
            {
                await Player.ReleaseMediaForOverwriteAsync();
                Edit.Reset();
                Timeline.ResetForNewMedia();
                Title = "VideoSplitter";
                Settings.UpdateMediaSample(null);
            }
        }
    }

    private async Task<List<MediaInfo>> ProbeSelectedFilesAsync(
        IReadOnlyList<string> rawPaths,
        bool skipExistingInList)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (skipExistingInList)
        {
            for (int i = 0; i < CompilationVideos.Count; i++)
            {
                seen.Add(CompilationVideos[i].FilePath);
            }
        }

        var candidates = new List<string>(rawPaths.Count);
        for (int i = 0; i < rawPaths.Count; i++)
        {
            string path = rawPaths[i];
            if (!string.IsNullOrWhiteSpace(path)
                && File.Exists(path)
                && PlayerViewModel.IsSupportedVideoFile(path)
                && seen.Add(path))
            {
                candidates.Add(path);
            }
        }

        var probed = new List<MediaInfo>(candidates.Count);
        if (candidates.Count == 0)
        {
            return probed;
        }

        var errors = new List<string>();
        IsProbingCompilationVideos = true;
        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                string path = candidates[i];
                try
                {
                    MediaInfo info = await _ffmpegService.ProbeAsync(path, CancellationToken.None);
                    probed.Add(info);
                }
                catch (MediaProbeException ex)
                {
                    _logger.Error($"Echec d'analyse ({path}) : {ex.UserMessage}", ex);
                    errors.Add($"{Path.GetFileName(path)} : {ex.UserMessage}");
                }
                catch (Exception ex)
                {
                    _logger.Error($"Erreur d'analyse ({path})", ex);
                    errors.Add($"{Path.GetFileName(path)} : {ex.Message}");
                }
            }
        }
        finally
        {
            IsProbingCompilationVideos = false;
        }

        if (errors.Count > 0 && ShowMessageAsync is not null)
        {
            await ShowMessageAsync.Invoke(
                $"Certaines vidéos n'ont pas pu être chargées :\n{string.Join("\n", errors)}");
        }

        return probed;
    }

    private async Task<bool> ConfirmAndAbortExportBeforeOpenAsync()
    {
        if (!Export.IsExporting)
        {
            return true;
        }

        if (ConfirmAbortExportForOpenAsync is null || !await ConfirmAbortExportForOpenAsync.Invoke())
        {
            return false;
        }

        await Export.CancelAndWaitAsync(TimeSpan.FromSeconds(5));
        return true;
    }

    public async Task<string?> UnloadCurrentVideoAsync(bool deleteSourceFile)
    {
        if (!await ConfirmAndAbortExportBeforeOpenAsync())
        {
            return null;
        }

        string? currentPath = Player.MediaInfo?.Path;

        await Player.ReleaseMediaForOverwriteAsync();

        Edit.Reset();
        Timeline.ResetForNewMedia();
        Export.Reset();
        Title = "VideoSplitter";
        Settings.UpdateMediaSample(null);

        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            for (int i = CompilationVideos.Count - 1; i >= 0; i--)
            {
                if (string.Equals(CompilationVideos[i].FilePath, currentPath, StringComparison.OrdinalIgnoreCase))
                {
                    CompilationVideos.RemoveAt(i);
                }
            }

            ReindexCompilationVideos();
            NotifyCompilationStateChanged();
        }

        if (deleteSourceFile && !string.IsNullOrWhiteSpace(currentPath) && File.Exists(currentPath))
        {
            try
            {
                await ExportViewModel.DeleteSourceFileWithRetriesAsync(currentPath);
                _logger.Info($"Video source supprimee et zone videe : {currentPath}");
            }
            catch (Exception ex)
            {
                _logger.Error($"Impossible de supprimer la video source '{currentPath}'", ex);
                return $"La zone vidéo a été vidée, mais le fichier source n'a pas pu être supprimé (verrouillé ou protégé) :\n{currentPath}\n\nDétail : {ex.Message}";
            }
        }
        else
        {
            _logger.Info("Video retiree et zone videe.");
        }

        return null;
    }

    private void SaveActiveSegmentsToCompilationItem()
    {
        if (!Edit.HasMedia || Player.MediaInfo is not { } activeMedia)
        {
            return;
        }

        for (int i = 0; i < CompilationVideos.Count; i++)
        {
            CompilationVideoItemViewModel item = CompilationVideos[i];
            if (string.Equals(item.FilePath, activeMedia.Path, StringComparison.OrdinalIgnoreCase))
            {
                item.UpdateSavedSegments(Edit.Segments, Edit.SelectedSegmentId);
                break;
            }
        }
    }

    private (int DistinctFormatCount, int IncludedVideoCount, int TotalClips, TimeSpan TotalDuration) GetIncludedCompilationStats()
    {
        var distinctFormats = new HashSet<(int Width, int Height)>();
        int includedCount = 0;
        int totalClips = 0;
        long totalTicks = 0;

        for (int i = 0; i < CompilationVideos.Count; i++)
        {
            CompilationVideoItemViewModel item = CompilationVideos[i];
            if (!item.IsIncluded)
            {
                continue;
            }

            includedCount++;
            IReadOnlyList<Segment>? segments = item.IsActive && Edit.HasMedia
                ? Edit.Segments
                : item.SavedSegments;
            (int clipCount, TimeSpan itemDuration, _) = item.AnalyzeSegments(segments);
            if (clipCount > 0)
            {
                distinctFormats.Add(item.FormatKey);
            }

            totalClips += clipCount;
            totalTicks += itemDuration.Ticks;
        }

        return (distinctFormats.Count, includedCount, totalClips, TimeSpan.FromTicks(totalTicks));
    }

    private void GroupCompilationVideosByFormat()
    {
        if (CompilationVideos.Count <= 1)
        {
            return;
        }

        var orderedBuckets = new List<List<CompilationVideoItemViewModel>>();
        var bucketByFormat = new Dictionary<(int Width, int Height), List<CompilationVideoItemViewModel>>();

        for (int i = 0; i < CompilationVideos.Count; i++)
        {
            CompilationVideoItemViewModel item = CompilationVideos[i];
            (int Width, int Height) key = item.FormatKey;
            if (!bucketByFormat.TryGetValue(key, out List<CompilationVideoItemViewModel>? bucket))
            {
                bucket = new List<CompilationVideoItemViewModel>();
                bucketByFormat[key] = bucket;
                orderedBuckets.Add(bucket);
            }

            bucket.Add(item);
        }

        var reordered = new List<CompilationVideoItemViewModel>(CompilationVideos.Count);
        for (int b = 0; b < orderedBuckets.Count; b++)
        {
            reordered.AddRange(orderedBuckets[b]);
        }

        bool orderChanged = false;
        for (int i = 0; i < reordered.Count; i++)
        {
            if (!ReferenceEquals(reordered[i], CompilationVideos[i]))
            {
                orderChanged = true;
                break;
            }
        }

        if (!orderChanged)
        {
            return;
        }

        CompilationVideoItemViewModel? previouslySelected = SelectedCompilationVideo;
        CompilationVideos.Clear();
        for (int i = 0; i < reordered.Count; i++)
        {
            CompilationVideos.Add(reordered[i]);
        }

        ReindexCompilationVideos();
        if (previouslySelected is not null && CompilationVideos.Contains(previouslySelected))
        {
            SelectedCompilationVideo = previouslySelected;
        }
    }

    private void ReindexCompilationVideos()
    {
        for (int i = 0; i < CompilationVideos.Count; i++)
        {
            CompilationVideos[i].Index = i + 1;
        }
    }

    private void NotifyCompilationStateChanged()
    {
        OnPropertyChanged(nameof(HasCompilationVideos));
        OnPropertyChanged(nameof(CanCompileVideos));
        OnPropertyChanged(nameof(CompileButtonText));
        OnPropertyChanged(nameof(CompilationSummaryText));
        OnPropertyChanged(nameof(CompilationTotalSizeText));
        OnPropertyChanged(nameof(CompilationTotalDurationText));
        CompileVideosCommand.NotifyCanExecuteChanged();
        ClearCompilationVideosCommand.NotifyCanExecuteChanged();
        SyncThumbnailPreloadQueue();
    }

    private void SyncThumbnailPreloadQueue()
    {
        var queue = new List<MediaInfo>(CompilationVideos.Count);
        for (int i = 0; i < CompilationVideos.Count; i++)
        {
            queue.Add(CompilationVideos[i].Media);
        }

        _thumbnailPreloadService.UpdateCompilationQueue(queue, Player.MediaInfo?.Path);
    }

    private static string FormatTotalSize(long bytes)
    {
        double mb = Math.Max(0L, bytes) / (1024.0 * 1024.0);
        return mb >= 1024.0
            ? $"{mb / 1024.0:F2} GB"
            : $"{mb:F1} MB";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        int totalHours = (int)duration.TotalHours;
        return $"{totalHours:D2}:{duration.Minutes:D2}:{duration.Seconds:D2}";
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.MediaInfo))
        {
            Title = Player.MediaInfo is { } info
                ? $"VideoSplitter - {Path.GetFileName(info.Path)}"
                : "VideoSplitter";

            Timeline.ResetForNewMedia();

            Settings.UpdateMediaSample(Player.MediaInfo?.Path);

            if (Player.MediaInfo is { } openedMedia)
            {
                CompilationVideoItemViewModel? match = null;
                for (int i = 0; i < CompilationVideos.Count; i++)
                {
                    if (string.Equals(CompilationVideos[i].FilePath, openedMedia.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        match = CompilationVideos[i];
                        break;
                    }
                }

                if (match is null && !_isReloadingAfterOverwrite && !_isSwappingCompilationMedia)
                {
                    match = new CompilationVideoItemViewModel(openedMedia, CompilationVideos.Count + 1, NotifyCompilationStateChanged);
                    CompilationVideos.Add(match);
                }
                else
                {
                    match?.UpdateMedia(openedMedia);
                }

                for (int i = 0; i < CompilationVideos.Count; i++)
                {
                    CompilationVideos[i].IsActive = ReferenceEquals(CompilationVideos[i], match);
                }

                if (match is not null)
                {
                    SelectedCompilationVideo = match;
                }

                _isRestoringCompilationSegments = true;
                try
                {
                    Edit.OnVideoOpened(openedMedia);
                    if (!_isReloadingAfterOverwrite && match?.SavedSegments is { Count: > 0 } savedSegments)
                    {
                        Edit.RestoreSavedSegments(savedSegments, match.SavedSelectedSegmentId);
                    }
                }
                finally
                {
                    _isRestoringCompilationSegments = false;
                }

                SaveActiveSegmentsToCompilationItem();

                if (_isReloadingAfterOverwrite)
                {
                    Export.UpdateCurrentMediaWithoutReset(openedMedia);
                }
                else
                {
                    Export.OnVideoOpened(openedMedia);
                }

                NotifyCompilationStateChanged();
            }
            else
            {
                for (int i = 0; i < CompilationVideos.Count; i++)
                {
                    CompilationVideos[i].IsActive = false;
                }

                NotifyCompilationStateChanged();
            }
        }
        else if (e.PropertyName is nameof(PlayerViewModel.Volume) or nameof(PlayerViewModel.IsMuted) or nameof(PlayerViewModel.Speed))
        {
            Settings.UpdatePlayerPreferences(Player.Volume, Player.IsMuted, Player.Speed);
        }
    }

    private void OnEditPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditViewModel.Segments))
        {
            if (!_isRestoringCompilationSegments)
            {
                SaveActiveSegmentsToCompilationItem();
            }

            Export.NotifySegmentsChanged();
            OnPropertyChanged(nameof(CanCompileVideos));
            OnPropertyChanged(nameof(CompileButtonText));
            OnPropertyChanged(nameof(CompilationSummaryText));
            CompileVideosCommand.NotifyCanExecuteChanged();
            if (!_isReloadingAfterOverwrite)
            {
                Export.ClearTransientErrorState();
            }
        }
        else if (e.PropertyName == nameof(EditViewModel.SnapToKeyframes))
        {
            Settings.UpdateSnapToKeyframes(Edit.SnapToKeyframes);
        }
    }

    private void OnTimelinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TimelineViewModel.FollowPlayback))
        {
            Settings.UpdateFollowPlayback(Timeline.FollowPlayback);
        }
    }

    private void OnExportPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ExportViewModel.Crf) or nameof(ExportViewModel.SelectedEncoder))
        {
            Settings.UpdateExportTuning(Export.Crf, Export.SelectedEncoder);
        }
        else if (e.PropertyName == nameof(ExportViewModel.IsExporting))
        {
            _thumbnailPreloadService.SetExportInProgress(Export.IsExporting);
            OnPropertyChanged(nameof(CanCompileVideos));
            CompileVideosCommand.NotifyCanExecuteChanged();
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.ExportMode))
        {
            Export.Mode = Settings.ExportMode;
        }
        else if (e.PropertyName == nameof(SettingsViewModel.FileNamePattern))
        {
            Export.FileNamePattern = Settings.FileNamePattern;
        }
        else if (e.PropertyName is nameof(SettingsViewModel.OutputFolderMode)
            or nameof(SettingsViewModel.CustomOutputFolder)
            or nameof(SettingsViewModel.OutputSubfolderName))
        {
            Export.ConfigureOutputLocation(Settings.OutputFolderMode, Settings.CustomOutputFolder, Settings.OutputSubfolderName);
        }
        else if (e.PropertyName == nameof(SettingsViewModel.SeparateCompilationsByFormat))
        {
            if (Settings.SeparateCompilationsByFormat)
            {
                GroupCompilationVideosByFormat();
            }

            NotifyCompilationStateChanged();
        }
    }

    public void Dispose()
    {
        Player.PropertyChanged -= OnPlayerPropertyChanged;
        Edit.PropertyChanged -= OnEditPropertyChanged;
        Timeline.PropertyChanged -= OnTimelinePropertyChanged;
        Export.PropertyChanged -= OnExportPropertyChanged;
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Player.BeforeOpenConfirmAsync = null;
        PickVideoFilesAsync = null;
        ShowMessageAsync = null;
    }
}
