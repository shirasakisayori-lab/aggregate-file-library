using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace FileLibrary.UI;

internal sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(T[] items)
    {
        CheckReentrancy();
        Items.Clear();
        if (Items is List<T> list) list.AddRange(items);
        else foreach (var item in items) Items.Add(item);
        NotifyReset();
    }

    private void NotifyReset()
    {
        // WPF's ListCollectionView does not support multi-item Add events.
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
