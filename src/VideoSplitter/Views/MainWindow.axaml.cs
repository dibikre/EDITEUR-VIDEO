using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using VideoSplitter.Models;
using VideoSplitter.Services;
using VideoSplitter.ViewModels;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace VideoSplitter.Views;

public partial class MainWindow : Window
{
    private const double StartupScreenRatio = 0.97;

    private static readonly FilePickerFileType VideoFileType = new("Fichiers vidéo")
    {
        Patterns = ["*.mp4", "*.mkv", "*.mov", "*.avi", "*.webm", "*.m4v", "*.ts", "*.wmv", "*.flv", "*.mpg"]
    };

    private readonly MainViewModel _viewModel = null!;
    private readonly VlcMediaPlayer _mediaPlayer = null!;
    private readonly IAppLogger _logger = null!;
    private SegmentRowViewModel? _mouseDownAlreadySelectedRow;
    private CompilationVideoItemViewModel? _compilationDragCandidate;
    private CompilationVideoItemViewModel? _compilationDraggingItem;
    private Point _compilationDragStartPoint;
    private bool _isDraggingCompilationItem;
    private bool _isClosingAfterExportCancel;
    private bool _isClosingPromptOpen;
    private bool _isPortraitLayout;
    private bool _startupBoundsApplied;
    private bool _isPointerOverVideoHost;
    private bool _isPointerOverPlaybackOverlay;
    private readonly DispatcherTimer _videoHoverHideTimer = null!;
    private SettingsDialog? _activeSettingsDialog;

    public MainWindow()
    {
        InitializeComponent();
    }

    [ActivatorUtilitiesConstructor]
    public MainWindow(MainViewModel viewModel, VlcMediaPlayer mediaPlayer, IAppLogger logger)
    {
        InitializeComponent();

        _viewModel = viewModel;
        DataContext = _viewModel;
        _mediaPlayer = mediaPlayer;
        _logger = logger;

        ApplyStartupWindowBounds();
        ConfigureBridges();

        _videoHoverHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(220)
        };
        _videoHoverHideTimer.Tick += OnVideoHoverHideTimerTick;

        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
        Deactivated += OnWindowDeactivated;
        PositionChanged += OnWindowPositionChanged;
        VideoHostBorder.SizeChanged += OnVideoHostSizeChanged;
        PlaybackHoverPopup.Opened += OnPlaybackHoverPopupOpened;
        OverlaySpeedComboBox.DropDownClosed += OnOverlaySpeedDropDownClosed;
        OverlaySeekBar.SeekCompleted += OnOverlaySeekBarSeekCompleted;
        _viewModel.Player.ErrorOccurred += OnPlayerErrorOccurred;
        _viewModel.Player.PropertyChanged += OnPlayerPropertyChanged;

        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DropEvent, OnWindowDrop, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnWindowTunnelKeyDown, RoutingStrategies.Tunnel);

        SegmentsListBox.AddHandler(PointerPressedEvent, OnSegmentsListPointerPressed, RoutingStrategies.Tunnel);
        SegmentsListBox.AddHandler(PointerReleasedEvent, OnSegmentsListPointerReleased, RoutingStrategies.Tunnel);

        CompilationVideosListBox.SelectionChanged += OnCompilationListSelectionChanged;
        CompilationVideosListBox.AddHandler(PointerPressedEvent, OnCompilationListPointerPressed, RoutingStrategies.Tunnel);
        CompilationVideosListBox.AddHandler(PointerMovedEvent, OnCompilationListPointerMoved, RoutingStrategies.Tunnel);
        CompilationVideosListBox.AddHandler(PointerReleasedEvent, OnCompilationListPointerReleased, RoutingStrategies.Tunnel);
        CompilationVideosListBox.AddHandler(PointerCaptureLostEvent, OnCompilationListPointerCaptureLost, RoutingStrategies.Tunnel);
    }

    private void ConfigureBridges()
    {
        _viewModel.PickVideoFilesAsync = async () =>
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Ouvrir une ou plusieurs vidéos",
                    AllowMultiple = true,
                    FileTypeFilter = [VideoFileType, FilePickerFileTypes.All]
                });

            var paths = new List<string>(files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                string? localPath = files[i].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(localPath))
                {
                    paths.Add(localPath);
                }
            }

            return paths;
        };

        _viewModel.Player.PickVideoFileAsync = async () =>
        {
            IReadOnlyList<string> paths = _viewModel.PickVideoFilesAsync is not null
                ? await _viewModel.PickVideoFilesAsync.Invoke()
                : Array.Empty<string>();
            return paths.Count > 0 ? paths[0] : null;
        };

        _viewModel.ShowMessageAsync = message =>
            ShowDialogMessageAsync("VideoSplitter — Information", message, isConfirmation: false);

        _viewModel.ConfirmAbortExportForOpenAsync = () =>
            ShowDialogMessageAsync(
                "VideoSplitter — Confirmation",
                "Un export est en cours. L'annuler et ouvrir la nouvelle vidéo ?",
                isConfirmation: true);

        _viewModel.Settings.PickFolderAsync = async initialDirectory =>
        {
            IStorageProvider provider = _activeSettingsDialog?.StorageProvider ?? StorageProvider;
            IStorageFolder? suggestedLocation = null;
            if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            {
                suggestedLocation = await provider.TryGetFolderFromPathAsync(initialDirectory);
            }

            IReadOnlyList<IStorageFolder> folders = await provider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = "Choisir le dossier de sortie",
                    AllowMultiple = false,
                    SuggestedStartLocation = suggestedLocation
                });

            return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        };

        _viewModel.Export.ConfigureBridges(
            sourceProvider: () => (_viewModel.Player.MediaInfo, _viewModel.Edit.Segments, _viewModel.Edit.Keyframes),
            fastCutWarningPrompt: async (outOfKeyframeCount, keyframesUnavailable, allowPerSegmentPrecise) =>
            {
                var dialog = new FastCutWarningDialog(outOfKeyframeCount, keyframesUnavailable, allowPerSegmentPrecise);
                return await dialog.ShowDialog<FastCutWarningChoice>(this);
            },
            conflictPrompt: async conflictingPaths =>
            {
                var dialog = new ExportConflictDialog(conflictingPaths);
                return await dialog.ShowDialog<ConflictPolicy?>(this);
            },
            confirmContinuePrompt: message =>
                ShowDialogMessageAsync("VideoSplitter — Avertissement", message, isConfirmation: true),
            errorPrompt: message =>
                ShowDialogMessageAsync("VideoSplitter — Erreur d'export", message, isConfirmation: false),
            copyTextAction: async text =>
            {
                if (Clipboard is not null)
                {
                    await Clipboard.SetTextAsync(text);
                }
            });

        _viewModel.Export.ConfigureExternalPlayback(
            externalPlaybackPrompt: message =>
                ShowDialogMessageAsync("VideoSplitter — Lecture externe", message, isConfirmation: true),
            pauseInternalPlayerAction: () => _viewModel.Player.PauseIfPlaying());

        _viewModel.Export.ConfigureDeleteSourcePrompt(message =>
            ShowDialogMessageAsync("VideoSplitter — Supprimer la source", message, isConfirmation: true));
    }

    private async void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        var dialog = new SettingsDialog(_viewModel.Settings, _viewModel.Export.IsExporting);
        _activeSettingsDialog = dialog;
        try
        {
            await dialog.ShowDialog(this);
        }
        finally
        {
            _activeSettingsDialog = null;
        }
    }

    private async void OnUnloadOrDeleteVideoClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Player.MediaInfo is not { } media)
        {
            return;
        }

        var dialog = new CloseOrDeleteVideoDialog(media.Path);
        CloseOrDeleteChoice choice = await dialog.ShowDialog<CloseOrDeleteChoice>(this);
        if (choice == CloseOrDeleteChoice.Cancel)
        {
            return;
        }

        string? error = await _viewModel.UnloadCurrentVideoAsync(
            deleteSourceFile: choice == CloseOrDeleteChoice.DeleteFileAndUnload);

        if (!string.IsNullOrEmpty(error))
        {
            await ShowDialogMessageAsync("VideoSplitter — Suppression impossible", error, isConfirmation: false);
        }
    }

    private Task<bool> ShowDialogMessageAsync(string title, string message, bool isConfirmation)
    {
        var dialog = new MessageDialog(title, message, isConfirmation);
        return dialog.ShowDialog<bool>(this);
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (!_startupBoundsApplied)
        {
            ApplyStartupWindowBounds();
        }

        if (LecteurVideoView.MediaPlayer is null)
        {
            LecteurVideoView.MediaPlayer = _mediaPlayer;
            _logger.Info("MediaPlayer LibVLC associe a VideoView (Avalonia).");
        }

        DisableNativeVideoHitTest();
        ApplyResponsiveLayout(_viewModel.Player.IsPortraitVideo);
    }

    private void ApplyStartupWindowBounds()
    {
        if (Design.IsDesignMode)
        {
            return;
        }

        Screen? screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }

        PixelRect workingArea = screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0
            ? screen.WorkingArea
            : screen.Bounds;
        if (workingArea.Width <= 0 || workingArea.Height <= 0)
        {
            return;
        }

        double scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        double maxDipWidth = workingArea.Width / scaling;
        double maxDipHeight = workingArea.Height / scaling;

        double targetDipWidth = Math.Round(maxDipWidth * StartupScreenRatio);
        double targetDipHeight = Math.Round(maxDipHeight * StartupScreenRatio);

        double finalDipWidth = Math.Clamp(targetDipWidth, Math.Min(MinWidth, maxDipWidth), maxDipWidth);
        double finalDipHeight = Math.Clamp(targetDipHeight, Math.Min(MinHeight, maxDipHeight), maxDipHeight);

        WindowState = WindowState.Normal;
        Width = finalDipWidth;
        Height = finalDipHeight;

        int pixelWidth = (int)Math.Round(finalDipWidth * scaling);
        int pixelHeight = (int)Math.Round(finalDipHeight * scaling);
        int posX = workingArea.X + Math.Max(0, (workingArea.Width - pixelWidth) / 2);
        int posY = workingArea.Y + Math.Max(0, (workingArea.Height - pixelHeight) / 2);

        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(posX, posY);
        _startupBoundsApplied = true;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (_isClosingAfterExportCancel || !_viewModel.Export.IsExporting)
        {
            return;
        }

        e.Cancel = true;
        if (_isClosingPromptOpen)
        {
            return;
        }

        _isClosingPromptOpen = true;
        _ = ConfirmCancelExportAndCloseAsync();
    }

    private async Task ConfirmCancelExportAndCloseAsync()
    {
        try
        {
            bool shouldQuit = await ShowDialogMessageAsync(
                "VideoSplitter — Confirmation",
                "Un export est en cours. L'annuler et quitter l'application ?",
                isConfirmation: true);

            if (shouldQuit)
            {
                await _viewModel.Export.CancelAndWaitAsync(TimeSpan.FromSeconds(5));
                _isClosingAfterExportCancel = true;
                Close();
            }
        }
        finally
        {
            _isClosingPromptOpen = false;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _videoHoverHideTimer.Stop();
        _videoHoverHideTimer.Tick -= OnVideoHoverHideTimerTick;
        HidePlaybackHoverPopupImmediate();

        Opened -= OnWindowOpened;
        Closed -= OnWindowClosed;
        Deactivated -= OnWindowDeactivated;
        PositionChanged -= OnWindowPositionChanged;
        VideoHostBorder.SizeChanged -= OnVideoHostSizeChanged;
        PlaybackHoverPopup.Opened -= OnPlaybackHoverPopupOpened;
        OverlaySpeedComboBox.DropDownClosed -= OnOverlaySpeedDropDownClosed;
        OverlaySeekBar.SeekCompleted -= OnOverlaySeekBarSeekCompleted;
        _viewModel.Player.ErrorOccurred -= OnPlayerErrorOccurred;
        _viewModel.Player.PropertyChanged -= OnPlayerPropertyChanged;
        _viewModel.Player.PickVideoFileAsync = null;
        _viewModel.PickVideoFilesAsync = null;
        _viewModel.ShowMessageAsync = null;
        _viewModel.Settings.PickFolderAsync = null;
        _viewModel.ConfirmAbortExportForOpenAsync = null;

        RemoveHandler(DragDrop.DragOverEvent, OnWindowDragOver);
        RemoveHandler(DragDrop.DropEvent, OnWindowDrop);
        RemoveHandler(KeyDownEvent, OnWindowTunnelKeyDown);

        SegmentsListBox.RemoveHandler(PointerPressedEvent, OnSegmentsListPointerPressed);
        SegmentsListBox.RemoveHandler(PointerReleasedEvent, OnSegmentsListPointerReleased);

        CompilationVideosListBox.SelectionChanged -= OnCompilationListSelectionChanged;
        CompilationVideosListBox.RemoveHandler(PointerPressedEvent, OnCompilationListPointerPressed);
        CompilationVideosListBox.RemoveHandler(PointerMovedEvent, OnCompilationListPointerMoved);
        CompilationVideosListBox.RemoveHandler(PointerReleasedEvent, OnCompilationListPointerReleased);
        CompilationVideosListBox.RemoveHandler(PointerCaptureLostEvent, OnCompilationListPointerCaptureLost);

        // Detacher le lecteur avant la liberation du conteneur DI dans App.OnDesktopExit.
        LecteurVideoView.MediaPlayer = null;
        _viewModel.Settings.SaveNow();
        _logger.Info("Fenetre principale fermee.");
    }

    private void OnPlayerErrorOccurred(object? sender, string message)
    {
        _ = ShowDialogMessageAsync("VideoSplitter — Erreur", message, isConfirmation: false);
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.IsPortraitVideo))
        {
            ApplyResponsiveLayout(_viewModel.Player.IsPortraitVideo);
        }
        else if (e.PropertyName == nameof(PlayerViewModel.IsMediaLoaded))
        {
            if (_viewModel.Player.IsMediaLoaded)
            {
                Dispatcher.UIThread.Post(DisableNativeVideoHitTest, DispatcherPriority.Loaded);
                if (_isPointerOverVideoHost)
                {
                    ShowPlaybackHoverPopup();
                }
            }
            else
            {
                HidePlaybackHoverPopupImmediate();
            }
        }
    }

    private void OnVideoHostPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_viewModel.Player.IsMediaLoaded)
        {
            return;
        }

        if (IsSourceInsidePlaybackOverlay(e.Source))
        {
            return;
        }

        if (!e.GetCurrentPoint(VideoHostBorder).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _viewModel.Player.PlayPauseCommand.Execute(null);
        e.Handled = true;
    }

    private bool IsSourceInsidePlaybackOverlay(object? source)
    {
        if (source is not Visual visual)
        {
            return false;
        }

        Visual? node = visual;
        while (node is not null)
        {
            if (ReferenceEquals(node, PlaybackOverlayBorder))
            {
                return true;
            }

            node = node.GetVisualParent();
        }

        return false;
    }

    private void OnVideoHostPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerOverVideoHost = true;
        _videoHoverHideTimer.Stop();
        ShowPlaybackHoverPopup();
    }

    private void OnVideoHostPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_viewModel.Player.IsMediaLoaded)
        {
            return;
        }

        _isPointerOverVideoHost = true;
        _videoHoverHideTimer.Stop();
        if (!PlaybackHoverPopup.IsOpen)
        {
            ShowPlaybackHoverPopup();
        }
    }

    private void OnVideoHostPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerOverVideoHost = false;
        ScheduleHidePlaybackHoverPopup();
    }

    private void OnPlaybackOverlayPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerOverPlaybackOverlay = true;
        _videoHoverHideTimer.Stop();
    }

    private void OnPlaybackOverlayPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerOverPlaybackOverlay = false;
        ScheduleHidePlaybackHoverPopup();
    }

    private void OnOverlaySpeedDropDownClosed(object? sender, EventArgs e)
    {
        if (!_isPointerOverVideoHost && !_isPointerOverPlaybackOverlay)
        {
            ScheduleHidePlaybackHoverPopup();
        }
    }

    private void OnOverlaySeekBarSeekCompleted(object? sender, TimeSpan target)
    {
        if (!_isPointerOverVideoHost && !_isPointerOverPlaybackOverlay)
        {
            ScheduleHidePlaybackHoverPopup();
        }
    }

    private void OnPlaybackHoverPopupOpened(object? sender, EventArgs e)
    {
        if (OperatingSystem.IsWindows()
            && TopLevel.GetTopLevel(PlaybackOverlayBorder)?.TryGetPlatformHandle()?.Handle is nint hwnd
            && hwnd != IntPtr.Zero)
        {
            nint exStyle = GetWindowLongPtr(hwnd, GwlExStyle);
            nint updatedStyle = (nint)((long)exStyle | WsExNoActivate);
            if (updatedStyle != exStyle)
            {
                SetWindowLongPtr(hwnd, GwlExStyle, updatedStyle);
            }
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (OverlaySpeedComboBox.IsDropDownOpen || OverlaySeekBar.IsDragging)
        {
            return;
        }

        HidePlaybackHoverPopupImmediate();
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (PlaybackHoverPopup.IsOpen)
        {
            HidePlaybackHoverPopupImmediate();
        }
    }

    private void OnVideoHostSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (PlaybackHoverPopup.IsOpen)
        {
            UpdatePlaybackHoverPopupLayout();
        }
    }

    private void OnVideoHoverHideTimerTick(object? sender, EventArgs e)
    {
        _videoHoverHideTimer.Stop();
        if (_isPointerOverVideoHost
            || _isPointerOverPlaybackOverlay
            || OverlaySpeedComboBox.IsDropDownOpen
            || OverlaySeekBar.IsDragging)
        {
            return;
        }

        PlaybackHoverPopup.IsOpen = false;
    }

    private void ShowPlaybackHoverPopup()
    {
        if (!_viewModel.Player.IsMediaLoaded || !IsVisible)
        {
            return;
        }

        if (!UpdatePlaybackHoverPopupLayout())
        {
            return;
        }

        bool wasOpen = PlaybackHoverPopup.IsOpen;
        PlaybackHoverPopup.IsOpen = true;
        if (!wasOpen)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (PlaybackHoverPopup.IsOpen)
                {
                    UpdatePlaybackHoverPopupLayout();
                }
            }, DispatcherPriority.Render);
        }
    }

    private void ScheduleHidePlaybackHoverPopup()
    {
        if (!PlaybackHoverPopup.IsOpen)
        {
            return;
        }

        _videoHoverHideTimer.Stop();
        _videoHoverHideTimer.Start();
    }

    private void HidePlaybackHoverPopupImmediate()
    {
        _videoHoverHideTimer.Stop();
        _isPointerOverVideoHost = false;
        _isPointerOverPlaybackOverlay = false;
        if (PlaybackHoverPopup.IsOpen)
        {
            PlaybackHoverPopup.IsOpen = false;
        }
    }

    private bool UpdatePlaybackHoverPopupLayout()
    {
        double hostWidth = VideoHostBorder.Bounds.Width;
        double hostHeight = VideoHostBorder.Bounds.Height;
        if (hostWidth <= 40.0 || hostHeight <= 40.0)
        {
            return false;
        }

        double minOverlayWidth = Math.Min(260.0, Math.Max(180.0, hostWidth - 16.0));
        double targetWidth = Math.Clamp(hostWidth - 24.0, minOverlayWidth, 780.0);

        ConfigurePlaybackHeaderForWidth(targetWidth);
        PlaybackOverlayBorder.Width = targetWidth;
        PlaybackOverlayBorder.Measure(new Size(targetWidth, double.PositiveInfinity));

        double measuredHeight = PlaybackOverlayBorder.DesiredSize.Height;
        double overlayHeight = measuredHeight > 0
            ? measuredHeight
            : (PlaybackOverlayBorder.Bounds.Height > 0 ? PlaybackOverlayBorder.Bounds.Height : 76.0);

        const double bottomMargin = 14.0;
        double horizontalOffset = Math.Max(0.0, (hostWidth - targetWidth) / 2.0);
        double maxUpwardOffset = Math.Max(48.0, hostHeight - 16.0);
        double verticalOffset = -Math.Min(maxUpwardOffset, overlayHeight + bottomMargin);

        PlaybackHoverPopup.HorizontalOffset = horizontalOffset;
        PlaybackHoverPopup.VerticalOffset = verticalOffset;
        return true;
    }

    private void DisableNativeVideoHitTest()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        IntPtr mainHwnd = this.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (mainHwnd == IntPtr.Zero)
        {
            return;
        }

        EnumChildWindows(
            mainHwnd,
            (childHwnd, _) =>
            {
                if (IsWindowEnabled(childHwnd))
                {
                    EnableWindow(childHwnd, false);
                }

                return true;
            },
            IntPtr.Zero);
    }

    private const int GwlExStyle = -20;
    private const long WsExNoActivate = 0x08000000L;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool bEnable);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = false)]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = false)]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    private void ApplyResponsiveLayout(bool isPortrait)
    {
        if (_isPortraitLayout == isPortrait)
        {
            return;
        }

        _isPortraitLayout = isPortrait;

        if (isPortrait)
        {
            MainWorkspaceGrid.ColumnDefinitions = ColumnDefinitions.Parse("*,500");
            MainWorkspaceGrid.RowDefinitions = RowDefinitions.Parse("*,Auto");

            Grid.SetRow(VideoHostBorder, 0);
            Grid.SetColumn(VideoHostBorder, 0);
            Grid.SetColumnSpan(VideoHostBorder, 1);

            Grid.SetRow(TimelineBorder, 1);
            Grid.SetColumn(TimelineBorder, 0);
            Grid.SetColumnSpan(TimelineBorder, 2);
            TimelineBorder.BorderThickness = new Thickness(0);

            BottomPanelsBorder.IsVisible = false;
            PortraitRightHostBorder.IsVisible = true;
            Grid.SetRow(PortraitRightHostBorder, 0);
            Grid.SetColumn(PortraitRightHostBorder, 1);

            DetachFromPanelParent(CompilationVideosBorder);
            DetachFromPanelParent(SegmentsCardBorder);
            DetachFromPanelParent(ExportOptionsBorder);
            DetachFromPanelParent(ExportProgressBorder);

            ConfigurePanelCardsForPortrait(true);

            Grid.SetRow(CompilationVideosBorder, 0);
            Grid.SetColumn(CompilationVideosBorder, 0);
            Grid.SetColumnSpan(CompilationVideosBorder, 1);

            Grid.SetRow(SegmentsCardBorder, 0);
            Grid.SetColumn(SegmentsCardBorder, 0);

            Grid.SetRow(ExportOptionsBorder, 0);
            Grid.SetColumn(ExportOptionsBorder, 0);

            Grid.SetRow(ExportProgressBorder, 0);
            Grid.SetColumn(ExportProgressBorder, 0);

            PortraitRightStack.Children.Add(CompilationVideosBorder);
            PortraitRightStack.Children.Add(SegmentsCardBorder);
            PortraitRightStack.Children.Add(ExportOptionsBorder);
            PortraitRightStack.Children.Add(ExportProgressBorder);
        }
        else
        {
            MainWorkspaceGrid.ColumnDefinitions = ColumnDefinitions.Parse("*,340");
            MainWorkspaceGrid.RowDefinitions = RowDefinitions.Parse("*,Auto,Auto");

            Grid.SetRow(VideoHostBorder, 0);
            Grid.SetColumn(VideoHostBorder, 0);
            Grid.SetColumnSpan(VideoHostBorder, 1);

            Grid.SetRow(TimelineBorder, 1);
            Grid.SetColumn(TimelineBorder, 0);
            Grid.SetColumnSpan(TimelineBorder, 2);
            TimelineBorder.BorderThickness = new Thickness(0, 0, 0, 1);

            Grid.SetRow(BottomPanelsBorder, 2);
            Grid.SetColumn(BottomPanelsBorder, 0);
            Grid.SetColumnSpan(BottomPanelsBorder, 2);

            PortraitRightHostBorder.IsVisible = false;
            BottomPanelsBorder.IsVisible = true;

            DetachFromPanelParent(CompilationVideosBorder);
            DetachFromPanelParent(SegmentsCardBorder);
            DetachFromPanelParent(ExportOptionsBorder);
            DetachFromPanelParent(ExportProgressBorder);

            ConfigurePanelCardsForPortrait(false);

            Grid.SetRow(CompilationVideosBorder, 0);
            Grid.SetColumn(CompilationVideosBorder, 1);
            Grid.SetColumnSpan(CompilationVideosBorder, 1);
            MainWorkspaceGrid.Children.Add(CompilationVideosBorder);

            Grid.SetRow(SegmentsCardBorder, 0);
            Grid.SetColumn(SegmentsCardBorder, 0);
            BottomPanelsGrid.Children.Add(SegmentsCardBorder);

            Grid.SetRow(ExportOptionsBorder, 0);
            Grid.SetColumn(ExportOptionsBorder, 2);
            BottomPanelsGrid.Children.Add(ExportOptionsBorder);

            Grid.SetRow(ExportProgressBorder, 0);
            Grid.SetColumn(ExportProgressBorder, 4);
            BottomPanelsGrid.Children.Add(ExportProgressBorder);
        }

        if (PlaybackHoverPopup.IsOpen)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (PlaybackHoverPopup.IsOpen)
                {
                    UpdatePlaybackHoverPopupLayout();
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private void ConfigurePlaybackHeaderForWidth(double overlayWidth)
    {
        if (overlayWidth < 580.0)
        {
            PlaybackHeaderGrid.ColumnDefinitions = ColumnDefinitions.Parse("*");
            PlaybackHeaderGrid.RowDefinitions = RowDefinitions.Parse("Auto,Auto");

            Grid.SetRow(TransportTimeStack, 0);
            Grid.SetColumn(TransportTimeStack, 0);

            Grid.SetRow(AudioSpeedStack, 1);
            Grid.SetColumn(AudioSpeedStack, 0);
            AudioSpeedStack.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            AudioSpeedStack.Margin = new Thickness(0, 6, 0, 0);
        }
        else
        {
            PlaybackHeaderGrid.ColumnDefinitions = ColumnDefinitions.Parse("*,Auto");
            PlaybackHeaderGrid.RowDefinitions = RowDefinitions.Parse("Auto");

            Grid.SetRow(TransportTimeStack, 0);
            Grid.SetColumn(TransportTimeStack, 0);

            Grid.SetRow(AudioSpeedStack, 0);
            Grid.SetColumn(AudioSpeedStack, 1);
            AudioSpeedStack.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
            AudioSpeedStack.Margin = new Thickness(0);
        }
    }

    private void ConfigurePanelCardsForPortrait(bool isPortrait)
    {
        IBrush? windowBg = TryResolveBrush("WindowBackgroundBrush");
        IBrush? surfaceBg = TryResolveBrush("SurfaceBrush");
        IBrush? borderBrush = TryResolveBrush("BorderBrush");

        if (isPortrait)
        {
            CompilationVideosBorder.Background = windowBg ?? surfaceBg;
            CompilationVideosBorder.BorderBrush = borderBrush;
            CompilationVideosBorder.BorderThickness = new Thickness(1);
            CompilationVideosBorder.CornerRadius = new CornerRadius(4);
            CompilationVideosBorder.Padding = new Thickness(10);
            CompilationVideosBorder.Height = 310;

            SegmentsCardBorder.Background = windowBg;
            SegmentsCardBorder.BorderBrush = borderBrush;
            SegmentsCardBorder.BorderThickness = new Thickness(1);
            SegmentsCardBorder.CornerRadius = new CornerRadius(4);
            SegmentsCardBorder.Padding = new Thickness(10);
            SegmentsCardBorder.Height = 170;

            ExportProgressBorder.Height = 180;
        }
        else
        {
            CompilationVideosBorder.Background = surfaceBg;
            CompilationVideosBorder.BorderBrush = borderBrush;
            CompilationVideosBorder.BorderThickness = new Thickness(1, 0, 0, 1);
            CompilationVideosBorder.CornerRadius = new CornerRadius(0);
            CompilationVideosBorder.Padding = new Thickness(10);
            CompilationVideosBorder.Height = double.NaN;

            SegmentsCardBorder.Background = Brushes.Transparent;
            SegmentsCardBorder.BorderBrush = null;
            SegmentsCardBorder.BorderThickness = new Thickness(0);
            SegmentsCardBorder.CornerRadius = new CornerRadius(0);
            SegmentsCardBorder.Padding = new Thickness(0);
            SegmentsCardBorder.Height = double.NaN;

            ExportProgressBorder.Height = double.NaN;
        }
    }

    private IBrush? TryResolveBrush(string resourceKey)
    {
        return this.TryFindResource(resourceKey, ActualThemeVariant, out object? found) && found is IBrush brush
            ? brush
            : null;
    }

    private static void DetachFromPanelParent(Control control)
    {
        if (control.Parent is Panel parent)
        {
            parent.Children.Remove(control);
        }
    }

    private void OnSeekBarSeekRequested(object? sender, TimeSpan target)
    {
        _viewModel.Player.SeekFromBar(target, isFinal: false);
    }

    private void OnSeekBarSeekCompleted(object? sender, TimeSpan target)
    {
        _viewModel.Player.SeekFromBar(target, isFinal: true);
    }

    private void OnTimelineSetInRequested(object? sender, TimeSpan target)
    {
        _viewModel.Edit.SetPendingSegmentStart(target);
    }

    private void OnTimelineSetOutRequested(object? sender, TimeSpan target)
    {
        _viewModel.Edit.CompleteSegmentWithEnd(target);
    }

    private void OnTimelineSegmentSelectionRequested(object? sender, Guid? segmentId)
    {
        _viewModel.Edit.SelectSegment(segmentId);
    }

    private void OnTimelineMarkerSelectionRequested(object? sender, int? markerIndex)
    {
        _viewModel.Edit.SelectMarker(markerIndex);
    }

    private void OnTimelineBoundaryDragPreview(object? sender, (int Index, TimeSpan Time) e)
    {
        _viewModel.Player.SeekFromBar(e.Time, isFinal: false);
    }

    private void OnTimelineBoundaryDragCompleted(object? sender, (int Index, TimeSpan Time, bool Cancelled) e)
    {
        if (e.Cancelled)
        {
            return;
        }

        _viewModel.Edit.ApplyBoundaryMove(e.Index, e.Time);
        _viewModel.Player.SeekFromBar(e.Time, isFinal: true);
    }

    private void OnTimelineRangeZoomSelected(object? sender, (double StartSeconds, double EndSeconds, double ViewportWidth) e)
    {
        _viewModel.Player.RequestRangeThumbnails(e.StartSeconds, e.EndSeconds, e.ViewportWidth);
    }

    private void OnTimelineRangeZoomCleared(object? sender, EventArgs e)
    {
        _viewModel.Player.ClearRangeThumbnails();
    }

    private void OnSegmentsListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _mouseDownAlreadySelectedRow = null;
        if (!e.GetCurrentPoint(SegmentsListBox).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.Source is not Visual source)
        {
            return;
        }

        if (source.FindAncestorOfType<TextBox>(includeSelf: true) is not null
            || source.FindAncestorOfType<CheckBox>(includeSelf: true) is not null)
        {
            return;
        }

        ListBoxItem? item = source.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item is { IsSelected: true, DataContext: SegmentRowViewModel row })
        {
            _mouseDownAlreadySelectedRow = row;
        }
    }

    private void OnSegmentsListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        SegmentRowViewModel? targetRow = _mouseDownAlreadySelectedRow;
        _mouseDownAlreadySelectedRow = null;

        if (targetRow is null || e.InitialPressMouseButton != MouseButton.Left || e.Source is not Visual source)
        {
            return;
        }

        if (source.FindAncestorOfType<TextBox>(includeSelf: true) is not null
            || source.FindAncestorOfType<CheckBox>(includeSelf: true) is not null)
        {
            return;
        }

        ListBoxItem? item = source.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item is { DataContext: SegmentRowViewModel releasedRow } && ReferenceEquals(releasedRow, targetRow))
        {
            _viewModel.Edit.SeekToSegmentStart(releasedRow.Id);
        }
    }

    private void OnSegmentNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox)
        {
            return;
        }

        if (e.Key == Key.Enter || e.Key == Key.Return)
        {
            FocusManager?.ClearFocus();
            Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (textBox.DataContext is SegmentRowViewModel row)
            {
                textBox.Text = row.Name;
            }

            FocusManager?.ClearFocus();
            Focus();
            e.Handled = true;
        }
    }

    private void OnActivateCompilationVideoMenuClick(object? sender, RoutedEventArgs e)
    {
        if (CompilationVideosListBox.SelectedItem is CompilationVideoItemViewModel item)
        {
            _ = _viewModel.ActivateCompilationVideoAsync(item);
        }
    }

    private void OnCompilationListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        EndCompilationDrag(null);

        if (!e.GetCurrentPoint(CompilationVideosListBox).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.Source is not Visual source)
        {
            return;
        }

        if (source.FindAncestorOfType<Button>(includeSelf: true) is not null
            || source.FindAncestorOfType<CheckBox>(includeSelf: true) is not null)
        {
            return;
        }

        ListBoxItem? item = source.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item is { DataContext: CompilationVideoItemViewModel videoItem })
        {
            _compilationDragCandidate = videoItem;
            _compilationDragStartPoint = e.GetPosition(CompilationVideosListBox);
        }
    }

    private void OnCompilationListPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_compilationDragCandidate is null)
        {
            return;
        }

        if (!e.GetCurrentPoint(CompilationVideosListBox).Properties.IsLeftButtonPressed)
        {
            EndCompilationDrag(e.Pointer);
            return;
        }

        Point pos = e.GetPosition(CompilationVideosListBox);
        if (!_isDraggingCompilationItem)
        {
            if (Math.Abs(pos.Y - _compilationDragStartPoint.Y) < 6.0
                && Math.Abs(pos.X - _compilationDragStartPoint.X) < 6.0)
            {
                return;
            }

            _isDraggingCompilationItem = true;
            _compilationDraggingItem = _compilationDragCandidate;
            _compilationDraggingItem.IsDragging = true;
            e.Pointer.Capture(CompilationVideosListBox);
        }

        if (_compilationDraggingItem is not null)
        {
            int targetIndex = FindCompilationDropIndex(pos.Y);
            if (targetIndex >= 0)
            {
                int currentIndex = _viewModel.CompilationVideos.IndexOf(_compilationDraggingItem);
                if (currentIndex >= 0 && currentIndex != targetIndex)
                {
                    _viewModel.MoveCompilationVideo(currentIndex, targetIndex);
                }
            }

            e.Handled = true;
        }
    }

    private void OnCompilationListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        CompilationVideoItemViewModel? candidate = _compilationDragCandidate;
        bool wasDragging = _isDraggingCompilationItem;
        EndCompilationDrag(e.Pointer);

        if (candidate is null)
        {
            return;
        }

        if (wasDragging)
        {
            e.Handled = true;
            return;
        }

        if (e.InitialPressMouseButton == MouseButton.Left)
        {
            if (!candidate.IsActive)
            {
                _ = _viewModel.ActivateCompilationVideoAsync(candidate);
            }

            Dispatcher.UIThread.Post(
                () => EnsureNextCompilationItemVisible(candidate),
                DispatcherPriority.Loaded);
        }
    }

    private void OnCompilationListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isDraggingCompilationItem)
        {
            return;
        }

        if (CompilationVideosListBox.SelectedItem is CompilationVideoItemViewModel item)
        {
            Dispatcher.UIThread.Post(
                () => EnsureNextCompilationItemVisible(item),
                DispatcherPriority.Loaded);
        }
    }

    private void EnsureNextCompilationItemVisible(CompilationVideoItemViewModel item)
    {
        if (_isDraggingCompilationItem || !IsVisible)
        {
            return;
        }

        int index = _viewModel.CompilationVideos.IndexOf(item);
        if (index < 0 || index >= _viewModel.CompilationVideos.Count - 1)
        {
            return;
        }

        ScrollViewer? scrollViewer = CompilationVideosListBox.FindDescendantOfType<ScrollViewer>();
        double viewportHeight = scrollViewer is not null && scrollViewer.Viewport.Height > 0
            ? scrollViewer.Viewport.Height
            : CompilationVideosListBox.Bounds.Height;
        if (viewportHeight <= 0)
        {
            return;
        }

        Control? clickedContainer = CompilationVideosListBox.ContainerFromIndex(index);
        double clickedHeight = clickedContainer?.Bounds.Height ?? 0;
        if (clickedHeight > 0 && clickedHeight * 2 > viewportHeight)
        {
            return;
        }

        CompilationVideosListBox.ScrollIntoView(index + 1);
    }

    private void OnCompilationListPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        EndCompilationDrag(null);
    }

    private void EndCompilationDrag(IPointer? pointer)
    {
        if (_compilationDraggingItem is not null)
        {
            _compilationDraggingItem.IsDragging = false;
        }

        _compilationDraggingItem = null;
        _compilationDragCandidate = null;
        _isDraggingCompilationItem = false;

        if (pointer is not null && Equals(pointer.Captured, CompilationVideosListBox))
        {
            pointer.Capture(null);
        }
    }

    private int FindCompilationDropIndex(double pointerY)
    {
        int count = _viewModel.CompilationVideos.Count;
        if (count == 0)
        {
            return -1;
        }

        int firstRealizedIndex = -1;
        double firstTop = double.MaxValue;
        int lastRealizedIndex = -1;
        double lastBottom = double.MinValue;

        for (int i = 0; i < count; i++)
        {
            Control? container = CompilationVideosListBox.ContainerFromIndex(i);
            if (container is null)
            {
                continue;
            }

            Point? origin = container.TranslatePoint(new Point(0, 0), CompilationVideosListBox);
            if (origin is not Point topLeft)
            {
                continue;
            }

            double top = topLeft.Y;
            double bottom = top + container.Bounds.Height;

            if (firstRealizedIndex < 0)
            {
                firstRealizedIndex = i;
                firstTop = top;
            }

            lastRealizedIndex = i;
            lastBottom = bottom;

            if (pointerY >= top && pointerY <= bottom)
            {
                return i;
            }
        }

        if (firstRealizedIndex >= 0 && pointerY < firstTop)
        {
            return firstRealizedIndex;
        }

        if (lastRealizedIndex >= 0 && pointerY > lastBottom)
        {
            return lastRealizedIndex;
        }

        return -1;
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File))
        {
            return;
        }

        e.DragEffects = TryGetDroppedVideoPaths(e).Count > 0
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWindowDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File))
        {
            return;
        }

        e.Handled = true;
        List<string> paths = TryGetDroppedVideoPaths(e);
        if (paths.Count > 0)
        {
            bool appendToCompilation = IsDropInsideControl(e, CompilationVideosBorder);
            Dispatcher.UIThread.Post(() => _ = OpenDroppedVideosAsync(paths, appendToCompilation));
        }
    }

    private async Task OpenDroppedVideosAsync(IReadOnlyList<string> paths, bool appendToCompilation)
    {
        Activate();
        Focus();

        if (appendToCompilation)
        {
            await _viewModel.AddCompilationVideoPathsAsync(paths);
        }
        else
        {
            await _viewModel.OpenVideoPathsAsync(paths);
        }
    }

    private static bool IsDropInsideControl(DragEventArgs e, Control control)
    {
        if (!control.IsVisible)
        {
            return false;
        }

        Point pos = e.GetPosition(control);
        return pos.X >= 0
               && pos.Y >= 0
               && pos.X <= control.Bounds.Width
               && pos.Y <= control.Bounds.Height;
    }

    private static List<string> TryGetDroppedVideoPaths(DragEventArgs e)
    {
        var paths = new List<string>();
        if (!e.DataTransfer.Contains(DataFormat.File))
        {
            return paths;
        }

        IEnumerable<IStorageItem>? items = e.DataTransfer.TryGetFiles();
        if (items is null)
        {
            return paths;
        }

        foreach (IStorageItem item in items)
        {
            string? candidate = item.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(candidate)
                && File.Exists(candidate)
                && PlayerViewModel.IsSupportedVideoFile(candidate))
            {
                paths.Add(candidate);
            }
        }

        return paths;
    }

    private void OnWindowTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsTextInputFocused())
        {
            return;
        }

        if (e.Key == Key.Escape && (MainTimelineView.CancelActiveDrag() || _viewModel.Edit.ClearPendingSegmentStart()))
        {
            e.Handled = true;
            return;
        }

        if (!_viewModel.Player.IsMediaLoaded)
        {
            return;
        }

        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        bool ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.Z when shift:
                    _viewModel.Edit.RedoCommand.Execute(null);
                    e.Handled = true;
                    break;

                case Key.Z:
                    _viewModel.Edit.UndoCommand.Execute(null);
                    e.Handled = true;
                    break;

                case Key.Y:
                    _viewModel.Edit.RedoCommand.Execute(null);
                    e.Handled = true;
                    break;

                case Key.Left:
                    _viewModel.Edit.PreviousKeyframeCommand.Execute(null);
                    e.Handled = true;
                    break;

                case Key.Right:
                    _viewModel.Edit.NextKeyframeCommand.Execute(null);
                    e.Handled = true;
                    break;

                case Key.OemPlus:
                case Key.Add:
                    _viewModel.Timeline.ZoomInCommand.Execute(null);
                    e.Handled = true;
                    break;

                case Key.OemMinus:
                case Key.Subtract:
                    _viewModel.Timeline.ZoomOutCommand.Execute(null);
                    e.Handled = true;
                    break;

                case Key.D0:
                case Key.NumPad0:
                    _viewModel.Timeline.FitToWindowCommand.Execute(null);
                    e.Handled = true;
                    break;
            }

            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                _viewModel.Player.PlayPauseCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.S:
                _viewModel.Edit.SplitCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.I:
                _viewModel.Edit.SetInCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.O:
                _viewModel.Edit.SetOutCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.E:
                _viewModel.Edit.ToggleEnabledCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Delete:
                _viewModel.Edit.DeleteMarkerCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.PageUp:
                _viewModel.Edit.PreviousMarkerCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.PageDown:
                _viewModel.Edit.NextMarkerCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Left when shift:
                _viewModel.Player.SkipBackward5sCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Right when shift:
                _viewModel.Player.SkipForward5sCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Left:
                _viewModel.Player.StepBackwardCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Right:
                _viewModel.Player.StepForwardCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Home:
                _viewModel.Player.GoToStartCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.End:
                _viewModel.Player.GoToEndCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private bool IsTextInputFocused()
    {
        if (FocusManager?.GetFocusedElement() is Visual visual)
        {
            return visual.FindAncestorOfType<TextBox>(includeSelf: true) is not null;
        }

        return false;
    }
}
