using System.Globalization;
using System.Text;
using System.Xml;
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

    /// <summary>Strips characters illegal in XML 1.0 (such as NUL or stray control bytes in audio tags).</summary>
    internal static string SanitizeXml(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        StringBuilder? sb = null;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                sb?.Append(c).Append(value[i + 1]);
                i++;
                continue;
            }
            if (XmlConvert.IsXmlChar(c))
            {
                sb?.Append(c);
            }
            else
            {
                sb ??= new StringBuilder(value, 0, i, value.Length);
            }
        }
        return sb?.ToString() ?? value;
    }

    public static string ForTrack(Track t, Uri trackUri, Uri? artUri)
    {
        var title = SanitizeXml(t.DisplayTitle);
        var artist = SanitizeXml(t.Artist);
        var album = SanitizeXml(t.Album);

        var item = new XElement(Ns + "item",
            new XAttribute("id", "ss-" + SanitizeXml(t.Id)),
            new XAttribute("parentID", "ss"),
            new XAttribute("restricted", "true"),
            new XElement(Dc + "title", title),
            new XElement(Upnp + "class", "object.item.audioItem.musicTrack"));

        if (artist.Length > 0)
        {
            item.Add(new XElement(Dc + "creator", artist));
            item.Add(new XElement(Upnp + "artist", artist));
        }
        if (album.Length > 0) item.Add(new XElement(Upnp + "album", album));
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

    public static string FormatTime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}");
    }

    public static TimeSpan ParseTime(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s == "NOT_IMPLEMENTED") return TimeSpan.Zero;
        var parts = s.Split(':');
        if (parts.Length != 3) return TimeSpan.Zero;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ||
            h < 0 || m < 0)
            return TimeSpan.Zero;
        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) || sec < 0)
            return TimeSpan.Zero;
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
