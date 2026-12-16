using Barotrauma;
using Vostok.Vehicles.Effects;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleAtmosphere
{
    internal static void Emit(Item owner, Vector2 position, Vector2 velocity, bool wake, Vector2 groundNormal, bool grit = false)
    {
        if (owner is not { Removed: false } || owner.InWater) return;
        if (grit) VehicleFx.Native("bovtrackgrit", position, velocity);
        else VehicleFx.Spawn(wake ? FxEffect.TrackWake : FxEffect.TrackDust, position, velocity, VehicleFx.Random() * MathHelper.TwoPi, 1, 1, groundNormal);
    }
}
