using System;
using Barotrauma;
using Vostok.Vehicles.Damage;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleAddOnDebris
{
    private const float DebrisRadius = 6f;

    internal static void Shed(Item vehicle, VostokVehicleComponent tracked, ulong sections)
    {
        if (VehicleFx.Particles == null || vehicle?.body == null) return;
        ReadOnlySpan<AddOnSection> all = tracked.AddOns;
        float rotation = vehicle.body.Rotation;
        Vector2 up = new(-MathF.Sin(rotation), MathF.Cos(rotation)), along = new(up.Y, -up.X);
        for (ulong mask = sections; mask != 0; mask &= mask - 1)
        {
            int index = System.Numerics.BitOperations.TrailingZeroCount(mask);
            if (index >= all.Length) break;
            ref readonly AddOnSection section = ref all[index];
            Rectangle r = section.Bounds;
            Vector2 centre = VehicleAccessGeometry.World(vehicle, -new Vector2(r.Center.X, r.Center.Y));
            float size = MathF.Sqrt(r.Width * (float)r.Height) * vehicle.Scale;
            float side = VehicleFx.Random() < .5f ? -1 : 1;
            bool box = section.Kind is AddOnKind.Explosive or AddOnKind.Stowage;
            VehicleFx.Spawn(FxEffect.Debris, centre, up * (240 + 160 * VehicleFx.Random()) + along * side * (80 + 140 * VehicleFx.Random()),
                VehicleFx.Random() * MathHelper.TwoPi, Math.Clamp(size * .32f / DebrisRadius, 1f, 9f));
            int pieces = section.Kind == AddOnKind.Stowage ? 7 : box ? 4 : 3;
            for (int i = 0; i < pieces; i++)
                VehicleFx.Spawn(FxEffect.Debris, centre + along * (VehicleFx.Random() - .5f) * size * .6f,
                    up * (120 + 260 * VehicleFx.Random()) + along * (VehicleFx.Random() - .5f) * 360, VehicleFx.Random() * MathHelper.TwoPi,
                    .5f + VehicleFx.Random() * (box ? 1.1f : .7f));
            VehicleFx.Spawn(FxEffect.ArmorDust, centre, up * 50 + along * side * 30, VehicleFx.Random() * MathHelper.TwoPi,
                Math.Clamp(size / 120f, .6f, 2.2f));
        }
    }
}
