using SonosStreamer.Core.Library;

namespace SonosStreamer.Core.Taste;

/// <summary>A recommended track, with the reason in plain words.</summary>
public sealed record Recommendation(Track Track, double Score, string Reason);

/// <summary>
/// Learns what you like and ranks your own music by it. Runs 100% locally with zero cloud calls:
///
///   1. Every play is a small vote. Finishing a track is a vote for it, skipping it early a vote against.
///   2. Votes also count for artist, genre, decade, and time-of-day context so unheard tracks get scored.
///   3. Votes fade exponentially (90-day half-life) so the model follows changing taste even across long sessions.
///   4. Tracks and artists played in the same session build a 1-hop and 2-hop transition graph for "More like this".
///   5. Promising under-explored tracks get a UCB-style exploration nudge, and MMR interleaving keeps results varied.
/// </summary>
public sealed class TasteModel
{
    private const double HalfLifeDays = 90;
    private const double LikeWeight = 3;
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
    private readonly Dictionary<string, Votes>[] _daypartGenres =
        Enumerable.Range(0, 4).Select(_ => new Dictionary<string, Votes>(StringComparer.OrdinalIgnoreCase)).ToArray();
    private readonly Dictionary<string, Votes>[] _daypartArtists =
        Enumerable.Range(0, 4).Select(_ => new Dictionary<string, Votes>(StringComparer.OrdinalIgnoreCase)).ToArray();
    private readonly Dictionary<string, long> _lastPlayed = [];
    private readonly Dictionary<string, Dictionary<string, double>> _playedAfter = [];
    private readonly Dictionary<string, Dictionary<string, double>> _artistLinks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _finished = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _liked = [];
    private readonly HashSet<string> _hidden = [];
    private (string Key, string Artist, long Time)? _previous;

    /// <summary>How many plays the model has learned from.</summary>
    public int Plays { get; private set; }

    public TasteModel(IEnumerable<Listen> history, DateTimeOffset now)
    {
        _start = now;
        foreach (var e in history) Learn(e);
    }

    public bool IsLiked(Track t) => _liked.Contains(Key(t));

    private static string Key(Track t) => Listen.KeyOf(t.Artist, t.DisplayTitle);

    private int DaypartOf(long unixSeconds)
    {
        int hour = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToOffset(_start.Offset).Hour;
        return DaypartOfHour(hour);
    }

    private static int DaypartOfHour(int hour) => hour switch
    {
        >= 5 and < 11 => 1,  // Morning
        >= 11 and < 17 => 2, // Afternoon
        >= 17 and < 22 => 3, // Evening
        _ => 0,              // Late night
    };

    private static string DaypartLabel(int daypart) => daypart switch
    {
        1 => "morning",
        2 => "afternoon",
        3 => "evening",
        _ => "late-night",
    };

    /// <summary>Takes one more event into account. Costs next to nothing, so it runs after every track.</summary>
    public void Learn(Listen e)
    {
        var key = Listen.KeyOf(e.Artist, e.Title);
        // Continuous relative exponential decay: equals 0.5^(age/90) for past events and
        // smoothly scales up for future events during long-running sessions.
        double deltaDays = Math.Clamp((e.Time - _start.ToUnixTimeSeconds()) / 86400.0, -3650, 365);
        double weight = Math.Pow(2.0, deltaDays / HalfLifeDays);

        switch (e.Kind)
        {
            case ListenKind.Hidden:
                if (_liked.Remove(key)) Unvote(1, LikeWeight);
                if (_hidden.Add(key)) Vote(-1, HideWeight);
                return;
            case ListenKind.Unliked:
                if (_liked.Remove(key)) Unvote(1, LikeWeight);
                return;
            case ListenKind.Liked:
                if (_hidden.Remove(key)) Unvote(-1, HideWeight);
                if (_liked.Add(key)) Vote(1, LikeWeight); // a like counts for three plays, idempotently
                return;
        }

        Plays++;
        _lastPlayed[key] = Math.Max(e.Time, _lastPlayed.GetValueOrDefault(key));
        double vote = e.Part switch { >= 0.8 => 1, >= 0.5 => 0.4, >= 0.25 => -0.3, _ => -1 };
        Vote(vote, weight);

        int daypart = DaypartOf(e.Time);
        if (e.Artist.Length > 0)
            _daypartArtists[daypart][e.Artist] = _daypartArtists[daypart].GetValueOrDefault(e.Artist).Add(vote, weight);
        foreach (var g in Genres(e.Genre))
            _daypartGenres[daypart][g] = _daypartGenres[daypart].GetValueOrDefault(g).Add(vote, weight);

        if (vote == 1 && e.Artist.Length > 0) _finished[e.Artist] = _finished.GetValueOrDefault(e.Artist) + 1;
        if (vote > 0)
        {
            // Heard two tracks to the end within half an hour? Then they go together.
            if (_previous is { } p && p.Key != key && e.Time - p.Time is >= 0 and < 1800)
            {
                Link(_playedAfter, p.Key, key, weight);
                Link(_playedAfter, key, p.Key, weight * 0.5);
                if (p.Artist.Length > 0 && e.Artist.Length > 0 && !p.Artist.Equals(e.Artist, StringComparison.OrdinalIgnoreCase))
                {
                    Link(_artistLinks, p.Artist, e.Artist, weight);
                    Link(_artistLinks, e.Artist, p.Artist, weight * 0.7);
                }
            }
            _previous = (key, e.Artist, e.Time);
        }

        void Vote(double value, double w)
        {
            _tracks[key] = _tracks.GetValueOrDefault(key).Add(value, w);
            if (e.Artist.Length > 0) _artists[e.Artist] = _artists.GetValueOrDefault(e.Artist).Add(value, w);
            foreach (var g in Genres(e.Genre)) _genres[g] = _genres.GetValueOrDefault(g).Add(value, w);
            if (e.Year > 0) _decades[e.Year / 10] = _decades.GetValueOrDefault(e.Year / 10).Add(value, w);
        }

        void Unvote(double value, double w)
        {
            _tracks[key] = _tracks.GetValueOrDefault(key).Remove(value, w);
            if (e.Artist.Length > 0) _artists[e.Artist] = _artists.GetValueOrDefault(e.Artist).Remove(value, w);
            foreach (var g in Genres(e.Genre)) _genres[g] = _genres.GetValueOrDefault(g).Remove(value, w);
            if (e.Year > 0) _decades[e.Year / 10] = _decades.GetValueOrDefault(e.Year / 10).Remove(value, w);
        }

        static void Link(Dictionary<string, Dictionary<string, double>> graph, string from, string to, double w)
        {
            if (!graph.TryGetValue(from, out var next)) graph[from] = next = new(graph.Comparer);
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
        var seedKey = similarTo is null ? null : Key(similarTo);
        var after = seedKey is null ? null : _playedAfter.GetValueOrDefault(seedKey);
        var twoHop = seedKey is null ? null : BuildTwoHop(seedKey, after);
        var relatedArtists = similarTo is { Artist.Length: > 0 } ? _artistLinks.GetValueOrDefault(similarTo.Artist) : null;
        int daypart = DaypartOfHour(now.Hour);
        double logPlays = Math.Log(Plays + 2.0);
        var ranked = new List<(Track Track, string Key, double Score, string Reason)>();

        foreach (var t in library)
        {
            double luck = random.NextDouble() * 0.08; // gentle variety; drawn first so it never depends on filters
            if (!t.IsPlayable || t.Id == similarTo?.Id || exclude?.Contains(t.Id) == true) continue;
            var key = Key(t);
            if (_hidden.Contains(key)) continue;

            double artist = _artists.GetValueOrDefault(t.Artist).Average();
            var (genreName, genre) = BestGenre(t.Genre);
            double decade = t.Year > 0 ? _decades.GetValueOrDefault(t.Year / 10).Average(8) : 0;
            var ownVotes = _tracks.GetValueOrDefault(key);
            double own = ownVotes.Average(1);
            bool played = _lastPlayed.TryGetValue(key, out var last);
            double days = played ? (now.ToUnixTimeSeconds() - last) / 86400.0 : double.PositiveInfinity;

            // Circadian / time-of-day lift relative to global baseline
            double ctxGenre = BestDaypartGenre(daypart, t.Genre) - genre;
            double ctxArtist = t.Artist.Length > 0 ? _daypartArtists[daypart].GetValueOrDefault(t.Artist).Average(4) - artist : 0;
            double contextLift = Math.Clamp(ctxGenre, -0.25, 0.35) + 0.5 * Math.Clamp(ctxArtist, -0.25, 0.35);

            double score = 0.40 * artist + 0.25 * genre + 0.10 * decade + 0.25 * own + 0.15 * contextLift + luck;
            if (_liked.Contains(key)) score += 0.15;

            // UCB-inspired exploration bonus for promising under-explored tracks
            if (!played)
            {
                double ucb = (artist >= -0.05 && genre >= -0.05)
                    ? Math.Min(0.14, 0.06 * Math.Sqrt(logPlays / (ownVotes.Weight + 1.0)))
                    : 0.02;
                score += ucb;
            }
            else
            {
                score -= 0.6 * Math.Exp(-Math.Max(0, days) / 4); // heard recently: give it a rest
            }

            string reason =
                own > 0.3 && days > 30 ? "You used to play this, not lately"
                : _liked.Contains(key) ? "You liked this"
                : contextLift > 0.15 ? $"Fits your {DaypartLabel(daypart)} listening"
                : artist > 0.15 ? played ? $"You often play {t.Artist}" : $"New to you, from {t.Artist}"
                : genre > 0.15 ? $"You enjoy {genreName}"
                : !played ? "You haven't played this yet" : "For a change";

            if (similarTo is not null)
            {
                bool sameArtist = t.Artist.Length > 0 && t.Artist.Equals(similarTo.Artist, StringComparison.OrdinalIgnoreCase);
                bool sameGenre = seedGenres.Length > 0 && Genres(t.Genre).Any(g => seedGenres.Contains(g, StringComparer.OrdinalIgnoreCase));
                double link = after is null ? 0 : Math.Min(1, after.GetValueOrDefault(key) / 2);
                double hop2 = twoHop is null ? 0 : Math.Min(1, twoHop.GetValueOrDefault(key));
                double artistLink = relatedArtists is null || t.Artist.Length == 0 ? 0 : Math.Min(1, relatedArtists.GetValueOrDefault(t.Artist) / 2.5);
                double near = t.Year > 0 && similarTo.Year > 0 ? Math.Max(0, 1 - Math.Abs(t.Year - similarTo.Year) / 15.0) : 0;
                if (!sameArtist && !sameGenre && link == 0 && hop2 == 0 && artistLink == 0) score -= 1; // only when nothing better is left
                score = 0.5 * score + (sameArtist ? 0.35 : 0) + (sameGenre ? 0.35 : 0) + 0.40 * link + 0.25 * hop2 + 0.28 * artistLink + 0.1 * near;
                reason = link > 0 ? $"You play this around {similarTo.DisplayTitle}"
                    : hop2 > 0.1 ? $"Connected to {similarTo.DisplayTitle} in your sessions"
                    : artistLink > 0.1 ? $"Often played alongside {similarTo.Artist}"
                    : sameArtist ? $"Also by {t.Artist}"
                    : sameGenre ? $"Also {Genres(t.Genre).First(g => seedGenres.Contains(g, StringComparer.OrdinalIgnoreCase))}" : reason;
            }
            ranked.Add((t, key, score, reason));
        }

        // Deduplicate by song key (keeping highest-scoring format/copy) and sort best first.
        ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
        var unique = new List<(Track Track, string Key, double Score, string Reason)>(Math.Min(ranked.Count, Math.Max(count * 8, 120)));
        var seenKeys = new HashSet<string>();
        int poolLimit = Math.Max(count * 8, 120);
        foreach (var r in ranked)
        {
            if (seenKeys.Add(r.Key))
            {
                unique.Add(r);
                if (unique.Count >= poolLimit) break;
            }
        }

        // MMR-style greedy diversity re-ranking over top pool: keeps quality high while interleaving artists & albums.
        // Untagged tracks (empty Artist) are never throttled together as a single bucket.
        int perArtist = Math.Max(2, count / 6);
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var albumCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var picked = new bool[unique.Count];
        var picks = new List<Recommendation>(Math.Min(count, unique.Count));

        while (picks.Count < count && picks.Count < unique.Count)
        {
            int bestIdx = -1;
            double bestMmr = double.NegativeInfinity;

            for (int i = 0; i < unique.Count; i++)
            {
                if (picked[i]) continue;
                var item = unique[i];
                bool hasArtist = item.Track.Artist.Length > 0;
                int aCount = hasArtist ? artistCounts.GetValueOrDefault(item.Track.Artist) : 0;
                int alCount = item.Track.Album.Length > 0 ? albumCounts.GetValueOrDefault(item.Track.Album) : 0;

                double penalty = 0.14 * aCount + 0.08 * alCount + (hasArtist && aCount >= perArtist ? 0.65 : 0);
                double mmr = item.Score - penalty;
                if (mmr > bestMmr)
                {
                    bestMmr = mmr;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0) break;
            picked[bestIdx] = true;
            var chosen = unique[bestIdx];
            if (chosen.Track.Artist.Length > 0) artistCounts[chosen.Track.Artist] = artistCounts.GetValueOrDefault(chosen.Track.Artist) + 1;
            if (chosen.Track.Album.Length > 0) albumCounts[chosen.Track.Album] = albumCounts.GetValueOrDefault(chosen.Track.Album) + 1;
            picks.Add(new Recommendation(chosen.Track, chosen.Score, chosen.Reason));
        }

        return picks;
    }

    private Dictionary<string, double>? BuildTwoHop(string seedKey, Dictionary<string, double>? firstHop)
    {
        if (firstHop is null || firstHop.Count == 0) return null;
        Dictionary<string, double>? result = null;
        foreach (var (mid, w1) in firstHop.OrderByDescending(kv => kv.Value).Take(12))
        {
            if (!_playedAfter.TryGetValue(mid, out var secondHop)) continue;
            double s1 = Math.Min(1.0, w1 / 2.0);
            foreach (var (dest, w2) in secondHop)
            {
                if (dest == seedKey || firstHop.ContainsKey(dest)) continue;
                result ??= [];
                result[dest] = result.GetValueOrDefault(dest) + s1 * Math.Min(1.0, w2 / 2.0) * 0.6;
            }
        }
        return result;
    }

    private (string Name, double Score) BestGenre(string genres)
    {
        var best = ("", 0.0);
        foreach (var g in Genres(genres))
            if (_genres.TryGetValue(g, out var v) && (best.Item1.Length == 0 || v.Average() > best.Item2)) best = (g, v.Average());
        return best;
    }

    private double BestDaypartGenre(int daypart, string genres)
    {
        var map = _daypartGenres[daypart];
        double best = 0;
        bool any = false;
        foreach (var g in Genres(genres))
        {
            if (map.TryGetValue(g, out var v))
            {
                double avg = v.Average(4);
                if (!any || avg > best) { best = avg; any = true; }
            }
        }
        return best;
    }

    /// <summary>"Rock; Indie / Pop" → Rock, Indie, Pop.</summary>
    private static string[] Genres(string text) => text.Length == 0 ? [] :
        text.Split([';', '/', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
