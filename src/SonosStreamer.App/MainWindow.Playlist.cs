using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PlacementMode = System.Windows.Controls.Primitives.PlacementMode;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SonosStreamer.Core.Library;
using SonosStreamer.Core.Playback;

namespace SonosStreamer.App;

public partial class MainWindow
{
    private const string RowDragFormat = "SonosStreamer.Row";

    private readonly BulkCollection<TrackItem> _playlist = [];
    private string? _sortedBy;
    private bool _sortDescending;
    private Point _dragStart;
    private TrackItem? _dragItem;

    // =====================================================================
    //  Adding music
    // =====================================================================

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var patterns = string.Join(";", Track.SupportedExtensions.Select(x => "*" + x));
        var dlg = new OpenFileDialog { Title = "Add music files", Multiselect = true, Filter = $"Music files|{patterns}" };
        if (dlg.ShowDialog(this) == true) _ = AddPathsAsync(dlg.FileNames);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Add a music folder (sub-folders included)", Multiselect = true };
        if (dlg.ShowDialog(this) == true) _ = AddPathsAsync(dlg.FolderNames);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy
            : e.Data.GetDataPresent(RowDragFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            _ = AddPathsAsync(paths);
        }
        else if (e.Data.GetDataPresent(RowDragFormat) && _dragItem is { } item)
        {
            // Dropped on a row: take its place. Dropped below the last row: go to the end.
            var target = RowAt(e.OriginalSource);
            MoveItem(item, target is null ? _playlist.Count - 1 : _playlist.IndexOf(target));
        }
    }

    /// <summary>Adds files, folders (searched to the bottom) and .m3u playlists to the end of the playlist.</summary>
    private async Task AddPathsAsync(IEnumerable<string> paths, bool sort = true)
    {
        var input = paths.ToList();
        if (input.Count == 0) return;
        SetStatus("Reading music files…");
        List<Track> tracks;
        try { tracks = await Task.Run(() => ReadTracks(input, sort)); }
        catch (Exception ex) { SetStatus("Couldn't read the music: " + ex.Message); return; }

        var known = _playlist.Select(p => p.Track.Id).ToHashSet();
        var added = tracks.Where(t => known.Add(t.Id)).Select(t => new TrackItem(t)).ToList();
        // Registering straight away means a speaker that is still playing this playlist
        // from the last time the app was open can go on downloading it.
        foreach (var item in added.Where(i => i.IsPlayable)) _server.Register(item.Track);
        _playlist.AddRange(added);
        QueueAdded(added);

        int skipped = added.Count(i => !i.IsPlayable);
        SetStatus((added.Count == 1 ? "Added 1 track." : $"Added {added.Count:N0} tracks.") +
                  (skipped > 0 ? $" {skipped:N0} can't play on Sonos; hover over them to see why." : ""));
    }

    /// <summary>Is the speaker already playing this playlist? Then its queue gets the new tracks too.</summary>
    private void QueueAdded(List<TrackItem> added) => EditQueue(async sonos =>
    {
        foreach (var item in added.Where(i => i.IsPlayable))
            await QueueLoader.AddOneAsync(sonos, _server, item.Track, 0);
    });

    private static List<Track> ReadTracks(List<string> input, bool sort)
    {
        var everything = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var result = new List<Track>();
        var loose = new List<string>();
        foreach (var path in input)
        {
            if (Directory.Exists(path)) loose.AddRange(Directory.EnumerateFiles(path, "*", everything).Where(Track.IsSupportedExtension));
            else if (M3uPlaylist.IsPlaylist(path)) result.AddRange(Load(M3uPlaylist.Load(path))); // keeps its own order
            else loose.Add(path);
        }

        var tracks = Load(loose);
        if (sort)
        {
            // Album order: by folder, then track number, then file name.
            tracks = tracks.OrderBy(t => Path.GetDirectoryName(t.FilePath), StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(t => t.TrackNumber == 0 ? uint.MaxValue : t.TrackNumber)
                .ThenBy(t => Path.GetFileName(t.FilePath), StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        result.AddRange(tracks);
        return result;

        static List<Track> Load(IEnumerable<string> files) =>
            files.Where(f => Track.IsSupportedExtension(f) && File.Exists(f)).AsParallel().AsOrdered()
                .WithDegreeOfParallelism(Math.Max(1, Environment.ProcessorCount / 2)).Select(Track.Load).ToList();
    }

    // =====================================================================
    //  Playlist files
    // =====================================================================

    private void More_Click(object sender, RoutedEventArgs e)
    {
        SaveMenu.IsEnabled = ClearMenu.IsEnabled = _playlist.Count > 0;
        OpenMenu(MoreButton, PlacementMode.Bottom);
    }

    private void OpenPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Open playlist", Filter = "Playlists|*.m3u8;*.m3u" };
        if (dlg.ShowDialog(this) != true) return;
        ReplacePlaylist([]);
        _ = AddPathsAsync([dlg.FileName]);
    }

    private void SavePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist.Count == 0) return;
        var dlg = new SaveFileDialog { Title = "Save playlist", Filter = "Playlist|*.m3u8", FileName = "My playlist.m3u8" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            M3uPlaylist.Save(dlg.FileName, _playlist.Select(p => p.Track));
            SetStatus($"Saved {Path.GetFileName(dlg.FileName)}.");
        }
        catch (Exception ex) { SetStatus("Couldn't save the playlist: " + ex.Message); }
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => ReplacePlaylist([]);

    /// <summary>Changes the whole playlist at once. The speaker's queue is rebuilt the next time you start a track.</summary>
    private void ReplacePlaylist(IEnumerable<TrackItem> items)
    {
        ForgetQueue();
        _playlist.ReplaceAll(items);
    }

    // =====================================================================
    //  Changing the order, removing
    // =====================================================================

    /// <summary>Where a track sits in the speaker's queue (1 = first). Unplayable tracks are never in there.</summary>
    private int QueuePosition(TrackItem item) => _playlist.TakeWhile(p => p != item).Count(p => p.IsPlayable) + 1;

    private void MoveItem(TrackItem item, int newIndex)
    {
        int oldIndex = _playlist.IndexOf(item);
        newIndex = Math.Clamp(newIndex, 0, _playlist.Count - 1);
        if (oldIndex < 0 || oldIndex == newIndex) return;

        int from = QueuePosition(item);
        _playlist.Move(oldIndex, newIndex);
        int to = QueuePosition(item);
        PlaylistView.SelectedItem = item;
        PlaylistView.ScrollIntoView(item);
        // Sonos wants "insert before entry N", counted before the move.
        if (item.IsPlayable && from != to) EditQueue(s => s.MoveInQueueAsync(from, to > from ? to + 1 : to));
    }

    private void MoveSelected(int step)
    {
        if (PlaylistView.SelectedItems.Count != 1 || SearchBox.Text.Length > 0) return;
        var item = (TrackItem)PlaylistView.SelectedItem;
        MoveItem(item, _playlist.IndexOf(item) + step);
    }

    private void RowUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void RowDown_Click(object sender, RoutedEventArgs e) => MoveSelected(+1);
    private void Remove_Click(object sender, RoutedEventArgs e) => RemoveSelected();

    private void RemoveSelected()
    {
        var selected = PlaylistView.SelectedItems.Cast<TrackItem>().ToHashSet();
        if (selected.Count == 0) return;
        if (selected.Count > 50 || selected.Count == _playlist.Count)
        {
            ReplacePlaylist(_playlist.Where(p => !selected.Contains(p)).ToList());
            return;
        }

        // From the bottom up, so the positions of the others don't shift.
        var positions = _playlist.Where(p => selected.Contains(p) && p.IsPlayable).Select(QueuePosition).OrderDescending().ToList();
        int index = PlaylistView.SelectedIndex;
        foreach (var item in selected) _playlist.Remove(item);
        PlaylistView.SelectedIndex = Math.Min(index, PlaylistView.Items.Count - 1);
        EditQueue(async sonos =>
        {
            foreach (var position in positions) await sonos.RemoveFromQueueAsync(position);
        });
    }

    private void RowPlayNext_Click(object sender, RoutedEventArgs e)
    {
        var selected = PlaylistView.SelectedItems.Cast<TrackItem>().Where(i => i.IsPlayable && !i.IsPlaying).OrderBy(_playlist.IndexOf).ToList();
        var playing = _playlist.FirstOrDefault(p => p.IsPlaying);
        if (playing is null) { SetStatus("Start a track first, then choose what plays next."); return; }
        foreach (var item in Enumerable.Reverse(selected))
        {
            int now = _playlist.IndexOf(playing);
            MoveItem(item, _playlist.IndexOf(item) < now ? now : now + 1);
        }
    }

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Tag: string column } || _playlist.Count < 2) return;
        bool descending = _sortedBy == column && !_sortDescending;

        IEnumerable<TrackItem> sorted = column switch
        {
            "Artist" => _playlist.OrderBy(p => p.Artist, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Album, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Track.TrackNumber),
            "Album" => _playlist.OrderBy(p => p.Album, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Track.TrackNumber),
            "Format" => _playlist.OrderBy(p => p.Format, StringComparer.CurrentCultureIgnoreCase),
            "Time" => _playlist.OrderBy(p => p.Track.Duration),
            _ => _playlist.OrderBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase),
        };
        bool wasPlaying = _queueMatchesPlaylist;
        ReplacePlaylist(descending ? sorted.Reverse().ToList() : sorted.ToList());
        ShowSorted(column, descending);
        SetStatus($"Sorted by {column.ToLowerInvariant()}{(descending ? ", reversed" : "")}." +
                  (wasPlaying ? " The speaker keeps its current order until you start a track." : ""));
    }

    /// <summary>Puts the arrow on the sorted column. Null: the playlist is no longer sorted.</summary>
    private void ShowSorted(string? column, bool descending = false)
    {
        if (column is null && _sortedBy is null) return;
        (_sortedBy, _sortDescending) = (column, descending);
        var headers = new (GridViewColumnHeader Header, string Label)[]
        {
            (TitleHeader, "Title"),
            (ArtistHeader, "Artist"),
            (AlbumHeader, "Album"),
            (FormatHeader, "Format"),
            (TimeHeader, "Time"),
        };
        foreach (var (header, label) in headers)
        {
            header.Content = _sortedBy == label ? $"{label} {(_sortDescending ? "▼" : "▲")}" : label;
        }
    }

    // =====================================================================
    //  Rows: mouse, keyboard and right-click menu
    // =====================================================================

    /// <summary>The playlist row under the mouse, if any.</summary>
    private static TrackItem? RowAt(object source)
    {
        var element = source as DependencyObject;
        while (element is not null and not ListViewItem)
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        return (element as ListViewItem)?.DataContext as TrackItem;
    }

    private void PlaylistView_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _dragItem = RowAt(e.OriginalSource);
    }

    private void PlaylistView_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragItem is null || e.LeftButton != MouseButtonState.Pressed || SearchBox.Text.Length > 0 || PlaylistView.SelectedItems.Count > 1) return;
        var moved = e.GetPosition(this) - _dragStart;
        if (Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        DragDrop.DoDragDrop(PlaylistView, new DataObject(RowDragFormat, true), DragDropEffects.Move);
        _dragItem = null;
    }

    private void PlaylistView_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) RemoveSelected();
        if (e.Key == Key.Enter && PlaylistView.SelectedItem is TrackItem item) _ = PlayFromAsync(item);
    }

    private void PlaylistView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && RowAt(e.OriginalSource) is { } item) _ = PlayFromAsync(item);
    }

    private void RowMenu_Opened(object sender, RoutedEventArgs e)
    {
        foreach (var entry in ((ContextMenu)sender).Items.OfType<MenuItem>()) entry.IsEnabled = PlaylistView.SelectedItem is not null;
    }

    private void RowPlay_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistView.SelectedItem is TrackItem item) _ = PlayFromAsync(item);
    }

    private void RowShow_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistView.SelectedItem is not TrackItem item) return;
        var path = item.Track.FilePath;
        if (!File.Exists(path))
        {
            SetStatus($"File no longer exists on disk: {path}");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path.Replace("\"", "")}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("Couldn't open File Explorer: " + ex.Message);
        }
    }

    // =====================================================================
    //  Search and layout
    // =====================================================================

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasQuery = SearchBox.Text.Length > 0;
        SearchHint.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchButton.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;
        CollectionViewSource.GetDefaultView(_playlist).Refresh();
        UpdateSearchCount();
        ShowEmptyHint();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void UpdateSearchCount()
    {
        if (SearchBox.Text.Length == 0 || _playlist.Count == 0)
        {
            SearchCount.Visibility = Visibility.Collapsed;
            return;
        }
        SearchCount.Text = $"{PlaylistView.Items.Count:N0} / {_playlist.Count:N0}";
        SearchCount.Visibility = Visibility.Visible;
    }

    private void PlaylistChanged()
    {
        PlaylistSummary.Text = _playlist.Count == 0 ? "" :
            $"{_playlist.Count:N0} {(_playlist.Count == 1 ? "track" : "tracks")}, {LibraryStats.FormatDuration(TimeSpan.FromSeconds(_playlist.Sum(p => p.Track.Duration.TotalSeconds)))}";
        _shownId = null; // look up the playing row again
        UpdateSearchCount();
        ShowEmptyHint();
        if (StatsTab.IsChecked == true) UpdateStats();
    }

    private void ShowEmptyHint()
    {
        EmptyHint.Visibility = PlaylistTab.IsChecked == true && PlaylistView.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool searching = _playlist.Count > 0;
        EmptyTitle.Text = searching ? "No matches" : "Drop music here";
        EmptyText.Text = searching ? "Try another word, or press Esc to clear the search." : "Files or whole folders: FLAC, ALAC, WAV, AIFF, MP3, AAC, OGG, WMA";
    }

    private void PlaylistView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Title, artist and album share whatever width the fixed columns leave over.
        double free = Math.Max(300, PlaylistView.ActualWidth - 34 - 224 - 66 - 18);
        TitleColumn.Width = free * 0.42;
        ArtistColumn.Width = free * 0.28;
        AlbumColumn.Width = free * 0.30;
    }
}
