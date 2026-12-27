using System.Security.Cryptography;
using System.Text;

namespace SonosStreamer.Core.Library;

/// <summary>
/// One music file on the PC, with its tags and audio format.
/// The file itself is never modified or converted: Sonos receives the original bytes.
/// </summary>
public sealed class Track
{
    /// <summary>Highest sample rate any Sonos speaker can play.</summary>
    public const int SonosMaxSampleRate = 48_000;

    /// <summary>Highest bit depth Sonos S2 can play (S1 systems play 16-bit only).</summary>
    public const int SonosMaxBitDepth = 24;

    // File types Sonos decodes natively, and the MIME type we announce for each.
    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".flac"] = "audio/flac",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",   // AAC or ALAC (Apple Lossless) inside an MP4 container
        [".mp4"] = "audio/mp4",
        [".aac"] = "audio/aac",
        [".wav"] = "audio/wav",
        [".aif"] = "audio/aiff",
        [".aiff"] = "audio/aiff",
        [".ogg"] = "audio/ogg",
        [".oga"] = "audio/ogg",
        [".wma"] = "audio/x-ms-wma",
    };

    public static IReadOnlyCollection<string> SupportedExtensions => MimeTypes.Keys;

    public static bool IsSupportedExtension(string path) =>
        MimeTypes.ContainsKey(Path.GetExtension(path));

    public required string Id { get; init; }
    public required string FilePath { get; init; }
    public required string Extension { get; init; }
    public required string MimeType { get; init; }
    public long FileSize { get; init; }

    /// <summary>When the file last changed; lets the library skip files it has already read.</summary>
    public long ModifiedTicks { get; init; }

    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string Genre { get; init; } = "";
    public int Year { get; init; }
    public uint TrackNumber { get; init; }
    public TimeSpan Duration { get; init; }

    public string Codec { get; init; } = "";
    public int SampleRate { get; init; }
    public int BitsPerSample { get; init; }
    public int Channels { get; init; }
    public int BitrateKbps { get; init; }
    public bool HasArt { get; init; }

    /// <summary>Null when Sonos can play the file as-is; otherwise the reason it can't.</summary>
    public string? Problem { get; init; }
    public bool IsPlayable => Problem is null;

    public bool IsLossless => Extension.ToLowerInvariant() switch
    {
        ".flac" or ".wav" or ".aif" or ".aiff" => true,
        ".m4a" or ".mp4" => Codec.Contains("alac", StringComparison.OrdinalIgnoreCase)
                            || Codec.Contains("lossless", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>Short format name: FLAC, ALAC, MP3, AAC…</summary>
    public string FormatName => Extension.ToLowerInvariant() switch
    {
        ".m4a" or ".mp4" => IsLossless ? "ALAC" : "AAC",
        ".aif" or ".aiff" => "AIFF",
        ".ogg" or ".oga" => "OGG",
        _ => Extension.TrimStart('.').ToUpperInvariant(),
    };

    /// <summary>Human-friendly format, e.g. "FLAC · 24-bit / 44.1 kHz".</summary>
    public string FormatLabel
    {
        get
        {
            var name = FormatName;
            var khz = SampleRate > 0 ? $"{SampleRate / 1000.0:0.#} kHz" : "";
            if (IsLossless && BitsPerSample > 0)
                return khz.Length > 0 ? $"{name} · {BitsPerSample}-bit / {khz}" : $"{name} · {BitsPerSample}-bit";
            if (BitrateKbps > 0)
                return khz.Length > 0 ? $"{name} · {BitrateKbps} kbps / {khz}" : $"{name} · {BitrateKbps} kbps";
            return $"{name} {khz}".Trim();
        }
    }

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Path.GetFileNameWithoutExtension(FilePath) : Title;

    /// <summary>Stable short id from the file path, used in the URL Sonos requests.</summary>
    public static string MakeId(string fullPath)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(fullPath.ToLowerInvariant()));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>Reads tags and audio properties. Never throws for a bad file: it sets <see cref="Problem"/>.</summary>
    public static Track Load(string path)
    {
        string fullPath;
        try { fullPath = System.IO.Path.GetFullPath(path); }
        catch (Exception ex)
        {
            return new Track
            {
                Id = MakeId(path ?? ""), FilePath = path ?? "", Extension = "", MimeType = "application/octet-stream",
                Problem = "Could not read this file: " + ex.Message,
            };
        }

        var ext = System.IO.Path.GetExtension(fullPath).ToLowerInvariant();
        var id = MakeId(fullPath);

        long size, modified;
        try
        {
            var info = new FileInfo(fullPath);
            size = info.Length;
            modified = info.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex)
        {
            var fallbackMime = MimeTypes.GetValueOrDefault(ext, "application/octet-stream");
            return new Track
            {
                Id = id, FilePath = fullPath, Extension = ext, MimeType = fallbackMime,
                Problem = "Could not read this file: " + ex.Message,
            };
        }

        if (!MimeTypes.TryGetValue(ext, out var mime))
        {
            return new Track
            {
                Id = id, FilePath = fullPath, Extension = ext, MimeType = "application/octet-stream",
                FileSize = size, ModifiedTicks = modified, Problem = $"Sonos cannot play {ext} files.",
            };
        }

        try
        {
            using var file = TagLib.File.Create(fullPath);
            var p = file.Properties;
            var tag = file.Tag;
            int rate = p?.AudioSampleRate ?? 0;
            int bits = p?.BitsPerSample ?? 0;
            string codec = p?.Description ?? "";
            if (p?.Codecs != null)
                codec = string.Join(", ", p.Codecs.Where(c => c != null).Select(c => c.Description)) is { Length: > 0 } c2 ? c2 : codec;

            bool isAlac = (ext is ".m4a" or ".mp4") && codec.Contains("alac", StringComparison.OrdinalIgnoreCase);
            if (isAlac && AlacInfo.Read(fullPath) is { } alac)
            {
                bits = alac.Bits;
                rate = alac.SampleRate;
            }

            string? problem = null;
            if (rate > SonosMaxSampleRate)
                problem = $"{rate / 1000.0:0.#} kHz is above the Sonos limit of 48 kHz. " +
                          "Playing it would need resampling, so it is skipped to keep playback bit-perfect.";
            else if (bits > SonosMaxBitDepth)
                problem = $"{bits}-bit audio is above the Sonos limit of 24-bit.";

            return new Track
            {
                Id = id,
                FilePath = fullPath,
                Extension = ext,
                MimeType = mime,
                FileSize = size,
                ModifiedTicks = modified,
                Title = tag.Title ?? "",
                Artist = tag.FirstPerformer ?? tag.FirstAlbumArtist ?? "",
                Album = tag.Album ?? "",
                Genre = tag.JoinedGenres ?? "",
                Year = (int)tag.Year,
                TrackNumber = tag.Track,
                Duration = p?.Duration ?? TimeSpan.Zero,
                Codec = codec,
                SampleRate = rate,
                BitsPerSample = bits,
                Channels = p?.AudioChannels ?? 0,
                BitrateKbps = p?.AudioBitrate ?? 0,
                HasArt = tag.Pictures is { Length: > 0 },
                Problem = problem,
            };
        }
        catch (Exception ex)
        {
            return new Track
            {
                Id = id, FilePath = fullPath, Extension = ext, MimeType = mime, FileSize = size, ModifiedTicks = modified,
                Problem = "Could not read this file: " + ex.Message,
            };
        }
    }

    /// <summary>Embedded cover art (front cover if present), or null.</summary>
    public (byte[] Data, string Mime)? ReadArt()
    {
        try
        {
            using var file = TagLib.File.Create(FilePath);
            var pics = file.Tag.Pictures;
            if (pics is not { Length: > 0 }) return null;
            var pic = pics.FirstOrDefault(x => x.Type == TagLib.PictureType.FrontCover) ?? pics[0];
            var mime = string.IsNullOrEmpty(pic.MimeType) ? "image/jpeg" : pic.MimeType;
            return (pic.Data.Data, mime);
        }
        catch
        {
            return null;
        }
    }
}
