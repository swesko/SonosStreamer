using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Xml.Linq;
using SonosStreamer.Core.Library;
using SonosStreamer.Core.Playback;
using SonosStreamer.Core.Sonos;
using SonosStreamer.Core.Streaming;
using Xunit;

namespace SonosStreamer.Tests;

public class TrackTests
{
    [Fact]
    public void Reads_format_of_cd_quality_wav()
    {
        var t = Track.Load(TestAudio.MakeWav(44100, 16, 2, 0.5));
        Assert.True(t.IsPlayable);
        Assert.Equal(44100, t.SampleRate);
        Assert.Equal(16, t.BitsPerSample);
        Assert.Equal("audio/wav", t.MimeType);
        Assert.Equal("WAV · 16-bit / 44.1 kHz", t.FormatLabel);
    }

    [Fact]
    public void Hi_res_above_48k_is_refused_rather_than_resampled()
    {
        var t = Track.Load(TestAudio.MakeWav(96000, 24, 2, 0.2));
        Assert.False(t.IsPlayable);
        Assert.Contains("48 kHz", t.Problem);
    }

    [Fact]
    public void Unknown_extension_is_not_playable()
    {
        var p = Path.Combine(Path.GetTempPath(), $"x{Guid.NewGuid():N}.xyz");
        File.WriteAllText(p, "hi");
        Assert.False(Track.Load(p).IsPlayable);
    }
}

public class MediaServerTests
{
    private static (MediaServer server, Track track, HttpClient http) Setup()
    {
        var server = new MediaServer();
        server.Start(0);
        var track = Track.Load(TestAudio.MakeWav(48000, 24, 2, 1));
        server.Register(track);
        return (server, track, new HttpClient());
    }

    [Fact]
    public async Task Serves_exact_original_bytes()
    {
        var (server, track, http) = Setup();
        using var _ = server;
        var bytes = await http.GetByteArrayAsync(server.GetTrackUri(track, IPAddress.Loopback));
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(track.FilePath)), SHA256.HashData(bytes));
    }

    [Fact]
    public async Task Supports_range_requests_for_seeking()
    {
        var (server, track, http) = Setup();
        using var _ = server;
        var req = new HttpRequestMessage(HttpMethod.Get, server.GetTrackUri(track, IPAddress.Loopback));
        req.Headers.Range = new RangeHeaderValue(1000, 1999);
        var resp = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
        var body = await resp.Content.ReadAsByteArrayAsync();
        Assert.Equal(File.ReadAllBytes(track.FilePath).AsSpan(1000, 1000).ToArray(), body);
        Assert.Equal("audio/wav", resp.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Unknown_ids_and_paths_are_rejected()
    {
        var (server, _, http) = Setup();
        using var __ = server;
        var r1 = await http.GetAsync($"http://127.0.0.1:{server.Port}/track/deadbeef.flac");
        var r2 = await http.GetAsync($"http://127.0.0.1:{server.Port}/../../etc/passwd");
        Assert.Equal(HttpStatusCode.NotFound, r1.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, r2.StatusCode);
    }

    [Theory]
    [InlineData("bytes=0-99", 0, 99)]
    [InlineData("bytes=500-", 500, 999)]
    [InlineData("bytes=-100", 900, 999)]
    [InlineData("bytes=900-5000", 900, 999)]
    public void Parses_ranges(string header, long start, long end)
    {
        var r = MediaServer.ParseRange(header, 1000);
        Assert.True(r!.Value.Valid);
        Assert.Equal(start, r.Value.Start);
        Assert.Equal(end, r.Value.End);
    }

    [Fact]
    public void Range_past_end_is_invalid() => Assert.False(MediaServer.ParseRange("bytes=2000-", 1000)!.Value.Valid);
}

public class SonosProtocolTests
{
    [Fact]
    public void Parses_zone_groups_and_skips_invisible_speakers()
    {
        var xml = """
            <ZoneGroupState><ZoneGroups>
              <ZoneGroup Coordinator="RINCON_A" ID="RINCON_A:1">
                <ZoneGroupMember UUID="RINCON_A" Location="http://192.168.1.10:1400/xml/device_description.xml" ZoneName="Living Room"/>
                <ZoneGroupMember UUID="RINCON_SUB" Location="http://192.168.1.11:1400/xml/device_description.xml" ZoneName="Living Room" Invisible="1"/>
                <ZoneGroupMember UUID="RINCON_B" Location="http://192.168.1.12:1400/xml/device_description.xml" ZoneName="Kitchen"/>
              </ZoneGroup>
              <ZoneGroup Coordinator="RINCON_C" ID="RINCON_C:2">
                <ZoneGroupMember UUID="RINCON_C" Location="http://192.168.1.13:1400/xml/device_description.xml" ZoneName="Bedroom"/>
              </ZoneGroup>
            </ZoneGroups></ZoneGroupState>
            """;
        var groups = ZoneGroupParser.Parse(xml);
        Assert.Equal(2, groups.Count);
        Assert.Equal("Bedroom", groups[0].DisplayName);
        Assert.Equal("Living Room + Kitchen", groups[1].DisplayName);
        Assert.Equal(IPAddress.Parse("192.168.1.10"), groups[1].Coordinator.Ip);
    }

    [Fact]
    public void Metadata_survives_special_characters_and_declares_true_format()
    {
        var t = Track.Load(TestAudio.MakeWav(44100, 16, 2, 0.1));
        var didl = Didl.ForTrack(t, new Uri("http://10.0.0.2:52100/track/abc.wav"), null);
        var doc = XDocument.Parse(didl);
        var res = doc.Descendants().Single(e => e.Name.LocalName == "res");
        Assert.Equal("http-get:*:audio/wav:*", (string?)res.Attribute("protocolInfo"));
        Assert.Equal("44100", (string?)res.Attribute("sampleFrequency"));

        var envelope = SoapForTest("AddURIToQueue", ("EnqueuedURIMetaData", didl + "<&>\"Rock & Roll\""));
        var parsed = XDocument.Parse(envelope).Descendants().Single(e => e.Name.LocalName == "EnqueuedURIMetaData").Value;
        Assert.Equal(didl + "<&>\"Rock & Roll\"", parsed);
    }

    private static string SoapForTest(string action, params (string, string)[] args) =>
        (string)typeof(SonosController).Assembly.GetType("SonosStreamer.Core.Sonos.Soap")!
            .GetMethod("BuildEnvelope")!.Invoke(null, ["urn:schemas-upnp-org:service:AVTransport:1", action, args])!;

    [Theory]
    [InlineData("0:03:25", 205)]
    [InlineData("1:00:01.500", 3601)]
    [InlineData("NOT_IMPLEMENTED", 0)]
    public void Parses_sonos_times(string s, int seconds) => Assert.Equal(TimeSpan.FromSeconds(seconds), Didl.ParseTime(s));

    [Fact]
    public async Task Loads_queue_starting_at_chosen_track_and_keeps_playlist_order()
    {
        using var fake = new FakeSonos();
        using var server = new MediaServer();
        server.Start(0);
        var group = new SonosGroup("g", new SonosPlayer("RINCON_X", "Test", IPAddress.Loopback, fake.Port), []);
        var c = new SonosController(group);

        var tracks = Enumerable.Range(0, 4).Select(_ => Track.Load(TestAudio.MakeWav(44100, 16, 2, 0.1))).ToList();
        tracks.Insert(2, Track.Load(TestAudio.MakeWav(192000, 24, 2, 0.1))); // unplayable, must be skipped

        await QueueLoader.LoadAndPlayAsync(c, server, tracks, startIndex: 3); // 4th item = 3rd playable

        var actions = fake.Calls.Select(x => x.Action).ToList();
        Assert.Equal(["RemoveAllTracksFromQueue", "AddURIToQueue", "SetAVTransportURI", "Seek", "Play"], actions.Take(5));
        Assert.Equal("x-rincon-queue:RINCON_X#0", fake.Calls[2].Args["CurrentURI"]);

        var adds = fake.Calls.Where(x => x.Action == "AddURIToQueue").Select(x => (x.Args["EnqueuedURI"], x.Args["DesiredFirstTrackNumberEnqueued"])).ToList();
        Assert.Equal(4, adds.Count);  // the 192 kHz file was not sent
        Assert.Contains(tracks[3].Id, adds[0].Item1); Assert.Equal("0", adds[0].Item2); // chosen track first
        Assert.Contains(tracks[0].Id, adds[1].Item1); Assert.Equal("1", adds[1].Item2); // then inserted before it
        Assert.Contains(tracks[1].Id, adds[2].Item1); Assert.Equal("2", adds[2].Item2);
        Assert.Contains(tracks[4].Id, adds[3].Item1); Assert.Equal("0", adds[3].Item2); // then appended after

        // The URL Sonos got really serves the file.
        var bytes = await new HttpClient().GetByteArrayAsync(adds[0].Item1);
        Assert.Equal(File.ReadAllBytes(tracks[3].FilePath), bytes);
    }

    [Fact]
    public void Track_load_never_throws_on_missing_file_and_format_label_has_no_dangling_slash()
    {
        var missing = Track.Load(Path.Combine(Path.GetTempPath(), $"does-not-exist-{Guid.NewGuid():N}.flac"));
        Assert.False(missing.IsPlayable);
        Assert.NotNull(missing.Problem);

        var noRateLossless = new Track
        {
            Id = "1", FilePath = "a.flac", Extension = ".flac", MimeType = "audio/flac",
            BitsPerSample = 24, SampleRate = 0,
        };
        Assert.Equal("FLAC · 24-bit", noRateLossless.FormatLabel);

        var noRateLossy = new Track
        {
            Id = "2", FilePath = "a.mp3", Extension = ".mp3", MimeType = "audio/mpeg",
            BitrateKbps = 320, SampleRate = 0,
        };
        Assert.Equal("MP3 · 320 kbps", noRateLossy.FormatLabel);
    }

    [Fact]
    public void Didl_and_soap_strip_illegal_xml_control_characters_and_clamp_negative_times()
    {
        var dirty = new Track
        {
            Id = "abc", FilePath = "a.flac", Extension = ".flac", MimeType = "audio/flac",
            Title = "Song\0With\u0007Control\u001FChars",
            Artist = "Band\0Name",
            Album = "Album\u000BName",
            Duration = TimeSpan.FromSeconds(125),
        };
        var didl = Didl.ForTrack(dirty, new Uri("http://127.0.0.1:52100/track/abc.flac"), null);
        var parsed = Didl.ReadInfo(didl);
        Assert.Equal("SongWithControlChars", parsed.Title);
        Assert.Equal("BandName", parsed.Artist);
        Assert.Equal("AlbumName", parsed.Album);

        var env = SoapForTest("AddURIToQueue", ("EnqueuedURIMetaData", "A\0B\u0001C"));
        Assert.Equal("ABC", XDocument.Parse(env).Descendants().Single(e => e.Name.LocalName == "EnqueuedURIMetaData").Value);

        Assert.Equal("0:00:00", Didl.FormatTime(TimeSpan.FromSeconds(-5)));
    }

    [Fact]
    public void MediaServer_sanitizes_mime_types_and_parses_track_ids_with_query_strings()
    {
        Assert.Equal("image/png", MediaServer.SanitizeMimeType("image/png"));
        Assert.Equal("image/jpeg", MediaServer.SanitizeMimeType("image/jpeg; charset=utf-8"));
        Assert.Equal("image/jpeg", MediaServer.SanitizeMimeType("image/jpeg\r\nX-Injected: evil"));
        Assert.Equal("image/jpeg", MediaServer.SanitizeMimeType("not-a-mime"));
        Assert.Equal("deadbeef", MediaServer.TryGetTrackId("http://10.0.0.2:52100/track/deadbeef.flac?foo=1#bar"));
        Assert.False(MediaServer.ParseRange("bytes=+10-20", 100)!.Value.Valid);
    }

    [Fact]
    public async Task MediaServer_returns_400_for_malformed_request_and_handles_pipelined_keep_alive()
    {
        using var server = new MediaServer();
        server.Start(0);
        var track = Track.Load(TestAudio.MakeWav(44100, 16, 2, 0.1));
        server.Register(track);

        // Malformed request line should return 400 cleanly.
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = tcp.GetStream();
            var badReq = System.Text.Encoding.ASCII.GetBytes("BADREQUEST\r\nHost: localhost\r\n\r\n");
            await stream.WriteAsync(badReq);
            using var reader = new StreamReader(stream);
            var status = await reader.ReadLineAsync();
            Assert.Contains("400", status);
        }

        // Two pipelined HEAD requests in a single TCP write should both be answered cleanly.
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = tcp.GetStream();
            var path = $"/track/{track.Id}{track.Extension}";
            var reqs =
                $"HEAD {path} HTTP/1.1\r\nHost: localhost\r\nConnection: keep-alive\r\n\r\n" +
                $"HEAD {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(reqs));
            using var reader = new StreamReader(stream);
            var all = await reader.ReadToEndAsync();
            int okCount = all.Split("HTTP/1.1 200 OK").Length - 1;
            Assert.Equal(2, okCount);
        }
    }

    [Fact]
    public void ListenHistory_clear_does_not_throw_when_missing_and_m3u_handles_file_uris()
    {
        var missingDir = Path.Combine(Path.GetTempPath(), $"ss-missing-{Guid.NewGuid():N}", "history.jsonl");
        new SonosStreamer.Core.Taste.ListenHistory(missingDir).Clear(); // must not throw

        var dir = Directory.CreateTempSubdirectory("ss-m3u-uri").FullName;
        var trackPath = Path.Combine(dir, "song.flac");
        var m3u = Path.Combine(dir, "list.m3u8");
        File.WriteAllLines(m3u, [
            "#EXTM3U",
            new Uri(trackPath).AbsoluteUri,
            "http://stream.example.com/live.mp3",
        ]);
        var loaded = M3uPlaylist.Load(m3u);
        Assert.Equal([trackPath], loaded);
    }
}
