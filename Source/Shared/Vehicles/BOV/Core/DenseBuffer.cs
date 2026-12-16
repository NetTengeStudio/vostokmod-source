using System;

namespace Vostok.Vehicles.Core;

internal sealed class DenseBuffer<T>(int initialCapacity)
{
    private T[] values = initialCapacity > 0 ? new T[initialCapacity] : throw new ArgumentOutOfRangeException(nameof(initialCapacity));
    internal int Count { get; private set; }
    internal ref T At(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        return ref values[index];
    }
    internal void Add(in T value)
    {
        if (Count == values.Length) Array.Resize(ref values, checked(values.Length * 2));
        values[Count++] = value;
    }
    internal void RemoveAt(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        values[index] = values[--Count]; values[Count] = default;
    }
    internal void Clear() { Array.Clear(values, 0, Count); Count = 0; }
}
