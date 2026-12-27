using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using SonosStreamer.Core.Library;
using SonosStreamer.Core.Sonos;
using SonosStreamer.Core.Taste;
using PlacementMode = System.Windows.Controls.Primitives.PlacementMode;

namespace SonosStreamer.App;

public partial class MainWindow
{
    private const int PickCount = 25;

    private readonly ListenHistory _history = new(Settings.PathOf("history.jsonl"));
    private readonly LibraryIndex _library = new(Settings.PathOf("library.json"));
    private readonly ListenTracker _tracker = new();
    private TasteModel? _taste;
    private Task? _libraryReady;      // set once the music folders are being read
    private CancellationTokenSource? _scanCancel;
    private List<TrackItem> _picks = [];
    private Track? _similarTo;
    private int _pickSeed = Environment.TickCount;
    private string? _keptGoingAfter;

    // =====================================================================
    //  Learning
    // =====================================================================

    private async Task LoadTasteAsync()
    {
        _taste = await Task.Run(() => new TasteModel(_history.Load(), DateTimeOffset.UtcNow));
        if (_settings.KeepGoing) _ = EnsureLibraryAsync();
    }

    private void Learn(Listen? e)
    {
        if (e is null || _taste is null) return;
        lock (_taste) _taste.Learn(e);
        try { _history.Add(e); }
        catch (Exception ex) { AddLog("Couldn't save the listening history: " + ex.Message); }
    }

    private void Like_Click(object sender, RoutedEventArgs e)
    {
        if (_server.Find(_shownId) is not { } t || _taste is not { } taste) return;
        bool wasLiked;
        lock (taste) wasLiked = taste.IsLiked(t);
        Learn(Listen.Of(t, wasLiked ? ListenKind.Unliked : ListenKind.Liked, DateTimeOffset.UtcNow));
        ShowLike(t);
    }

    private void ShowLike(Track? t)
    {
        bool liked = false;
        if (t is not null && _taste is { } taste)
        {
            lock (taste) liked = taste.IsLiked(t);
        }
        LikeButton.Tag = liked ? "on" : null;
        LikeIcon.Filled = liked;
        LikeButton.ToolTip = liked ? "You like this. Click to undo." : "Like: recommend more of this";
    }

    // =====================================================================
    //  The music folders
    // =====================================================================

    /// <summary>Loads the list of your music when it is first needed, then checks the folders for changes.</summary>
    private Task EnsureLibraryAsync() => _libraryReady ??= ScanAsync(loadFirst: true);

    private async Task ScanAsync(bool loadFirst = false)
    {
        _scanCancel?.Cancel();
        var cancel = (_scanCancel = new CancellationTokenSource()).Token;
        var folders = _settings.MusicFolders.ToList();
        var progress = new Progress<int>(n => { if (!cancel.IsCancellationRequested) SetStatus($"Reading your music folders: {n:N0} new files so far…"); });
        try
        {
            await Task.Run(() =>
            {
                lock (_library) // one scan at a time
                {
                    if (loadFirst) _library.Load();
                    cancel.ThrowIfCancellationRequested();
                    _library.Scan(folders, progress, cancel);
                }
            });
            if (folders.Count > 0) SetStatus($"Your music folders hold {_library.Tracks.Count:N0} tracks.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetStatus("Couldn't read the music folders: " + ex.Message); }
    }

    /// <summary>Everything that can be recommended: the music folders plus the playlist.</summary>
    private List<Track> Candidates() => _library.Tracks.Concat(_playlist.Select(p => p.Track)).DistinctBy(t => t.Id).ToList();

    private void Folders_Click(object sender, RoutedEventArgs e)
    {
        FoldersMenu.Items.Clear();
        Add("Add a music folder…", AddMusicFolder);
        foreach (var folder in _settings.MusicFolders)
        {
            var name = Path.GetFileName(folder.TrimEnd('\\'));
            Add($"Stop using {(name.Length > 0 ? name : folder)}", () => { _settings.MusicFolders.Remove(folder); Rescan(); }, folder);
        }
        if (_settings.MusicFolders.Count > 0) Add("Look for new music now", Rescan);
        FoldersMenu.Items.Add(new Separator());
        Add("Forget everything it learned", ForgetTaste);
        OpenMenu(FoldersButton, PlacementMode.Bottom);

        void Add(string text, Action action, string? tip = null)
        {
            // A lone underscore in a menu text would turn into a keyboard shortcut.
            var item = new MenuItem { Header = text.Replace("_", "__"), ToolTip = tip };
            item.Click += (_, _) => action();
            FoldersMenu.Items.Add(item);
        }
    }

    private void AddMusicFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Choose the folder with your music", Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        foreach (var folder in dlg.FolderNames.Where(f => !_settings.MusicFolders.Contains(f, StringComparer.OrdinalIgnoreCase))) _settings.MusicFolders.Add(folder);
        Rescan();
    }

    private async void Rescan()
    {
        _libraryReady = ScanAsync();
        await _libraryReady;
        await ShowPicksAsync();
    }

    private void ForgetTaste()
    {
        var answer = MessageBox.Show(this, "Delete your listening history and likes from this PC? Your music isn't touched.", "Forget everything",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        try
        {
            _history.Clear();
            _taste = new TasteModel([], DateTimeOffset.UtcNow);
            ShowLike(_server.Find(_shownId));
            SetStatus("Listening history deleted.");
        }
        catch (Exception ex) { SetStatus("Couldn't delete the history: " + ex.Message); }
        _ = ShowPicksAsync();
    }

    // =====================================================================
    //  The page
    // =====================================================================

    private async Task OpenForYouAsync()
    {
        if (_libraryReady is null && _settings.MusicFolders.Count > 0) ForYouText.Text = "Checking your music folders…";
        await EnsureLibraryAsync();
        await ShowPicksAsync();
    }

    private async Task ShowPicksAsync()
    {
        if (_taste is not { } taste) return;
        var (seed, similarTo, candidates) = (_pickSeed, _similarTo, Candidates());
        var found = await Task.Run(() => { lock (taste) return taste.Recommend(candidates, PickCount, DateTimeOffset.UtcNow, similarTo, seed: seed); });
        if (seed != _pickSeed || similarTo != _similarTo) return; // a newer request is on its way

        var rows = _playlist.ToDictionary(p => p.Track.Id);
        _picks = found.Select(r => new TrackItem(r.Track, r.Reason) { IsPlaying = rows.TryGetValue(r.Track.Id, out var row) && row.IsPlaying }).ToList();
        PicksView.ItemsSource = _picks;

        ForYouTitle.Text = similarTo is null ? "For you" : $"More like {similarTo.DisplayTitle}";
        BackToForYou.Visibility = similarTo is null ? Visibility.Collapsed : Visibility.Visible;
        PlayPicksButton.IsEnabled = MorePicksButton.IsEnabled = _picks.Count > 0;
        string source = _library.Tracks.Count > 0 ? $"{candidates.Count:N0} tracks" : "your playlist only. Add your music folders to get better picks";
        ForYouText.Text = candidates.Count == 0
            ? "Choose your music folders, and this page will suggest what to play from them. Everything it learns stays on this PC."
            : taste.Plays < 10
                ? $"Still getting to know you: {taste.Plays} of the first 10 plays. Finish, skip or like tracks to teach it. Choosing from {source}."
                : $"Learned from {taste.Plays:N0} plays. Choosing from {source}.";
    }

    private void ShowSimilar(Track t)
    {
        _similarTo = t;
        if (ForYouTab.IsChecked == true) _ = ShowPicksAsync();
        else ForYouTab.IsChecked = true;
    }

    private void MorePicks_Click(object sender, RoutedEventArgs e) { _pickSeed++; _ = ShowPicksAsync(); }
    private void BackToForYou_Click(object sender, RoutedEventArgs e) { _similarTo = null; _ = ShowPicksAsync(); }

    private void PlayPicks_Click(object sender, RoutedEventArgs e)
    {
        if (_picks.Count == 0) return;
        // Picks that are already in the playlist move along to the end, so that they play as one set.
        var ids = _picks.Select(p => p.Track.Id).ToHashSet();
        var picks = _picks.ToList();
        ReplacePlaylist(_playlist.Where(p => !ids.Contains(p.Track.Id)).Concat(picks.Select(Register)));
        _ = PlayFromAsync(picks[0]);
    }

    private TrackItem Register(TrackItem item)
    {
        _server.Register(item.Track);
        return item;
    }

    /// <summary>Puts a track in the playlist, unless it is there already, and returns its row.</summary>
    private TrackItem AddToPlaylist(TrackItem pick)
    {
        if (_playlist.FirstOrDefault(p => p.Track.Id == pick.Track.Id) is { } known) return known;
        _playlist.Add(Register(pick));
        QueueAdded([pick]);
        return pick;
    }

    private void PlayPick() { if (PicksView.SelectedItem is TrackItem pick) _ = PlayFromAsync(AddToPlaylist(pick)); }
    private void PickPlay_Click(object sender, RoutedEventArgs e) => PlayPick();
    private void PicksView_MouseDoubleClick(object sender, MouseButtonEventArgs e) { if (e.ChangedButton == MouseButton.Left && RowAt(e.OriginalSource) is not null) PlayPick(); }

    private void PicksView_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) PlayPick();
        if (e.Key == Key.Delete) PickHide_Click(sender, e);
    }

    private void PickAdd_Click(object sender, RoutedEventArgs e)
    {
        if (PicksView.SelectedItem is not TrackItem pick) return;
        AddToPlaylist(pick);
        SetStatus($"{pick.Title} is in your playlist.");
    }

    private void PickHide_Click(object sender, RoutedEventArgs e)
    {
        if (PicksView.SelectedItem is not TrackItem pick) return;
        Learn(Listen.Of(pick.Track, ListenKind.Hidden, DateTimeOffset.UtcNow));
        SetStatus($"{pick.Title} won't be recommended again. Liking it later undoes this.");
        _ = ShowPicksAsync();
    }

    private void PickSimilar_Click(object sender, RoutedEventArgs e) { if (PicksView.SelectedItem is TrackItem pick) ShowSimilar(pick.Track); }
    private void RowSimilar_Click(object sender, RoutedEventArgs e) { if (PlaylistView.SelectedItem is TrackItem item) ShowSimilar(item.Track); }

    private void PicksMenu_Opened(object sender, RoutedEventArgs e)
    {
        foreach (var entry in ((ContextMenu)sender).Items.OfType<MenuItem>()) entry.IsEnabled = PicksView.SelectedItem is not null;
    }

    private void PicksView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double free = Math.Max(300, PicksView.ActualWidth - 34 - 66 - 18);
        PickTitle.Width = free * 0.36;
        PickArtist.Width = free * 0.26;
        PickReason.Width = free * 0.38;
    }

    // =====================================================================
    //  Keep the music going
    // =====================================================================

    private async void KeepGoing_Click(object sender, RoutedEventArgs e)
    {
        _settings.KeepGoing = KeepGoingBox.IsChecked == true;
        _keptGoingAfter = null;
        if (_settings.KeepGoing) await EnsureLibraryAsync();
    }

    /// <summary>When the last or last-but-one track starts, adds five that go well with it.</summary>
    private async Task KeepGoingAsync(Track current)
    {
        if (!_settings.KeepGoing || _taste is not { } taste || _keptGoingAfter == current.Id || _libraryReady is not { IsCompleted: true }) return;
        if (!_queueMatchesPlaylist || _loadingQueue || _playMode.Shuffle || _playMode.Repeat != RepeatMode.Off || _playingRow is null) return;
        _keptGoingAfter = current.Id;
        if (_playlist.Count(p => p.IsPlayable) - QueuePosition(_playingRow) > 1) return;

        var inPlaylist = _playlist.Select(p => p.Track.Id).ToHashSet();
        var candidates = _library.Tracks;
        int seed = ++_pickSeed;
        int version = _queueVersion;

        List<Recommendation> found;
        try
        {
            found = await Task.Run(() =>
            {
                lock (taste) return taste.Recommend(candidates, 5, DateTimeOffset.UtcNow, current, inPlaylist, seed);
            });
        }
        catch { return; }

        if (found.Count == 0 || version != _queueVersion || !_settings.KeepGoing || !_queueMatchesPlaylist) return;
        var existing = _playlist.Select(p => p.Track.Id).ToHashSet();
        var added = found.Where(r => existing.Add(r.Track.Id)).Select(r => Register(new TrackItem(r.Track, r.Reason))).ToList();
        if (added.Count == 0) return;
        _playlist.AddRange(added);
        QueueAdded(added);
        SetStatus($"Keeping the music going: added {added.Count} tracks like {current.DisplayTitle}.");
    }
}
