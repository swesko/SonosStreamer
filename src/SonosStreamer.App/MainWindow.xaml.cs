using System.Collections.ObjectModel;
using System.IO;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SonosStreamer.Core.Streaming;

namespace SonosStreamer.App;

/// <summary>
/// The main window. Its code is split by topic:
///   MainWindow.xaml.cs      start-up, shut-down, keyboard, status bar
///   MainWindow.Speakers.cs  finding speakers, grouping rooms
///   MainWindow.Playlist.cs  adding, sorting, searching, moving, saving
///   MainWindow.Playback.cs  play, pause, volume, sleep timer, "now playing"
///   MainWindow.ForYou.cs    recommendations and what the app learns
///   MainWindow.Stats.cs     the charts
/// </summary>
public partial class MainWindow : Window
{
    private readonly MediaServer _server = new();
    private readonly Settings _settings = Settings.Load();
    private readonly ObservableCollection<string> _log = [];
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _volumeTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    public MainWindow()
    {
        InitializeComponent();

        Width = Math.Clamp(_settings.WindowWidth, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
        Height = Math.Clamp(_settings.WindowHeight, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        if (_settings.Maximized) WindowState = WindowState.Maximized;

        PlaylistView.ItemsSource = _playlist;
        CollectionViewSource.GetDefaultView(_playlist).Filter = o => SearchBox.Text.Length == 0 || ((TrackItem)o).Matches(SearchBox.Text);
        LogList.ItemsSource = _log;
        _playlist.CollectionChanged += (_, e) =>
        {
            if (e.Action != NotifyCollectionChangedAction.Remove) ShowSorted(null); // the order may have changed
            PlaylistChanged();
        };
        _pollTimer.Tick += async (_, _) => await PollAsync();
        _volumeTimer.Tick += async (_, _) => await SendVolumeAsync();
        PreviewKeyDown += Window_PreviewKeyDown;
        SourceInitialized += (_, _) => WindowsFeatures.UseDarkTitleBar(this);
        StateChanged += async (_, _) => { if (WindowState != WindowState.Minimized) await PollAsync(); };
        KeepGoingBox.IsChecked = _settings.KeepGoing;
        BuildSleepMenu();
        PlaylistChanged();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _server.Log += msg => Dispatcher.BeginInvoke(() => AddLog(msg));
        _server.Start();
        AddLog($"Music server listening on port {_server.Port}. Sonos downloads the original files from here.");

        // Read the saved playlist and look for speakers at the same time.
        var playlist = AddPathsAsync(_settings.Playlist.Where(File.Exists), sort: false);
        await DiscoverAsync();
        await playlist;
        await LoadTasteAsync();
        _pollTimer.Start();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _pollTimer.Stop();
        _volumeTimer.Stop();
        ForgetQueue();
        _loadCts?.Dispose();
        _scanCancel?.Cancel();
        _scanCancel?.Dispose();

        Learn(_tracker.Finish(DateTimeOffset.UtcNow));
        _settings.Playlist = _playlist.Select(p => p.Track.FilePath).ToList();
        _settings.Maximized = WindowState == WindowState.Maximized;
        var bounds = RestoreBounds;
        if (!bounds.IsEmpty && double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height) && bounds.Width > 0 && bounds.Height > 0)
        {
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
        }
        else if (double.IsFinite(ActualWidth) && double.IsFinite(ActualHeight) && ActualWidth > 0 && ActualHeight > 0)
        {
            _settings.WindowWidth = ActualWidth;
            _settings.WindowHeight = ActualHeight;
        }
        _settings.Save();
        WindowsFeatures.KeepAwake(false);
        _server.Dispose();
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        bool typing = Keyboard.FocusedElement is TextBox;

        if (e.Key == Key.Escape && ReferenceEquals(Keyboard.FocusedElement, SearchBox))
        {
            SearchBox.Clear();
            PlaylistView.Focus();
        }
        else if (ctrl && e.Key == Key.F) { PlaylistTab.IsChecked = true; SearchBox.Focus(); SearchBox.SelectAll(); }
        else if (ctrl && e.Key == Key.O) AddFiles_Click(sender, e);
        else if (ctrl && e.Key == Key.S) SavePlaylist_Click(sender, e);
        else if (typing) return;
        else if (ctrl && e.Key == Key.Up) MoveSelected(-1);
        else if (ctrl && e.Key == Key.Down) MoveSelected(+1);
        else if (ctrl && e.Key == Key.Left) { e.Handled = true; await RunAsync(s => s.PreviousAsync()); }
        else if (ctrl && e.Key == Key.Right) { e.Handled = true; await RunAsync(s => s.NextAsync()); }
        else if (e.Key == Key.Space && Keyboard.FocusedElement is not (CheckBox or RadioButton)) { e.Handled = true; await TogglePlayAsync(); }
        else return;
        e.Handled = true;
    }

    // =====================================================================
    //  Status bar and activity log
    // =====================================================================

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        AddLog(text);
    }

    private void AddLog(string text)
    {
        _log.Insert(0, $"{DateTime.Now:HH:mm:ss}  {text}");
        while (_log.Count > 300) _log.RemoveAt(_log.Count - 1);
    }

    private void Log_Click(object sender, RoutedEventArgs e)
    {
        bool show = LogList.Visibility != Visibility.Visible;
        LogList.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        LogIcon.RenderTransformOrigin = new Point(0.5, 0.5);
        LogIcon.RenderTransform = new RotateTransform(show ? 180 : 0);
    }

    // =====================================================================
    //  Pages
    // =====================================================================

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        static Visibility If(bool? on) => on == true ? Visibility.Visible : Visibility.Collapsed;
        PlaylistTools.Visibility = PlaylistView.Visibility = If(PlaylistTab.IsChecked);
        ForYouPage.Visibility = If(ForYouTab.IsChecked);
        StatsPage.Visibility = If(StatsTab.IsChecked);
        ShowEmptyHint();
        if (StatsTab.IsChecked == true) UpdateStats();
        if (ForYouTab.IsChecked == true) _ = OpenForYouAsync();
    }

    // =====================================================================
    //  Helpers
    // =====================================================================

    internal static string FormatTime(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private Geometry Shape(string name) => (Geometry)FindResource(name);

    /// <summary>Opens the menu that belongs to a button, just below or above it.</summary>
    private static void OpenMenu(Button button, System.Windows.Controls.Primitives.PlacementMode placement)
    {
        button.ContextMenu!.PlacementTarget = button;
        button.ContextMenu.Placement = placement;
        button.ContextMenu.IsOpen = true;
    }
}
