using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class TrackDustEffect
{
    private static float Intensity(float speed, float from, float span) => Math.Clamp((speed - from) / span, 0f, 1f);

    internal static void Cloud(Vector2 position, Vector2 travel, Vector2 normal, float speed, uint seed)
    {
        float intensity = Intensity(speed, Core.TrackGround.CloudSpeed, 8f);
        VehicleFx.Spawn(FxEffect.DustCloud, position + normal * 12f, -travel * (25f + speed * 9f) + normal * (10f + FxNoise.Unit(seed + 1) * 25f),
            FxNoise.Unit(seed + 2) * MathHelper.TwoPi, .75f + intensity * .9f, .7f + .3f * intensity, normal);
        VehicleFx.Spawn(FxEffect.DustSheet, position + normal * 2f, -travel * (60f + speed * 14f) + normal * 4f, 0f, .8f + intensity * .6f, .8f, normal);
    }

    internal static void Trail(Vector2 position, Vector2 travel, Vector2 normal, float speed, float dust, uint seed)
    {
        float intensity = Intensity(speed, Core.TrackGround.TrailSpeed, 10f), loose = Math.Clamp(dust, .5f, 1.3f);
        VehicleFx.Spawn(FxEffect.DustCloud, position + normal * 30f - travel * 20f,
            -travel * (40f + speed * 12f) + normal * (50f + speed * 9f + FxNoise.Unit(seed + 1) * 40f),
            FxNoise.Unit(seed + 2) * MathHelper.TwoPi, (1f + intensity * 1.4f) * loose, (.55f + .4f * intensity) * loose, normal);
        if (VehicleFx.Quality > 1)
            VehicleFx.Spawn(FxEffect.DustSheet, position + normal * 6f - travel * 30f, -travel * (90f + speed * 16f) + normal * 10f, 0f, 1f + intensity * .8f, .7f * loose, normal);
    }

    internal static void Clod(Vector2 position, Vector2 travel, Vector2 normal, float speed, uint seed) =>
        VehicleFx.Spawn(FxEffect.Clod, position + normal * 18f, -travel * (90f + speed * 22f + FxNoise.Unit(seed) * 60f) + normal * (140f + FxNoise.Unit(seed + 1) * 180f),
            FxNoise.Unit(seed + 2) * MathHelper.TwoPi, .7f + FxNoise.Unit(seed + 3) * .9f);

    internal static void Skid(Vector2 position, Vector2 travel, Vector2 normal, float speed, uint seed)
    {
        VehicleFx.Spawn(FxEffect.DustSheet, position + normal * 4f, travel * (120f + speed * 18f) + normal * 12f, 0f, 1f + speed * .05f, .9f, normal);
        if (VehicleFx.Quality > 1)
            VehicleFx.Spawn(FxEffect.DustCloud, position + normal * 16f + travel * 20f, travel * (60f + speed * 8f) + normal * (30f + FxNoise.Unit(seed) * 30f),
                FxNoise.Unit(seed + 1) * MathHelper.TwoPi, .9f, .7f, normal);
    }

    internal static void Thump(Vector2 position, Vector2 normal, float dust, uint seed)
    {
        Vector2 side = new(normal.Y, -normal.X);
        for (int sign = -1; sign <= 1; sign += 2)
            VehicleFx.Spawn(FxEffect.DustSheet, position + normal * 3f, side * sign * (110f + FxNoise.Unit(seed + (uint)sign + 2) * 60f) + normal * 8f,
                0f, .6f + .4f * Math.Clamp(dust, 0f, 1.2f), .6f, normal);
    }
}
