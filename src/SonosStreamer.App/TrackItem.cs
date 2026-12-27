using System.ComponentModel;
using SonosStreamer.Core.Library;

namespace SonosStreamer.App;

/// <summary>One row of the playlist on screen.</summary>
public sealed class TrackItem(Track track, string reason = "") : INotifyPropertyChanged
{
    private bool _isPlaying;

    public Track Track { get; } = track;
    /// <summary>Why it was recommended (empty for tracks you added yourself).</summary>
    public string Reason { get; } = reason;
    public string Title => Track.DisplayTitle;
    public string Artist => Track.Artist;
    public string Album => Track.Album;
    public string Format => Track.FormatLabel;
    public bool IsLossless => Track.IsLossless;
    public bool IsPlayable => Track.IsPlayable;
    public string Length => MainWindow.FormatTime(Track.Duration);
    public string ToolTip => Track.Problem ?? $"{Track.FilePath}\n{Track.FormatLabel} · sent to Sonos as the original file";

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying == value) return;
            _isPlaying = value;
            PropertyChanged?.Invoke(this, new(nameof(IsPlaying)));
        }
    }

    public bool Matches(string search) =>
        search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
            Title.Contains(word, StringComparison.CurrentCultureIgnoreCase) ||
            Artist.Contains(word, StringComparison.CurrentCultureIgnoreCase) ||
            Album.Contains(word, StringComparison.CurrentCultureIgnoreCase) ||
            Format.Contains(word, StringComparison.CurrentCultureIgnoreCase));

    public event PropertyChangedEventHandler? PropertyChanged;
}
