using System.IO;
using System.Windows;
using System.Windows.Controls;
using PlacementMode = System.Windows.Controls.Primitives.PlacementMode;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SonosStreamer.Core.Library;
using SonosStreamer.Core.Playback;
using SonosStreamer.Core.Sonos;
using SonosStreamer.Core.Streaming;

namespace SonosStreamer.App;

public partial class MainWindow
{
    private TransportState _state = TransportState.Unknown;
    private PlayMode _playMode = PlayMode.Normal;
    private TimeSpan? _sleepLeft;
    private bool _muted;
    private bool _currentIsOurs;

    // The speaker has its own copy of the playlist: its "queue". While both are the same,
    // every change to the playlist is repeated on the speaker, one after the other.
    private bool _queueMatchesPlaylist;
    private bool _loadingQueue;
    private int _queueVersion;             // goes up whenever a new queue is started; older work then stops
    private Task _queueWork = Task.CompletedTask;
    private CancellationTokenSource? _loadCts;

    private bool _polling;
    private int _pollCount;
    private int _pollFailures;
    private bool _seeking;
    private bool _settingVolumeFromSpeaker;
    private DateTime _volumeTouchedAt = DateTime.MinValue;
    private string? _coverTrackId;
    private string? _shownId;
    private TrackItem? _playingRow;

    // =====================================================================
    //  The speaker's queue
    // =====================================================================

    /// <summary>From now on the speaker's queue no longer follows the playlist (until a track is started).</summary>
    private void ForgetQueue()
    {
        _queueVersion++;
        _loadCts?.Cancel();
        _queueMatchesPlaylist = false;
        _loadingQueue = false;
    }

    /// <summary>Repeats a playlist change on the speaker, after any earlier change has finished.</summary>
    private void EditQueue(Func<SonosController, Task> edit)
    {
        if (!_queueMatchesPlaylist || _sonos is not { } sonos) return;
        _queueWork = RunAfter(_queueWork, _queueVersion);

        async Task RunAfter(Task earlier, int version)
        {
            await earlier; // never fails: errors are handled below
            if (version != _queueVersion) return;
            try { await edit(sonos); }
            catch (Exception ex)
            {
                if (version != _queueVersion) return;
                ForgetQueue();
                SetStatus("The speaker's queue is out of step with the playlist. Start a track to fix it. " + ex.Message);
            }
        }
    }

    private async Task PlayFromAsync(TrackItem item)
    {
        if (_sonos is not { } sonos) { SetStatus("Choose a speaker on the left first."); return; }
        if (!item.IsPlayable) { SetStatus(item.Track.Problem!); return; }

        if (_queueMatchesPlaylist && !_loadingQueue)
        {
            int position = QueuePosition(item);
            EditQueue(async s => { await s.PlayQueueTrackAsync(position); await s.PlayAsync(); });
            await _queueWork;
            await PollAsync();
            return;
        }

        ForgetQueue(); // stops a load that is still busy
        int version = _queueVersion;
        var cancel = _loadCts = new CancellationTokenSource();
        var tracks = _playlist.Select(p => p.Track).ToList();
        int start = _playlist.IndexOf(item);
        _queueMatchesPlaylist = _loadingQueue = true;
        _queueWork = LoadAfter(_queueWork);
        await _queueWork;

        async Task LoadAfter(Task earlier)
        {
            await earlier;
            if (version != _queueVersion) return;
            try
            {
                await QueueLoader.LoadAndPlayAsync(sonos, _server, tracks, start, _playMode,
                    new Progress<string>(text => { if (version == _queueVersion) SetStatus(text); }), cancel.Token);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (version != _queueVersion) return;
                ForgetQueue();
                SetStatus("Couldn't start playback: " + ex.Message);
            }
            finally
            {
                if (version == _queueVersion) _loadingQueue = false;
            }
        }
    }

    // =====================================================================
    //  Buttons
    // =====================================================================

    private async void Play_Click(object sender, RoutedEventArgs e) => await TogglePlayAsync();

    private async Task TogglePlayAsync()
    {
        if (_sonos is null) { SetStatus("Choose a speaker on the left first."); return; }
        if (_state is TransportState.Playing or TransportState.Transitioning)
        {
            await RunAsync(s => s.PauseAsync());
        }
        else if (_currentIsOurs)
        {
            await RunAsync(s => s.PlayAsync());
        }
        else
        {
            var start = PlaylistView.SelectedItem as TrackItem ?? _playlist.FirstOrDefault(p => p.IsPlayable);
            if (start is null) SetStatus("Add some music first.");
            else await PlayFromAsync(start);
        }
    }

    private async void Next_Click(object sender, RoutedEventArgs e) => await RunAsync(s => s.NextAsync());
    private async void Previous_Click(object sender, RoutedEventArgs e) => await RunAsync(s => s.PreviousAsync());

    private async void Shuffle_Click(object sender, RoutedEventArgs e) =>
        await SetPlayModeAsync(_playMode with { Shuffle = !_playMode.Shuffle });

    private async void Repeat_Click(object sender, RoutedEventArgs e) =>
        await SetPlayModeAsync(_playMode with { Repeat = (RepeatMode)(((int)_playMode.Repeat + 1) % 3) });

    private async Task SetPlayModeAsync(PlayMode mode)
    {
        ShowPlayMode(mode);
        // Sonos only accepts this while it plays a queue. Otherwise it is remembered for the next start.
        if (_currentIsOurs) await RunAsync(s => s.SetPlayModeAsync(mode));
    }

    private void ShowPlayMode(PlayMode mode)
    {
        _playMode = mode;
        ShuffleButton.Tag = mode.Shuffle ? "on" : null;
        ShuffleButton.ToolTip = mode.Shuffle ? "Shuffle: on" : "Shuffle: off";
        RepeatButton.Tag = mode.Repeat != RepeatMode.Off ? "on" : null;
        RepeatButton.ToolTip = mode.Repeat switch { RepeatMode.All => "Repeat: whole playlist", RepeatMode.One => "Repeat: this track", _ => "Repeat: off" };
        RepeatOne.Visibility = mode.Repeat == RepeatMode.One ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Sends one command and shows a readable message if the speaker refuses it.</summary>
    private async Task RunAsync(Func<SonosController, Task> command)
    {
        if (_sonos is not { } sonos) return;
        try { await command(sonos); }
        catch (SonosException ex) when (ex.UpnpErrorCode is 701 or 711)
        {
            // Nothing to skip to, or nothing to pause: not worth a message.
        }
        catch (Exception ex) { SetStatus(ex.Message); }
        await PollAsync();
    }

    private void ProgressSlider_MouseDown(object sender, MouseButtonEventArgs e) => _seeking = true;

    private async void ProgressSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var target = TimeSpan.FromSeconds(ProgressSlider.Value);
        ElapsedText.Text = FormatTime(target);
        if (_sonos is { } sonos)
        {
            try { await sonos.SeekAsync(target); }
            catch (Exception ex) { SetStatus("Couldn't jump to that point: " + ex.Message); }
        }
        _seeking = false;
        await PollAsync();
    }

    // =====================================================================
    //  Volume and sleep timer
    // =====================================================================

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        VolumeText.Text = ((int)VolumeSlider.Value).ToString();
        if (_settingVolumeFromSpeaker) return;
        _volumeTouchedAt = DateTime.UtcNow;
        _volumeTimer.Stop();
        _volumeTimer.Start(); // waits a moment, so dragging doesn't flood the speaker
    }

    private async Task SendVolumeAsync()
    {
        _volumeTimer.Stop();
        if (_sonos is not { } sonos) return;
        try { await sonos.SetVolumeAsync((int)VolumeSlider.Value); }
        catch (Exception ex) { SetStatus("Couldn't change the volume: " + ex.Message); }
    }

    private async void Mute_Click(object sender, RoutedEventArgs e)
    {
        bool mute = !_muted;
        ShowMute(mute);
        _volumeTouchedAt = DateTime.UtcNow;
        await RunAsync(s => s.SetMuteAsync(mute));
    }

    private void ShowMute(bool muted)
    {
        _muted = muted;
        MuteIcon.Data = Shape(muted ? "IcoMuted" : "IcoVolume");
        MuteButton.Tag = muted ? "on" : null;
        MuteButton.ToolTip = muted ? "Unmute" : "Mute";
    }

    private void BuildSleepMenu()
    {
        foreach (var minutes in new[] { 0, 15, 30, 45, 60, 90 })
        {
            var entry = new MenuItem { Header = minutes == 0 ? "Off" : $"Stop after {minutes} minutes" };
            entry.Click += async (_, _) =>
            {
                await RunAsync(async s =>
                {
                    TimeSpan? duration = minutes == 0 ? null : TimeSpan.FromMinutes(minutes);
                    await s.SetSleepTimerAsync(duration);
                    ShowSleep(duration);
                    SetStatus(minutes == 0 ? "Sleep timer off." : $"The music will stop in {minutes} minutes.");
                });
            };
            SleepMenu.Items.Add(entry);
        }
    }

    private void Sleep_Click(object sender, RoutedEventArgs e)
    {
        ((MenuItem)SleepMenu.Items[0]!).IsChecked = _sleepLeft is null;
        OpenMenu(SleepButton, PlacementMode.Top);
    }

    private void ShowSleep(TimeSpan? left)
    {
        _sleepLeft = left;
        SleepButton.Tag = left is null ? null : "on";
        SleepText.Text = left is { } t ? $"{Math.Ceiling(t.TotalMinutes):0} min" : "";
    }

    // =====================================================================
    //  Once a second: what is the speaker doing?
    // =====================================================================

    private async Task PollAsync()
    {
        if (_sonos is not { } sonos || _polling) return;
        _polling = true;
        try
        {
            var state = await sonos.GetStateAsync();
            var position = await sonos.GetPositionAsync();
            // Things that rarely change are asked less often, and not at all while nobody can see them.
            bool visible = WindowState != WindowState.Minimized;
            bool showVolume = visible && _pollCount % 3 == 0 && DateTime.UtcNow - _volumeTouchedAt > TimeSpan.FromSeconds(2);
            int volume = showVolume ? await sonos.GetVolumeAsync() : 0;
            bool muted = showVolume && await sonos.GetMuteAsync();
            bool slowTurn = visible && _pollCount % 6 == 0;
            _pollCount++;
            var sleep = slowTurn ? await sonos.GetSleepTimerAsync() : null;
            var modeBefore = _playMode;
            var mode = slowTurn ? await sonos.GetPlayModeAsync() : null;

            if (_sonos?.Group.Coordinator.Uuid != sonos.Group.Coordinator.Uuid) return; // another speaker was chosen meanwhile
            if (_pollFailures >= 3) SetStatus("Back in contact with the speaker.");
            _pollFailures = 0;
            _state = state;
            bool busy = state is TransportState.Playing or TransportState.Transitioning;
            _pollTimer.Interval = TimeSpan.FromSeconds(busy && visible ? 1 : 4);
            ShowNowPlaying(position);
            if (showVolume && DateTime.UtcNow - _volumeTouchedAt > TimeSpan.FromSeconds(2))
            {
                _settingVolumeFromSpeaker = true;
                VolumeSlider.Value = volume;
                _settingVolumeFromSpeaker = false;
                ShowMute(muted);
            }
            if (slowTurn) ShowSleep(sleep);
            if (mode is not null && _currentIsOurs && modeBefore == _playMode) ShowPlayMode(mode);
        }
        catch (Exception ex)
        {
            if (++_pollFailures == 3) SetStatus("Lost contact with the speaker: " + ex.Message);
        }
        finally { _polling = false; }
    }

    private void ShowNowPlaying(PositionInfo pos)
    {
        bool active = _state is TransportState.Playing or TransportState.Transitioning;
        PlayIcon.Data = Shape(active ? "IcoPause" : "IcoPlay");

        var id = MediaServer.TryGetTrackId(pos.TrackUri);
        var t = _server.Find(id);
        _currentIsOurs = t is not null;
        WindowsFeatures.KeepAwake(active && t is not null);
        Learn(_tracker.Observe(t, _state == TransportState.Playing, pos.Position, DateTimeOffset.UtcNow));

        if (id != _shownId || t is null) ShowTrack(t, id, pos);
        if (active && t is not null) _ = KeepGoingAsync(t);

        if (_seeking && Mouse.LeftButton == MouseButtonState.Released) _seeking = false; // let go outside the slider
        if (!_seeking)
        {
            ProgressSlider.Maximum = Math.Max(1, pos.Duration.TotalSeconds);
            ProgressSlider.Value = Math.Min(pos.Position.TotalSeconds, ProgressSlider.Maximum);
            ElapsedText.Text = FormatTime(pos.Position);
        }
        DurationText.Text = FormatTime(pos.Duration);
    }

    /// <summary>Title, cover and highlighted row. Only needed when the track changes, not every second.</summary>
    private void ShowTrack(Track? t, string? id, PositionInfo pos)
    {
        _shownId = id;
        var row = t is null ? null : _playlist.FirstOrDefault(p => p.Track.Id == t.Id);
        if (_playingRow != row)
        {
            if (_playingRow is not null) _playingRow.IsPlaying = false;
            if (row is not null) row.IsPlaying = true;
            _playingRow = row;
        }

        if (t is not null)
        {
            NowTitle.Text = t.DisplayTitle;
            NowArtist.Text = JoinNames(t.Artist, t.Album);
            FormatBadgeText.Text = (t.IsLossless ? "Bit-perfect, " : "Original file, ") + t.FormatLabel;
            FormatBadge.ToolTip = "The speaker is playing the original file from this PC. Windows audio isn't used, so nothing is resampled.";
        }
        else
        {
            bool other = pos.TrackUri.Length > 0;
            NowTitle.Text = !other ? "Nothing playing" : pos.Title.Length > 0 ? pos.Title : "Playing from another source";
            NowArtist.Text = JoinNames(pos.Artist, pos.Album);
            // Someone started something else on this speaker, for example from the Sonos app.
            if (other && id is null && _queueMatchesPlaylist && !_loadingQueue) ForgetQueue();
        }
        FormatBadge.Visibility = LikeButton.Visibility = t is not null ? Visibility.Visible : Visibility.Collapsed;
        ShowLike(t);
        ShowCover(t);
        Title = pos.TrackUri.Length > 0 ? $"{NowTitle.Text} - Sonos Streamer" : "Sonos Streamer";
    }

    private static string JoinNames(string artist, string album) => string.Join(" · ", new[] { artist, album }.Where(s => s.Length > 0));

    private void ShowCover(Track? t)
    {
        if (t?.Id == _coverTrackId) return;
        _coverTrackId = t?.Id;
        Cover.Background = null;
        if (t is null || !t.HasArt || t.ReadArt() is not { } art) return;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 160;
            img.StreamSource = new MemoryStream(art.Data);
            img.EndInit();
            img.Freeze();
            Cover.Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
        }
        catch { /* damaged picture: the note symbol stays */ }
    }
}
