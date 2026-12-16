using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibVLCSharp.Shared;
using VideoSplitter.Models;
using VideoSplitter.Services;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace VideoSplitter.ViewModels;

public sealed partial class PlayerViewModel : ObservableObject, IDisposable
{
    private const long ScrubThrottleMilliseconds = 90;

    public static readonly string[] SupportedVideoExtensions =
    [
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".ts", ".wmv", ".flv", ".mpg"
    ];

    private readonly VlcMediaPlayer _mediaPlayer;
    private readonly LibVLC _libVlc;
    private readonly IFfmpegService _ffmpegService;
    private readonly IThumbnailPreloadService _thumbnailPreloadService;
    private readonly IRangeThumbnailService _rangeThumbnailService;
    private readonly IHoverThumbnailService _hoverThumbnailService;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _vlcSeekLock = new(1, 1);
    private readonly object _seekSignalLock = new();

    private CancellationTokenSource? _openCts;
    private CancellationTokenSource? _thumbnailCts;
    private CancellationTokenSource? _rangeThumbnailCts;
    private TaskCompletionSource<long>? _pendingSeekTcs;
    private Media? _currentMedia;
    private int _pauseOnFirstPlay;
    private int _suppressPlayingEvents;
    private int _userPlayIntended;
    private int _hasVoutForCurrentOpen;
    private long _openGeneration;
    private long _seekGeneration;
    private long _stepGeneration;
    private long _pendingSeekTargetMs = -1;
    private long _lastSeekTargetMs = -1;
    private long _seekSuppressUntilTick;
    private long _lastScrubSeekTickMs;
    private bool _disposed;

    public IHoverThumbnailService HoverThumbnails => _hoverThumbnailService;

    public IReadOnlyList<double> SpeedOptions { get; } = [0.5, 1.0, 1.5, 2.0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MediaSummary))]
    [NotifyPropertyChangedFor(nameof(IsPortraitVideo))]
    private MediaInfo? _mediaInfo;

    public bool IsPortraitVideo => MediaInfo is { Width: > 0, Height: > 0 } info && info.Width < info.Height;

    public string MediaSummary => MediaInfo is { } info
        ? $"{info.Width}x{info.Height} · {info.Fps:F2} fps · {info.VideoCodec}"
        : "Aucun fichier chargé";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(PlayPauseCommand),
        nameof(StepForwardCommand),
        nameof(StepBackwardCommand),
        nameof(SkipForward5sCommand),
        nameof(SkipBackward5sCommand),
        nameof(GoToStartCommand),
        nameof(GoToEndCommand),
        nameof(ToggleMuteCommand),
        nameof(OpenInExternalPlayerCommand))]
    private bool _isMediaLoaded;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private TimeSpan _position;

    [ObservableProperty]
    private TimeSpan _duration;

    [ObservableProperty]
    private int _volume = 100;

    [ObservableProperty]
    private bool _isMuted;

    [ObservableProperty]
    private double _speed = 1.0;

    [ObservableProperty]
    private IThumbnailProvider? _thumbnails;

    [ObservableProperty]
    private IRangeThumbnailProvider? _rangeThumbnails;

    [ObservableProperty]
    private bool _isGeneratingThumbnails;

    [ObservableProperty]
    private double _thumbnailProgress;

    [ObservableProperty]
    private string _thumbnailStatus = "En attente";

    public event EventHandler<string>? ErrorOccurred;
    public Func<Task<bool>>? BeforeOpenConfirmAsync { get; set; }
    public Func<Task<string?>>? PickVideoFileAsync { get; set; }

    public PlayerViewModel(
        VlcMediaPlayer mediaPlayer,
        LibVLC libVlc,
        IFfmpegService ffmpegService,
        IThumbnailPreloadService thumbnailPreloadService,
        IRangeThumbnailService rangeThumbnailService,
        IHoverThumbnailService hoverThumbnailService,
        IAppLogger logger)
    {
        _mediaPlayer = mediaPlayer;
        _libVlc = libVlc;
        _ffmpegService = ffmpegService;
        _thumbnailPreloadService = thumbnailPreloadService;
        _rangeThumbnailService = rangeThumbnailService;
        _hoverThumbnailService = hoverThumbnailService;
        _logger = logger;

        _mediaPlayer.EnableMouseInput = false;
        _mediaPlayer.EnableKeyInput = false;

        AttachMediaPlayerEvents();
    }

    public static bool IsSupportedVideoFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string ext = Path.GetExtension(path);
        return SupportedVideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    partial void OnVolumeChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 100);
        if (clamped != value)
        {
            Volume = clamped;
            return;
        }

        _mediaPlayer.Volume = clamped;
    }

    partial void OnIsMutedChanged(bool value)
    {
        _mediaPlayer.Mute = value;
    }

    partial void OnSpeedChanged(double value)
    {
        if (value > 0)
        {
            _mediaPlayer.SetRate((float)value);
        }
    }

    [RelayCommand]
    private async Task OuvrirAsync()
    {
        if (PickVideoFileAsync is null)
        {
            return;
        }

        string? filePath = await PickVideoFileAsync.Invoke();
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            await OpenAsync(filePath);
        }
    }

    public Task OpenAsync(string path) => OpenCoreAsync(path, confirmBeforeOpen: true);

    public Task OpenPreProbedAsync(MediaInfo preProbed, bool confirmBeforeOpen = false)
        => OpenCoreAsync(preProbed.Path, confirmBeforeOpen, preProbed);

    public Task ReloadAfterOverwriteAsync(string path)
    {
        _thumbnailPreloadService.Invalidate(path);
        _hoverThumbnailService.Invalidate(path);
        return OpenCoreAsync(path, confirmBeforeOpen: false);
    }

    public async Task ReleaseMediaForOverwriteAsync()
    {
        _openCts?.Cancel();
        _openCts?.Dispose();
        _openCts = null;

        CancelThumbnailGeneration(notifyDetached: true);
        _hoverThumbnailService.Invalidate(MediaInfo?.Path);

        Interlocked.Increment(ref _openGeneration);
        Interlocked.Increment(ref _seekGeneration);
        Interlocked.Exchange(ref _pauseOnFirstPlay, 0);
        Interlocked.Exchange(ref _suppressPlayingEvents, 0);
        Interlocked.Exchange(ref _userPlayIntended, 0);
        Interlocked.Exchange(ref _pendingSeekTargetMs, -1);
        Interlocked.Exchange(ref _hasVoutForCurrentOpen, 0);
        Volatile.Write(ref _lastSeekTargetMs, -1);
        Volatile.Write(ref _seekSuppressUntilTick, 0);
        CancelPendingSeekSignal();

        await Task.Run(() =>
        {
            if (_mediaPlayer.State is VLCState.Playing or VLCState.Paused or VLCState.Ended or VLCState.Opening or VLCState.Buffering)
            {
                _mediaPlayer.Stop();
            }

            _mediaPlayer.Media = null;
        });

        _mediaPlayer.Mute = IsMuted;
        _currentMedia?.Dispose();
        _currentMedia = null;

        IsPlaying = false;
        IsMediaLoaded = false;
        Position = TimeSpan.Zero;
        Duration = TimeSpan.Zero;
        MediaInfo = null;

        // Laisser un court delai a Windows/LibVLC pour fermer le descripteur de fichier.
        await Task.Delay(60);
    }

    private async Task OpenCoreAsync(string path, bool confirmBeforeOpen, MediaInfo? preProbed = null)
    {
        if (confirmBeforeOpen && BeforeOpenConfirmAsync is not null)
        {
            bool shouldContinue = await BeforeOpenConfirmAsync.Invoke();
            if (!shouldContinue)
            {
                return;
            }
        }

        _openCts?.Cancel();
        _openCts?.Dispose();
        _openCts = new CancellationTokenSource();
        CancellationToken ct = _openCts.Token;

        CancelThumbnailGeneration(notifyDetached: false);

        IsLoading = true;
        _logger.Info($"Ouverture demandee : {path}");

        long generation = Interlocked.Increment(ref _openGeneration);

        try
        {
            MediaInfo info = preProbed ?? await _ffmpegService.ProbeAsync(path, ct);
            ct.ThrowIfCancellationRequested();

            if (_mediaPlayer.IsPlaying || _mediaPlayer.State == VLCState.Paused)
            {
                await Task.Run(() => _mediaPlayer.Stop(), ct);
            }

            _currentMedia?.Dispose();
            _currentMedia = new Media(_libVlc, path, FromType.FromPath);

            MediaInfo = info;
            Duration = info.Duration;
            Position = TimeSpan.Zero;
            IsMediaLoaded = true;
            IsPlaying = false;

            _mediaPlayer.Volume = Volume;
            _mediaPlayer.SetRate((float)Speed);

            Interlocked.Increment(ref _seekGeneration);
            Interlocked.Exchange(ref _suppressPlayingEvents, 0);
            Interlocked.Exchange(ref _userPlayIntended, 0);
            Interlocked.Exchange(ref _pendingSeekTargetMs, -1);
            Interlocked.Exchange(ref _hasVoutForCurrentOpen, 0);
            Interlocked.Exchange(ref _pauseOnFirstPlay, 1);
            Volatile.Write(ref _lastSeekTargetMs, -1);
            Volatile.Write(ref _seekSuppressUntilTick, 0);
            CancelPendingSeekSignal();

            // Couper temporairement le son pendant le pre-roll de la premiere image
            _mediaPlayer.Mute = true;

            if (!_mediaPlayer.Play(_currentMedia))
            {
                Interlocked.Exchange(ref _pauseOnFirstPlay, 0);
                _mediaPlayer.Mute = IsMuted;
                throw new InvalidOperationException("LibVLC n'a pas pu demarrer la lecture du media.");
            }

            ScheduleInitialPauseFallback(generation, 1500);
            _ = StartThumbnailGenerationAsync(info);
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _openGeneration) == generation)
            {
                Interlocked.Exchange(ref _pauseOnFirstPlay, 0);
                _mediaPlayer.Mute = IsMuted;
            }

            _logger.Info("Ouverture annulee.");
        }
        catch (MediaProbeException ex)
        {
            Interlocked.Exchange(ref _pauseOnFirstPlay, 0);
            _mediaPlayer.Mute = IsMuted;
            _logger.Error($"Echec d'ouverture ({path}) : {ex.UserMessage} | {ex.TechnicalDetails}", ex);
            ErrorOccurred?.Invoke(this, ex.UserMessage);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _pauseOnFirstPlay, 0);
            _mediaPlayer.Mute = IsMuted;
            _logger.Error($"Erreur inattendue lors de l'ouverture de {path}", ex);
            ErrorOccurred?.Invoke(this, $"Impossible d'ouvrir la video.\n\nDetail : {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task StartThumbnailGenerationAsync(MediaInfo info)
    {
        if (_disposed)
        {
            return;
        }

        if (_thumbnailPreloadService.TryGetReadyStore(info, out ThumbnailStore? readyStore) && readyStore is not null)
        {
            Thumbnails = readyStore;
            IsGeneratingThumbnails = false;
            ThumbnailProgress = 1.0;
            ThumbnailStatus = "Vignettes pretes";
            return;
        }

        var cts = new CancellationTokenSource();
        _thumbnailCts = cts;

        try
        {
            IsGeneratingThumbnails = true;
            ThumbnailProgress = 0.0;
            ThumbnailStatus = "Vignettes : 0 %";

            var progress = new Progress<double>(fraction =>
            {
                if (cts.IsCancellationRequested || _disposed)
                {
                    return;
                }

                ThumbnailProgress = fraction;
                int percent = (int)Math.Round(fraction * 100.0);
                ThumbnailStatus = $"Vignettes : {percent} %";
            });

            void AttachStore(ThumbnailStore store)
            {
                if (cts.IsCancellationRequested || _disposed)
                {
                    return;
                }

                if (Dispatcher.UIThread.CheckAccess())
                {
                    if (!cts.IsCancellationRequested && !_disposed)
                    {
                        Thumbnails = store;
                    }
                }
                else
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!cts.IsCancellationRequested && !_disposed)
                        {
                            Thumbnails = store;
                        }
                    });
                }
            }

            ThumbnailStore finalStore = await _thumbnailPreloadService
                .AcquireForActiveAsync(info, AttachStore, progress, cts.Token);

            if (!cts.IsCancellationRequested && !_disposed)
            {
                Thumbnails = finalStore;
                ThumbnailProgress = 1.0;
                ThumbnailStatus = "Vignettes pretes";
            }
        }
        catch (OperationCanceledException)
        {
            // Annulation normale lors du changement de video ou fermeture.
        }
        catch (Exception ex)
        {
            _logger.Error($"Vignettes indisponibles pour {info.Path}", ex);
            if (!cts.IsCancellationRequested && !_disposed)
            {
                ThumbnailProgress = 0.0;
                ThumbnailStatus = "Vignettes indisponibles";
            }
        }
        finally
        {
            if (ReferenceEquals(_thumbnailCts, cts))
            {
                IsGeneratingThumbnails = false;
            }
        }
    }

    public void RequestRangeThumbnails(double startSeconds, double endSeconds, double viewportWidth)
    {
        if (_disposed || MediaInfo is not { } media)
        {
            return;
        }

        _rangeThumbnailCts?.Cancel();
        _rangeThumbnailCts?.Dispose();
        var cts = new CancellationTokenSource();
        _rangeThumbnailCts = cts;

        _ = LoadRangeThumbnailsAsync(media, startSeconds, endSeconds, viewportWidth, cts);
    }

    public void ClearRangeThumbnails()
    {
        _rangeThumbnailCts?.Cancel();
        _rangeThumbnailCts?.Dispose();
        _rangeThumbnailCts = null;

        IRangeThumbnailProvider? previous = RangeThumbnails;
        if (previous is not null)
        {
            RangeThumbnails = null;
            previous.Dispose();
        }
    }

    private async Task LoadRangeThumbnailsAsync(
        MediaInfo media,
        double startSeconds,
        double endSeconds,
        double viewportWidth,
        CancellationTokenSource cts)
    {
        try
        {
            IRangeThumbnailProvider? provider = await Task.Run(
                () => _rangeThumbnailService.ExtractRangeAsync(media, startSeconds, endSeconds, viewportWidth, cts.Token),
                cts.Token);

            if (cts.IsCancellationRequested || _disposed || !ReferenceEquals(_rangeThumbnailCts, cts))
            {
                provider?.Dispose();
                return;
            }

            IRangeThumbnailProvider? previous = RangeThumbnails;
            RangeThumbnails = provider;
            previous?.Dispose();
        }
        catch (OperationCanceledException)
        {
            // Annulation normale lors d'un nouveau zoom ou sortie du zoom.
        }
    }

    private void CancelThumbnailGeneration(bool notifyDetached = true)
    {
        string? detachedPath = MediaInfo?.Path;

        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;

        // Ne pas disposer le ThumbnailStore : il est gere et mis en cache par ThumbnailPreloadService.
        Thumbnails = null;
        ClearRangeThumbnails();
        IsGeneratingThumbnails = false;
        ThumbnailProgress = 0.0;
        ThumbnailStatus = "En attente";

        if (notifyDetached)
        {
            _thumbnailPreloadService.NotifyActiveVideoDetached(detachedPath);
        }
    }

    [RelayCommand(CanExecute = nameof(IsMediaLoaded))]
    private void PlayPause()
    {
        if (!IsMediaLoaded)
        {
            return;
        }

        if (Interlocked.Exchange(ref _pauseOnFirstPlay, 0) == 1)
        {
            Volatile.Write(ref _userPlayIntended, 1);
            _mediaPlayer.Mute = IsMuted;
            if (_mediaPlayer.State == VLCState.Paused)
            {
                _mediaPlayer.Play();
            }

            IsPlaying = true;
            return;
        }

        if (Interlocked.Exchange(ref _suppressPlayingEvents, 0) == 1)
        {
            Volatile.Write(ref _userPlayIntended, 1);
            Interlocked.Increment(ref _seekGeneration);
            CancelPendingSeekSignal();
            _mediaPlayer.Mute = IsMuted;
            if (!_mediaPlayer.IsPlaying)
            {
                _mediaPlayer.Play();
            }

            IsPlaying = true;
            return;
        }

        if (_mediaPlayer.IsPlaying)
        {
            Volatile.Write(ref _userPlayIntended, 0);
            _mediaPlayer.SetPause(true);
            return;
        }

        if (_mediaPlayer.State == VLCState.Ended)
        {
            Volatile.Write(ref _userPlayIntended, 1);
            Interlocked.Exchange(ref _pauseOnFirstPlay, 0);
            Interlocked.Exchange(ref _pendingSeekTargetMs, -1);
            _mediaPlayer.Mute = IsMuted;
            _ = Task.Run(() =>
            {
                _mediaPlayer.Stop();
                _mediaPlayer.Play();
            });
            return;
        }

        Volatile.Write(ref _userPlayIntended, 1);
        _mediaPlayer.Play();
    }

    [RelayCommand(CanExecute = nameof(IsMediaLoaded))]
    private void StepForward()
    {
        if (!IsMediaLoaded)
        {
            return;
        }

        Volatile.Write(ref _userPlayIntended, 0);
        if (_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.SetPause(true);
        }

        double fps = MediaInfo is { Fps: > 0 } ? MediaInfo.Fps : 30.0;
        long stepMs = Math.Max(1L, (long)Math.Round(1000.0 / fps));
        long currentMs = _mediaPlayer.Time >= 0
            ? _mediaPlayer.Time
            : (long)Position.TotalMilliseconds;

        _mediaPlayer.NextFrame();

        long openGen = Volatile.Read(ref _openGeneration);
        long stepGen = Interlocked.Increment(ref _stepGeneration);
        TimeSpan estimated = ClampToDuration(TimeSpan.FromMilliseconds(currentMs + stepMs));
        Position = estimated;

        _ = Task.Run(async () =>
        {
            await Task.Delay(35).ConfigureAwait(false);
            if (_disposed
                || Volatile.Read(ref _openGeneration) != openGen
                || Volatile.Read(ref _stepGeneration) != stepGen)
            {
                return;
            }

            if (_mediaPlayer.State == VLCState.Paused)
            {
                long actualMs = _mediaPlayer.Time;
                if (actualMs > currentMs)
                {
                    TimeSpan synced = ClampToDuration(TimeSpan.FromMilliseconds(actualMs));
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_disposed
                            && Volatile.Read(ref _openGeneration) == openGen
                            && Volatile.Read(ref _stepGeneration) == stepGen
                            && !IsPlaying)
                        {
                            Position = synced;
                        }
                    });
                }
            }
        });
    }

    [RelayCommand(CanExecute = nameof(IsMediaLoaded))]
    private void StepBackward()
    {
        if (!IsMediaLoaded)
        {
            return;
        }

        Volatile.Write(ref _userPlayIntended, 0);
        if (_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.SetPause(true);
        }

        double fps = MediaInfo is { Fps: > 0 } ? MediaInfo.Fps : 30.0;
        long stepMs = Math.Max(1L, (long)Math.Round(1000.0 / fps));
        long currentMs = _mediaPlayer.Time >= 0
            ? _mediaPlayer.Time
            : (long)Position.TotalMilliseconds;
        long targetMs = Math.Max(0L, currentMs - stepMs);

        SeekInternal(TimeSpan.FromMilliseconds(targetMs), isFinalSeek: true, isStepBackward: true);
    }

    [RelayCommand(CanExecute = nameof(IsMediaLoaded))]
    private void SkipForward5s()
    {
        if (!IsMediaLoaded)
        {
            return;
        }

        SeekTo(Position + TimeSpan.FromSeconds(5));
    }

    [RelayCommand(CanExecute = nameof(IsMediaLoaded))]
    private void SkipBackward5s()
    {
        if (!IsMediaLoaded)
        {
            return;
        }

        SeekTo(Position - TimeSpan.FromSeconds(5));
    }

    [RelayCommand(CanExecute = nameof(IsMediaLoaded))]
    private void GoToStart()
    {
        if (IsMediaLoaded)
        {
            SeekTo(TimeSpan.Zero);
        }
    }

    [RelayCommand(CanExecute = nameof(IsMediaLoaded))]
    private void GoToEnd()
    {
        if (IsMediaLoaded)
        {
            SeekTo(Duration);
        }
    }

    [RelayCommand(CanExecute = nameof(IsMediaLoaded))]
    private void ToggleMute()
    {
        IsMuted = !IsMuted;
    }

    public void PauseIfPlaying()
    {
        Volatile.Write(ref _userPlayIntended, 0);
        if (Interlocked.Exchange(ref _suppressPlayingEvents, 0) == 1)
        {
            Interlocked.Increment(ref _seekGeneration);
            CancelPendingSeekSignal();
            _mediaPlayer.Mute = IsMuted;
        }

        if (_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.SetPause(true);
        }
    }

    [RelayCommand(CanExecute = nameof(IsMediaLoaded))]
    private void OpenInExternalPlayer()
    {
        if (!IsMediaLoaded || MediaInfo is not { } info)
        {
            return;
        }

        PauseIfPlaying();
        if (!ExternalPlayerLauncher.TryOpenInDefaultPlayer(info.Path, _logger, out string? errorMessage)
            && errorMessage is not null)
        {
            ErrorOccurred?.Invoke(this, errorMessage);
        }
    }

    public void SeekTo(TimeSpan target)
    {
        if (!IsMediaLoaded)
        {
            return;
        }

        SeekInternal(target, isFinalSeek: true);
    }

    public void SeekFromBar(TimeSpan target, bool isFinal)
    {
        if (!IsMediaLoaded)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (!isFinal && now - _lastScrubSeekTickMs < ScrubThrottleMilliseconds)
        {
            return;
        }

        _lastScrubSeekTickMs = now;
        SeekInternal(target, isFinalSeek: isFinal);
    }

    private void SeekInternal(TimeSpan target, bool isFinalSeek, bool isStepBackward = false)
    {
        TimeSpan clamped = ClampToDuration(target);

        long targetMs = (long)clamped.TotalMilliseconds;
        long openGen = Volatile.Read(ref _openGeneration);
        long seekGen = Interlocked.Increment(ref _seekGeneration);
        Interlocked.Increment(ref _stepGeneration);
        Volatile.Write(ref _lastSeekTargetMs, targetMs);
        Volatile.Write(ref _seekSuppressUntilTick, Environment.TickCount64 + 320);

        Position = clamped;

        if (_mediaPlayer.State == VLCState.Ended)
        {
            Interlocked.Exchange(ref _suppressPlayingEvents, 0);
            CancelPendingSeekSignal();
            long generation = Interlocked.Increment(ref _openGeneration);
            Interlocked.Exchange(ref _pendingSeekTargetMs, targetMs);
            Interlocked.Exchange(ref _hasVoutForCurrentOpen, 0);
            Interlocked.Exchange(ref _pauseOnFirstPlay, 1);
            _mediaPlayer.Mute = true;
            _ = Task.Run(() =>
            {
                _mediaPlayer.Stop();
                _mediaPlayer.Play();
            });
            ScheduleInitialPauseFallback(generation, 1000);
            return;
        }

        bool isPlayingNow = Volatile.Read(ref _userPlayIntended) == 1
            || IsPlaying
            || (_mediaPlayer.IsPlaying && Volatile.Read(ref _suppressPlayingEvents) == 0);
        if (isPlayingNow || !isFinalSeek)
        {
            _ = Task.Run(async () =>
            {
                await _vlcSeekLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_disposed
                        || Volatile.Read(ref _openGeneration) != openGen
                        || Volatile.Read(ref _seekGeneration) != seekGen)
                    {
                        return;
                    }

                    _mediaPlayer.Time = targetMs;
                }
                finally
                {
                    _vlcSeekLock.Release();
                }
            });
            return;
        }

        // En pause (LibVLC 3.x), SetTime seul peut laisser vout sur l'ancienne image (surtout WebM/MKV en decodage materiel).
        // Une micro-impulsion muette force le pipeline de decodage et VideoView a afficher exactement l'image cible.
        _ = Task.Run(async () =>
        {
            await _vlcSeekLock.WaitAsync().ConfigureAwait(false);
            bool didSuppress = false;
            try
            {
                if (_disposed
                    || Volatile.Read(ref _openGeneration) != openGen
                    || Volatile.Read(ref _seekGeneration) != seekGen
                    || Volatile.Read(ref _userPlayIntended) == 1)
                {
                    return;
                }

                if (_mediaPlayer.State != VLCState.Paused)
                {
                    _mediaPlayer.Time = targetMs;
                    return;
                }

                long preSeekMs = _mediaPlayer.Time;
                didSuppress = true;
                Interlocked.Exchange(ref _suppressPlayingEvents, 1);
                _mediaPlayer.Mute = true;
                _mediaPlayer.Time = targetMs;

                await Task.Delay(15).ConfigureAwait(false);
                if (_disposed
                    || Volatile.Read(ref _openGeneration) != openGen
                    || Volatile.Read(ref _seekGeneration) != seekGen
                    || Volatile.Read(ref _userPlayIntended) == 1)
                {
                    return;
                }

                TaskCompletionSource<long> frameSignal = ResetPendingSeekSignal();
                _mediaPlayer.SetPause(false);

                long deadlineTick = Environment.TickCount64 + 220;
                while (!_disposed
                    && Volatile.Read(ref _openGeneration) == openGen
                    && Volatile.Read(ref _seekGeneration) == seekGen
                    && Volatile.Read(ref _userPlayIntended) == 0)
                {
                    long remainingMs = deadlineTick - Environment.TickCount64;
                    if (remainingMs <= 0)
                    {
                        break;
                    }

                    Task completed = await Task.WhenAny(frameSignal.Task, Task.Delay((int)Math.Min(remainingMs, 220))).ConfigureAwait(false);
                    if (completed != frameSignal.Task)
                    {
                        break;
                    }

                    long signaledMs = await frameSignal.Task.ConfigureAwait(false);
                    bool closeToTarget = Math.Abs(signaledMs - targetMs) <= 1500;
                    bool stillAtOldPos = preSeekMs >= 0
                        && Math.Abs(preSeekMs - targetMs) > 120
                        && Math.Abs(signaledMs - preSeekMs) < 60
                        && Math.Abs(signaledMs - targetMs) > Math.Abs(signaledMs - preSeekMs);

                    if (closeToTarget && !stillAtOldPos)
                    {
                        await Task.Delay(isStepBackward ? 15 : 25).ConfigureAwait(false);
                        break;
                    }

                    frameSignal = ResetPendingSeekSignal();
                }

                if (_disposed
                    || Volatile.Read(ref _openGeneration) != openGen
                    || Volatile.Read(ref _seekGeneration) != seekGen
                    || Volatile.Read(ref _userPlayIntended) == 1)
                {
                    return;
                }

                _mediaPlayer.SetPause(true);
                for (int wait = 0; wait < 4 && _mediaPlayer.State != VLCState.Paused; wait++)
                {
                    await Task.Delay(20).ConfigureAwait(false);
                }

                if (!_disposed
                    && Volatile.Read(ref _openGeneration) == openGen
                    && Volatile.Read(ref _seekGeneration) == seekGen
                    && Volatile.Read(ref _userPlayIntended) == 0
                    && _mediaPlayer.State == VLCState.Paused)
                {
                    long actualMs = _mediaPlayer.Time;
                    if (actualMs >= 0 && Math.Abs(actualMs - targetMs) > 20)
                    {
                        TimeSpan synced = ClampToDuration(TimeSpan.FromMilliseconds(actualMs));
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_disposed
                                && Volatile.Read(ref _openGeneration) == openGen
                                && Volatile.Read(ref _seekGeneration) == seekGen
                                && Volatile.Read(ref _userPlayIntended) == 0)
                            {
                                Position = synced;
                            }
                        });
                    }
                }
            }
            finally
            {
                CancelPendingSeekSignal();
                if (didSuppress
                    && !_disposed
                    && Volatile.Read(ref _openGeneration) == openGen
                    && Volatile.Read(ref _pauseOnFirstPlay) == 0)
                {
                    if (Volatile.Read(ref _userPlayIntended) == 0 && _mediaPlayer.IsPlaying)
                    {
                        _mediaPlayer.SetPause(true);
                    }

                    _mediaPlayer.Mute = IsMuted;
                    Interlocked.Exchange(ref _suppressPlayingEvents, 0);
                }

                _vlcSeekLock.Release();
            }
        });
    }

    private TimeSpan ClampToDuration(TimeSpan target)
    {
        if (target < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return Duration > TimeSpan.Zero && target > Duration ? Duration : target;
    }

    private void AttachMediaPlayerEvents()
    {
        _mediaPlayer.TimeChanged += OnVlcTimeChanged;
        _mediaPlayer.LengthChanged += OnVlcLengthChanged;
        _mediaPlayer.Vout += OnVlcVout;
        _mediaPlayer.Playing += OnVlcPlaying;
        _mediaPlayer.Paused += OnVlcPaused;
        _mediaPlayer.Stopped += OnVlcStopped;
        _mediaPlayer.EndReached += OnVlcEndReached;
        _mediaPlayer.EncounteredError += OnVlcEncounteredError;
    }

    private void DetachMediaPlayerEvents()
    {
        _mediaPlayer.TimeChanged -= OnVlcTimeChanged;
        _mediaPlayer.LengthChanged -= OnVlcLengthChanged;
        _mediaPlayer.Vout -= OnVlcVout;
        _mediaPlayer.Playing -= OnVlcPlaying;
        _mediaPlayer.Paused -= OnVlcPaused;
        _mediaPlayer.Stopped -= OnVlcStopped;
        _mediaPlayer.EndReached -= OnVlcEndReached;
        _mediaPlayer.EncounteredError -= OnVlcEncounteredError;
    }

    private void OnVlcTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        long ms = Math.Max(0L, e.Time);

        if (Volatile.Read(ref _pauseOnFirstPlay) == 1
            && Volatile.Read(ref _hasVoutForCurrentOpen) == 1
            && ms > 0)
        {
            CompleteInitialPause(Volatile.Read(ref _openGeneration));
            return;
        }

        if (Volatile.Read(ref _pauseOnFirstPlay) == 1)
        {
            return;
        }

        if (Volatile.Read(ref _suppressPlayingEvents) == 1)
        {
            TaskCompletionSource<long>? tcs;
            lock (_seekSignalLock)
            {
                tcs = _pendingSeekTcs;
            }

            tcs?.TrySetResult(ms);
            return;
        }

        if (Environment.TickCount64 < Volatile.Read(ref _seekSuppressUntilTick)
            && Math.Abs(ms - Volatile.Read(ref _lastSeekTargetMs)) > 200)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && _mediaPlayer.State != VLCState.Ended)
            {
                Position = ClampToDuration(TimeSpan.FromMilliseconds(ms));
            }
        });
    }

    private void OnVlcLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        if (e.Length <= 0)
        {
            return;
        }

        long lengthMs = e.Length;
        long openGen = Volatile.Read(ref _openGeneration);
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || Volatile.Read(ref _openGeneration) != openGen)
            {
                return;
            }

            TimeSpan vlcDuration = TimeSpan.FromMilliseconds(lengthMs);
            if (Duration <= TimeSpan.Zero)
            {
                Duration = vlcDuration;
                return;
            }

            double currentSec = Duration.TotalSeconds;
            double vlcSec = vlcDuration.TotalSeconds;
            if (Math.Abs(vlcSec - currentSec) > 1.0)
            {
                _logger.Warn($"Ecart de duree ffprobe ({currentSec:F3}s) vs LibVLC ({vlcSec:F3}s) pour {Path.GetFileName(MediaInfo?.Path ?? string.Empty)}");

                // Si ffprobe a retourne une duree conteneur manifestement tronquee (ex. reinitialisation PTS dans un flux TS),
                // aligner l'axe temporel sur la duree de lecture reelle de LibVLC.
                if (vlcSec > currentSec * 1.35 && lengthMs >= 500)
                {
                    Duration = vlcDuration;
                }
            }
        });
    }

    private void OnVlcVout(object? sender, MediaPlayerVoutEventArgs e)
    {
        if (e.Count <= 0 || Volatile.Read(ref _pauseOnFirstPlay) != 1)
        {
            return;
        }

        Interlocked.Exchange(ref _hasVoutForCurrentOpen, 1);
        long gen = Volatile.Read(ref _openGeneration);

        long seekTarget = Volatile.Read(ref _pendingSeekTargetMs);
        if (seekTarget >= 0)
        {
            CompleteInitialPause(gen);
            return;
        }

        ScheduleInitialPauseFallback(gen, 280);
    }

    private void ScheduleInitialPauseFallback(long generation, int delayMs)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
            if (!_disposed
                && Volatile.Read(ref _openGeneration) == generation
                && Volatile.Read(ref _pauseOnFirstPlay) == 1)
            {
                CompleteInitialPause(generation);
            }
        });
    }

    private void CompleteInitialPause(long generation)
    {
        if (_disposed || Volatile.Read(ref _openGeneration) != generation)
        {
            return;
        }

        if (Interlocked.Exchange(ref _pauseOnFirstPlay, 0) != 1)
        {
            return;
        }

        long seekTarget = Interlocked.Exchange(ref _pendingSeekTargetMs, -1);
        bool targetMute = IsMuted;
        float targetRate = Speed > 0 ? (float)Speed : 1.0f;
        _ = Task.Run(() =>
        {
            if (_disposed || Volatile.Read(ref _openGeneration) != generation)
            {
                return;
            }

            _mediaPlayer.Time = seekTarget >= 0 ? seekTarget : 0;

            _mediaPlayer.SetPause(true);
            _mediaPlayer.Mute = targetMute;
            _mediaPlayer.SetRate(targetRate);
        });

        TimeSpan uiPos = seekTarget >= 0 ? TimeSpan.FromMilliseconds(seekTarget) : TimeSpan.Zero;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && Volatile.Read(ref _openGeneration) == generation)
            {
                IsPlaying = false;
                Position = uiPos;
            }
        });
    }

    private void OnVlcPlaying(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _pauseOnFirstPlay) == 1 || Volatile.Read(ref _suppressPlayingEvents) == 1)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                {
                    IsPlaying = false;
                }
            });
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                IsPlaying = true;
            }
        });
    }

    private void OnVlcPaused(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _suppressPlayingEvents) == 1)
        {
            return;
        }

        Volatile.Write(ref _userPlayIntended, 0);

        long openGen = Volatile.Read(ref _openGeneration);
        long seekGen = Volatile.Read(ref _seekGeneration);
        long stepGen = Volatile.Read(ref _stepGeneration);

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                IsPlaying = false;
            }
        });

        _ = Task.Run(async () =>
        {
            foreach (int delayMs in new[] { 25, 95 })
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                if (_disposed
                    || Volatile.Read(ref _openGeneration) != openGen
                    || Volatile.Read(ref _seekGeneration) != seekGen
                    || Volatile.Read(ref _stepGeneration) != stepGen
                    || Volatile.Read(ref _suppressPlayingEvents) == 1)
                {
                    return;
                }

                if (_mediaPlayer.State == VLCState.Paused)
                {
                    long actualMs = _mediaPlayer.Time;
                    if (actualMs >= 0)
                    {
                        TimeSpan synced = ClampToDuration(TimeSpan.FromMilliseconds(actualMs));
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_disposed
                                && Volatile.Read(ref _openGeneration) == openGen
                                && Volatile.Read(ref _seekGeneration) == seekGen
                                && Volatile.Read(ref _stepGeneration) == stepGen
                                && Volatile.Read(ref _suppressPlayingEvents) == 0
                                && !IsPlaying)
                            {
                                Position = synced;
                            }
                        });
                    }
                }
            }
        });
    }

    private TaskCompletionSource<long> ResetPendingSeekSignal()
    {
        TaskCompletionSource<long>? previous;
        var next = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_seekSignalLock)
        {
            previous = _pendingSeekTcs;
            _pendingSeekTcs = next;
        }

        previous?.TrySetCanceled();
        return next;
    }

    private void CancelPendingSeekSignal()
    {
        TaskCompletionSource<long>? previous;
        lock (_seekSignalLock)
        {
            previous = _pendingSeekTcs;
            _pendingSeekTcs = null;
        }

        previous?.TrySetCanceled();
    }

    private void OnVlcStopped(object? sender, EventArgs e)
    {
        Volatile.Write(ref _userPlayIntended, 0);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                IsPlaying = false;
            }
        });
    }

    private void OnVlcEndReached(object? sender, EventArgs e)
    {
        Volatile.Write(ref _userPlayIntended, 0);
        bool wasPreRoll = Interlocked.Exchange(ref _pauseOnFirstPlay, 0) == 1;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                if (wasPreRoll)
                {
                    _mediaPlayer.Mute = IsMuted;
                }

                IsPlaying = false;
                Position = Duration;
            }
        });
    }

    private void OnVlcEncounteredError(object? sender, EventArgs e)
    {
        Interlocked.Exchange(ref _pauseOnFirstPlay, 0);
        _logger.Error("LibVLC a rencontre une erreur de lecture.");
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                _mediaPlayer.Mute = IsMuted;
                IsPlaying = false;
                ErrorOccurred?.Invoke(this, "Une erreur est survenue pendant la lecture de la video.");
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
        Interlocked.Exchange(ref _suppressPlayingEvents, 0);
        CancelPendingSeekSignal();
        DetachMediaPlayerEvents();

        _openCts?.Cancel();
        _openCts?.Dispose();
        _openCts = null;

        CancelThumbnailGeneration();

        _currentMedia?.Dispose();
        _currentMedia = null;
    }
}
