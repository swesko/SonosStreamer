using System.Globalization;

namespace SonosStreamer.Core.Sonos;

/// <summary>
/// Remote control for one Sonos group. Every command goes to the group's coordinator,
/// and Sonos keeps all rooms of the group in sync by itself.
/// </summary>
public sealed class SonosController(SonosGroup group)
{
    private const string AvTransport = "urn:schemas-upnp-org:service:AVTransport:1";
    private const string AvPath = "/MediaRenderer/AVTransport/Control";
    private const string GroupVolumeService = "urn:schemas-upnp-org:service:GroupRenderingControl:1";
    private const string GroupVolumePath = "/MediaRenderer/GroupRenderingControl/Control";

    public SonosGroup Group { get; } = group;
    private Uri Base => Group.Coordinator.BaseUri;

    private Task<Dictionary<string, string>> Av(string action, CancellationToken ct, params (string, string)[] args) =>
        Soap.CallAsync(Base, AvPath, AvTransport, action, new[] { ("InstanceID", "0") }.Concat(args), ct);

    // ---- The Sonos queue ---------------------------------------------------------------
    // We load the playlist into the speaker's own queue. Sonos then moves from one
    // track to the next by itself (gapless, no PC timing involved).

    public Task ClearQueueAsync(CancellationToken ct = default) => Av("RemoveAllTracksFromQueue", ct);

    /// <param name="position">1-based position to insert at; 0 appends to the end.</param>
    public async Task<int> AddToQueueAsync(Uri uri, string metadata, int position = 0, CancellationToken ct = default)
    {
        var r = await Av("AddURIToQueue", ct,
            ("EnqueuedURI", uri.ToString()),
            ("EnqueuedURIMetaData", metadata),
            ("DesiredFirstTrackNumberEnqueued", position.ToString(CultureInfo.InvariantCulture)),
            ("EnqueueAsNext", "0"));
        return int.TryParse(r.GetValueOrDefault("FirstTrackNumberEnqueued"), out var n) ? n : 0;
    }

    /// <summary>Switches the group to play from its queue (instead of radio, TV, etc.).</summary>
    public Task UseQueueAsync(CancellationToken ct = default) =>
        Av("SetAVTransportURI", ct, ("CurrentURI", $"x-rincon-queue:{Group.Coordinator.Uuid}#0"), ("CurrentURIMetaData", ""));

    public Task PlayQueueTrackAsync(int trackNumber, CancellationToken ct = default) =>
        Av("Seek", ct, ("Unit", "TRACK_NR"), ("Target", trackNumber.ToString(CultureInfo.InvariantCulture)));

    /// <param name="position">1-based position in the queue.</param>
    public Task RemoveFromQueueAsync(int position, CancellationToken ct = default) =>
        Av("RemoveTrackFromQueue", ct, ("ObjectID", $"Q:0/{position}"), ("UpdateID", "0"));

    /// <summary>Moves one queue entry. Positions are 1-based, as they were before the move.</summary>
    public Task MoveInQueueAsync(int from, int insertBefore, CancellationToken ct = default) =>
        Av("ReorderTracksInQueue", ct,
            ("StartingIndex", from.ToString(CultureInfo.InvariantCulture)),
            ("NumberOfTracks", "1"),
            ("InsertBefore", insertBefore.ToString(CultureInfo.InvariantCulture)),
            ("UpdateID", "0"));

    // ---- Shuffle and repeat ------------------------------------------------------------

    public async Task<PlayMode> GetPlayModeAsync(CancellationToken ct = default) =>
        PlayMode.Parse((await Av("GetTransportSettings", ct)).GetValueOrDefault("PlayMode"));

    public Task SetPlayModeAsync(PlayMode mode, CancellationToken ct = default) =>
        Av("SetPlayMode", ct, ("NewPlayMode", mode.ToSonos()));

    // ---- Sleep timer (runs on the speaker, so it works even if this app is closed) -------

    /// <param name="duration">Null switches the timer off.</param>
    public Task SetSleepTimerAsync(TimeSpan? duration, CancellationToken ct = default) =>
        Av("ConfigureSleepTimer", ct, ("NewSleepTimerDuration",
            duration is { } d && d > TimeSpan.Zero
                ? string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}")
                : ""));

    /// <summary>Time left on the sleep timer, or null when it is off.</summary>
    public async Task<TimeSpan?> GetSleepTimerAsync(CancellationToken ct = default)
    {
        var left = Didl.ParseTime((await Av("GetRemainingSleepTimerDuration", ct)).GetValueOrDefault("RemainingSleepTimerDuration"));
        return left > TimeSpan.Zero ? left : null;
    }

    // ---- Grouping rooms ----------------------------------------------------------------

    /// <summary>Makes another room play along with this group, in sync.</summary>
    public Task AddRoomAsync(SonosPlayer room, CancellationToken ct = default) =>
        Soap.CallAsync(room.BaseUri, AvPath, AvTransport, "SetAVTransportURI",
            [("InstanceID", "0"), ("CurrentURI", $"x-rincon:{Group.Coordinator.Uuid}"), ("CurrentURIMetaData", "")], ct);

    /// <summary>Takes a room out of its group; it becomes a separate, silent room.</summary>
    public static Task RemoveRoomAsync(SonosPlayer room, CancellationToken ct = default) =>
        Soap.CallAsync(room.BaseUri, AvPath, AvTransport, "BecomeCoordinatorOfStandaloneGroup", [("InstanceID", "0")], ct);

    // ---- Transport ---------------------------------------------------------------------

    public Task PlayAsync(CancellationToken ct = default) => Av("Play", ct, ("Speed", "1"));
    public Task PauseAsync(CancellationToken ct = default) => Av("Pause", ct);
    public Task StopAsync(CancellationToken ct = default) => Av("Stop", ct);
    public Task NextAsync(CancellationToken ct = default) => Av("Next", ct);
    public Task PreviousAsync(CancellationToken ct = default) => Av("Previous", ct);

    public Task SeekAsync(TimeSpan position, CancellationToken ct = default) =>
        Av("Seek", ct, ("Unit", "REL_TIME"), ("Target", Didl.FormatTime(position)));

    public async Task<TransportState> GetStateAsync(CancellationToken ct = default)
    {
        var r = await Av("GetTransportInfo", ct);
        return r.GetValueOrDefault("CurrentTransportState") switch
        {
            "PLAYING" => TransportState.Playing,
            "PAUSED_PLAYBACK" => TransportState.Paused,
            "STOPPED" => TransportState.Stopped,
            "TRANSITIONING" => TransportState.Transitioning,
            _ => TransportState.Unknown,
        };
    }

    public async Task<PositionInfo> GetPositionAsync(CancellationToken ct = default)
    {
        var r = await Av("GetPositionInfo", ct);
        var (title, artist, album) = Didl.ReadInfo(r.GetValueOrDefault("TrackMetaData"));
        int.TryParse(r.GetValueOrDefault("Track"), out var track);
        return new PositionInfo(track,
            Didl.ParseTime(r.GetValueOrDefault("TrackDuration")),
            Didl.ParseTime(r.GetValueOrDefault("RelTime")),
            r.GetValueOrDefault("TrackURI") ?? "",
            title, artist, album);
    }

    // ---- Volume (whole group) ----------------------------------------------------------

    public async Task<int> GetVolumeAsync(CancellationToken ct = default)
    {
        var r = await Soap.CallAsync(Base, GroupVolumePath, GroupVolumeService, "GetGroupVolume", [("InstanceID", "0")], ct);
        return int.TryParse(r.GetValueOrDefault("CurrentVolume"), out var v) ? v : 0;
    }

    public Task SetVolumeAsync(int volume, CancellationToken ct = default) =>
        Soap.CallAsync(Base, GroupVolumePath, GroupVolumeService, "SetGroupVolume",
            [("InstanceID", "0"), ("DesiredVolume", Math.Clamp(volume, 0, 100).ToString(CultureInfo.InvariantCulture))], ct);

    public async Task<bool> GetMuteAsync(CancellationToken ct = default)
    {
        var r = await Soap.CallAsync(Base, GroupVolumePath, GroupVolumeService, "GetGroupMute", [("InstanceID", "0")], ct);
        return r.GetValueOrDefault("CurrentMute") == "1";
    }

    public Task SetMuteAsync(bool mute, CancellationToken ct = default) =>
        Soap.CallAsync(Base, GroupVolumePath, GroupVolumeService, "SetGroupMute",
            [("InstanceID", "0"), ("DesiredMute", mute ? "1" : "0")], ct);
}
