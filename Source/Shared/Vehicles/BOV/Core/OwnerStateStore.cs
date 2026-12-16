using System;
using System.Collections.Generic;

namespace Vostok.Vehicles.Core;

internal sealed class OwnerStateStore<TOwner, TState> where TOwner : class
{
    private struct Entry { internal TOwner Owner; internal TState State; }
    private Entry[] entries = new Entry[16];
    private readonly Dictionary<TOwner, int> indices = new(ReferenceEqualityComparer.Instance);
    internal int Count { get; private set; }
    internal int Index(TOwner owner) => owner != null && indices.TryGetValue(owner, out int index) ? index : -1;
    internal TOwner OwnerAt(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        return entries[index].Owner;
    }
    internal ref TState At(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        return ref entries[index].State;
    }
    internal ref TState GetOrAdd(TOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (!indices.TryGetValue(owner, out int index))
        {
            if (Count == entries.Length) Array.Resize(ref entries, checked(entries.Length * 2));
            index = Count++; entries[index] = new Entry { Owner = owner }; indices.Add(owner, index);
        }
        return ref entries[index].State;
    }
    internal void RemoveAt(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        indices.Remove(entries[index].Owner);
        int last = --Count;
        if (index != last) { entries[index] = entries[last]; indices[entries[index].Owner] = index; }
        entries[last] = default;
    }
    internal void Clear() { Array.Clear(entries, 0, Count); indices.Clear(); Count = 0; }
}
