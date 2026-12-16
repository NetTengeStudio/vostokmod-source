using System;
using System.Runtime.CompilerServices;

namespace Vostok.Vehicles.Core;

internal struct VehicleCrewRoster : IEquatable<VehicleCrewRoster>
{
    [InlineArray(VehicleSeats.Max)]
    private struct SeatIds
    {
        private ushort value;
    }

    private SeatIds occupants;
    internal byte Count;

    internal ushort this[int seat]
    {
        readonly get => (uint)seat >= Count || (uint)seat >= VehicleSeats.Max ? (ushort)0 : occupants[seat];
        set
        {
            if ((uint)seat >= VehicleSeats.Max) return;
            occupants[seat] = value;
        }
    }

    internal readonly bool Contains(ushort character)
    {
        if (character == 0) return false;
        for (int i = 0; i < Count; i++) if (this[i] == character) return true;
        return false;
    }

    internal readonly bool Valid()
    {
        if (Count > VehicleSeats.Max) return false;
        for (int i = 0; i < Count; i++)
        {
            ushort id = this[i];
            if (id == 0) continue;
            for (int j = i + 1; j < Count; j++) if (this[j] == id) return false;
        }
        return true;
    }

    public readonly bool Equals(VehicleCrewRoster other)
    {
        if (Count != other.Count) return false;
        for (int seat = 0; seat < Count; seat++) if (this[seat] != other[seat]) return false;
        return true;
    }
    public override readonly bool Equals(object obj) => obj is VehicleCrewRoster other && Equals(other);
    public override readonly int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(Count);
        for (int seat = 0; seat < Count; seat++) hash.Add(this[seat]);
        return hash.ToHashCode();
    }
}
