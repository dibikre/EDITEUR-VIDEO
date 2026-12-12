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
    public string ResolutionText => Media.Width > 0 && Media.Height > 0
        ? $"{Media.Width}x{Media.Height}"
        : "Format inconnu";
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
    private bool _isIncluded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowOpacity))]
    private bool _isDragging;

    public double RowOpacity => IsDragging ? 0.45 : 1.0;

    public CompilationVideoItemViewModel(MediaInfo media, int index, Action? onIncludedChanged = null)
    {
        Id = Guid.NewGuid();
        Media = media;
        _index = index;
        _onIncludedChanged = onIncludedChanged;
    }

    public void UpdateMedia(MediaInfo media)
    {
        Media = media;
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(ResolutionText));
        OnPropertyChanged(nameof(MetadataText));
        OnPropertyChanged(nameof(Duration));
    }

    partial void OnIsIncludedChanged(bool value)
    {
        _onIncludedChanged?.Invoke();
    }
}
