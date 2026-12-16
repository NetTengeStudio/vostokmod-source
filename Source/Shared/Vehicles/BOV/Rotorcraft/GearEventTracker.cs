using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct GearObservation
{
    internal byte Touchdown, Lifted, Locked, Unlocked, Burst, Broken, Moving, Jammed;
    internal float Pressure;

    internal readonly bool Any => (Touchdown | Lifted | Locked | Unlocked | Burst | Broken | Jammed) != 0;
}

internal struct GearEventTracker
{
    private GearLegStates previous;
    private bool primed;

    internal void Reset() => primed = false;

    internal GearObservation Observe(GearLeg[] legs, in LandingGearState state)
    {
        GearObservation observation = new() { Pressure = state.Pressure };
        if (!primed)
        {
            for (int i = 0; i < legs.Length; i++) previous[i] = state.Legs[i];
            primed = true;
            return observation;
        }
        for (int i = 0; i < legs.Length; i++)
        {
            ref readonly GearLegState now = ref state.Legs[i];
            ref GearLegState before = ref previous[i];
            byte bit = (byte)(1 << i);
            if (now.Load > 0f && !(before.Load > 0f)) observation.Touchdown |= bit;
            if (!(now.Load > 0f) && before.Load > 0f) observation.Lifted |= bit;
            if (now.Locks != GearLock.None && now.Locks != before.Locks) observation.Locked |= bit;
            if (now.Locks == GearLock.None && before.Locks != GearLock.None && !now.Has(GearFault.StrutBroken)) observation.Unlocked |= bit;
            GearFault added = now.Faults & ~before.Faults;
            if ((added & GearFault.TyreBurst) != 0) observation.Burst |= bit;
            if ((added & GearFault.StrutBroken) != 0) observation.Broken |= bit;
            if ((added & GearFault.Jammed) != 0) observation.Jammed |= bit;
            if (MathF.Abs(now.Position - before.Position) > 1e-5f) observation.Moving |= bit;
            before = now;
        }
        return observation;
    }

    internal static Vector3 WheelBody(in GearLeg leg, in GearLegState state) => LandingGearModel.WheelCentre(leg, state.Position, state.Stroke) - Vector3.UnitY * leg.Tyre.Radius;
}
