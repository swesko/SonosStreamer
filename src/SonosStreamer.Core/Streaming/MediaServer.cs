using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SonosStreamer.Core.Library;

namespace SonosStreamer.Core.Streaming;

/// <summary>
/// A tiny HTTP server that hands the ORIGINAL music files to Sonos, byte for byte.
///
/// Why this gives bit-perfect playback: Sonos downloads the file itself and decodes it
/// on the speaker. Windows' audio engine (the mixer that resamples everything to one
/// rate) is never involved, and nothing is decoded or converted on the PC.
///
/// Only files that were added to the playlist can be downloaded. Their URL uses
/// a random-looking id, never the real path on disk.
/// </summary>
public sealed class MediaServer : IDisposable
{
    public const int DefaultPort = 52100;

    private readonly ConcurrentDictionary<string, Track> _tracks = new();
    private readonly ConcurrentDictionary<string, (byte[] Data, string Mime)?> _artCache = new();
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;

    public int Port { get; private set; }

    /// <summary>Raised for every request, so the app can show what Sonos is fetching.</summary>
    public event Action<string>? Log;

    /// <summary>Starts listening. Tries the fixed port first (friendlier for firewalls), then any free port.</summary>
    public void Start(int preferredPort = DefaultPort)
    {
        foreach (var port in new[] { preferredPort, 0 })
        {
            try
            {
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Start(backlog: 32);
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = AcceptLoopAsync(_cts.Token);
                return;
            }
            catch (SocketException) when (port != 0)
            {
                // Port busy: fall through to a random free port.
            }
        }
    }

    public void Register(Track track) => _tracks[track.Id] = track;

    /// <summary>The track behind an id from one of our web addresses, or null.</summary>
    public Track? Find(string? id) => id is not null && _tracks.TryGetValue(id, out var track) ? track : null;

    public Uri GetTrackUri(Track track, IPAddress localIp) =>
        new($"http://{localIp}:{Port}/track/{track.Id}{track.Extension}");

    public Uri GetArtUri(Track track, IPAddress localIp) =>
        new($"http://{localIp}:{Port}/art/{track.Id}.jpg");

    /// <summary>Gets the track id back out of a URL we produced (or null if it isn't ours).</summary>
    public static string? TryGetTrackId(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;
        var i = uri.IndexOf("/track/", StringComparison.Ordinal);
        if (i < 0) return null;
        var rest = uri[(i + 7)..];
        var dot = rest.IndexOf('.');
        return dot > 0 ? rest[..dot] : rest;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct);
            }
            catch
            {
                break; // stopped
            }
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
            try
            {
                var stream = client.GetStream();
                // Keep-alive: Sonos may send several requests (e.g. a seek) on one connection.
                while (!ct.IsCancellationRequested)
                {
                    var request = await ReadRequestAsync(stream, ct);
                    if (request is null) return;
                    bool keepOpen = await RespondAsync(stream, request, remote, ct);
                    if (!keepOpen) return;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // Normal: Sonos closes the connection when it skips or seeks.
            }
        }
    }

    internal sealed record HttpRequest(string Method, string Path, Dictionary<string, string> Headers);

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        // Read until the blank line that ends the HTTP headers (max 16 KB).
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var buffer = new byte[2048];
        int used = 0;
        while (buffer.AsSpan(0, used).IndexOf("\r\n\r\n"u8) < 0)
        {
            if (used == buffer.Length)
            {
                if (used >= 16_384) return null;
                Array.Resize(ref buffer, used * 2);
            }
            int n = await stream.ReadAsync(buffer.AsMemory(used), timeout.Token);
            if (n == 0) return null;
            used += n;
        }

        var lines = Encoding.ASCII.GetString(buffer, 0, used).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return new HttpRequest(first[0].ToUpperInvariant(), Uri.UnescapeDataString(first[1].Split('?')[0]), headers);
    }

    /// <returns>true if the connection can be reused for another request.</returns>
    private async Task<bool> RespondAsync(NetworkStream stream, HttpRequest req, string remote, CancellationToken ct)
    {
        bool head = req.Method == "HEAD";
        bool clientWantsClose = req.Headers.TryGetValue("Connection", out var conn) &&
                                conn.Equals("close", StringComparison.OrdinalIgnoreCase);

        if (req.Method is not ("GET" or "HEAD"))
        {
            await WriteSimpleAsync(stream, 405, "Method Not Allowed", ct);
            return false;
        }

        var parts = req.Path.Trim('/').Split('/');
        if (parts.Length != 2)
        {
            await WriteSimpleAsync(stream, 404, "Not Found", ct);
            return false;
        }

        var id = Path.GetFileNameWithoutExtension(parts[1]);
        if (!_tracks.TryGetValue(id, out var track))
        {
            await WriteSimpleAsync(stream, 404, "Not Found", ct);
            return false;
        }

        if (parts[0] == "art")
        {
            if (_artCache.Count > 8) _artCache.Clear(); // pictures are big: only keep the last few
            var art = _artCache.GetOrAdd(id, _ => track.ReadArt());
            if (art is null)
            {
                await WriteSimpleAsync(stream, 404, "Not Found", ct);
                return false;
            }
            var h = $"HTTP/1.1 200 OK\r\nContent-Type: {art.Value.Mime}\r\nContent-Length: {art.Value.Data.Length}\r\n" +
                    "Cache-Control: max-age=86400\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(h), ct);
            if (!head) await stream.WriteAsync(art.Value.Data, ct);
            return false;
        }

        if (parts[0] != "track")
        {
            await WriteSimpleAsync(stream, 404, "Not Found", ct);
            return false;
        }

        FileStream file;
        try
        {
            file = new FileStream(track.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                                  bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Cannot open {track.FilePath}: {ex.Message}");
            await WriteSimpleAsync(stream, 404, "Not Found", ct);
            return false;
        }

        await using (file)
        {
            long length = file.Length;
            var range = ParseRange(req.Headers.GetValueOrDefault("Range"), length);
            if (range is { Valid: false })
            {
                var bad = $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{length}\r\nContent-Length: 0\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(bad), ct);
                return !clientWantsClose;
            }

            long start = range?.Start ?? 0;
            long end = range?.End ?? length - 1;
            long count = Math.Max(0, end - start + 1);

            var sb = new StringBuilder();
            sb.Append(range is null ? "HTTP/1.1 200 OK\r\n" : "HTTP/1.1 206 Partial Content\r\n");
            sb.Append($"Content-Type: {track.MimeType}\r\n");
            sb.Append($"Content-Length: {count}\r\n");
            sb.Append("Accept-Ranges: bytes\r\n");
            if (range is not null) sb.Append($"Content-Range: bytes {start}-{end}/{length}\r\n");
            sb.Append(clientWantsClose ? "Connection: close\r\n" : "Connection: keep-alive\r\n");
            sb.Append("Server: SonosStreamer\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);

            if (!head)
            {
                Log?.Invoke($"{remote} ← {track.DisplayTitle} ({track.FormatLabel}) bytes {start:N0}–{end:N0} of {length:N0}");
                file.Seek(start, SeekOrigin.Begin);
                var buf = ArrayPool<byte>.Shared.Rent(64 * 1024); // reused, not allocated for every request
                try
                {
                    long left = count;
                    while (left > 0)
                    {
                        int n = await file.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)), ct);
                        if (n <= 0) return false; // the file became shorter: close, so the speaker notices
                        await stream.WriteAsync(buf.AsMemory(0, n), ct);
                        left -= n;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }
            }
        }
        return !clientWantsClose;
    }

    internal readonly record struct ByteRange(long Start, long End, bool Valid);

    /// <summary>Parses "bytes=a-b", "bytes=a-" and "bytes=-n". Null means "whole file".</summary>
    internal static ByteRange? ParseRange(string? header, long length)
    {
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return null;
        var spec = header[6..].Split(',')[0].Trim(); // only the first range is served
        var dash = spec.IndexOf('-');
        if (dash < 0) return new ByteRange(0, 0, false);

        var a = spec[..dash].Trim();
        var b = spec[(dash + 1)..].Trim();
        long start, end;
        if (a.Length == 0)
        {
            // Suffix range: the last N bytes.
            if (!long.TryParse(b, out var suffix) || suffix <= 0) return new ByteRange(0, 0, false);
            start = Math.Max(0, length - suffix);
            end = length - 1;
        }
        else
        {
            if (!long.TryParse(a, out start)) return new ByteRange(0, 0, false);
            end = b.Length == 0 ? length - 1 : long.TryParse(b, out var e) ? Math.Min(e, length - 1) : -1;
        }
        if (start >= length || end < start) return new ByteRange(0, 0, false);
        return new ByteRange(start, end, true);
    }

    private static async Task WriteSimpleAsync(NetworkStream stream, int code, string text, CancellationToken ct)
    {
        var body = Encoding.ASCII.GetBytes(text);
        var h = $"HTTP/1.1 {code} {text}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(h), ct);
        await stream.WriteAsync(body, ct);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { /* ignore */ }
    }
}
