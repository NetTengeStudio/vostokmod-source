using System;
using Barotrauma;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class RotorcraftRadarAltimeter
{
    private static readonly GroundProbe Probe = new();

    internal static float WheelClearance(Body body, RotorcraftRuntime runtime)
    {
        Vector2 centre = body.WorldCenter;
        if (GameMain.World == null || !Probe.Cast(GameMain.World, body, centre, centre - new Vector2(0f, RotorcraftInstruments.RadarRange * runtime.WorldScale), Vector2.UnitY,
            out _, out _, out Vector2 point, out _)) return float.NaN;
        return MathF.Max(0f, (centre.Y - point.Y) / runtime.WorldScale + runtime.LowestWheelOffset);
    }
}
