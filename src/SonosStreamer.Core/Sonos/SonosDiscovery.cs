using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace SonosStreamer.Core.Sonos;

/// <summary>
/// Finds Sonos speakers on the local network using SSDP (the same "who's there?"
/// multicast message the official Sonos app uses), then asks one speaker for the
/// full list of rooms and groups.
/// </summary>
public static class SonosDiscovery
{
    private static readonly IPEndPoint SsdpEndpoint = new(IPAddress.Parse("239.255.255.250"), 1900);

    private const string SearchMessage =
        "M-SEARCH * HTTP/1.1\r\n" +
        "HOST: 239.255.255.250:1900\r\n" +
        "MAN: \"ssdp:discover\"\r\n" +
        "MX: 1\r\n" +
        "ST: urn:schemas-upnp-org:device:ZonePlayer:1\r\n\r\n";

    /// <summary>Returns the IP addresses of the Sonos speakers that answered.</summary>
    public static async Task<IReadOnlyList<IPAddress>> FindSpeakerAddressesAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var found = new HashSet<IPAddress>();
        var tasks = new List<Task>();

        // Ask on every network adapter: PCs often have extra adapters (VPN, Hyper-V, WSL),
        // and Windows would otherwise send the question out of the wrong one.
        foreach (var local in LocalIPv4Addresses())
        {
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    using var udp = new UdpClient(new IPEndPoint(local, 0));
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                    var msg = Encoding.ASCII.GetBytes(SearchMessage);
                    for (int i = 0; i < 2; i++) await udp.SendAsync(msg, msg.Length, SsdpEndpoint);

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(timeout);
                    while (!cts.IsCancellationRequested)
                    {
                        UdpReceiveResult r;
                        try { r = await udp.ReceiveAsync(cts.Token); }
                        catch (OperationCanceledException) { break; }
                        var text = Encoding.ASCII.GetString(r.Buffer);
                        if (text.Contains("Sonos", StringComparison.OrdinalIgnoreCase) ||
                            text.Contains("ZonePlayer", StringComparison.OrdinalIgnoreCase))
                        {
                            lock (found) found.Add(r.RemoteEndPoint.Address);
                        }
                    }
                }
                catch (SocketException) { /* adapter can't multicast: ignore */ }
            }, ct));
        }

        await Task.WhenAll(tasks);
        return found.ToList();
    }

    /// <summary>Asks one speaker for every room and group in the household.</summary>
    public static async Task<List<SonosGroup>> GetGroupsAsync(IPAddress anySpeaker, CancellationToken ct = default)
    {
        var res = await Soap.CallAsync(new Uri($"http://{anySpeaker}:1400/"), "/ZoneGroupTopology/Control",
            "urn:schemas-upnp-org:service:ZoneGroupTopology:1", "GetZoneGroupState", [], ct);
        return ZoneGroupParser.Parse(res.GetValueOrDefault("ZoneGroupState") ?? "<ZoneGroups/>");
    }

    /// <summary>Full discovery: find speakers, then read the groups from the first one that answers.</summary>
    public static async Task<List<SonosGroup>> DiscoverGroupsAsync(IEnumerable<IPAddress>? extraAddresses = null, CancellationToken ct = default)
    {
        Exception? last = null;
        var addresses = new List<IPAddress>(extraAddresses ?? []);
        try
        {
            addresses.AddRange(await FindSpeakerAddressesAsync(TimeSpan.FromSeconds(3), ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            last = ex; // the search failed, but speakers added by IP address can still work
        }

        foreach (var ip in addresses.Distinct())
        {
            try { return await GetGroupsAsync(ip, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { last = ex; }
        }
        if (last != null) throw new SonosException("Could not reach a Sonos speaker: " + last.Message);
        return [];
    }

    /// <summary>Which of this PC's IP addresses the given speaker can reach us on.</summary>
    public static IPAddress GetLocalAddressFor(IPAddress speaker)
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Connect(speaker, 1400); // UDP "connect" sends nothing; it just picks the right route.
        return ((IPEndPoint)s.LocalEndPoint!).Address;
    }

    private static IEnumerable<IPAddress> LocalIPv4Addresses()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); } catch { continue; }
            foreach (var a in props.UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                    yield return a.Address;
        }
    }
}
