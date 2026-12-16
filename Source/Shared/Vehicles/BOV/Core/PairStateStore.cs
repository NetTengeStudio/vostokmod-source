using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Vostok.Vehicles.Core;

internal sealed class PairStateStore<TFirst, TSecond, TState> where TFirst : class where TSecond : class
{
    private readonly struct Key(TFirst first, TSecond second) : IEquatable<Key>
    {
        internal readonly TFirst First = first;
        internal readonly TSecond Second = second;
        public bool Equals(Key other) => ReferenceEquals(First, other.First) && ReferenceEquals(Second, other.Second);
        public override bool Equals(object value) => value is Key other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(First), RuntimeHelpers.GetHashCode(Second));
    }

    private struct Entry { internal Key Owners; internal TState State; }
    private Entry[] entries = new Entry[16];
    private readonly Dictionary<Key, int> indices = new();
    internal int Count { get; private set; }
    internal TFirst FirstAt(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        return entries[index].Owners.First;
    }
    internal TSecond SecondAt(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        return entries[index].Owners.Second;
    }
    internal ref TState At(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        return ref entries[index].State;
    }

    internal int GetOrAdd(TFirst first, TSecond second, out bool added)
    {
        ArgumentNullException.ThrowIfNull(first); ArgumentNullException.ThrowIfNull(second);
        var key = new Key(first, second);
        added = false;
        int index;
        if (Count <= 16)
        {
            for (index = 0; index < Count; index++) if (entries[index].Owners.Equals(key)) return index;
        }
        else if (indices.TryGetValue(key, out index)) return index;
        if (Count == entries.Length) Array.Resize(ref entries, checked(entries.Length * 2));
        index = Count++;
        entries[index] = new Entry { Owners = key };
        indices.Add(key, index); added = true;
        return index;
    }

    internal void RemoveAt(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        indices.Remove(entries[index].Owners);
        int last = --Count;
        if (index != last) { entries[index] = entries[last]; indices[entries[index].Owners] = index; }
        entries[last] = default;
    }

    internal void Clear() { Array.Clear(entries, 0, Count); indices.Clear(); Count = 0; }
}
