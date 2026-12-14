using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using VideoSplitter.Models;

namespace VideoSplitter.ViewModels;

public sealed partial class CompilationVideoItemViewModel : ObservableObject
{
    private readonly Action? _onIncludedChanged;

    public Guid Id { get; }
    public MediaInfo Media { get; private set; }
    public string FilePath => Media.Path;
    public string FileName => Path.GetFileName(Media.Path);
    public long FileSizeBytes { get; private set; }
    public string ResolutionText => Media.Width > 0 && Media.Height > 0
        ? $"{Media.Width}x{Media.Height}"
        : "Format inconnu";
    public (int Width, int Height) FormatKey => Media.Width > 0 && Media.Height > 0
        ? (Media.Width, Media.Height)
        : (0, 0);
    public string MetadataText => $"{ResolutionText} · {Media.Fps:F0} fps · {Media.VideoCodec}";
    public TimeSpan Duration => Media.Duration;

    public IReadOnlyList<Segment>? SavedSegments { get; set; }
    public Guid? SavedSelectedSegmentId { get; set; }

    [ObservableProperty]
    private int _index;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveBadgeText))]
    private bool _isActive;

    public string ActiveBadgeText => IsActive ? "LECTURE" : string.Empty;

    [ObservableProperty]
    private bool _isIncluded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowOpacity))]
    private bool _isDragging;

    [ObservableProperty]
    private string _segmentSummaryText = "Aucun segment extrait";

    [ObservableProperty]
    private bool _hasExtractedSegments;

    private int _previousClipCount;

    public double RowOpacity => IsDragging ? 0.45 : 1.0;

    public CompilationVideoItemViewModel(MediaInfo media, int index, Action? onIncludedChanged = null)
    {
        Id = Guid.NewGuid();
        Media = media;
        _index = index;
        _onIncludedChanged = onIncludedChanged;
        FileSizeBytes = TryGetFileSizeBytes(media.Path);
        RefreshSegmentSummary(null);
    }

    public void UpdateMedia(MediaInfo media)
    {
        Media = media;
        FileSizeBytes = TryGetFileSizeBytes(media.Path);
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(FileSizeBytes));
        OnPropertyChanged(nameof(ResolutionText));
        OnPropertyChanged(nameof(MetadataText));
        OnPropertyChanged(nameof(Duration));
        RefreshSegmentSummary(SavedSegments);
    }

    public void UpdateSavedSegments(IReadOnlyList<Segment>? segments, Guid? selectedSegmentId)
    {
        SavedSegments = segments;
        SavedSelectedSegmentId = selectedSegmentId;
        RefreshSegmentSummary(segments);
    }

    public void RefreshSegmentSummary(IReadOnlyList<Segment>? segments)
    {
        (int clipCount, TimeSpan totalDuration, _) = AnalyzeSegments(segments);
        bool hadExtracted = _previousClipCount > 0;
        bool hasExtracted = clipCount > 0;
        _previousClipCount = clipCount;
        HasExtractedSegments = hasExtracted;

        if (!hasExtracted)
        {
            SegmentSummaryText = "Aucun segment extrait";
            if (IsIncluded)
            {
                IsIncluded = false;
            }
            return;
        }

        if (!hadExtracted && !IsIncluded)
        {
            IsIncluded = true;
        }

        SegmentSummaryText = $"{clipCount} seg. · {FormatDuration(totalDuration)}";
    }

    public (int ClipCount, TimeSpan Duration, bool IsCustomized) AnalyzeSegments(IReadOnlyList<Segment>? segments)
    {
        if (segments is null || segments.Count == 0)
        {
            return (0, TimeSpan.Zero, false);
        }

        int enabledCount = 0;
        long totalTicks = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            Segment seg = segments[i];
            if (seg.Enabled && seg.Duration > TimeSpan.Zero)
            {
                enabledCount++;
                totalTicks += seg.Duration.Ticks;
            }
        }

        bool isUntouchedWholeVideo = segments.Count == 1
            && enabledCount == 1
            && segments[0].Start <= TimeSpan.FromMilliseconds(50)
            && Duration > TimeSpan.Zero
            && Math.Abs((segments[0].End - Duration).TotalMilliseconds) <= 100.0;

        return (enabledCount, TimeSpan.FromTicks(totalTicks), !isUntouchedWholeVideo);
    }

    partial void OnIsIncludedChanged(bool value)
    {
        if (value && !HasExtractedSegments)
        {
            IsIncluded = false;
            return;
        }

        _onIncludedChanged?.Invoke();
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

    private static long TryGetFileSizeBytes(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return 0L;
            }

            var info = new FileInfo(path);
            return info.Exists ? Math.Max(0L, info.Length) : 0L;
        }
        catch
        {
            return 0L;
        }
    }
}
