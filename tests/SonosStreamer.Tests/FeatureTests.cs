using System.Net;
using SonosStreamer.Core.Library;
using SonosStreamer.Core.Sonos;
using Xunit;

namespace SonosStreamer.Tests;

public class FeatureTests
{
    [Fact]
    public void Every_shuffle_and_repeat_combination_survives_the_round_trip()
    {
        foreach (var shuffle in new[] { false, true })
            foreach (var repeat in Enum.GetValues<RepeatMode>())
                Assert.Equal(new PlayMode(shuffle, repeat), PlayMode.Parse(new PlayMode(shuffle, repeat).ToSonos()));
    }

    [Fact]
    public void Playlist_file_round_trip_uses_relative_paths_inside_its_folder()
    {
        var dir = Directory.CreateTempSubdirectory("ss-m3u").FullName;
        Directory.CreateDirectory(Path.Combine(dir, "Älbum"));
        var inside = Path.Combine(dir, "Älbum", "één.wav");
        File.Move(TestAudio.MakeWav(44100, 16, 2, 0.1), inside);
        var outside = TestAudio.MakeWav(44100, 16, 2, 0.1);
        var file = Path.Combine(dir, "mix.m3u8");

        M3uPlaylist.Save(file, [Track.Load(inside), Track.Load(outside)]);

        Assert.Contains(Path.Combine("Älbum", "één.wav"), File.ReadAllLines(file));
        Assert.Equal([inside, outside], M3uPlaylist.Load(file));
        File.AppendAllText(file, "http://example.com/radio.mp3\n");
        Assert.Equal(2, M3uPlaylist.Load(file).Count);
    }

    private static Track Fake(string ext, string artist, int seconds, int rate = 44100, int bits = 16, string? problem = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"), FilePath = "x" + ext, Extension = ext, MimeType = "x", Artist = artist,
        Duration = TimeSpan.FromSeconds(seconds), SampleRate = rate, BitsPerSample = bits, FileSize = 1 << 20, Problem = problem,
    };

    [Fact]
    public void Stats_count_formats_and_rank_artists_by_playing_time()
    {
        var s = LibraryStats.From([Fake(".flac", "A", 100), Fake(".flac", "a", 100), Fake(".mp3", "B", 500, bits: 0), Fake(".flac", "", 10, 96000, 24, "too high")]);
        Assert.Equal(4, s.TrackCount);
        Assert.Equal(1, s.UnplayableCount);
        Assert.Equal(0.75, s.LosslessShare);
        Assert.Equal(["FLAC", "MP3"], s.Formats.Select(b => b.Label));
        Assert.Equal(1.0 / 3, s.Formats[1].Fraction, 6);
        Assert.Equal(["B", "A"], s.Artists.Select(b => b.Label)); // most playing time first, upper/lower case merged
        Assert.Contains(s.Qualities, b => b.Label == "24-bit / 96 kHz");
    }

    [Fact]
    public void Stats_of_an_empty_playlist_do_not_crash() => Assert.Empty(LibraryStats.From([]).Formats);

    [Fact]
    public async Task Grouping_sends_the_command_to_the_joining_room()
    {
        using var main = new FakeSonos();
        using var kitchen = new FakeSonos();
        var c = new SonosController(new SonosGroup("g", new SonosPlayer("RINCON_MAIN", "Main", IPAddress.Loopback, main.Port), []));
        var room = new SonosPlayer("RINCON_K", "Kitchen", IPAddress.Loopback, kitchen.Port);
        await c.AddRoomAsync(room);
        await SonosController.RemoveRoomAsync(room);
        Assert.Empty(main.Calls);
        Assert.Equal("x-rincon:RINCON_MAIN", kitchen.Calls[0].Args["CurrentURI"]);
        Assert.Equal("BecomeCoordinatorOfStandaloneGroup", kitchen.Calls[1].Action);
    }

    [Fact]
    public async Task Sleep_timer_and_queue_edits_use_the_format_sonos_expects()
    {
        using var fake = new FakeSonos();
        var c = new SonosController(new SonosGroup("g", new SonosPlayer("R", "Main", IPAddress.Loopback, fake.Port), []));
        await c.SetSleepTimerAsync(TimeSpan.FromMinutes(90));
        await c.SetSleepTimerAsync(null);
        await c.RemoveFromQueueAsync(3);
        await c.MoveInQueueAsync(5, 2);
        Assert.Equal("01:30:00", fake.Calls[0].Args["NewSleepTimerDuration"]);
        Assert.Equal("", fake.Calls[1].Args["NewSleepTimerDuration"]);
        Assert.Equal("Q:0/3", fake.Calls[2].Args["ObjectID"]);
        Assert.Equal(("5", "2"), (fake.Calls[3].Args["StartingIndex"], fake.Calls[3].Args["InsertBefore"]));
    }
}
