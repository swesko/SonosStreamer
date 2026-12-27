using System.Xml.Linq;
using SonosStreamer.Core.Library;

namespace SonosStreamer.Core.Sonos;

/// <summary>
/// Builds "DIDL-Lite", the small XML card that tells Sonos the title, artist,
/// album, cover art and exact file type of a track.
/// </summary>
public static class Didl
{
    private static readonly XNamespace Ns = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";
    private static readonly XNamespace R = "urn:schemas-rinconnetworks-com:metadata-1-0/";

    public static string ForTrack(Track t, Uri trackUri, Uri? artUri)
    {
        var item = new XElement(Ns + "item",
            new XAttribute("id", "ss-" + t.Id),
            new XAttribute("parentID", "ss"),
            new XAttribute("restricted", "true"),
            new XElement(Dc + "title", t.DisplayTitle),
            new XElement(Upnp + "class", "object.item.audioItem.musicTrack"));

        if (t.Artist.Length > 0)
        {
            item.Add(new XElement(Dc + "creator", t.Artist));
            item.Add(new XElement(Upnp + "artist", t.Artist));
        }
        if (t.Album.Length > 0) item.Add(new XElement(Upnp + "album", t.Album));
        if (t.TrackNumber > 0) item.Add(new XElement(Upnp + "originalTrackNumber", t.TrackNumber));
        if (artUri != null) item.Add(new XElement(Upnp + "albumArtURI", artUri.ToString()));

        var res = new XElement(Ns + "res", trackUri.ToString(),
            new XAttribute("protocolInfo", $"http-get:*:{t.MimeType}:*"));
        if (t.Duration > TimeSpan.Zero) res.Add(new XAttribute("duration", FormatTime(t.Duration) + ".000"));
        if (t.FileSize > 0) res.Add(new XAttribute("size", t.FileSize));
        if (t.SampleRate > 0) res.Add(new XAttribute("sampleFrequency", t.SampleRate));
        if (t.BitsPerSample > 0) res.Add(new XAttribute("bitsPerSample", t.BitsPerSample));
        if (t.Channels > 0) res.Add(new XAttribute("nrAudioChannels", t.Channels));
        item.Add(res);

        var root = new XElement(Ns + "DIDL-Lite",
            new XAttribute(XNamespace.Xmlns + "dc", Dc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "upnp", Upnp.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "r", R.NamespaceName),
            item);
        return root.ToString(SaveOptions.DisableFormatting);
    }

    public static string FormatTime(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";

    public static TimeSpan ParseTime(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s == "NOT_IMPLEMENTED") return TimeSpan.Zero;
        var parts = s.Split(':');
        if (parts.Length != 3) return TimeSpan.Zero;
        if (!int.TryParse(parts[0], out var h) || !int.TryParse(parts[1], out var m)) return TimeSpan.Zero;
        double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sec);
        return new TimeSpan(h, m, 0) + TimeSpan.FromSeconds(Math.Floor(sec));
    }

    /// <summary>Reads title/artist/album back out of the metadata Sonos reports while playing.</summary>
    public static (string Title, string Artist, string Album) ReadInfo(string? didl)
    {
        if (string.IsNullOrWhiteSpace(didl) || didl == "NOT_IMPLEMENTED") return ("", "", "");
        try
        {
            var doc = XDocument.Parse(didl);
            string Get(string local) =>
                doc.Descendants().FirstOrDefault(e => e.Name.LocalName == local)?.Value ?? "";
            var artist = Get("creator");
            if (artist.Length == 0) artist = Get("artist");
            return (Get("title"), artist, Get("album"));
        }
        catch
        {
            return ("", "", "");
        }
    }
}
