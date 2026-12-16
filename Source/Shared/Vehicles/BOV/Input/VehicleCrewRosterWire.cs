using Barotrauma.Networking;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Input;

internal static class VehicleCrewRosterWire
{
    internal static void Write(in VehicleCrewRoster roster, IWriteMessage message)
    {
        message.WriteByte(roster.Count);
        for (int seat = 0; seat < roster.Count; seat++) message.WriteUInt16(roster[seat]);
    }

    internal static bool TryRead(IReadMessage message, out VehicleCrewRoster roster)
    {
        roster = default;
        if (message.LengthBits - message.BitPosition < 8) return false;
        int count = message.ReadByte();
        if (count > VehicleSeats.Max || message.LengthBits - message.BitPosition < count * 16) return false;
        roster.Count = (byte)count;
        for (int seat = 0; seat < count; seat++) roster[seat] = message.ReadUInt16();
        return roster.Valid();
    }
}
