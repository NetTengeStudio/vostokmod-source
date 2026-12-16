using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Vostok.Vehicles.Core;

internal sealed class ExclusionLease<T> : IDisposable
{
    private ICollection<T> target;
    private T[] entries;
    private readonly HashSet<T> membership;
    private int count;

    internal ExclusionLease(ICollection<T> target)
    {
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        if (target is List<T>) membership = new HashSet<T>(target);
        entries = ArrayPool<T>.Shared.Rent(16);
    }

    internal bool Add(T value)
    {
        if (entries == null) throw new ObjectDisposedException(nameof(ExclusionLease<T>));
        if (membership != null ? membership.Contains(value) : target.Contains(value)) return false;
        if (count == entries.Length)
        {
            T[] expanded = ArrayPool<T>.Shared.Rent(checked(entries.Length * 2));
            entries.AsSpan(0, count).CopyTo(expanded);
            ArrayPool<T>.Shared.Return(entries, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            entries = expanded;
        }
        entries[count++] = value;
        membership?.Add(value);
        target.Add(value);
        return true;
    }

    public void Dispose()
    {
        T[] owned = entries;
        if (owned == null) return;
        ICollection<T> list = target;
        int length = count;
        entries = null; target = null; count = 0;
        try
        {
            if (list is List<T> ordered)
            {
                membership.Clear();
                for (int i = 0; i < length; i++) membership.Add(owned[i]);
                int retained = 0;
                for (int i = 0; i < ordered.Count; i++)
                {
                    T value = ordered[i];
                    if (!membership.Remove(value)) ordered[retained++] = value;
                }
                ordered.RemoveRange(retained, ordered.Count - retained);
            }
            else for (int i = 0; i < length; i++) list.Remove(owned[i]);
        }
        finally { membership?.Clear(); ArrayPool<T>.Shared.Return(owned, RuntimeHelpers.IsReferenceOrContainsReferences<T>()); }
    }
}
