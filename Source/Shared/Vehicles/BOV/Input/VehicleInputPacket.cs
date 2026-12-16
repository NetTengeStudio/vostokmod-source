using Barotrauma.Networking;

namespace Vostok.Vehicles.Input;

internal readonly struct VehicleInputPacket
{
    internal readonly ushort ItemId;
    internal readonly byte Sequence;
    internal readonly sbyte Throttle;
    internal readonly bool Brake;
    internal readonly sbyte Steering;

    internal VehicleInputPacket(ushort itemId, byte sequence, sbyte throttle, bool brake, sbyte steering = 0)
    {
        ItemId = itemId;
        Sequence = sequence;
        Throttle = throttle;
        Brake = brake;
        Steering = steering;
    }

    internal uint Pack()
    {
        uint throttleBits = (uint)(byte)Throttle & 0x7fu;
        uint packed = ItemId | ((uint)Sequence << 16) | (throttleBits << 24);
        if (Brake) { packed |= 0x80000000u; }
        return packed;
    }

    internal void Write(IWriteMessage message) { message.WriteUInt32(Pack()); message.WriteByte(unchecked((byte)Steering)); }

    internal static bool TryRead(IReadMessage message, out VehicleInputPacket packet)
    {
        packet = default;
        if (message.BitPosition < 0 || message.LengthBits - message.BitPosition != 40 ||
            !TryUnpack(message.ReadUInt32(), out VehicleInputPacket drive)) return false;
        sbyte steering = unchecked((sbyte)message.ReadByte());
        if (steering is < -1 or > 2) return false;
        packet = new VehicleInputPacket(drive.ItemId, drive.Sequence, drive.Throttle, drive.Brake, steering);
        return true;
    }

    internal static bool TryUnpack(uint packed, out VehicleInputPacket packet)
    {
        ushort itemId = (ushort)packed;
        byte sequence = (byte)(packed >> 16);
        int throttleBits = (int)((packed >> 24) & 0x7f);
        if ((throttleBits & 0x40) != 0) { throttleBits |= ~0x7f; }
        sbyte throttle = (sbyte)throttleBits;
        bool brake = (packed & 0x80000000u) != 0;
        if (itemId == 0 || throttle < -63 || throttle > 63)
        {
            packet = default;
            return false;
        }

        packet = new VehicleInputPacket(itemId, sequence, throttle, brake);
        return true;
    }
}
