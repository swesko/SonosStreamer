using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace SonosStreamer.Core.Sonos;

/// <summary>Raised when a Sonos speaker rejects a command.</summary>
public sealed class SonosException(string message, int? upnpErrorCode = null) : Exception(message)
{
    public int? UpnpErrorCode { get; } = upnpErrorCode;
}

/// <summary>
/// Sends UPnP "SOAP" commands to a speaker. Each Sonos command is a small XML
/// document POSTed to http://speaker:1400/... - this class builds and reads them.
/// </summary>
internal static class Soap
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private static readonly XNamespace Env = "http://schemas.xmlsoap.org/soap/envelope/";

    public static string BuildEnvelope(string serviceType, string action, IEnumerable<(string Name, string Value)> args)
    {
        XNamespace u = serviceType;
        var doc = new XElement(Env + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", Env.NamespaceName),
            new XAttribute(Env + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
            new XElement(Env + "Body",
                new XElement(u + action,
                    new XAttribute(XNamespace.Xmlns + "u", serviceType),
                    args.Select(a => new XElement(a.Name, Didl.SanitizeXml(a.Value))))));  // values are XML-escaped here
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + doc.ToString(SaveOptions.DisableFormatting);
    }

    public static async Task<Dictionary<string, string>> CallAsync(
        Uri baseUri, string controlPath, string serviceType, string action,
        IEnumerable<(string Name, string Value)> args, CancellationToken ct = default)
    {
        var body = BuildEnvelope(serviceType, action, args);
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, controlPath))
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml"),
        };
        req.Content.Headers.ContentType!.CharSet = "utf-8";
        req.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{serviceType}#{action}\"");

        using var resp = await Http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            int? code = null;
            try
            {
                var fault = XDocument.Parse(text).Descendants().FirstOrDefault(e => e.Name.LocalName == "errorCode");
                if (fault != null && int.TryParse(fault.Value, out var c)) code = c;
            }
            catch { /* not XML */ }
            throw new SonosException($"Sonos refused '{action}' (HTTP {(int)resp.StatusCode}{(code is null ? "" : $", UPnP error {code}")}).", code);
        }

        return ParseResponse(text, action);
    }

    public static Dictionary<string, string> ParseResponse(string xml, string action)
    {
        var result = new Dictionary<string, string>();
        var el = XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == action + "Response");
        if (el != null)
            foreach (var child in el.Elements())
                result[child.Name.LocalName] = child.Value;
        return result;
    }
}
