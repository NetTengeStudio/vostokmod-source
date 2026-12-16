using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class ExplosionEffect
{
    internal static void Blast(Vector2 center, float strength, bool submerged, float delay = 0)
    {
        if (submerged)
        {
            FxTimeline.Schedule(FxEffect.ShockRing, center, Vector2.Zero, delay, 1.4f * strength, 1.2f);
            for (int i = 0; i < 4; i++)
            {
                float angle = i * MathHelper.PiOver2 + .4f;
                FxTimeline.Native("bovexhauststeam", center, new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * 160 + Vector2.UnitY * 90, delay);
            }
            VehicleVfx.AddFlash(center, 1200 * strength, new Color(255, 190, 120), .12f);
            return;
        }
        VehicleFx.Particles?.Shock(center, 1500f * strength, 600f * strength);
        FxCompositions.Explosion(VehicleFx.Emitter, center, strength, delay);
        VehicleVfx.AddFlash(center, 2400 * strength, new Color(255, 170, 70), .26f);
        Weather.WeatherLightHalos.PushTransientFlash(Weather.WeatherMap.Local(center), 10f * strength, new Vector3(1.8f, 0.85f, 0.25f) * strength, 0.35f);
    }

    internal static void ShellBurst(Vector2 center, byte signature, byte packedDirection, bool submerged)
    {
        VehicleBurstProfile profile = VehicleBurstSignature.Profile(signature);
        float size = VehicleBurstSignature.Size(signature);
        FxCompositions.ShellBurst(VehicleFx.Emitter, center, profile, size, VehicleBurstSignature.Surface(packedDirection),
            VehicleBurstSignature.Direction(packedDirection), submerged);
        VehicleFx.Particles?.Shock(center, 1300f * MathHelper.Clamp(size, .5f, 1.6f), 520f * MathHelper.Clamp(size, .5f, 1.6f));
        if (!submerged) FragmentImpacts(center, VehicleBurstSignature.Surface(packedDirection), signature, size, packedDirection);
        VehicleVfx.AddFlash(center, (submerged ? 1000 : 3200) * size, new Color(255, 170, 70),
            submerged ? .12f : .3f);
    }

    private static int fragmentRaysThisFrame; private static double fragmentFrame = -1;

    private static void FragmentImpacts(Vector2 centre, VehicleBurstSurface surface, byte signature, float size, byte packed)
    {
        if (VehicleFx.Quality == 0 || VehicleFx.Particles == null) return;
        if (fragmentFrame != Timing.TotalTime) { fragmentFrame = Timing.TotalTime; fragmentRaysThisFrame = 0; }
        int rays = Math.Min(VehicleFx.Quality == 1 ? 10 : 18, 48 - fragmentRaysThisFrame);
        if (rays <= 0) return;
        fragmentRaysThisFrame += rays;
        uint seed = VehicleBlastField.SeedOf(centre, signature);
        bool solid = surface is VehicleBurstSurface.Earth or VehicleBurstSurface.Metal or VehicleBurstSurface.Structure;
        Vector2 travel = VehicleBurstSignature.Direction(packed);
        Vector2 normal = solid && travel.LengthSquared() > .01f ? -Vector2.Normalize(travel) : Vector2.UnitY;
        float reach = 1250f * MathHelper.Clamp(size, .5f, 1.6f), speed = 2600f;
        for (int i = 0; i < rays; i++)
        {
            seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
            float angle = ((seed & 0xffff) / 65535f) * MathHelper.TwoPi;
            Vector2 direction = new(MathF.Cos(angle), MathF.Sin(angle));
            if (solid && Vector2.Dot(direction, normal) < -.05f) direction = Vector2.Reflect(direction, normal);
            float distance = FxWalls.Probe(centre + direction * 6f, direction, reach, out Vector2 wall);
            Vector2 end = centre + direction * (distance + 6f);
            float delay = distance / speed;
            if (distance < reach * .98f)
            {
                FxTimeline.Schedule(FxEffect.ImpactSpark, end, Vector2.Reflect(direction, wall) * 380f + wall * 120f, delay, .8f, 1f);
                FxTimeline.Schedule(FxEffect.ImpactSpark, end, wall * 260f + new Vector2(-wall.Y, wall.X) * ((seed >> 20 & 255) / 128f - 1f) * 160f, delay, .7f, .9f);
                if ((i & 1) == 0) FxTimeline.Schedule(FxEffect.ArmorDust, end + wall * 4f, wall * 40f, delay + .02f, .55f);
                if ((i & 3) == 0) FxTimeline.Schedule(FxEffect.Clod, end, wall * 220f + Vector2.UnitY * 80f, delay, .3f, 1);
            }
            FxTimeline.Schedule(FxEffect.FragStreak, centre + direction * 8f, direction * speed, 0, 1, .9f);
        }
    }

    internal static void Ignition(Item owner, Vector2 center)
    {
        Vector2 ring = Ring(owner, center, out Vector2 up, out _);
        VehicleVfx.AddFlash(ring, 1400, new Color(255, 150, 60), .25f);
        VehicleFx.Spawn(FxEffect.ImpactFlash, ring + up * 20, Vector2.Zero, 0, 1.4f, 1.3f);
    }

    internal static void BlowOut(Item owner, Vector2 vent, float strength)
    {
        float rotation = owner?.body?.Rotation ?? 0;
        Vector2 up = new(-MathF.Sin(rotation), MathF.Cos(rotation)), along = new(up.Y, -up.X);
        VehicleVfx.AddFlash(vent, 900, new Color(255, 160, 70), .6f);
        for (int i = 0; i < 10; i++)
        {
            float lateral = (i % 2 == 0 ? -1 : 1) * (18 + VehicleFx.Random() * 22);
            VehicleFx.Spawn(FxEffect.CookoffJet, vent + along * lateral, up * (520 + 420 * VehicleFx.Random()) * strength + along * lateral * 2,
                MathHelper.PiOver2, .8f + .6f * strength);
        }
        for (int i = 0; i < 6; i++)
            VehicleFx.Spawn(FxEffect.FireSmoke, vent + up * 40, up * (90 + 70 * VehicleFx.Random()) + along * (VehicleFx.Random() - .5f) * 80,
                VehicleFx.Random() * MathHelper.TwoPi, 1.1f + .5f * strength);
        for (int i = 0; i < 4; i++)
            VehicleFx.Spawn(FxEffect.Debris, vent, up * (380 + 200 * VehicleFx.Random()) + along * (VehicleFx.Random() - .5f) * 260);
    }

    internal static Vector2 Ring(Item owner, Vector2 fallback, out Vector2 up, out Vector2 along)
    {
        float rotation = owner?.body?.Rotation ?? 0;
        up = new(-MathF.Sin(rotation), MathF.Cos(rotation)); along = new(up.Y, -up.X);
        return owner?.body != null ? VehicleAccessGeometry.World(owner, VehicleGeometry.For(owner).WreckCenter) : fallback;
    }

    internal static void Smoulder(Item owner, Vector2 ring, Vector2 up, Vector2 along, Vector2 inherited, float intensity)
    {
        VehicleVfx.SustainFireLight(owner, ring + up * 10, .6f + .5f * intensity);
        float lateral = VehicleFx.Random() * 2 - 1;
        VehicleFx.Spawn(FxEffect.FireSmoke, ring + along * lateral * 40, inherited + up * (60 + 80 * intensity) + along * lateral * 30,
            VehicleFx.Random() * MathHelper.TwoPi, .7f + .4f * intensity);
    }

    internal static void Torch(Item owner, Vector2 ring, Vector2 up, Vector2 along, Vector2 inherited, float charge)
    {
        VehicleVfx.SustainFireLight(owner, ring + up * 60, 1.6f + charge);
        float lateral = VehicleFx.Random() * 2 - 1;
        VehicleFx.Spawn(FxEffect.CookoffJet, ring + along * lateral * 18, inherited + up * (420 + 520 * charge + VehicleFx.Random() * 300) +
            along * lateral * 50, 0, 1 + .6f * charge + VehicleFx.Random() * .4f, 1.3f);
        if (VehicleFx.Quality > 0)
            VehicleFx.Spawn(FxEffect.CookoffEmber, ring, inherited + up * (380 + VehicleFx.Random() * 420) + along * (lateral * 260));
        if (VehicleFx.Quality > 1 && VehicleFx.Random() < .3f)
            VehicleFx.Spawn(FxEffect.HeatHaze, ring + up * 120, inherited + up * 200, 0, 1.4f, .9f);
    }

    internal static void Vent(Vector2 ring, Vector2 up)
    {
        VehicleFx.Spawn(FxEffect.ExplosionFlash, ring, up * 40, 0, 1.1f, 1.3f);
        VehicleVfx.AddFlash(ring, 2000, new Color(255, 160, 70), .35f);
    }

    internal static void Detonation(Item owner, Vector2 ring, Vector2 up, Vector2 along, bool submerged)
    {
        float size = owner == null ? 1f : Math.Clamp(MathF.Cbrt(Math.Max(1000f, owner.body?.Mass ?? 46000f) / 46000f), .45f, 1.4f);
        if (owner != null && VehicleProjectileCatalog.TryGetVehicle(owner.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition))
            size = Math.Clamp(MathF.Cbrt(definition.MassKg / 46000f), .45f, 1.4f);
        DestructionProfile profile = new(VehicleDestructionEffects.StateOf(owner, size, true));
        if (submerged) { Blast(ring, 1.3f + .3f * MathF.Cbrt(profile.TntKg) / 3f, true); return; }
        VehicleDestructionEffects.Stage(owner, ring, up, along, in profile);
    }

    internal static void Secondary(Item owner, Vector2 ring, Vector2 up, Vector2 along)
    {
        Vector2 point = ring + along * ((VehicleFx.Random() - .5f) * 90) + up * (VehicleFx.Random() * 40);
        VehicleFx.Spawn(FxEffect.ImpactFlash, point, Vector2.Zero, 0, 1.6f, 1.5f);
        VehicleFx.Spawn(FxEffect.CookoffJet, point, up * (300 + VehicleFx.Random() * 300), 0, .8f, 1.2f);
        for (int e = 0; e < (VehicleFx.Quality > 1 ? 6 : 3); e++)
            VehicleFx.Spawn(FxEffect.CookoffEmber, point, (up + along * (VehicleFx.Random() * 2 - 1)) * (250 + VehicleFx.Random() * 350));
    }

    internal static void Column(Item owner, Vector2 ring, Vector2 up, Vector2 along, Vector2 inherited, float strength)
    {
        VehicleFx.Spawn(FxEffect.ExplosionSmoke, ring + up * (40 + VehicleFx.Random() * 40) + along * ((VehicleFx.Random() - .5f) * 60),
            inherited * .4f + up * (90 + VehicleFx.Random() * 70) * (.6f + .4f * strength) + along * ((VehicleFx.Random() - .5f) * 30),
            VehicleFx.Random() * MathHelper.TwoPi, (.8f + VehicleFx.Random() * .6f) * (.7f + .5f * strength));
        if (strength > .2f && VehicleFx.Random() < .55f)
        {
            float spread = (VehicleFx.Random() - .5f) * 170;
            VehicleFx.Spawn(FxEffect.FlameTongue, ring + along * spread + up * 20, inherited * .3f + up * (340 + VehicleFx.Random() * 420) * strength + along * (spread * .4f),
                MathF.Atan2(up.Y, up.X), (1.1f + VehicleFx.Random() * .8f) * (.6f + .6f * strength), 1.2f);
        }
        if (strength > .4f && VehicleFx.Quality > 0 && VehicleFx.Random() < .35f)
            VehicleFx.Spawn(FxEffect.Ember, ring + up * 20, inherited + up * 160 + along * ((VehicleFx.Random() - .5f) * 120), 0, .8f, .9f);
    }
}
