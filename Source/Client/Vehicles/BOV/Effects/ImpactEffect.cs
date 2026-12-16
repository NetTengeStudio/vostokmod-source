using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class ImpactEffect
{
    internal static void Armor(Vector2 position, Vector2 normal, byte intensity, bool penetrated, in ImpactFrame frame)
    {
        VehicleHitKind kind = VehicleHitSignature.Kind(intensity);
        float strength = VehicleHitSignature.Strength(intensity);
        FxSpectacle.ArmorHit(VehicleFx.Emitter, position, normal, strength, penetrated, kind, in frame);
        if (!penetrated) { VehicleVfx.AddFlash(position, 500 + 400 * strength, new Color(255, 225, 170), .06f); return; }
        bool jet = kind == VehicleHitKind.ShapedCharge;
        VehicleVfx.AddFlash(position, (jet ? 1300 : 1000) + 900 * strength, jet ? new Color(255, 200, 130) : new Color(255, 220, 160), jet ? .07f : .12f);
    }

    internal static void Ricochet(Vector2 position, Vector2 normal, byte intensity, in ImpactFrame frame)
    {
        FxSpectacle.Ricochet(VehicleFx.Emitter, position, normal, VehicleHitSignature.Strength(intensity) * .85f, VehicleHitSignature.Kind(intensity), in frame);
        VehicleVfx.AddFlash(position, 650, new Color(255, 230, 170), .06f);
    }

    internal static void Panel(Vector2 position, Vector2 normal, bool torn)
    {
        if (normal.LengthSquared() < .0001f) normal = Vector2.UnitY;
        normal.Normalize();
        int chips = torn ? 4 : 2;
        for (int i = 0; i < chips; i++)
            VehicleFx.Spawn(FxEffect.Debris, position, (normal + new Vector2(VehicleFx.Random() - .5f, VehicleFx.Random() * .6f)) * (140 + 160 * VehicleFx.Random()),
                VehicleFx.Random() * MathHelper.TwoPi, .5f + VehicleFx.Random() * .5f);
        VehicleFx.Spawn(FxEffect.ArmorDust, position, normal * 50, VehicleFx.Random() * MathHelper.TwoPi, torn ? 1f : .6f);
    }

    internal static void ReactiveArmor(Vector2 position, Vector2 normal)
    {
        if (normal.LengthSquared() < .0001f) normal = -Vector2.UnitY;
        normal.Normalize();
        VehicleVfx.AddFlash(position, 1400, new Color(255, 236, 190), .12f);
        VehicleFx.Spawn(FxEffect.ExplosionFlash, position, Vector2.Zero, 0, .55f);
        VehicleFx.Spawn(FxEffect.ShockRing, position, Vector2.Zero, 0, .5f);
        for (int i = 0; i < 3; i++)
            VehicleFx.Spawn(FxEffect.ExplosionSmoke, position, normal * (40 + 30 * i) + new Vector2(VehicleFx.Random() - .5f, VehicleFx.Random()) * 50,
                VehicleFx.Random() * MathHelper.TwoPi, .45f + .2f * i);
        Vector2 throwDirection = Vector2.Normalize(normal + new Vector2(VehicleFx.Random() - .5f, .3f + VehicleFx.Random() * .5f));
        VehicleFx.Spawn(FxEffect.Debris, position, throwDirection * (420 + VehicleFx.Random() * 320), VehicleFx.Random() * MathHelper.TwoPi,
            2.4f + VehicleFx.Random());
        for (int i = 0; i < 10; i++)
        {
            float spread = (VehicleFx.Random() - .5f) * 2.2f;
            Vector2 spark = new(normal.X * MathF.Cos(spread) - normal.Y * MathF.Sin(spread), normal.X * MathF.Sin(spread) + normal.Y * MathF.Cos(spread));
            VehicleFx.Spawn(FxEffect.ImpactSpark, position, spark * (500 + VehicleFx.Random() * 500));
        }
    }
}
