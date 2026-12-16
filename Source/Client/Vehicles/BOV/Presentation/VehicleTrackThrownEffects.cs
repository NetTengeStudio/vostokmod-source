using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleTrackThrownEffects
{
    internal static void Play(Item item, bool rightSide)
    {
        if (item?.body == null || VehicleFx.Particles == null) return;
        VehicleGeometry geometry = VehicleGeometry.For(item);
        Vector2 sprocket = VehicleAccessGeometry.World(item, new Vector2(geometry.Sprocket.X, -geometry.Sprocket.Y));
        Vector2 ground = VehicleAccessGeometry.World(item, new Vector2((geometry.Sprocket.X + geometry.Idler.X) * .5f, geometry.SweepLower));
        float rotation = item.body.Rotation;
        Vector2 up = new(-MathF.Sin(rotation), MathF.Cos(rotation)), along = new(up.Y, -up.X);
        Vector2 carried = ConvertUnitsDisplay(item);
        for (int i = 0; i < 18; i++)
            VehicleFx.Spawn(FxEffect.MoltenDrop, sprocket, carried + Rotate(up, (VehicleFx.Random() - .5f) * 2.4f) * (160 + VehicleFx.Random() * 520), 0, .8f + VehicleFx.Random() * .6f);
        for (int i = 0; i < 10; i++)
            VehicleFx.Spawn(FxEffect.Debris, sprocket, carried + Rotate(up, (VehicleFx.Random() - .5f) * 2.2f) * (140 + VehicleFx.Random() * 320),
                VehicleFx.Random() * MathHelper.TwoPi, .5f + VehicleFx.Random() * .6f);
        VehicleFx.Spawn(FxEffect.ImpactFlash, sprocket, Vector2.Zero, 0, 1.1f, 1.4f);
        for (int side = -1; side <= 1; side += 2)
            VehicleFx.Spawn(FxEffect.BlastDust, ground, carried * .4f + along * side * 260 + up * 40, VehicleFx.Random() * MathHelper.TwoPi, 1.2f, 1);
        VehicleFx.Spawn(FxEffect.DustCloud, ground + up * 20, carried * .3f + up * 50, 0, 1.6f, 1);
        VehicleVfx.AddFlash(sprocket, 600, new Color(255, 200, 130), .1f);
        VehicleImpactAudio.PlayPop(sprocket, .5f);
    }

    private static Vector2 ConvertUnitsDisplay(Item item) =>
        FarseerPhysics.ConvertUnits.ToDisplayUnits(item.body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero)) * .5f;

    private static Vector2 Rotate(Vector2 v, float angle)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }
}
