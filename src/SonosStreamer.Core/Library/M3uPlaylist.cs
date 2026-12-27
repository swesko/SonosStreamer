using System.Globalization;
using System.Text;

namespace SonosStreamer.Core.Library;

/// <summary>Reads and writes .m3u8 playlists, a plain-text format most music players understand.</summary>
public static class M3uPlaylist
{
    public static bool IsPlaylist(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".m3u" or ".m3u8";

    public static void Save(string playlistPath, IEnumerable<Track> tracks)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(playlistPath))!;
        var sb = new StringBuilder("#EXTM3U\n");
        foreach (var t in tracks)
        {
            var name = t.Artist.Length > 0 ? $"{t.Artist} - {t.DisplayTitle}" : t.DisplayTitle;
            sb.Append(CultureInfo.InvariantCulture, $"#EXTINF:{(int)t.Duration.TotalSeconds},{name.ReplaceLineEndings(" ")}\n");

            // Files next to the playlist get a relative path, so the whole folder can be moved.
            var relative = Path.GetRelativePath(folder, t.FilePath);
            bool inside = !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar);
            sb.Append(inside ? relative : t.FilePath).Append('\n');
        }
        File.WriteAllText(playlistPath, sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>The full path of each entry. Web addresses are left out; files may no longer exist.</summary>
    public static List<string> Load(string playlistPath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(playlistPath))!;
        return File.ReadAllLines(playlistPath)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#') && !line.Contains("://"))
            .Select(line => Path.GetFullPath(Path.Combine(folder, line)))
            .ToList();
    }
}
