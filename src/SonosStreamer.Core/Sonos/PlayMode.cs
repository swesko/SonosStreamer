namespace SonosStreamer.Core.Sonos;

public enum RepeatMode { Off, All, One }

/// <summary>Shuffle + repeat. Sonos combines both into a single word, translated here.</summary>
public sealed record PlayMode(bool Shuffle, RepeatMode Repeat)
{
    public static readonly PlayMode Normal = new(false, RepeatMode.Off);

    public string ToSonos() => (Shuffle, Repeat) switch
    {
        (false, RepeatMode.All) => "REPEAT_ALL",
        (false, RepeatMode.One) => "REPEAT_ONE",
        (true, RepeatMode.Off) => "SHUFFLE_NOREPEAT",
        (true, RepeatMode.All) => "SHUFFLE", // yes: for Sonos, plain "SHUFFLE" also repeats
        (true, RepeatMode.One) => "SHUFFLE_REPEAT_ONE",
        _ => "NORMAL",
    };

    public static PlayMode Parse(string? s) => s switch
    {
        "REPEAT_ALL" => new(false, RepeatMode.All),
        "REPEAT_ONE" => new(false, RepeatMode.One),
        "SHUFFLE_NOREPEAT" => new(true, RepeatMode.Off),
        "SHUFFLE" => new(true, RepeatMode.All),
        "SHUFFLE_REPEAT_ONE" => new(true, RepeatMode.One),
        _ => Normal,
    };
}
