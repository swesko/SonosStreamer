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

    private void UpdateStats()
    {
        var stats = LibraryStats.From(_playlist.Select(p => p.Track).ToList());
        StatTracks.Text = stats.TrackCount.ToString("N0");
        StatTime.Text = LibraryStats.FormatDuration(stats.Duration);
        StatSize.Text = LibraryStats.FormatSize(stats.Bytes);
        StatLossless.Text = stats.LosslessShare.ToString("P0");
        double share = Math.Clamp(stats.LosslessShare, 0, 1);
        LosslessRatioFilled.Width = new GridLength(share, GridUnitType.Star);
        LosslessRatioEmpty.Width = new GridLength(1 - share, GridUnitType.Star);
        StatSkipped.Text = $"{stats.UnplayableCount:N0} of these can't play on Sonos and will be skipped. Hover over them in the playlist to see why.";
        StatSkipped.Visibility = stats.UnplayableCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        List<(string Artist, int Plays)> heard;
        if (_taste is { } taste)
        {
            lock (taste) heard = taste.TopArtists(8);
        }
        else
        {
            heard = [];
        }
        HeardSection.Visibility = heard.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HeardBars.ItemsSource = heard.Select(a => new BarRow(new StatBar(a.Artist, a.Plays, a.Plays.ToString("N0"),
            $"{a.Artist}: {a.Plays:N0} {(a.Plays == 1 ? "track" : "tracks")} played to the end", (double)a.Plays / heard[0].Plays))).ToList();
        FormatBars.ItemsSource = stats.Formats.Select(b => new BarRow(b)).ToList();
        QualityBars.ItemsSource = stats.Qualities.Select(b => new BarRow(b)).ToList();
        ArtistBars.ItemsSource = stats.Artists.Select(b => new BarRow(b)).ToList();
    }
}
