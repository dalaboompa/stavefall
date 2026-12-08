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

        int currentCount = Count;
        int targetCount = target.Count;

        // 1. Sequence equality early-exit (0 events, 0 allocations).
        if (currentCount == targetCount)
        {
            bool identical = true;
            for (int i = 0; i < currentCount; i++)
            {
                if (!ItemsEqual(Items[i], target[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical)
            {
                return;
            }
        }

        // 2. Empty target -> Clear().
        if (targetCount == 0)
        {
            Clear();
            return;
        }

        // 3. Empty current -> ReplaceAll(target).
        if (currentCount == 0)
        {
            ReplaceAll(target);
            return;
        }

        // 4. Single-item Move via zero-alloc first/last mismatch scan.
        if (currentCount == targetCount)
        {
            int firstMismatch = 0;
            while (firstMismatch < currentCount && ItemsEqual(Items[firstMismatch], target[firstMismatch]))
            {
                firstMismatch++;
            }

            int lastMismatch = currentCount - 1;
            while (lastMismatch > firstMismatch && ItemsEqual(Items[lastMismatch], target[lastMismatch]))
            {
                lastMismatch--;
            }

            if (firstMismatch < lastMismatch)
            {
                if (ItemsEqual(Items[firstMismatch], target[lastMismatch]))
                {
                    bool forwardShiftMatches = true;
                    for (int i = firstMismatch; i < lastMismatch; i++)
                    {
                        if (!ItemsEqual(Items[i + 1], target[i]))
                        {
                            forwardShiftMatches = false;
                            break;
                        }
                    }
                    if (forwardShiftMatches)
                    {
                        Move(firstMismatch, lastMismatch);
                        return;
                    }
                }

                if (ItemsEqual(Items[lastMismatch], target[firstMismatch]))
                {
                    bool backwardShiftMatches = true;
                    for (int i = firstMismatch; i < lastMismatch; i++)
                    {
                        if (!ItemsEqual(Items[i], target[i + 1]))
                        {
                            backwardShiftMatches = false;
                            break;
                        }
                    }
                    if (backwardShiftMatches)
                    {
                        Move(lastMismatch, firstMismatch);
                        return;
                    }
                }
            }
        }

        // 5. Small order-preserving delta (<= 8 edits) via zero-alloc two-pointer subsequence checks.
        if (targetCount < currentCount && currentCount - targetCount <= 8)
        {
            int ti = 0;
            for (int ci = 0; ci < currentCount && ti < targetCount; ci++)
            {
                if (ItemsEqual(Items[ci], target[ti]))
                {
                    ti++;
                }
            }
            if (ti == targetCount)
            {
                int cIdx = 0;
                for (int tIdx = 0; tIdx < targetCount; tIdx++)
                {
                    T want = target[tIdx];
                    while (!ItemsEqual(Items[cIdx], want))
                    {
                        RemoveAt(cIdx);
                    }
                    cIdx++;
                }
                while (Count > targetCount)
                {
                    RemoveAt(Count - 1);
                }
                return;
            }
        }
        else if (targetCount > currentCount && targetCount - currentCount <= 8)
        {
            int ci = 0;
            for (int ti = 0; ti < targetCount && ci < currentCount; ti++)
            {
                if (ItemsEqual(Items[ci], target[ti]))
                {
                    ci++;
                }
            }
            if (ci == currentCount)
            {
                for (int ti = 0; ti < targetCount; ti++)
                {
                    if (ti >= Count || !ItemsEqual(Items[ti], target[ti]))
                    {
                        Insert(ti, target[ti]);
                    }
                }
                return;
            }
        }

        // 6. Fallback -> ReplaceAll(target) (single Reset).
        ReplaceAll(target);
    }

    private static bool ItemsEqual(T a, T b)
        => typeof(T).IsValueType
            ? EqualityComparer<T>.Default.Equals(a, b)
            : ReferenceEquals(a, b);
}
