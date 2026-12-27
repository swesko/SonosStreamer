using System.Text.Json;

namespace SonosStreamer.Core.Taste;

/// <summary>Your listening history: a plain text file on this PC with one line per event. It is never sent anywhere.</summary>
public sealed class ListenHistory(string filePath)
{
    private const int MaxPlays = 20_000; // years of listening, about 3 MB

    public List<Listen> Load()
    {
        var events = new List<Listen>();
        try
        {
            if (!File.Exists(filePath)) return events;
            foreach (var line in File.ReadLines(filePath))
            {
                try { if (JsonSerializer.Deserialize<Listen>(line) is { Artist: not null, Title: not null, Genre: not null } e) events.Add(e); }
                catch (JsonException) { /* one damaged line doesn't spoil the rest */ }
            }

            int tooMany = events.Count(e => e.Kind == ListenKind.Played) - MaxPlays;
            if (tooMany > MaxPlays / 10)
            {
                events.RemoveAll(e => e.Kind == ListenKind.Played && tooMany-- > 0); // the oldest plays; likes stay
                File.WriteAllLines(filePath, events.Select(e => JsonSerializer.Serialize(e)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return events;
    }

    public void Add(Listen e)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.AppendAllText(filePath, JsonSerializer.Serialize(e) + "\n");
    }

    public void Clear() => File.Delete(filePath);
}
