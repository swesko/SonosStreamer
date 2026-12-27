using System.Windows;
using SonosStreamer.Core.Library;

namespace SonosStreamer.App;

public partial class MainWindow
{
    /// <summary>A chart bar: the row is split into a filled and an empty part.</summary>
    private sealed record BarRow(StatBar Bar)
    {
        public GridLength Filled => new(Bar.Fraction, GridUnitType.Star);
        public GridLength Empty => new(1 - Bar.Fraction, GridUnitType.Star);
    }

    private void Stats_Click(object sender, RoutedEventArgs e) => ShowStats(StatsPage.Visibility != Visibility.Visible);

    private void ShowStats(bool show)
    {
        StatsPage.Visibility = show && _playlist.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (show && _playlist.Count == 0) SetStatus("Add some music first to see its stats.");
        show = StatsPage.Visibility == Visibility.Visible;
        PlaylistView.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        SearchArea.Visibility = show ? Visibility.Hidden : Visibility.Visible;
        StatsLabel.Text = show ? "Playlist" : "Stats";
        StatsIcon.Data = Shape(show ? "IcoList" : "IcoStats");
        if (show) UpdateStats();
        ShowEmptyHint();
    }

    private void UpdateStats()
    {
        if (_playlist.Count == 0) { ShowStats(false); return; }
        var stats = LibraryStats.From(_playlist.Select(p => p.Track).ToList());
        StatTracks.Text = stats.TrackCount.ToString("N0");
        StatTime.Text = LibraryStats.FormatDuration(stats.Duration);
        StatSize.Text = LibraryStats.FormatSize(stats.Bytes);
        StatLossless.Text = stats.LosslessShare.ToString("P0");
        StatSkipped.Text = $"{stats.UnplayableCount:N0} of these can't play on Sonos and will be skipped. Hover over them in the playlist to see why.";
        StatSkipped.Visibility = stats.UnplayableCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        FormatBars.ItemsSource = stats.Formats.Select(b => new BarRow(b)).ToList();
        QualityBars.ItemsSource = stats.Qualities.Select(b => new BarRow(b)).ToList();
        ArtistBars.ItemsSource = stats.Artists.Select(b => new BarRow(b)).ToList();
    }
}
