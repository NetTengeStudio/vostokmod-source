using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal struct VehicleHatchAudio
{
    private const float Opened = .05f;
    private ulong open;

    internal void Update(Item item)
    {
        var doors = C4310Hatches.For(item);
        int seats = doors == null ? Math.Min(64, VehicleGeometry.For(item).SeatCount) : C4310Leaf.Count;
        ulong now = 0;
        for (int seat = 0; seat < seats; seat++)
            if ((doors?.Opening(seat) ?? VehicleBoardingService.HatchOpening(item, seat)) > Opened) now |= 1UL << seat;
        ulong changed = now ^ open;
        open = now;
        if (changed == 0) return;
        SoundOrigin roof = new(item.ID, 1f);
        for (int seat = 0; seat < seats; seat++)
            if ((changed >> seat & 1) != 0)
                VehicleImpactAudio.PlayMechanism(VehicleImpactAudio.Hatch, "hatch", item, doors == null ? VehicleBoardingService.Hatch(item, (byte)seat) : doors.Contact(seat, doors.Opening(seat)), .55f, in roof);
    }
}
