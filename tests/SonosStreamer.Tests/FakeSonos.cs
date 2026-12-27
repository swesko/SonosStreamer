using System.Net;
using System.Text;
using System.Xml.Linq;

namespace SonosStreamer.Tests;

/// <summary>Pretends to be a Sonos speaker and records every command it is sent.</summary>
internal sealed class FakeSonos : IDisposable
{
    private readonly HttpListener _listener = new();
    public int Port { get; }
    public List<(string Action, Dictionary<string, string> Args)> Calls { get; } = new();

    public FakeSonos()
    {
        Port = Random.Shared.Next(20000, 40000);
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _ = Loop();
    }

    private async Task Loop()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch { return; }
            var soapAction = ctx.Request.Headers["SOAPACTION"]!.Trim('"');
            var action = soapAction.Split('#')[1];
            var body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
            var el = XDocument.Parse(body).Descendants().First(e => e.Name.LocalName == action);
            lock (Calls) Calls.Add((action, el.Elements().ToDictionary(e => e.Name.LocalName, e => e.Value)));

            var ns = soapAction.Split('#')[0];
            var resp = $"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:{action}Response xmlns:u=\"{ns}\">" +
                       (action == "AddURIToQueue" ? "<FirstTrackNumberEnqueued>1</FirstTrackNumberEnqueued>" : "") +
                       (action == "GetTransportInfo" ? "<CurrentTransportState>PLAYING</CurrentTransportState>" : "") +
                       $"</u:{action}Response></s:Body></s:Envelope>";
            var bytes = Encoding.UTF8.GetBytes(resp);
            ctx.Response.ContentType = "text/xml";
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    }

    public void Dispose() => _listener.Stop();
}
