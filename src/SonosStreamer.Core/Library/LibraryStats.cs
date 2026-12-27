namespace SonosStreamer.Core.Library;

/// <summary>One bar of a chart. Fraction is its length compared with the longest bar (0 to 1).</summary>
public sealed record StatBar(string Label, double Value, string ValueText, string Detail, double Fraction);

/// <summary>The numbers behind the Stats page, worked out from the playlist.</summary>
public sealed record LibraryStats(
    int TrackCount, TimeSpan Duration, long Bytes, double LosslessShare, int UnplayableCount,
    IReadOnlyList<StatBar> Formats, IReadOnlyList<StatBar> Qualities, IReadOnlyList<StatBar> Artists)
{
    public static LibraryStats From(IReadOnlyCollection<Track> tracks, int topArtists = 8)
    {
        var total = TimeSpan.FromSeconds(tracks.Sum(t => t.Duration.TotalSeconds));

        List<StatBar> CountBy(Func<Track, string> key) =>
            Bars(tracks.GroupBy(key).Select(g => (g.Key, (double)g.Count(), g.Count().ToString("N0"),
                $"{g.Key}: {g.Count():N0} of {tracks.Count:N0} tracks · {FormatSize(g.Sum(t => t.FileSize))} · {FormatDuration(Sum(g))}")));

        var artists = tracks.Where(t => t.Artist.Length > 0)
            .GroupBy(t => t.Artist, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => (g.Key, Sum(g).TotalSeconds, FormatDuration(Sum(g)), $"{g.Key}: {FormatDuration(Sum(g))} in {g.Count():N0} track(s)"));

        return new LibraryStats(
            tracks.Count, total, tracks.Sum(t => t.FileSize),
            tracks.Count == 0 ? 0 : (double)tracks.Count(t => t.IsLossless) / tracks.Count,
            tracks.Count(t => !t.IsPlayable),
            CountBy(t => t.FormatName), CountBy(Quality), Bars(artists).Take(topArtists).ToList());
    }

    private static string Quality(Track t) =>
        t.SampleRate <= 0 ? "Unknown"
        : t.IsLossless && t.BitsPerSample > 0 ? $"{t.BitsPerSample}-bit / {t.SampleRate / 1000.0:0.#} kHz"
        : $"Lossy / {t.SampleRate / 1000.0:0.#} kHz";

    private static TimeSpan Sum(IEnumerable<Track> g) => TimeSpan.FromSeconds(g.Sum(t => t.Duration.TotalSeconds));

    private static List<StatBar> Bars(IEnumerable<(string Label, double Value, string Text, string Detail)> rows)
    {
        var sorted = rows.OrderByDescending(r => r.Value).ThenBy(r => r.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
        double max = sorted.Count == 0 ? 0 : sorted[0].Value;
        return sorted.Select(r => new StatBar(r.Label, r.Value, r.Text, r.Detail, max > 0 ? r.Value / max : 0)).ToList();
    }

    public static string FormatDuration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours:N0} h {t.Minutes:00} min" : $"{t.Minutes} min {t.Seconds:00} s";

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };
}
