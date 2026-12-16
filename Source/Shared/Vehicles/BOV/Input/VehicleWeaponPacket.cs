using Barotrauma.Networking;

namespace Vostok.Vehicles.Input;

internal readonly struct VehicleWeaponPacket
{
    internal readonly ushort ItemId;
    internal readonly byte Sequence;
    internal readonly byte Mode;
    internal readonly bool Fire;
    internal readonly sbyte Aim;

    internal VehicleWeaponPacket(ushort itemId, byte sequence, byte mode, bool fire, sbyte aim)
    {
        ItemId = itemId;
        Sequence = sequence;
        Mode = mode;
        Fire = fire;
        Aim = aim;
    }

    internal uint Pack() => ItemId | ((uint)Sequence << 16) | ((uint)Mode << 24) | (Fire ? 0x04000000u : 0u);

    internal void Write(IWriteMessage message)
    {
        message.WriteUInt32(Pack());
        message.WriteByte(unchecked((byte)Aim));
    }

    internal static bool TryRead(IReadMessage message, out VehicleWeaponPacket packet)
    {
        packet = default;
        return message.BitPosition >= 0 && message.LengthBits - message.BitPosition == 40 &&
            TryUnpack(message.ReadUInt32(), message.ReadByte(), out packet);
    }

    internal static bool TryUnpack(uint packed, byte aimBits, out VehicleWeaponPacket packet)
    {
        packet = default;
        ushort itemId = (ushort)packed;
        byte sequence = (byte)(packed >> 16);
        byte mode = (byte)((packed >> 24) & 3u);
        bool fire = (packed & 0x04000000u) != 0;
        sbyte aim = unchecked((sbyte)aimBits);
        if (itemId == 0 || mode > 3 || aim == sbyte.MinValue ||
            (packed & 0xf8000000u) != 0) { return false; }
        packet = new VehicleWeaponPacket(itemId, sequence, mode, fire, aim);
        return true;
    }
}
