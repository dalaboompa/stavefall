using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Stavefall.App.ViewModels;

internal sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();
        Items.Clear();
        for (int i = 0; i < items.Count; i++)
        {
            Items.Add(items[i]);
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    internal void SyncTo(IReadOnlyList<T> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        int cur = Count, dst = target.Count;
        if (cur == dst)
        {
            int first = 0;
            while (first < cur && ItemsEqual(Items[first], target[first]))
            {
                first++;
            }
            if (first == cur)
            {
                return;
            }
            int last = cur - 1;
            while (last > first && ItemsEqual(Items[last], target[last]))
            {
                last--;
            }
            if (first < last)
            {
                if (ItemsEqual(Items[first], target[last]) && RangeMatches(first + 1, first, last - first, target))
                {
                    Move(first, last);
                    return;
                }
                if (ItemsEqual(Items[last], target[first]) && RangeMatches(first, first + 1, last - first, target))
                {
                    Move(last, first);
                    return;
                }
            }
        }
        else if (dst == 0)
        {
            Clear();
            return;
        }
        else if (cur == 0)
        {
            ReplaceAll(target);
            return;
        }
        else if (dst < cur && cur - dst <= 8 && IsSubsequence(target, this))
        {
            int cIdx = 0;
            for (int tIdx = 0; tIdx < dst; tIdx++)
            {
                while (!ItemsEqual(Items[cIdx], target[tIdx]))
                {
                    RemoveAt(cIdx);
                }
                cIdx++;
            }
            while (Count > dst)
            {
                RemoveAt(Count - 1);
            }
            return;
        }
        else if (dst > cur && dst - cur <= 8 && IsSubsequence(this, target))
        {
            for (int ti = 0; ti < dst; ti++)
            {
                if (ti >= Count || !ItemsEqual(Items[ti], target[ti]))
                {
                    Insert(ti, target[ti]);
                }
            }
            return;
        }

        ReplaceAll(target);
    }

    private bool RangeMatches(int srcStart, int dstStart, int count, IReadOnlyList<T> target)
    {
        for (int i = 0; i < count; i++)
        {
            if (!ItemsEqual(Items[srcStart + i], target[dstStart + i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsSubsequence(IReadOnlyList<T> sub, IReadOnlyList<T> sup)
    {
        int si = 0;
        for (int i = 0; i < sup.Count && si < sub.Count; i++)
        {
            if (ItemsEqual(sup[i], sub[si]))
            {
                si++;
            }
        }
        return si == sub.Count;
    }

    private static bool ItemsEqual(T a, T b) => typeof(T).IsValueType ? EqualityComparer<T>.Default.Equals(a, b) : ReferenceEquals(a, b);
}
