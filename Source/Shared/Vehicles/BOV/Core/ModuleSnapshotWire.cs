using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Core;

[InlineArray(VehicleModuleState.ModuleCount)]
internal struct ModuleSnapshotHealth { private ushort first; }

internal struct ModuleSnapshot
{
    internal ushort ItemId;
    internal uint Generation, Revision;
    internal ulong AddOnLost, AddOnDamaged;
    internal ModuleSnapshotHealth Health;
}

internal static class ModuleSnapshotWire
{
    internal const int Bytes = 26 + VehicleModuleState.ModuleCount * sizeof(ushort);
    private const int HealthOffset = 10;
    private const int LostOffset = HealthOffset + VehicleModuleState.ModuleCount * sizeof(ushort);

    internal static bool Write(Span<byte> bytes, in ModuleSnapshot snapshot)
    {
        if (bytes.Length != Bytes || snapshot.ItemId == 0 || snapshot.Generation == 0) return false;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, snapshot.ItemId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[2..], snapshot.Generation);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[6..], snapshot.Revision);
        for (int i = 0; i < VehicleModuleState.ModuleCount; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes[(HealthOffset + i * sizeof(ushort))..], snapshot.Health[i]);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[LostOffset..], snapshot.AddOnLost);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[(LostOffset + sizeof(ulong))..], snapshot.AddOnDamaged & ~snapshot.AddOnLost);
        return true;
    }

    internal static bool Read(ReadOnlySpan<byte> bytes, out ModuleSnapshot snapshot)
    {
        snapshot = default;
        if (bytes.Length != Bytes) return false;
        ushort id = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        uint generation = BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..]);
        ulong lost = BinaryPrimitives.ReadUInt64LittleEndian(bytes[LostOffset..]);
        ulong damaged = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(LostOffset + sizeof(ulong))..]);
        if (id == 0 || generation == 0 || (lost & damaged) != 0) return false;
        snapshot.ItemId = id; snapshot.Generation = generation;
        snapshot.Revision = BinaryPrimitives.ReadUInt32LittleEndian(bytes[6..]);
        snapshot.AddOnLost = lost; snapshot.AddOnDamaged = damaged;
        for (int i = 0; i < VehicleModuleState.ModuleCount; i++)
            snapshot.Health[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(HealthOffset + i * sizeof(ushort))..]);
        return true;
    }
}
