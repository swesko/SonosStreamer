using System.Text.Json;

namespace SonosStreamer.Core.Library;

/// <summary>
/// A list of all music in the chosen folders, kept in one small file. A scan only opens
/// files that are new or changed, so after the first time it takes moments.
/// </summary>
public sealed class LibraryIndex(string filePath)
{
    private static readonly JsonSerializerOptions Json = new() { IgnoreReadOnlyProperties = true };
    private static readonly EnumerationOptions Everything = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };

    public IReadOnlyList<Track> Tracks { get; private set; } = [];

    public void Load()
    {
        try
        {
            if (!File.Exists(filePath)) return;
            using var stream = File.OpenRead(filePath);
            Tracks = JsonSerializer.Deserialize<List<Track>>(stream, Json) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { Tracks = []; } // rebuilt by the next scan
    }

    /// <summary>Brings the list up to date. Works on two processor cores at most, to stay out of the way.</summary>
    public void Scan(IEnumerable<string> folders, IProgress<int>? newFilesRead = null, CancellationToken ct = default)
    {
        var old = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in Tracks) old[t.FilePath] = t;
        var files = folders.Where(Directory.Exists)
            .SelectMany(f => new DirectoryInfo(f).EnumerateFiles("*", Everything))
            .Where(f => Track.IsSupportedExtension(f.Name))
            .DistinctBy(f => f.FullName, StringComparer.OrdinalIgnoreCase);

        int read = 0;
        var tracks = files.AsParallel().AsOrdered().WithDegreeOfParallelism(2).WithCancellation(ct).Select(f =>
        {
            try
            {
                if (old.TryGetValue(f.FullName, out var known) && known.FileSize == f.Length && known.ModifiedTicks == f.LastWriteTimeUtc.Ticks) return known;
                var track = Track.Load(f.FullName);
                int n = Interlocked.Increment(ref read);
                if (n % 100 == 0) newFilesRead?.Report(n);
                return track;
            }
            catch (IOException) { return null; } // vanished during the scan
        }).OfType<Track>().ToList();

        bool changed = read > 0 || tracks.Count != Tracks.Count;
        Tracks = tracks;
        if (changed) Save();
    }

    private void Save()
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using (var stream = File.Create(filePath + ".new")) JsonSerializer.Serialize(stream, Tracks, Json);
        File.Move(filePath + ".new", filePath, overwrite: true); // never leaves a half-written file
    }
}
