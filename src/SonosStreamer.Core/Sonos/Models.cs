using System.Net;

namespace SonosStreamer.Core.Sonos;

/// <summary>One physical Sonos speaker (a "room").</summary>
public sealed record SonosPlayer(string Uuid, string RoomName, IPAddress Ip, int Port = 1400)
{
    public Uri BaseUri => new($"http://{Ip}:{Port}/");
}

/// <summary>
/// A group of rooms playing together. Commands always go to the group's
/// coordinator; Sonos itself keeps the other rooms in perfect sync.
/// </summary>
public sealed record SonosGroup(string Id, SonosPlayer Coordinator, IReadOnlyList<SonosPlayer> Members)
{
    public string DisplayName =>
        Members.Count <= 1
            ? Coordinator.RoomName
            : Coordinator.RoomName + " + " + string.Join(", ", Members.Where(m => m.Uuid != Coordinator.Uuid).Select(m => m.RoomName));

    /// <summary>Second line in the speaker list; empty for a room on its own.</summary>
    public string Subtitle =>
        Members.Count <= 1
            ? ""
            : "with " + string.Join(", ", Members.Where(m => m.Uuid != Coordinator.Uuid).Select(m => m.RoomName));

    public override string ToString() => DisplayName;
}

public sealed record PositionInfo(int TrackNumber, TimeSpan Duration, TimeSpan Position, string TrackUri, string Title, string Artist, string Album);

public enum TransportState { Unknown, Stopped, Playing, Paused, Transitioning }
