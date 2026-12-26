using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace WhatsAppNative.Models;

/// <summary>
/// An observable list that can take a whole page at once.
///
/// <see cref="ObservableCollection{T}"/> raises one CollectionChanged per item, and each one is
/// work for whatever is bound to it: the conversation's repeater asks its layout to make room for
/// that row and invalidates its measure, so a 300-message page that had just been emptied was 300
/// rounds of that. <see cref="ReplaceAll"/> swaps the contents and raises the single Reset that
/// Clear already raised for the empty list it replaced.
/// </summary>
public sealed class RangeCollection<T> : ObservableCollection<T>
{
    /// <summary>The whole contents at once: one notification instead of one per item.</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        var contents = items as IList<T> ?? items.ToList();
        // The base class would raise an event per item here; only the one that says "all new" is
        // worth raising, since nothing can be watching index by index anyway.
        Items.Clear();
        foreach (var item in contents) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>Rows in at once, at a position: one notification carrying the whole block.</summary>
    public void InsertRange(int index, IList<T> items)
    {
        if (items.Count == 0) return;
        for (var i = 0; i < items.Count; i++) Items.Insert(index + i, items[i]);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, items as IList ?? items.ToList(), index));
    }
}
