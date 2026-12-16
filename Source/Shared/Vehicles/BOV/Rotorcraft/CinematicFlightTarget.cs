using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct CinematicFlightTarget
{
    internal Vector2 Velocity, Acceleration;
    internal float Heading;
    internal bool Active, Landing;
}

internal struct CinematicFlightLease
{
    internal const float Timeout = 4f;
    internal ulong Owner;
    internal float Age;
    internal bool PreviousMaster, PreviousGear, Holding;
    internal CinematicFlightTarget Target;
    internal bool Active => Owner != 0 && Age < Timeout;

    internal bool Acquire(ulong owner, bool master, bool gear)
    {
        if (owner == 0 || Active && Owner != owner) return false;
        if (Owner == owner && Active) return true;
        this = new CinematicFlightLease { Owner = owner, PreviousMaster = master, PreviousGear = gear };
        return true;
    }

    internal bool Renew(ulong owner, Vector2 velocity, Vector2 acceleration, float heading, bool landing, bool holding = false)
    {
        if (!Active || Owner != owner || !Finite(velocity) || !Finite(acceleration) || !float.IsFinite(heading)) return false;
        Age = 0f;
        Holding = holding;
        Target = new CinematicFlightTarget { Active = true, Velocity = velocity, Acceleration = acceleration, Heading = heading, Landing = landing };
        return true;
    }

    internal bool Tick(float dt)
    {
        if (Owner == 0) return false;
        Age += dt;
        if (Age < Timeout) return false;
        this = default;
        return true;
    }

    private static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);
}
