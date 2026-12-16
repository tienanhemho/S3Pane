using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace S3Desk.Core.Utilities;

/// <summary>
/// High-performance ObservableCollection that supports replacing hundreds of thousands
/// of rows with a single Reset notification to prevent UI thread stalls on large buckets.
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceRange(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        if (items is ICollection<T> col && Items is List<T> list)
        {
            list.EnsureCapacity(col.Count);
        }

        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void AddRange(IEnumerable<T> items)
    {
        CheckReentrancy();
        var addedAny = false;
        foreach (var item in items)
        {
            Items.Add(item);
            addedAny = true;
        }

        if (!addedAny)
        {
            return;
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
