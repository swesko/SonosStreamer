using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SonosStreamer.Core.Sonos;

namespace SonosStreamer.App;

public partial class MainWindow
{
    private SonosController? _sonos;
    private List<SonosGroup> _groups = [];
    private bool _searching;

    private async Task DiscoverAsync()
    {
        if (_searching) return;
        _searching = true;
        if (_groups.Count == 0) SpeakerHint.Text = "Searching for speakers…";
        SetStatus("Searching the network for Sonos speakers…");
        try
        {
            var manual = _settings.ManualSpeakerIps.Select(s => IPAddress.TryParse(s, out var ip) ? ip : null).OfType<IPAddress>();
            ShowGroups(await SonosDiscovery.DiscoverGroupsAsync(manual));
            if (_groups.Count == 0)
            {
                SpeakerHint.Text = "No Sonos speakers found.\n\nCheck that this PC is on the same network as Sonos, and that " +
                                   "Windows Firewall allows Sonos Streamer on private networks.\n\nThen refresh, or add a speaker by its IP address below.";
                SetStatus("No speakers found.");
            }
            else
            {
                int rooms = _groups.Sum(g => g.Members.Count);
                SetStatus(rooms == 1 ? "Found 1 room." : $"Found {rooms} rooms.");
            }
        }
        catch (Exception ex)
        {
            if (_groups.Count == 0) SpeakerHint.Text = "Couldn't find a speaker. Refresh to try again, or add one by its IP address below.";
            SetStatus("Speaker search failed: " + ex.Message);
        }
        finally { _searching = false; }
    }

    /// <summary>Shows the rooms on the left, keeping the same one selected.</summary>
    private void ShowGroups(List<SonosGroup> groups)
    {
        _groups = groups;
        var current = _sonos?.Group.Coordinator.Uuid;
        var select = groups.FirstOrDefault(g => g.Coordinator.Uuid == current)
                  ?? groups.FirstOrDefault(g => g.Members.Any(m => m.Uuid == current))
                  ?? groups.FirstOrDefault(g => g.Members.Any(m => m.RoomName == _settings.LastSpeaker))
                  ?? groups.FirstOrDefault();
        SpeakerList.ItemsSource = groups;
        SpeakerList.SelectedItem = select;
        SpeakerHint.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        GroupButton.IsEnabled = groups.Sum(g => g.Members.Count) > 1;
    }

    private void SpeakerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeakerList.SelectedItem is not SonosGroup group) return;
        bool sameSpeaker = _sonos?.Group.Coordinator.Uuid == group.Coordinator.Uuid;
        _sonos = new SonosController(group);
        if (sameSpeaker) return; // the list was only refreshed: playback carries on

        ForgetQueue();
        Learn(_tracker.Finish(DateTimeOffset.UtcNow));
        _settings.LastSpeaker = group.Coordinator.RoomName;
        SetStatus($"Connected to {group.DisplayName}.");
        _ = PollAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await DiscoverAsync();

    private void AddIpToggle_Click(object sender, RoutedEventArgs e)
    {
        bool show = AddIpRow.Visibility != Visibility.Visible;
        AddIpRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) IpBox.Focus();
    }

    private async void AddIp_Click(object sender, RoutedEventArgs e)
    {
        if (!IPAddress.TryParse(IpBox.Text.Trim(), out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            SetStatus("That isn't an IP address. It should look like 192.168.1.42.");
            return;
        }
        if (!_settings.ManualSpeakerIps.Contains(ip.ToString())) _settings.ManualSpeakerIps.Add(ip.ToString());
        IpBox.Clear();
        AddIpRow.Visibility = Visibility.Collapsed;
        await DiscoverAsync();
    }

    private void IpBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddIp_Click(sender, e);
    }

    // ---- Grouping: tick the rooms that should play together -------------------------------

    private void Group_Click(object sender, RoutedEventArgs e)
    {
        if (_sonos is not { } sonos) return;
        var main = sonos.Group.Coordinator;
        GroupTitle.Text = $"Play together with {main.RoomName}";
        GroupRooms.Children.Clear();
        foreach (var room in _groups.SelectMany(g => g.Members).Where(r => r.Uuid != main.Uuid).OrderBy(r => r.RoomName, StringComparer.CurrentCulture))
        {
            var box = new CheckBox { Content = room.RoomName, IsChecked = sonos.Group.Members.Any(m => m.Uuid == room.Uuid) };
            box.Click += async (_, _) => await SetRoomInGroupAsync(box, room);
            GroupRooms.Children.Add(box);
        }
        GroupPopup.IsOpen = true;
    }

    private async Task SetRoomInGroupAsync(CheckBox box, SonosPlayer room)
    {
        if (_sonos is not { } sonos) return;
        bool join = box.IsChecked == true;
        GroupRooms.IsEnabled = false;
        try
        {
            if (join) await sonos.AddRoomAsync(room);
            else await SonosController.RemoveRoomAsync(room);
            await Task.Delay(700); // Sonos needs a moment before it reports the new groups
            ShowGroups(await SonosDiscovery.GetGroupsAsync(sonos.Group.Coordinator.Ip));
            SetStatus(join ? $"{room.RoomName} now plays together with {sonos.Group.Coordinator.RoomName}." : $"{room.RoomName} left the group.");
        }
        catch (Exception ex)
        {
            box.IsChecked = !join;
            SetStatus($"Couldn't change the group: {ex.Message}");
        }
        finally { GroupRooms.IsEnabled = true; }
    }
}
