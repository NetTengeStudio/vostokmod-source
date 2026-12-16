using Barotrauma;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class TrackContactEffect
{
    internal static void Emit(Item owner, Vector2 position, Vector2 velocity, Vector2 normal, Vector2 tangent,
        VehicleSurfaceKind surface, float agitation, float slip, uint seed, bool submerged)
    {
        if (submerged || surface is VehicleSurfaceKind.ShallowWater or VehicleSurfaceKind.DeepWater)
        {
            VehicleFx.Native("bovwaterspray", position, velocity * .55f + normal * (25 + slip * 15));
            return;
        }
        bool loose = surface is VehicleSurfaceKind.Dirt or VehicleSurfaceKind.Sand;
        bool mineral = loose || surface is VehicleSurfaceKind.Rock or VehicleSurfaceKind.Concrete;
        float spread = 4 + MathHelper.Min(agitation, 12) * 1.3f;
        Vector2 jitter = tangent * ((FxNoise.Unit(seed) - .5f) * spread);
        Vector2 shear = velocity * (loose ? .65f : .35f);
        if (!mineral)
        {
            string prefab = surface switch
            {
                VehicleSurfaceKind.Mud => "bovtrackmud",
                VehicleSurfaceKind.Snow => "bovtracksnow",
                VehicleSurfaceKind.Ice => "boviceshard",
                _ => "bovtrackgrit"
            };
            VehicleFx.Native(prefab, position + jitter, shear + normal * (5 + FxNoise.Unit(seed + 1) * 15), FxNoise.Unit(seed + 2) * MathHelper.Pi, .05f);
        }
        else VehicleAtmosphere.Emit(owner, position + jitter, shear + normal * (3 + FxNoise.Unit(seed + 1) * 10), false, normal);
        if (mineral && VehicleFx.Quality > 0)
        {
            if (agitation > 1)
                for (int i = 0; i < (VehicleFx.Quality > 1 ? 2 : 1); i++)
                    VehicleAtmosphere.Emit(owner, position + jitter, shear * .7f + tangent * ((FxNoise.Unit(seed + (uint)i + 71) - .5f) * 30) +
                        normal * (15 + FxNoise.Unit(seed + (uint)i + 83) * 35), false, normal, true);
            VehicleAtmosphere.Emit(owner, position + jitter * 2, shear * .28f + normal * (8 + FxNoise.Unit(seed + 3) * 8), true, normal);
            if (loose && agitation > 3 && VehicleFx.Quality > 1)
                VehicleAtmosphere.Emit(owner, position - tangent * spread, shear * .5f + normal * 8, false, normal);
        }
        if (surface is VehicleSurfaceKind.Metal or VehicleSurfaceKind.Rock && slip > 1.5f && FxNoise.Unit(seed + 5) > .65f)
            VehicleFx.Spawn(FxEffect.ImpactSpark, position, shear + normal * (40 + slip * 14), 0, .5f, .6f);
    }
}
