using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class FxCompositions
{
    internal struct FireState
    {
        internal float Flame, Smoke, Ember, Haze;
        internal uint Sequence;
    }

    internal static void SectionFire(IFxEmitter fx, ref FireState state, Vector2 source, Vector2 up, Vector2 inherited,
        float heat, float size, float dt, bool oily, FxEffect flame = FxEffect.ModuleFlame, float span = 0)
    {
        if (!float.IsFinite(dt) || dt <= 0 || !float.IsFinite(heat) || heat <= 0 || !float.IsFinite(size) || size <= 0 ||
            !float.IsFinite(source.X) || !float.IsFinite(source.Y) || !float.IsFinite(inherited.X) || !float.IsFinite(inherited.Y)) return;
        float length = up.LengthSquared();
        if (!float.IsFinite(length) || length < .0001f) return;
        up /= MathF.Sqrt(length);
        Vector2 tangent = new(up.Y, -up.X);
        float q = fx.Quality == 0 ? .4f : fx.Quality == 1 ? .7f : 1f;
        float step = MathF.Min(dt, .1f);
        heat = Math.Clamp(heat, 0, 2);
        state.Flame += 16 * heat * q * step;
        state.Smoke += (oily ? 7 : 4) * heat * q * step;
        state.Ember += 5 * heat * q * step;
        state.Haze += 2 * heat * q * step;
        for (; state.Flame >= 1; state.Flame--)
        {
            float noise = FxNoise.Unit(++state.Sequence), lick = .6f + noise * .8f;
            float lateral = FxNoise.Unit(state.Sequence + 17) - .5f;
            Vector2 root = source + tangent * (lateral * (span > 0 ? span : 24 * size));
            float rise = 150 + 250 * heat * lick;
            float brightness = 1.1f;
            if (span > 0)
            {
                // A distributed burning surface has shorter flames at its edges.
                float centre = 1 - 4 * lateral * lateral;
                rise *= .55f + .42f * centre;
                brightness *= .38f + .21f * centre;
            }
            fx.Emit(flame, root, inherited + up * rise + tangent * ((noise - .5f) * 60),
                MathF.Atan2(up.Y, up.X), (.5f + .6f * heat) * lick * size, brightness);
        }
        for (; state.Smoke >= 1; state.Smoke--)
        {
            float noise = FxNoise.Unit(++state.Sequence);
            fx.Emit(oily ? FxEffect.BurnSmoke : FxEffect.FireSmoke, source + up * 20 * size + tangent * ((noise - .5f) * 18 * size),
                inherited + up * (60 + 90 * noise) * heat + tangent * ((FxNoise.Unit(state.Sequence + 9) - .5f) * 40),
                FxNoise.Unit(state.Sequence + 13) * MathHelper.TwoPi, (.35f + .55f * noise) * size, .95f);
        }
        for (; state.Ember >= 1; state.Ember--)
            if (fx.Quality > 0) fx.Emit(FxEffect.Ember, source + up * 10 * size, inherited + up * (140 + 280 * FxNoise.Unit(++state.Sequence)) +
                tangent * ((FxNoise.Unit(state.Sequence + 3) - .5f) * 180), 0, .8f * size, .9f);
        for (; state.Haze >= 1; state.Haze--)
            if (fx.Quality > 1) fx.Emit(FxEffect.HeatHaze, source + up * 40 * size, inherited + up * 60 * heat, 0, size, .8f);
    }

    internal static void CannonBlast(IFxEmitter fx, Vector2 muzzle, Vector2 bore, Vector2 carried, bool sabot, float energyScale = 1f)
    {
        if (bore.LengthSquared() < .0001f || !float.IsFinite(energyScale) || energyScale <= 0) return;
        bore.Normalize();
        Vector2 lateral = new(-bore.Y, bore.X);
        if (lateral.Y < 0) lateral = -lateral;
        float heading = MathF.Atan2(bore.Y, bore.X);
        float length = MathF.Pow(energyScale, 2f / 3f);
        float duration = .03f * length;
        float impulse = MathF.Sqrt(length);
        int quality = fx.Quality;
        fx.Emit(FxEffect.MuzzleFlash, muzzle + bore * 12 * length, carried, heading, .55f * length, 1.4f);
        int lobes = quality == 0 ? 3 : quality == 1 ? 5 : 8;
        for (int i = 0; i < lobes; i++)
        {
            float s = (i + .5f) / lobes;
            float delay = s * duration;
            fx.Emit(FxEffect.MuzzleFireball, muzzle + carried * delay + bore * (12 + s * 90) * length + lateral * (Signed(fx) * 9 * s * length),
                carried + bore * ((580 * (1 - s * .65f) + Signed(fx) * 70) * impulse) + lateral * (Signed(fx) * 150 * impulse),
                heading + Signed(fx) * .5f, (.32f + .34f * s) * length, 1f + (1 - s) * .4f, delay);
        }
        int puffs = quality == 0 ? 2 : quality == 1 ? 3 : 5;
        for (int i = 0; i < puffs; i++)
        {
            float s = puffs == 1 ? 0 : i / (float)(puffs - 1);
            float delay = duration + .025f + s * .045f * length;
            fx.Emit(FxEffect.MuzzleSmoke, muzzle + carried * delay + bore * (35 + s * 125) * length + lateral * (Signed(fx) * 22 * length),
                carried + bore * ((300 * (1 - s * .7f) + Signed(fx) * 65) * impulse) + lateral * (Signed(fx) * (70 + 120 * s) * impulse) + Vector2.UnitY * 45,
                fx.Random() * MathHelper.TwoPi, (.25f + .38f * s + fx.Random() * .18f) * length, .65f, delay);
        }
        int embers = quality == 0 ? 4 : quality == 1 ? 8 : 16;
        for (int i = 0; i < embers; i++)
            fx.Emit(FxEffect.Ember, muzzle + bore * (30 + fx.Random() * 60),
                carried + Rotate(bore, Signed(fx) * .38f) * (550 + fx.Random() * 900) * impulse + Vector2.UnitY * (fx.Random() * 140),
                0, (.5f + fx.Random() * .35f) * length, .8f + fx.Random() * .6f);
        if (!sabot) return;
        for (int petal = 0; petal < 3; petal++)
        {
            float side = petal - 1;
            fx.Emit(FxEffect.SabotPetal, muzzle + bore * (520 + petal * 30) + lateral * (side * 10),
                carried + bore * (1250 - petal * 140) + lateral * (side * 420 + Signed(fx) * 90), 0, 1, 1, .015f + petal * .006f);
        }
    }

    internal static void Explosion(IFxEmitter fx, Vector2 center, float strength, float delay = 0)
    {
        int quality = fx.Quality;
        strength = Math.Clamp(strength, .3f, 2f);
        fx.Emit(FxEffect.ShockRing, center, Vector2.Zero, 0, 1.4f * strength, 1.2f, delay);
        fx.Emit(FxEffect.ExplosionFlash, center, Vector2.Zero, 0, strength, 1.6f, delay);
        int lobes = quality == 0 ? 4 : quality == 1 ? 7 : 11;
        for (int i = 0; i < lobes; i++)
        {
            Vector2 direction = Radial(fx, i, lobes) * (.6f + .4f * fx.Random()) + Vector2.UnitY * .55f;
            fx.Emit(FxEffect.ExplosionFire, center + direction * 25 * strength, direction * (260 + fx.Random() * 380) * strength,
                fx.Random() * MathHelper.TwoPi, (.8f + fx.Random() * .6f) * strength, 1.2f, delay + fx.Random() * .03f);
        }
        int chunks = quality == 0 ? 5 : quality == 1 ? 10 : 18;
        for (int i = 0; i < chunks; i++)
        {
            Vector2 direction = Radial(fx, i, chunks) + Vector2.UnitY * .7f;
            fx.Emit(FxEffect.Debris, center, direction * (420 + fx.Random() * 800) * MathF.Sqrt(strength), fx.Random() * MathHelper.TwoPi,
                .6f + fx.Random() * .8f, 1, delay);
            if ((i & 1) == 0) fx.Emit(FxEffect.Ember, center, direction * (500 + fx.Random() * 900), 0, 1, 1.2f, delay);
        }
        int puffs = quality == 0 ? 4 : quality == 1 ? 7 : 11;
        for (int i = 0; i < puffs; i++)
        {
            Vector2 direction = Radial(fx, i, puffs) * .5f + Vector2.UnitY * (.4f + fx.Random() * .5f);
            fx.Emit(FxEffect.ExplosionSmoke, center + direction * 40 * strength, direction * (180 + fx.Random() * 220) * strength,
                fx.Random() * MathHelper.TwoPi, (.8f + fx.Random() * .5f) * strength, 1, delay + .04f + i * .025f);
        }
    }

    internal static void ShellBurst(IFxEmitter fx, Vector2 center, VehicleBurstProfile profile, float size, VehicleBurstSurface surface,
        Vector2 travel, bool submerged, float delay = 0)
    {
        int quality = fx.Quality;
        size = Math.Clamp(size, .3f, 1.3f);
        if (submerged) { WaterBurst(fx, center, size, delay); return; }
        float heavy = Math.Clamp((size - .4f) / .6f, 0f, 1f);
        size *= 1.45f + .5f * heavy;
        bool solid = surface is VehicleBurstSurface.Earth or VehicleBurstSurface.Metal or VehicleBurstSurface.Structure;
        Vector2 normal = solid && travel.LengthSquared() > .01f ? -Vector2.Normalize(travel) : Vector2.UnitY;
        if (solid && surface == VehicleBurstSurface.Earth && normal.Y < .35f)
            normal = Vector2.Normalize(new Vector2(normal.X, MathF.Max(.35f, normal.Y + .5f)));
        Vector2 lateral = new(-normal.Y, normal.X);
        bool shaped = profile == VehicleBurstProfile.Shaped;
        float fire = profile switch { VehicleBurstProfile.Shaped => .95f, VehicleBurstProfile.MultiPurpose => .85f, _ => 1.15f };
        float flash = shaped ? 1.1f : profile == VehicleBurstProfile.MultiPurpose ? .95f : 1.3f;
        Vector2 origin = center + (solid ? normal * 8 * size : Vector2.Zero);

        fx.Emit(FxEffect.ExplosionFlash, origin, Vector2.Zero, 0, flash * size, shaped ? 1.9f : 1.6f, delay);
        if (shaped) fx.Emit(FxEffect.ImpactFlash, origin + normal * 6, Vector2.Zero, MathF.Atan2(normal.Y, normal.X), 1.6f * size, 1.8f, delay);
        fx.Emit(FxEffect.ShockRing, origin, Vector2.Zero, 0, (profile == VehicleBurstProfile.MultiPurpose ? 1.05f : 1.5f) * size, 1.2f, delay);

        int lobes = quality == 0 ? 3 : quality == 1 ? 5 : 8;
        for (int i = 0; i < lobes; i++)
        {
            Vector2 radial = Radial(fx, i, lobes);
            Vector2 direction = solid ? normal * (.55f + .5f * fx.Random()) + lateral * radial.X * .95f : radial * (.7f + .3f * fx.Random());
            fx.Emit(FxEffect.ExplosionFire, origin + direction * 22 * size, direction * (220 + fx.Random() * 340) * size,
                fx.Random() * MathHelper.TwoPi, (.7f + fx.Random() * .55f) * size * fire, 1.2f, delay + fx.Random() * .03f);
        }

        int streaks = (int)((quality == 0 ? 6 : quality == 1 ? 12 : 22) * (.6f + .6f * size));
        float cone = solid ? 1.35f : MathHelper.Pi;
        for (int i = 0; i < streaks; i++)
        {
            float spread = Signed(fx) * cone;
            Vector2 direction = solid ? Rotate(normal, spread) : Radial(fx, i, streaks);
            float speed = (900 + fx.Random() * 1300) * (.6f + .5f * size);
            fx.Emit(FxEffect.FragStreak, origin, direction * speed, 0, 1, .8f + fx.Random() * .5f, delay + fx.Random() * .015f);
            if ((i & 1) == 0 && quality > 0)
                fx.Emit(FxEffect.Ember, origin, direction * (450 + fx.Random() * 800), 0, .9f, 1, delay);
        }

        int soot = (quality == 0 ? 2 : quality == 1 ? 4 : 7) + (profile == VehicleBurstProfile.Fragmentation ? 1 : 0);
        for (int i = 0; i < soot; i++)
        {
            Vector2 direction = solid ? normal * (.6f + .6f * fx.Random()) + lateral * Signed(fx) * .5f :
                Radial(fx, i, soot) * .5f + Vector2.UnitY * (.3f + .5f * fx.Random());
            fx.Emit(FxEffect.SootSmoke, origin + direction * 30 * size, direction * (120 + fx.Random() * 240) * size,
                fx.Random() * MathHelper.TwoPi, (.8f + fx.Random() * .6f) * size * (profile == VehicleBurstProfile.Fragmentation ? 1.15f : .85f), 1,
                delay + .05f + i * .035f);
        }
        if (shaped && travel.LengthSquared() > .01f)
            fx.Emit(FxEffect.ShapedJet, origin, Vector2.Normalize(travel) * 1800f, 0, 1, 1, delay);
        if (profile == VehicleBurstProfile.MultiPurpose)
            for (int i = 0; i < (quality == 0 ? 3 : 6); i++)
                fx.Emit(FxEffect.ShapedJet, origin, Rotate(solid ? normal : Vector2.UnitY, Signed(fx) * .3f) * (1200 + fx.Random() * 800), 0, 1, 1, delay);

        switch (surface)
        {
            case VehicleBurstSurface.Earth:
                EarthThrow(fx, origin, normal, lateral, size, delay);
                break;
            case VehicleBurstSurface.Metal:
                for (int i = 0; i < (quality == 0 ? 3 : quality == 1 ? 6 : 10); i++)
                    fx.Emit(FxEffect.Debris, origin, Rotate(normal, Signed(fx) * 1.1f) * (320 + fx.Random() * 760) * MathF.Sqrt(size),
                        fx.Random() * MathHelper.TwoPi, .6f + fx.Random() * .7f, 1, delay);
                fx.Emit(FxEffect.FireSmoke, origin + normal * 20, normal * 90 + Vector2.UnitY * 40, 0, 1.1f * size, 1, delay + .12f);
                break;
            case VehicleBurstSurface.Structure:
                for (int i = 0; i < (quality == 0 ? 3 : 6); i++)
                    fx.Emit(FxEffect.Debris, origin, Rotate(normal, Signed(fx) * 1.2f) * (280 + fx.Random() * 600) * MathF.Sqrt(size),
                        fx.Random() * MathHelper.TwoPi, .5f + fx.Random() * .7f, 1, delay);
                fx.Emit(FxEffect.DustCloud, origin + normal * 20, normal * 60, fx.Random() * MathHelper.TwoPi, 1.6f * size, 1, delay + .06f);
                break;
        }
        if (quality > 1)
            fx.Emit(FxEffect.HeatHaze, origin + normal * 50 * size, normal * 90, 0, 1.8f * size, 1, delay + .1f);
        if (heavy > .05f) HeavyBurst(fx, origin, normal, lateral, solid, size, heavy, delay);
    }

    private static void HeavyBurst(IFxEmitter fx, Vector2 origin, Vector2 normal, Vector2 lateral, bool solid, float size, float heavy, float delay)
    {
        int quality = fx.Quality;
        Vector2 up = solid ? normal : Vector2.UnitY;
        fx.Emit(FxEffect.Fireball, origin + up * 20 * size, up * 120 * size, fx.Random() * MathHelper.TwoPi, .75f * size * heavy, 1.2f, delay);
        fx.Emit(FxEffect.ShockRing, origin, Vector2.Zero, 0, 2.1f * size * heavy, .9f, delay + .07f);
        if (quality == 0) return;
        int column = quality == 1 ? 4 : 7;
        for (int i = 0; i < column; i++)
        {
            float rise = i / (float)column;
            Vector2 start = origin + up * (50 + 120 * rise) * size + lateral * Signed(fx) * 25 * size;
            fx.Emit(i < 3 ? FxEffect.FireSmoke : FxEffect.SootSmoke, start, up * (140 + 230 * rise) * size + lateral * Signed(fx) * 40,
                fx.Random() * MathHelper.TwoPi, (.9f + .7f * rise) * size * heavy, 1, delay + .06f + i * .07f);
        }
        if (solid)
        {
            for (int side = -1; side <= 1; side += 2)
                for (int i = 0; i < (quality == 1 ? 2 : 3); i++)
                    fx.Emit(FxEffect.DirtColumn, origin, Rotate(up, side * (.45f + .2f * i + .1f * fx.Random())) * (900 + fx.Random() * 600) * MathF.Sqrt(size) * heavy,
                        fx.Random() * MathHelper.TwoPi, (.6f + .3f * fx.Random()) * size * heavy, 1, delay + .02f + i * .03f);
            for (int side = -1; side <= 1; side += 2)
                for (int i = 0; i < 3; i++)
                    fx.Emit(FxEffect.BlastDust, origin + lateral * side * 40 * size, lateral * side * (520 + i * 260) * size * heavy + up * 30, fx.Random() * MathHelper.TwoPi,
                        (1.3f + .4f * i) * size, 1, delay + .12f + i * .1f, up);
            for (int i = 0; i < (quality == 1 ? 8 : 16); i++)
                fx.Emit(FxEffect.Clod, origin, Rotate(up, Signed(fx) * .9f) * (900 + fx.Random() * 900) * MathF.Sqrt(size) * heavy, fx.Random() * MathHelper.TwoPi,
                    1.1f + fx.Random() * 1.2f * size, 1, delay + fx.Random() * .05f);
        }
        if (solid && quality > 1)
            for (int side = -1; side <= 1; side += 2)
                for (int i = 0; i < 4; i++)
                    fx.Emit(FxEffect.FragStreak, origin + normal * 6, (lateral * side + normal * (.06f + .05f * i)) * (1500 + fx.Random() * 1200) * (.6f + .4f * size),
                        0, 1, .9f, delay + fx.Random() * .02f);
        fx.Emit(FxEffect.ExplosionFlash, origin + up * 30 * size, Vector2.Zero, 0, 1.1f * size * heavy, 1.3f, delay + .04f);
    }

    private static void EarthThrow(IFxEmitter fx, Vector2 origin, Vector2 normal, Vector2 lateral, float size, float delay)
    {
        int quality = fx.Quality;
        int columns = quality == 0 ? 2 : quality == 1 ? 3 : 5;
        for (int i = 0; i < columns; i++)
        {
            Vector2 direction = Rotate(normal, Signed(fx) * .3f);
            fx.Emit(FxEffect.DirtColumn, origin + direction * 10, direction * (700 + fx.Random() * 700) * MathF.Sqrt(size),
                fx.Random() * MathHelper.TwoPi, (.7f + fx.Random() * .5f) * size, 1, delay + i * .025f);
        }
        int clods = (quality == 0 ? 6 : quality == 1 ? 12 : 22) * 2;
        for (int i = 0; i < clods; i++)
            fx.Emit(FxEffect.Clod, origin, Rotate(normal, Signed(fx) * 1.0f) * (300 + fx.Random() * 900) * MathF.Sqrt(size), fx.Random() * MathHelper.TwoPi,
                .8f + fx.Random() * .9f * size, 1, delay);
        for (int side = -1; side <= 1; side += 2)
            for (int i = 0; i < (quality == 0 ? 1 : 2); i++)
                fx.Emit(FxEffect.BlastDust, origin, lateral * side * (380 + i * 160) * size + normal * 40, fx.Random() * MathHelper.TwoPi,
                    (1.1f + i * .3f) * size, 1, delay + .03f + i * .04f, normal);
        fx.Emit(FxEffect.DustCloud, origin + normal * 30, normal * 70, fx.Random() * MathHelper.TwoPi, 2.2f * size, 1, delay + .1f);
    }

    private static void WaterBurst(IFxEmitter fx, Vector2 center, float size, float delay)
    {
        int quality = fx.Quality;
        fx.Emit(FxEffect.ShockRing, center, Vector2.Zero, 0, 1.5f * size, 1.2f, delay);
        fx.Emit(FxEffect.ExplosionFlash, center, Vector2.Zero, 0, .7f * size, 1.1f, delay);
        for (int i = 0; i < (quality == 0 ? 3 : quality == 1 ? 5 : 8); i++)
            fx.Emit(FxEffect.WaterColumn, center + new Vector2(Signed(fx) * 30 * size, 0), new Vector2(Signed(fx) * 90, 300 + fx.Random() * 380) * MathF.Sqrt(size),
                fx.Random() * MathHelper.TwoPi, (.8f + fx.Random() * .6f) * size, 1, delay + i * .03f);
        for (int i = 0; i < (quality == 0 ? 8 : quality == 1 ? 16 : 30); i++)
            fx.Emit(FxEffect.WaterDrop, center, new Vector2(Signed(fx) * 380, 260 + fx.Random() * 620) * MathF.Sqrt(size), fx.Random() * MathHelper.TwoPi,
                .7f + fx.Random() * .7f, 1, delay);
    }

    internal static void Impact(IFxEmitter fx, Vector2 position, Vector2 normal, float strength, bool penetrated)
    {
        int quality = fx.Quality;
        fx.Emit(FxEffect.ImpactFlash, position + normal * 6, Vector2.Zero, MathF.Atan2(normal.Y, normal.X), .6f + strength * .6f, 1.2f);
        int sparks = (quality == 0 ? 5 : quality == 1 ? 10 : 18) + (int)(strength * 6);
        for (int i = 0; i < sparks; i++)
            fx.Emit(FxEffect.ImpactSpark, position, Rotate(normal, Signed(fx) * (penetrated ? .55f : 1.1f)) * (350 + fx.Random() * 900 * (.5f + strength)),
                0, 1, .8f + fx.Random() * .5f);
        fx.Emit(FxEffect.ArmorDust, position + normal * 10, normal * 90, fx.Random() * MathHelper.TwoPi, .7f + strength * .5f);
        if (!penetrated) return;
        fx.Emit(FxEffect.ShockRing, position, Vector2.Zero, 0, .45f + strength * .3f, .8f);
        fx.Emit(FxEffect.FireSmoke, position + normal * 12, normal * 70 + Vector2.UnitY * 25, 0, .8f, 1, .1f);
    }

    internal static void MachineGunShot(IFxEmitter fx, Vector2 muzzle, Vector2 bore, Vector2 carried, Core.VehicleBulletClass kind, int burst = 1)
    {
        if (bore.LengthSquared() < .0001f) return;
        bore.Normalize();
        float scale = Core.VehicleBulletClasses.Scale(kind);
        float heading = MathF.Atan2(bore.Y, bore.X);
        int quality = fx.Quality;
        float flicker = burst == 0 ? 1.3f : .8f + .4f * fx.Random();
        fx.Emit(FxEffect.MgFlash, muzzle + bore * (3 * scale), carried, heading + (burst == 0 ? 0 : Signed(fx) * .06f), scale * flicker, burst == 0 ? 1.4f : .8f + .3f * fx.Random());
        int heated = kind == Core.VehicleBulletClass.Rifle ? 14 : kind == Core.VehicleBulletClass.Heavy ? 8 : 5;
        if (burst >= heated && quality > 0 && (burst & 3) == 0)
        {
            fx.Emit(FxEffect.HeatHaze, muzzle + bore * (10 * scale), carried + new Vector2(0, 40), 0, .28f * scale, .8f);
            fx.Emit(FxEffect.MgSmoke, muzzle + bore * (6 * scale), carried + bore * 40 + new Vector2(0, 60), fx.Random() * MathHelper.TwoPi, scale * 1.3f, .9f);
        }
        if (kind != Core.VehicleBulletClass.Rifle)
            for (int side = -1; side <= 1; side += 2)
                fx.Emit(FxEffect.MgFlash, muzzle + bore * (2 * scale), carried, heading + side * (.34f + fx.Random() * .12f), scale * .55f, .85f);
        if (kind != Core.VehicleBulletClass.Rifle && quality > 0)
            fx.Emit(FxEffect.MgGas, muzzle + bore * (8 * scale), carried + bore * 240, heading, scale * .8f, 1);
        int sparks = kind == Core.VehicleBulletClass.Autocannon ? 4 : kind == Core.VehicleBulletClass.Heavy ? 2 : 1;
        if (quality == 0) sparks = Math.Min(sparks, 1);
        for (int i = 0; i < sparks; i++)
            fx.Emit(FxEffect.MgSpark, muzzle + bore * (4 * scale), carried + Rotate(bore, Signed(fx) * .5f) * (500 + fx.Random() * 700), 0, 1, .7f + fx.Random() * .5f);
        if (quality == 0 && fx.Random() < .5f) return;
        int wisps = kind == Core.VehicleBulletClass.Autocannon ? 2 : 1;
        for (int i = 0; i < wisps; i++)
            fx.Emit(FxEffect.MgSmoke, muzzle + bore * (6 * scale + i * 10), carried * .7f + bore * (70 + fx.Random() * 60) + new Vector2(0, 14),
                fx.Random() * MathHelper.TwoPi, scale * (.75f + .35f * fx.Random()), 1);
    }

    internal static void MachineGunBrass(IFxEmitter fx, Vector2 port, Vector2 velocity, Core.VehicleBulletClass kind)
    {
        if (fx.Quality == 0) return;
        fx.Emit(FxEffect.MgBrassGlint, port, velocity, 0, Core.VehicleBulletClasses.Scale(kind) * .8f, 1);
    }

    internal static void MachineGunImpact(IFxEmitter fx, Vector2 position, Vector2 normal, MachineGunImpact material, Core.VehicleBulletClass kind)
    {
        if (normal.LengthSquared() < .0001f) normal = Vector2.UnitY;
        normal.Normalize();
        float scale = Core.VehicleBulletClasses.Scale(kind);
        int quality = fx.Quality;
        int heavy = kind == Core.VehicleBulletClass.Rifle ? 0 : kind == Core.VehicleBulletClass.Heavy ? 1 : 2;
        float heading = MathF.Atan2(normal.Y, normal.X);
        switch (material)
        {
            case Vostok.Vehicles.MachineGunImpact.Earth:
            {
                fx.Emit(FxEffect.MgDust, position + normal * 2, Rotate(normal, Signed(fx) * .5f) * (60 + fx.Random() * 100) + new Vector2(0, 20),
                    fx.Random() * MathHelper.TwoPi, scale * (.8f + fx.Random() * .5f), 1);
                if (heavy > 0 && quality > 0)
                    fx.Emit(FxEffect.MgDust, position + normal * 4, normal * (40 + fx.Random() * 60), fx.Random() * MathHelper.TwoPi, scale * .7f, .8f, .04f);
                int grit = 1 + heavy + (quality > 1 ? 1 : 0);
                for (int i = 0; i < grit; i++)
                    fx.Emit(FxEffect.Clod, position, Rotate(normal, Signed(fx) * .8f) * (160 + fx.Random() * 340), fx.Random() * MathHelper.TwoPi,
                        .2f + fx.Random() * .12f * scale, 1);
                return;
            }
            case Vostok.Vehicles.MachineGunImpact.ArmorGlance:
            {
                Vector2 tangent = new(-normal.Y, normal.X);
                float side = fx.Random() < .5f ? -1 : 1;
                fx.Emit(FxEffect.ImpactFlash, position + normal * 2, Vector2.Zero, heading, .06f * scale, .9f);
                for (int i = 0; i < 1 + heavy; i++)
                    fx.Emit(FxEffect.MgSpark, position, (tangent * side + normal * (.15f + .3f * fx.Random())) * (700 + fx.Random() * 700), 0, 1, 1);
                return;
            }
            case Vostok.Vehicles.MachineGunImpact.ArmorPerforated:
            {
                fx.Emit(FxEffect.ImpactFlash, position + normal * 2, Vector2.Zero, heading, .11f * scale, 1.3f);
                for (int i = 0; i < 2 + heavy; i++)
                    fx.Emit(FxEffect.MgSpark, position, Rotate(-normal, Signed(fx) * .5f) * (300 + fx.Random() * 400), 0, .8f, .9f);
                fx.Emit(FxEffect.MgSpark, position, Rotate(normal, Signed(fx) * 1f) * (260 + fx.Random() * 400), 0, 1, 1);
                if (heavy > 0) fx.Emit(FxEffect.MgSmoke, position + normal * 3, normal * 40 + new Vector2(0, 15), fx.Random() * MathHelper.TwoPi, scale * .3f, .5f);
                return;
            }
            default:
            {
                fx.Emit(FxEffect.ImpactFlash, position + normal * 2, Vector2.Zero, heading, .07f * scale, .9f);
                int sparks = 1 + heavy + (quality > 1 && heavy > 0 ? 1 : 0);
                for (int i = 0; i < sparks; i++)
                    fx.Emit(FxEffect.MgSpark, position + normal * 2, Rotate(normal, Signed(fx) * 1.1f) * (240 + fx.Random() * 520 * (.6f + scale * .25f)),
                        0, 1, .8f + fx.Random() * .4f);
                if (heavy > 0) fx.Emit(FxEffect.MgSmoke, position + normal * 4, normal * 50 + new Vector2(0, 18), fx.Random() * MathHelper.TwoPi, scale * .3f, .55f);
                return;
            }
        }
    }

    private static float Signed(IFxEmitter fx) => fx.Random() * 2 - 1;

    private static Vector2 Rotate(Vector2 v, float angle)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    private static Vector2 Radial(IFxEmitter fx, int index, int count)
    {
        float angle = index * MathHelper.TwoPi / Math.Max(1, count) + (fx.Random() - .5f) * .6f;
        return new Vector2(MathF.Cos(angle), MathF.Sin(angle));
    }
}
