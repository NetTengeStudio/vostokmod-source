using System;

namespace Vostok.Vehicles.Core;

internal sealed class EntityStateStore<TOwner, TState> where TOwner : class
{
    private struct Entry { internal TOwner Owner; internal ushort Id; internal TState State; }
    private Entry[] entries = new Entry[128];
    private readonly int[] indices = new int[ushort.MaxValue + 1];
    internal int Count { get; private set; }

    internal int Index(ushort id, TOwner owner)
    {
        int slot = indices[id] - 1;
        return slot >= 0 && ReferenceEquals(entries[slot].Owner, owner) ? slot : -1;
    }

    internal int Slot(ushort id) => indices[id] - 1;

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

    internal ref TState Upsert(ushort id, TOwner owner)
    {
        if (id == 0 || owner == null) throw new ArgumentException("An entity state requires an id and owner");
        int slot = indices[id] - 1;
        if (slot < 0)
        {
            VehicleStorage.Ensure(ref entries, Count + 1);
            slot = Count++; indices[id] = slot + 1;
        }
        if (!ReferenceEquals(entries[slot].Owner, owner)) entries[slot] = new Entry { Owner = owner, Id = id };
        return ref entries[slot].State;
    }

    internal void RemoveAt(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        indices[entries[index].Id] = 0;
        int last = --Count;
        if (index != last) { entries[index] = entries[last]; indices[entries[index].Id] = index + 1; }
        entries[last] = default;
    }

    internal void Clear()
    {
        Array.Clear(entries, 0, Count); Array.Clear(indices); Count = 0;
    }
}
