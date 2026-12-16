using System;

namespace Vostok.Vehicles.Core;

internal sealed class SlotMask
{
    private ulong[] words = new ulong[1];
    internal int WordCount => words.Length;
    internal ulong Word(int index) => (uint)index < (uint)words.Length ? words[index] : 0;
    internal bool Contains(int index) => index >= 0 && (Word(index >> 6) & (1UL << (index & 63))) != 0;
    internal void Add(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        int word = index >> 6;
        if (word >= words.Length) Array.Resize(ref words, Math.Max(word + 1, words.Length * 2));
        words[word] |= 1UL << (index & 63);
    }
    internal void Remove(int index)
    {
        if (index >= 0 && index >> 6 < words.Length) words[index >> 6] &= ~(1UL << (index & 63));
    }
    internal void Clear() => Array.Clear(words);
}
