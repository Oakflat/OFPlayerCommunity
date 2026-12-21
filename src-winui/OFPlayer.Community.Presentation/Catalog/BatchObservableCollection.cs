using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace OFPlayer.WinUI.Core.Catalog;

/// <summary>
/// An <see cref="ObservableCollection{T}"/> that can swap its full contents in one
/// <see cref="NotifyCollectionChangedAction.Reset"/> instead of emitting N individual
/// Add/Remove notifications during view switches.
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        CheckReentrancy();
        if (Items.Count == 0 && items.Count == 0) return;
        Items.Clear();
        if (Items is List<T> list && list.Capacity < items.Count)
            list.Capacity = items.Count;
        for (var i = 0; i < items.Count; i++) Items.Add(items[i]);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
