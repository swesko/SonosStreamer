using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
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
    private const int MaxConcurrentClients = 64;

    private readonly ConcurrentDictionary<string, Track> _tracks = new();
    private readonly ConcurrentDictionary<string, (byte[] Data, string Mime)?> _artCache = new();
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private int _disposed;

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
        new($"http://{FormatHost(localIp)}:{Port}/track/{track.Id}{track.Extension}");

    public Uri GetArtUri(Track track, IPAddress localIp) =>
        new($"http://{FormatHost(localIp)}:{Port}/art/{track.Id}.jpg");

    private static string FormatHost(IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();

    /// <summary>Gets the track id back out of a URL we produced (or null if it isn't ours).</summary>
    public static string? TryGetTrackId(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;
        var i = uri.IndexOf("/track/", StringComparison.Ordinal);
        if (i < 0) return null;
        var rest = uri[(i + 7)..];
        var cut = rest.IndexOfAny(['?', '#']);
        if (cut >= 0) rest = rest[..cut];
        var dot = rest.IndexOf('.');
        var id = dot > 0 ? rest[..dot] : rest;
        return id.Length > 0 ? id : null;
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

            if (!_clientSlots.Wait(0))
            {
                try { client.Dispose(); } catch { /* ignore */ }
                continue;
            }

            _ = Task.Run(async () =>
            {
                try { await HandleClientAsync(client, ct); }
                finally
                {
                    try { _clientSlots.Release(); } catch (ObjectDisposedException) { }
                }
            }, CancellationToken.None);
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
                var pending = new PendingBuffer();
                // Keep-alive: Sonos may send several requests (e.g. a seek) on one connection.
                while (!ct.IsCancellationRequested)
                {
                    var (request, badRequest) = await ReadRequestAsync(stream, pending, ct);
                    if (badRequest)
                    {
                        await WriteSimpleAsync(stream, 400, "Bad Request", ct);
                        return;
                    }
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

    private sealed class PendingBuffer
    {
        public byte[] Data = new byte[2048];
        public int Count;
    }

    private static async Task<(HttpRequest? Request, bool BadRequest)> ReadRequestAsync(
        NetworkStream stream, PendingBuffer pending, CancellationToken ct)
    {
        // Read until the blank line that ends the HTTP headers (max 16 KB).
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        int headerEnd;
        while ((headerEnd = pending.Data.AsSpan(0, pending.Count).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (pending.Count == pending.Data.Length)
            {
                if (pending.Count >= 16_384) return (null, true);
                Array.Resize(ref pending.Data, pending.Count * 2);
            }
            int n = await stream.ReadAsync(pending.Data.AsMemory(pending.Count), timeout.Token);
            if (n == 0) return (null, false);
            pending.Count += n;
        }

        // Parse strictly up to the end of the headers and retain any pipelined bytes for the next request.
        var headerText = Encoding.ASCII.GetString(pending.Data, 0, headerEnd);
        int consumed = headerEnd + 4;
        int leftover = pending.Count - consumed;
        if (leftover > 0)
            Buffer.BlockCopy(pending.Data, consumed, pending.Data, 0, leftover);
        pending.Count = leftover;

        var lines = headerText.Split("\r\n");
        var first = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (first.Length < 2) return (null, true);

        string path;
        try
        {
            path = Uri.UnescapeDataString(first[1].Split('?')[0]);
        }
        catch (UriFormatException)
        {
            return (null, true);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return (new HttpRequest(first[0].ToUpperInvariant(), path, headers), false);
    }

    /// <summary>Ensures embedded metadata MIME types cannot inject HTTP headers (CRLF / control characters).</summary>
    internal static string SanitizeMimeType(string? mime, string fallback = "image/jpeg")
    {
        if (string.IsNullOrWhiteSpace(mime)) return fallback;
        var clean = mime.Split(';')[0].Trim();
        var slash = clean.IndexOf('/');
        if (slash <= 0 || slash == clean.Length - 1 || clean.IndexOf('/', slash + 1) >= 0) return fallback;
        foreach (char c in clean)
        {
            if (c == '/') continue;
            bool ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '.' or '+' or '_';
            if (!ok) return fallback;
        }
        return clean;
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
            var mime = SanitizeMimeType(art.Value.Mime);
            var h = string.Create(CultureInfo.InvariantCulture,
                $"HTTP/1.1 200 OK\r\nContent-Type: {mime}\r\nContent-Length: {art.Value.Data.Length}\r\nCache-Control: max-age=86400\r\nConnection: close\r\n\r\n");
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
                var bad = string.Create(CultureInfo.InvariantCulture,
                    $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{length}\r\nContent-Length: 0\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(bad), ct);
                return !clientWantsClose;
            }

            long start = range?.Start ?? 0;
            long end = range?.End ?? length - 1;
            long count = Math.Max(0, end - start + 1);

            var sb = new StringBuilder();
            sb.Append(range is null ? "HTTP/1.1 200 OK\r\n" : "HTTP/1.1 206 Partial Content\r\n");
            sb.Append(CultureInfo.InvariantCulture, $"Content-Type: {SanitizeMimeType(track.MimeType, "application/octet-stream")}\r\n");
            sb.Append(CultureInfo.InvariantCulture, $"Content-Length: {count}\r\n");
            sb.Append("Accept-Ranges: bytes\r\n");
            if (range is not null) sb.Append(CultureInfo.InvariantCulture, $"Content-Range: bytes {start}-{end}/{length}\r\n");
            sb.Append(clientWantsClose ? "Connection: close\r\n" : "Connection: keep-alive\r\n");
            sb.Append("Server: SonosStreamer\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);

            if (!head && count > 0)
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
            if (!long.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0)
                return new ByteRange(0, 0, false);
            start = Math.Max(0, length - suffix);
            end = length - 1;
        }
        else
        {
            if (!long.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out start))
                return new ByteRange(0, 0, false);
            end = b.Length == 0
                ? length - 1
                : long.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var e) ? Math.Min(e, length - 1) : -1;
        }
        if (start < 0 || start >= length || end < start) return new ByteRange(0, 0, false);
        return new ByteRange(start, end, true);
    }

    private static async Task WriteSimpleAsync(NetworkStream stream, int code, string text, CancellationToken ct)
    {
        var body = Encoding.ASCII.GetBytes(text);
        var h = string.Create(CultureInfo.InvariantCulture,
            $"HTTP/1.1 {code} {text}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(h), ct);
        await stream.WriteAsync(body, ct);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { /* ignore */ }
        try { _listener?.Stop(); } catch { /* ignore */ }
        _cts.Dispose();
        _clientSlots.Dispose();
    }
}
