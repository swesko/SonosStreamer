using System.IO;
using System.Text.Json;

namespace SonosStreamer.App;

/// <summary>Remembers the playlist, speaker and window size between runs (%AppData%\SonosStreamer\settings.json).</summary>
public sealed class Settings
{
    public List<string> Playlist { get; set; } = [];
    public string? LastSpeaker { get; set; }
    public List<string> ManualSpeakerIps { get; set; } = [];
    public double WindowWidth { get; set; } = 1200;
    public double WindowHeight { get; set; } = 760;
    public bool Maximized { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SonosStreamer", "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { /* damaged file: start fresh */ }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* not critical */ }
    }
}
