using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace PortKiller.Models;

/// <summary>保留 ItemsSource；大批变化用范围通知，让虚拟化面板继续复用容器池。</summary>
public sealed class ConnectionCollection : ObservableCollection<PortConnectionItem>
{
    private static readonly PropertyChangedEventArgs CountChanged = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChanged = new("Item[]");

    internal void ApplySnapshot(IReadOnlyList<PortConnectionItem> target)
    {
        CheckReentrancy();
        var backing = Items as List<PortConnectionItem>;
        int common = System.Math.Min(Count, target.Count);
        for (int i = 0; i < common;)
        {
            if (ReferenceEquals(this[i], target[i])) { i++; continue; }
            int start = i;
            var previous = new List<PortConnectionItem>();
            var next = new List<PortConnectionItem>();
            do
            {
                previous.Add(this[i]);
                next.Add(target[i]);
                Items[i] = target[i];
                i++;
            } while (i < common && !ReferenceEquals(this[i], target[i]));
            OnPropertyChanged(IndexerChanged);
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Replace, next, previous, start));
        }
        if (Count > target.Count)
        {
            int start = target.Count;
            int removeCount = Count - start;
            var removed = new List<PortConnectionItem>(removeCount);
            for (int i = start; i < Count; i++) removed.Add(this[i]);
            if (backing != null) backing.RemoveRange(start, removeCount);
            else while (Count > start) Items.RemoveAt(Count - 1);
            OnPropertyChanged(CountChanged);
            OnPropertyChanged(IndexerChanged);
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Remove, removed, start));
        }
        else if (Count < target.Count)
        {
            int start = Count;
            int addCount = target.Count - start;
            var added = new List<PortConnectionItem>(addCount);
            backing?.EnsureCapacity(target.Count);
            for (int i = start; i < target.Count; i++) { var item = target[i]; added.Add(item); Items.Add(item); }
            OnPropertyChanged(CountChanged);
            OnPropertyChanged(IndexerChanged);
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Add, added, start));
        }
    }
}
