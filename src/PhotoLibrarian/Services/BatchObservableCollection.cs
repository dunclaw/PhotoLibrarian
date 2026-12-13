// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace PhotoLibrarian.Services;

/// <summary>
/// ObservableCollection with batch mutations that raise a single Reset notification instead of
/// one CollectionChanged event per item.
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();

        Items.Clear();
        foreach (var item in items)
            Items.Add(item);

        NotifyBatchReset();
    }

    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();

        var startCount = Items.Count;
        foreach (var item in items)
            Items.Add(item);

        if (Items.Count != startCount)
            NotifyBatchReset();
    }

    private void NotifyBatchReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
