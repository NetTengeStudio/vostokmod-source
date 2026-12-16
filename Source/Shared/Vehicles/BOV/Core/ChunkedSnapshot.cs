using System;

namespace Vostok.Vehicles.Core;

internal sealed class ChunkedSnapshot<T> where T : unmanaged
{
    private readonly int chunkSize, maximumCount;
    internal ChunkedSnapshot(int chunkSize, int maximumCount)
    {
        if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize));
        if (maximumCount < 0) throw new ArgumentOutOfRangeException(nameof(maximumCount));
        this.chunkSize = chunkSize; this.maximumCount = maximumCount;
    }
    private T[] values = Array.Empty<T>();
    private bool[] received = Array.Empty<bool>();
    private uint revision;
    internal double ReceivedAt { get; private set; }
    private int count, missing;
    private bool initialized, complete;

    internal bool Accept(uint incoming, int total, int offset, ReadOnlySpan<T> chunk, out ReadOnlySpan<T> snapshot, double receivedAt = 0)
    {
        snapshot = default;
        if (!double.IsFinite(receivedAt) || total < 0 || total > maximumCount || offset < 0 || offset > total || offset % chunkSize != 0 ||
            chunk.Length != Math.Min(chunkSize, total - offset) || total > 0 && chunk.IsEmpty) return false;
        if (initialized && (unchecked((int)(incoming - revision)) < 0 || incoming == revision && (complete || total != count))) return false;
        if (!initialized || incoming != revision)
        {
            int chunks = total == 0 ? 0 : (total - 1) / chunkSize + 1;
            if (total > values.Length) Array.Resize(ref values, Math.Max(total, Math.Min(maximumCount, (int)Math.Min((long)values.Length * 2, int.MaxValue))));
            if (chunks > received.Length) Array.Resize(ref received, Math.Max(chunks, received.Length * 2));
            Array.Clear(received);
            ReceivedAt = receivedAt;
            revision = incoming; count = total; missing = chunks; initialized = true; complete = false;
        }
        if (total > 0)
        {
            int index = offset / chunkSize;
            if (received[index]) return false;
            chunk.CopyTo(values.AsSpan(offset, chunk.Length));
            received[index] = true; missing--;
        }
        if (missing != 0) return false;
        complete = true;
        snapshot = values.AsSpan(0, count);
        return true;
    }

    internal void Reset()
    {
        Array.Clear(received); ReceivedAt = 0; revision = 0; count = missing = 0; initialized = complete = false;
    }
}
