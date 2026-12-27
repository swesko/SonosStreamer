using SonosStreamer.Core.Library;
using SonosStreamer.Core.Sonos;
using SonosStreamer.Core.Streaming;

namespace SonosStreamer.Core.Playback;

/// <summary>
/// Puts a playlist into the Sonos queue and starts playing.
///
/// To start quickly even with a huge playlist, the chosen track is queued and
/// started FIRST; the tracks before and after it are then added around it while
/// the music is already playing. The final queue order matches the playlist.
/// </summary>
public static class QueueLoader
{
    /// <summary>Adds one track to a queue that is already loaded.</summary>
    /// <param name="position">1-based position to insert at; 0 appends to the end.</param>
    public static async Task AddOneAsync(SonosController sonos, MediaServer server, Track track, int position)
    {
        var (uri, meta) = Describe(track, server, SonosDiscovery.GetLocalAddressFor(sonos.Group.Coordinator.Ip));
        await sonos.AddToQueueAsync(uri, meta, position);
    }

    private static (Uri Uri, string Meta) Describe(Track t, MediaServer server, System.Net.IPAddress localIp)
    {
        server.Register(t);
        var uri = server.GetTrackUri(t, localIp);
        return (uri, Didl.ForTrack(t, uri, t.HasArt ? server.GetArtUri(t, localIp) : null));
    }

    public static async Task LoadAndPlayAsync(
        SonosController sonos, MediaServer server, IReadOnlyList<Track> playlist, int startIndex,
        PlayMode? mode = null, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var tracks = playlist.Where(t => t.IsPlayable).ToList();
        if (tracks.Count == 0) throw new InvalidOperationException("There are no playable tracks in the playlist.");

        var start = startIndex >= 0 && startIndex < playlist.Count ? playlist[startIndex] : tracks[0];
        int s = tracks.IndexOf(start);
        if (s < 0) s = 0;

        var localIp = SonosDiscovery.GetLocalAddressFor(sonos.Group.Coordinator.Ip);

        (Uri uri, string meta) Describe(Track t) => QueueLoader.Describe(t, server, localIp);

        progress?.Report("Starting…");
        await sonos.ClearQueueAsync(ct);
        var (u0, m0) = Describe(tracks[s]);
        await sonos.AddToQueueAsync(u0, m0, 0, ct);
        await sonos.UseQueueAsync(ct);
        if (mode is not null) await sonos.SetPlayModeAsync(mode, ct);
        await sonos.PlayQueueTrackAsync(1, ct);
        await sonos.PlayAsync(ct);
        progress?.Report("Playing. Sending the rest of the playlist to the speaker…");

        // Tracks before the chosen one go in front of it, in order: positions 1, 2, 3…
        for (int k = 0; k < s; k++)
        {
            var (u, m) = Describe(tracks[k]);
            await sonos.AddToQueueAsync(u, m, k + 1, ct);
        }
        // Tracks after it are appended.
        for (int k = s + 1; k < tracks.Count; k++)
        {
            var (u, m) = Describe(tracks[k]);
            await sonos.AddToQueueAsync(u, m, 0, ct);
        }

        int skipped = playlist.Count - tracks.Count;
        progress?.Report($"Playing. {tracks.Count:N0} in the queue" + (skipped > 0 ? $", {skipped:N0} skipped because Sonos can't play them." : "."));
    }
}
