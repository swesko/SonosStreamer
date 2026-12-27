using SonosStreamer.Core.Library;

namespace SonosStreamer.Core.Taste;

/// <summary>A recommended track, with the reason in plain words.</summary>
public sealed record Recommendation(Track Track, double Score, string Reason);

/// <summary>
/// Learns what you like and ranks your own music by it. No neural network and no internet:
/// just running totals per artist, genre, decade and track.
///
///   1. Every play is a small vote. Finishing a track is a vote for it, skipping it early a vote against.
///   2. The vote also counts for its artist, genre and decade, so tracks you never played get a score too.
///   3. Votes fade: after 90 days one counts half, so the model follows you when your taste changes.
///   4. Tracks you often play one after the other become linked.
/// </summary>
public sealed class TasteModel
{
    private const double HalfLifeDays = 90;
    private const double LikeWeight = 3; // a like counts for three plays
    private const double HideWeight = 1;

    private readonly record struct Votes(double Sum, double Weight)
    {
        public Votes Add(double vote, double weight) => new(Sum + vote * weight, Weight + weight);
        public Votes Remove(double vote, double weight) => new(Sum - vote * weight, Math.Max(0, Weight - weight));

        /// <summary>Average vote, from -1 to 1. The extra weight pulls it to 0 while there is little evidence.</summary>
        public double Average(double doubt = 3) => Sum / (Weight + doubt);
    }

    private readonly DateTimeOffset _start;
    private readonly Dictionary<string, Votes> _artists = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Votes> _genres = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, Votes> _decades = [];
    private readonly Dictionary<string, Votes> _tracks = [];
    private readonly Dictionary<string, long> _lastPlayed = [];
    private readonly Dictionary<string, Dictionary<string, double>> _playedAfter = [];
    private readonly Dictionary<string, int> _finished = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _liked = [];
    private readonly HashSet<string> _hidden = [];
    private (string Key, long Time)? _previous;

    /// <summary>How many plays the model has learned from.</summary>
    public int Plays { get; private set; }

    public TasteModel(IEnumerable<Listen> history, DateTimeOffset now)
    {
        _start = now;
        foreach (var e in history) Learn(e);
    }

    public bool IsLiked(Track t) => _liked.Contains(Key(t));

    private static string Key(Track t) => Listen.KeyOf(t.Artist, t.DisplayTitle);

    /// <summary>Takes one more event into account. Costs next to nothing, so it runs after every track.</summary>
    public void Learn(Listen e)
    {
        var key = Listen.KeyOf(e.Artist, e.Title);
        // Older plays weigh less. Plays from after the app was opened weigh more, so that it also
        // follows your taste when it stays open for weeks.
        double days = Math.Clamp((e.Time - _start.ToUnixTimeSeconds()) / 86400.0, -3650, 365);
        double weight = Math.Pow(2, days / HalfLifeDays);

        switch (e.Kind)
        {
            // Each counts once, however often you click, and undoing it takes its votes back.
            case ListenKind.Hidden:
                if (_liked.Remove(key)) Unvote(1, LikeWeight);
                if (_hidden.Add(key)) Vote(-1, HideWeight);
                return;
            case ListenKind.Unliked:
                if (_liked.Remove(key)) Unvote(1, LikeWeight);
                return;
            case ListenKind.Liked:
                if (_hidden.Remove(key)) Unvote(-1, HideWeight);
                if (_liked.Add(key)) Vote(1, LikeWeight);
                return;
        }

        Plays++;
        _lastPlayed[key] = Math.Max(e.Time, _lastPlayed.GetValueOrDefault(key));
        double vote = e.Part switch { >= 0.8 => 1, >= 0.5 => 0.4, >= 0.25 => -0.3, _ => -1 };
        Vote(vote, weight);

        if (vote == 1 && e.Artist.Length > 0) _finished[e.Artist] = _finished.GetValueOrDefault(e.Artist) + 1;
        if (vote > 0)
        {
            // Heard two tracks to the end within half an hour? Then they go together.
            if (_previous is { } p && p.Key != key && e.Time - p.Time is >= 0 and < 1800)
            {
                Link(p.Key, key, weight);
                Link(key, p.Key, weight * 0.5);
            }
            _previous = (key, e.Time);
        }

        void Vote(double value, double w) => Change(v => v.Add(value, w));
        void Unvote(double value, double w) => Change(v => v.Remove(value, w));

        void Change(Func<Votes, Votes> change)
        {
            _tracks[key] = change(_tracks.GetValueOrDefault(key));
            if (e.Artist.Length > 0) _artists[e.Artist] = change(_artists.GetValueOrDefault(e.Artist));
            foreach (var g in Genres(e.Genre)) _genres[g] = change(_genres.GetValueOrDefault(g));
            if (e.Year > 0) _decades[e.Year / 10] = change(_decades.GetValueOrDefault(e.Year / 10));
        }

        void Link(string from, string to, double w)
        {
            if (!_playedAfter.TryGetValue(from, out var next)) _playedAfter[from] = next = [];
            next[to] = next.GetValueOrDefault(to) + w;
        }
    }

    /// <summary>The artists whose tracks you play to the end most often, for the Stats page.</summary>
    public List<(string Artist, int Plays)> TopArtists(int count) =>
        _finished.OrderByDescending(a => a.Value).ThenBy(a => a.Key, StringComparer.CurrentCultureIgnoreCase)
            .Take(count).Select(a => (a.Key, a.Value)).ToList();

    /// <summary>Picks tracks for you, best first, with a reason for each.</summary>
    /// <param name="similarTo">When given, tracks that go with this one are preferred.</param>
    /// <param name="exclude">Ids of tracks to leave out, such as those already in the playlist.</param>
    /// <param name="seed">Another number gives another selection of equally suitable tracks.</param>
    public List<Recommendation> Recommend(IEnumerable<Track> library, int count, DateTimeOffset now,
        Track? similarTo = null, IReadOnlySet<string>? exclude = null, int seed = 0)
    {
        var random = new Random(seed);
        var seedGenres = similarTo is null ? [] : Genres(similarTo.Genre);
        var after = similarTo is null ? null : _playedAfter.GetValueOrDefault(Key(similarTo));
        var ranked = new List<(Track Track, string Key, double Score, string Reason)>();

        foreach (var t in library)
        {
            double luck = random.NextDouble() * 0.12; // a little variety; drawn first so that it never depends on the filters
            if (!t.IsPlayable || t.Id == similarTo?.Id || exclude?.Contains(t.Id) == true) continue;
            var key = Key(t);
            if (_hidden.Contains(key)) continue;

            double artist = _artists.GetValueOrDefault(t.Artist).Average();
            var (genreName, genre) = BestGenre(t.Genre);
            double decade = t.Year > 0 ? _decades.GetValueOrDefault(t.Year / 10).Average(8) : 0;
            double own = _tracks.GetValueOrDefault(key).Average(1);
            bool played = _lastPlayed.TryGetValue(key, out var last);
            double days = played ? (now.ToUnixTimeSeconds() - last) / 86400.0 : double.PositiveInfinity;

            double score = 0.40 * artist + 0.25 * genre + 0.10 * decade + 0.25 * own + luck;
            if (_liked.Contains(key)) score += 0.15;
            if (!played) score += 0.08;                         // a nudge towards undiscovered music
            else score -= 0.6 * Math.Exp(-Math.Max(0, days) / 4); // heard recently: give it a rest

            string reason =
                own > 0.3 && days > 30 ? "You used to play this, not lately"
                : _liked.Contains(key) ? "You liked this"
                : artist > 0.15 ? played ? $"You often play {t.Artist}" : $"New to you, from {t.Artist}"
                : genre > 0.15 ? $"You enjoy {genreName}"
                : !played ? "You haven't played this yet" : "For a change";

            if (similarTo is not null)
            {
                bool sameArtist = t.Artist.Length > 0 && t.Artist.Equals(similarTo.Artist, StringComparison.OrdinalIgnoreCase);
                bool sameGenre = seedGenres.Length > 0 && Genres(t.Genre).Any(g => seedGenres.Contains(g, StringComparer.OrdinalIgnoreCase));
                double link = after is null ? 0 : Math.Min(1, after.GetValueOrDefault(key) / 2);
                double near = t.Year > 0 && similarTo.Year > 0 ? Math.Max(0, 1 - Math.Abs(t.Year - similarTo.Year) / 15.0) : 0;
                if (!sameArtist && !sameGenre && link == 0) score -= 1; // only when nothing better is left
                score = 0.5 * score + (sameArtist ? 0.35 : 0) + (sameGenre ? 0.35 : 0) + 0.4 * link + 0.1 * near;
                reason = link > 0 ? $"You play this around {similarTo.DisplayTitle}"
                    : sameArtist ? $"Also by {t.Artist}"
                    : sameGenre ? $"Also {Genres(t.Genre).First(g => seedGenres.Contains(g, StringComparer.OrdinalIgnoreCase))}" : reason;
            }
            ranked.Add((t, key, score, reason));
        }

        // Best first, but never one song twice and not too much from one artist, unless there is nothing else.
        // Tracks without an artist tag aren't one artist, so that limit doesn't apply to them.
        ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
        int perArtist = Math.Max(2, count / 6);
        var used = new HashSet<string>();
        var artists = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var picks = new List<Recommendation>(count);
        foreach (bool strict in new[] { true, false })
        {
            foreach (var r in ranked)
            {
                if (picks.Count >= count) return picks;
                int already = artists.GetValueOrDefault(r.Track.Artist);
                if ((strict && already >= perArtist && r.Track.Artist.Length > 0) || !used.Add(r.Key)) continue;
                artists[r.Track.Artist] = already + 1;
                picks.Add(new Recommendation(r.Track, r.Score, r.Reason));
            }
        }
        return picks;
    }

    private (string Name, double Score) BestGenre(string genres)
    {
        var best = ("", 0.0);
        foreach (var g in Genres(genres))
            if (_genres.TryGetValue(g, out var v) && (best.Item1.Length == 0 || v.Average() > best.Item2)) best = (g, v.Average());
        return best;
    }

    /// <summary>"Rock; Indie / Pop" → Rock, Indie, Pop.</summary>
    private static string[] Genres(string text) => text.Length == 0 ? [] :
        text.Split([';', '/', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
