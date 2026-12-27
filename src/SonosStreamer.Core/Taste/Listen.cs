using SonosStreamer.Core.Library;

namespace SonosStreamer.Core.Taste;

public enum ListenKind { Played, Liked, Unliked, Hidden }

/// <summary>One thing the app remembers: you played (part of) a track, liked it, or asked not to see it again.</summary>
/// <param name="Time">Seconds since 1970 (UTC).</param>
/// <param name="Part">How much of the track was heard, 0 to 1.</param>
public sealed record Listen(long Time, ListenKind Kind, string Artist, string Title, string Genre, int Year, double Part)
{
    public static Listen Of(Track t, ListenKind kind, DateTimeOffset when, double part = 0) =>
        new(when.ToUnixTimeSeconds(), kind, t.Artist, t.DisplayTitle, t.Genre, t.Year, Math.Round(Math.Clamp(part, 0, 1), 2));

    /// <summary>Same artist and title = same song, even if the file moves or exists as both FLAC and MP3.</summary>
    public static string KeyOf(string artist, string title) => (artist + "\n" + title).ToLowerInvariant();
}

/// <summary>
/// Works out how much of each track you really heard, by watching the speaker.
/// It counts playing time, so jumping to the end of a track doesn't count as listening to it.
/// </summary>
public sealed class ListenTracker
{
    private Track? _track;
    private double _heard;
    private DateTimeOffset _last;
    private bool _wasPlaying;

    /// <returns>What you heard of the previous track, once the speaker has moved on to another one.</returns>
    public Listen? Observe(Track? track, bool playing, TimeSpan position, DateTimeOffset now)
    {
        // A long silence between two looks (PC asleep, network gone) isn't listening time.
        var gap = (now - _last).TotalSeconds;
        if (_track is not null && _wasPlaying && gap is > 0 and < 15) _heard += gap;
        _last = now;
        _wasPlaying = playing;

        if (track?.Id == _track?.Id)
        {
            // Back at the start after hearing nearly all of it: the track is on repeat.
            bool startedOver = track is not null && position.TotalSeconds < 10 && _heard >= 0.8 * track.Duration.TotalSeconds;
            if (!startedOver) return null;
        }
        var finished = Finish(now, movedOn: track is not null);
        _track = track;
        _heard = position.TotalSeconds; // already under way when first seen, for example because the app was just opened
        return finished;
    }

    /// <summary>Call when watching stops: the app closes or another speaker is chosen.</summary>
    /// <param name="movedOn">False when the music merely stopped. That says nothing bad about the track.</param>
    public Listen? Finish(DateTimeOffset now, bool movedOn = false)
    {
        var (track, heard) = (_track, _heard);
        _track = null;
        _heard = 0;
        if (track is null || track.Duration.TotalSeconds < 1) return null;
        double part = heard / track.Duration.TotalSeconds;
        if (heard < 2 || (!movedOn && part < 0.5)) return null;
        return Listen.Of(track, ListenKind.Played, now, part);
    }
}
