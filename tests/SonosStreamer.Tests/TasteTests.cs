using System.Diagnostics;
using SonosStreamer.Core.Library;
using SonosStreamer.Core.Taste;
using Xunit;
using Xunit.Abstractions;

namespace SonosStreamer.Tests;

public class TasteTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);

    private static Track Song(string artist, string title, string genre = "", int year = 0, string? problem = null) => new()
    {
        Id = Track.MakeId(artist + title), FilePath = title, Extension = ".flac", MimeType = "x",
        Artist = artist, Title = title, Genre = genre, Year = year, Duration = TimeSpan.FromSeconds(200), Problem = problem,
    };

    private static Listen Play(Track t, double daysAgo, double part = 1) => Listen.Of(t, ListenKind.Played, Now.AddDays(-daysAgo), part);

    [Fact]
    public void Tracker_counts_time_heard_not_the_position_in_the_track()
    {
        var (a, b, c) = (Song("A", "1"), Song("B", "2"), Song("C", "3"));
        var tracker = new ListenTracker();
        var t = Now;
        for (int i = 0; i <= 200; i += 5) Assert.Null(tracker.Observe(a, true, TimeSpan.FromSeconds(i), t = t.AddSeconds(5)));
        Assert.Equal(1, tracker.Observe(b, true, TimeSpan.Zero, t = t.AddSeconds(5))!.Part);   // heard to the end
        tracker.Observe(b, false, TimeSpan.Zero, t = t.AddSeconds(10));                         // paused after 10 s...
        tracker.Observe(b, false, TimeSpan.Zero, t = t.AddHours(2));                            // ...for two hours
        var skipped = tracker.Observe(c, true, TimeSpan.Zero, t.AddSeconds(1))!;
        Assert.Equal("2", skipped.Title);
        Assert.Equal(0.05, skipped.Part);
    }

    [Fact]
    public void Opening_the_app_halfway_a_track_is_not_a_skip_and_repeats_count_again()
    {
        var a = Song("A", "1"); // 200 seconds
        var tracker = new ListenTracker();
        tracker.Observe(a, true, TimeSpan.FromSeconds(190), Now);
        var again = tracker.Observe(a, true, TimeSpan.FromSeconds(1), Now.AddSeconds(10)); // repeat-one starts over
        Assert.Equal(1, again!.Part);
        Assert.Null(tracker.Observe(a, true, TimeSpan.FromSeconds(3), Now.AddSeconds(12)));
    }

    [Fact]
    public void Stopping_the_music_early_is_not_a_vote_against_the_track()
    {
        var tracker = new ListenTracker();
        tracker.Observe(Song("A", "1"), true, TimeSpan.Zero, Now);
        tracker.Observe(Song("A", "1"), true, TimeSpan.Zero, Now.AddSeconds(10));
        Assert.Null(tracker.Finish(Now.AddSeconds(11)));
    }

    [Fact]
    public void Learns_from_skips_likes_and_hides()
    {
        var good = Enumerable.Range(0, 5).Select(i => Song("Good", $"g{i}", "Jazz")).ToList();
        var bad = Enumerable.Range(0, 5).Select(i => Song("Bad", $"b{i}", "Metal")).ToList();
        var model = new TasteModel(good.Take(3).Select(t => Play(t, 20)).Concat(bad.Take(3).Select(t => Play(t, 20, 0.05))), Now);

        var picks = model.Recommend(good.Concat(bad), 4, Now);
        Assert.Equal("Good", picks[0].Track.Artist);
        Assert.Contains("Good", picks[0].Reason);
        Assert.DoesNotContain(picks.Take(2), p => p.Track.Artist == "Bad");

        model.Learn(Listen.Of(good[4], ListenKind.Hidden, Now));
        model.Learn(Listen.Of(bad[4], ListenKind.Liked, Now));
        Assert.True(model.IsLiked(bad[4]));
        Assert.DoesNotContain(model.Recommend(good.Concat(bad), 10, Now), p => p.Track.Id == good[4].Id);
        model.Learn(Listen.Of(bad[4], ListenKind.Unliked, Now));
        Assert.False(model.IsLiked(bad[4]));
    }

    [Fact]
    public void Gives_a_track_you_just_heard_a_rest_and_skips_what_sonos_cannot_play()
    {
        var tracks = new[] { Song("A", "today"), Song("A", "last month"), Song("A", "hi-res", problem: "96 kHz") };
        var picks = new TasteModel([Play(tracks[0], 0.05), Play(tracks[1], 30)], Now).Recommend(tracks, 5, Now);
        Assert.Equal(["last month", "today"], picks.Select(p => p.Track.Title));
    }

    [Fact]
    public void Similar_tracks_use_genre_and_what_you_play_together()
    {
        var seed = Song("A", "seed", "Folk; Acoustic", 1998);
        var folk = Song("B", "folk", "acoustic", 1999);
        var friend = Song("C", "friend", "Techno");
        var other = Song("D", "other", "Techno");
        var history = new List<Listen>();
        for (int d = 40; d > 30; d--) { history.Add(Play(seed, d)); history.Add(Play(friend, d - 0.003)); }
        var picks = new TasteModel(history, Now).Recommend([other, folk, friend, seed], 3, Now, similarTo: seed);
        Assert.Equal("other", picks[2].Track.Title);
        Assert.Contains("around seed", picks.Single(p => p.Track == friend).Reason);
    }

    [Fact]
    public void Same_song_in_two_formats_is_recommended_once_and_an_empty_history_works()
    {
        var a = Song("A", "x");
        var b = new Track { Id = "other", FilePath = "x.mp3", Extension = ".mp3", MimeType = "x", Artist = "a", Title = "X" };
        Assert.Single(new TasteModel([], Now).Recommend([a, b], 10, Now));
    }

    /// <summary>
    /// A made-up listener with a secret taste uses the app for 300 plays of random music.
    /// Does the model then find tracks this listener enjoys, among music never played before?
    /// </summary>
    [Fact]
    public void Finds_music_a_simulated_listener_likes_far_better_than_chance()
    {
        double chance = 0, found = 0;
        const int listeners = 30;
        for (int who = 0; who < listeners; who++)
        {
            var random = new Random(who);
            string[] genres = ["Rock", "Jazz", "Pop", "Metal", "Folk", "Techno", "Classical", "Soul"];
            var library = Enumerable.Range(0, 3000).Select(i => { int a = i % 250; return Song($"Artist {a}", $"T{i}", genres[a % 8], 1960 + a % 60); }).ToList();
            var genreTaste = genres.ToDictionary(g => g, _ => random.NextDouble());
            var artistTaste = Enumerable.Range(0, 250).ToDictionary(a => $"Artist {a}", _ => random.NextDouble());
            double Enjoys(Track t) => 0.5 * genreTaste[t.Genre] + 0.5 * artistTaste[t.Artist] > 0.65 ? 0.9 : 0.15;

            var history = Enumerable.Range(0, 300).Select(i =>
            {
                var t = library[random.Next(library.Count)];
                return Play(t, 60 - i / 5.0, random.NextDouble() < Enjoys(t) ? 1 : 0.1);
            }).ToList();
            var heard = history.Select(h => h.Title).ToHashSet();
            var fresh = library.Where(t => !heard.Contains(t.Title)).ToList();
            chance += fresh.Average(t => Enjoys(t) > 0.5 ? 1 : 0) / listeners;
            found += new TasteModel(history, Now).Recommend(fresh, 25, Now).Average(r => Enjoys(r.Track) > 0.5 ? 1 : 0) / listeners;
        }
        output.WriteLine($"enjoyed: random pick {chance:P0}, recommended {found:P0}");
        Assert.True(found > chance * 2, $"{found:P0} vs {chance:P0}");
    }

    [Fact]
    public void Stays_light_with_a_huge_library()
    {
        var library = Enumerable.Range(0, 50_000).Select(i => Song($"Artist {i % 2000}", $"T{i}", "Rock; Pop", 1960 + i % 60)).ToList();
        var history = Enumerable.Range(0, 20_000).Select(i => Play(library[i * 7 % library.Count], 700 - i / 30.0)).ToList();
        new TasteModel(history.Take(500), Now).Recommend(library, 25, Now); // warm-up
        long before = GC.GetTotalMemory(true);
        var watch = Stopwatch.StartNew();
        var model = new TasteModel(history, Now);
        var learn = watch.ElapsedMilliseconds;
        long size = GC.GetTotalMemory(true) - before;
        watch.Restart();
        model.Recommend(library, 25, Now);
        output.WriteLine($"20,000 plays learned in {learn} ms, model {size >> 20} MB; 50,000 tracks ranked in {watch.ElapsedMilliseconds} ms");
        Assert.True(watch.ElapsedMilliseconds < 2000);
        GC.KeepAlive(history);
    }

    [Fact]
    public void History_and_library_survive_a_restart_and_damage()
    {
        var dir = Directory.CreateTempSubdirectory("ss-taste").FullName;
        var history = new ListenHistory(Path.Combine(dir, "h.jsonl"));
        history.Add(Play(Song("Ä", "ö"), 1));
        File.AppendAllText(Path.Combine(dir, "h.jsonl"), "{broken\n{}\n");
        history.Add(Listen.Of(Song("B", "2"), ListenKind.Liked, Now));
        Assert.Equal(["ö", "2"], history.Load().Select(e => e.Title));

        var music = Directory.CreateDirectory(Path.Combine(dir, "music")).FullName;
        File.Move(TestAudio.MakeWav(44100, 16, 2, 0.1), Path.Combine(music, "a.wav"));
        var file = Path.Combine(dir, "library.json");
        new LibraryIndex(file).Scan([music, music]);
        var again = new LibraryIndex(file);
        again.Load();
        var known = Assert.Single(again.Tracks);
        Assert.Equal(44100, known.SampleRate);
        Assert.True(known.IsPlayable);
        File.Move(TestAudio.MakeWav(96000, 24, 2, 0.1), Path.Combine(music, "b.wav"));
        again.Scan([music]);
        Assert.Equal(2, again.Tracks.Count);
        Assert.Contains(again.Tracks, t => ReferenceEquals(t, known)); // unchanged file was not read again
        again.Scan([]);
        Assert.Empty(again.Tracks);
    }

    [Fact]
    public void Repeated_like_and_unlike_does_not_inflate_scores()
    {
        var a = Song("BandA", "A1", "Jazz");
        var b = Song("BandB", "B1", "Rock");
        var model = new TasteModel([], Now);

        // Toggle Like/Unlike on BandA 10 times; final state is Unliked.
        for (int i = 0; i < 10; i++)
        {
            model.Learn(Listen.Of(a, ListenKind.Liked, Now.AddMinutes(i * 2)));
            model.Learn(Listen.Of(a, ListenKind.Unliked, Now.AddMinutes(i * 2 + 1)));
        }
        // Give BandB a single honest play.
        model.Learn(Play(b, 20));

        Assert.False(model.IsLiked(a));
        var picks = model.Recommend([a, b], 2, Now);
        Assert.Equal("BandB", picks[0].Track.Artist);
    }

    [Fact]
    public void Time_decay_continues_for_plays_recorded_after_model_startup()
    {
        var oldFav = Song("OldArtist", "Old", "Pop");
        var newFav = Song("NewArtist", "New", "Folk");
        var model = new TasteModel([Play(oldFav, 10)], Now);

        // App stays running for 180 days without restart; user switches taste.
        var future = Now.AddDays(180);
        model.Learn(Listen.Of(newFav, ListenKind.Played, future.AddDays(-10), 1.0));
        model.Learn(Listen.Of(oldFav, ListenKind.Played, future.AddDays(-10), 0.05));

        var picks = model.Recommend([oldFav, newFav], 2, future);
        Assert.Equal("NewArtist", picks[0].Track.Artist);
    }

    [Fact]
    public void Untagged_tracks_are_not_throttled_together_as_one_artist()
    {
        var untagged = Enumerable.Range(0, 6).Select(i => Song("", $"Track {i}", "Ambient")).ToList();
        var tagged = Enumerable.Range(0, 4).Select(i => Song($"Other{i}", $"Other {i}", "Metal")).ToList();
        var model = new TasteModel(untagged.Take(2).Select(t => Play(t, 30)), Now);

        var picks = model.Recommend(untagged.Concat(tagged), 6, Now);
        Assert.True(picks.Take(4).All(p => p.Track.Genre == "Ambient"));
    }

    [Fact]
    public void Contextual_daypart_adapts_recommendations_between_morning_and_late_night()
    {
        var morningSongs = Enumerable.Range(0, 6).Select(i => Song($"Morning{i}", $"M{i}", "Classical")).ToList();
        var nightSongs = Enumerable.Range(0, 6).Select(i => Song($"Night{i}", $"N{i}", "Ambient")).ToList();
        var history = new List<Listen>();
        for (int d = 30; d > 15; d--)
        {
            var morning = new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero).AddDays(-d);
            var night = new DateTimeOffset(2026, 1, 1, 23, 30, 0, TimeSpan.Zero).AddDays(-d);
            history.Add(Listen.Of(morningSongs[d % 3], ListenKind.Played, morning, 1.0));
            history.Add(Listen.Of(nightSongs[d % 3], ListenKind.Played, morning.AddMinutes(5), 0.05)); // skipped in morning
            history.Add(Listen.Of(nightSongs[d % 3], ListenKind.Played, night, 1.0));
            history.Add(Listen.Of(morningSongs[d % 3], ListenKind.Played, night.AddMinutes(5), 0.05)); // skipped at night
        }

        var model = new TasteModel(history, Now);
        var fresh = morningSongs.Skip(3).Concat(nightSongs.Skip(3)).ToList();

        var morningPick = model.Recommend(fresh, 3, new DateTimeOffset(2026, 1, 1, 8, 30, 0, TimeSpan.Zero))[0];
        var nightPick = model.Recommend(fresh, 3, new DateTimeOffset(2026, 1, 1, 23, 30, 0, TimeSpan.Zero))[0];
        Assert.Equal("Classical", morningPick.Track.Genre);
        Assert.Equal("Ambient", nightPick.Track.Genre);
    }

    [Fact]
    public void Similar_tracks_discovers_two_hop_session_and_artist_cooccurrence_links()
    {
        var seed = Song("ArtistA", "Seed", "Jazz");
        var bridge = Song("ArtistB", "Bridge", "Electronic");
        var hop2 = Song("ArtistC", "TwoHop", "Funk");
        var artistPeer = Song("ArtistB", "PeerTrack", "Soul");
        var unrelated = Song("ArtistZ", "Unrelated", "Metal");

        var history = new List<Listen>();
        for (int d = 40; d > 30; d--)
        {
            // Session 1: Seed -> Bridge (creates 1-hop Seed->Bridge and artist link ArtistA->ArtistB)
            history.Add(Play(seed, d));
            history.Add(Play(bridge, d - 0.002));
            // Session 2 (hours later): Bridge -> TwoHop (creates 2-hop Seed -> Bridge -> TwoHop)
            history.Add(Play(bridge, d - 0.2));
            history.Add(Play(hop2, d - 0.202));
        }

        var model = new TasteModel(history, Now);
        var picks = model.Recommend([unrelated, hop2, artistPeer], 3, Now, similarTo: seed);
        Assert.Equal("Unrelated", picks[2].Track.Title);
        Assert.Contains(picks.Take(2), p => p.Track.Title == "TwoHop");
        Assert.Contains(picks.Take(2), p => p.Track.Title == "PeerTrack");
    }
}
