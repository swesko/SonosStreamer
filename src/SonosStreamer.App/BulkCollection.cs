using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace SonosStreamer.App;

/// <summary>A list the screen can watch, able to add thousands of rows with a single screen update.</summary>
public sealed class BulkCollection<T> : ObservableCollection<T>
{
    public void AddRange(IEnumerable<T> items)
    {
        foreach (var item in items) Items.Add(item);
        RaiseReset();
    }

    public void ReplaceAll(IEnumerable<T> items)
    {
        var copy = items.ToList();
        Items.Clear();
        foreach (var item in copy) Items.Add(item);
        RaiseReset();
    }

    private void RaiseReset()
    {
        OnPropertyChanged(new(nameof(Count)));
        OnPropertyChanged(new("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
