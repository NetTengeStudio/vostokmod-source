using System;

namespace Vostok.Vehicles.Core;

internal static class VehicleStorage
{
    internal static void Ensure<T>(ref T[] values, int count)
    {
        if (count <= values.Length) return;
        if ((uint)count > VehicleStore.MaximumSlots) throw new ArgumentOutOfRangeException(nameof(count));
        Array.Resize(ref values, Math.Min(VehicleStore.MaximumSlots, Math.Max(count, values.Length * 2)));
    }
}
