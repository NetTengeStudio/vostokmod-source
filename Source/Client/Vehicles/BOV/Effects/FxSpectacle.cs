using System;
using System.Runtime.CompilerServices;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class FxSpectacle
{
    private readonly struct DirectEmitter(IFxEmitter inner) : IFxEmitter
    {
        public int Quality
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => inner.Quality;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Random() => inner.Random();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Emit(FxEffect effect, Vector2 position, Vector2 velocity, float angle = 0f, float scale = 1f, float intensity = 1f,
            float delay = 0f, Vector2 groundNormal = default) =>
            inner.Emit(effect, position, velocity, angle, scale, intensity, delay, groundNormal);
    }

    private readonly struct CarriedEmitter(IFxEmitter inner, Vector2 carried) : IFxEmitter
    {
        public int Quality
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => inner.Quality;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Random() => inner.Random();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Emit(FxEffect effect, Vector2 position, Vector2 velocity, float angle = 0f, float scale = 1f, float intensity = 1f,
            float delay = 0f, Vector2 groundNormal = default) =>
            inner.Emit(effect, position + carried * delay, velocity + carried, angle, scale, intensity, delay, groundNormal);
    }

    private readonly struct Basis2D
    {
        public readonly Vector2 X, Y;
        public readonly float Heading;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Basis2D(Vector2 x, Vector2 y)
        {
            X = x;
            Y = y;
            Heading = MathF.Atan2(x.Y, x.X);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Basis2D FromForward(Vector2 forward, Vector2 fallback)
        {
            Vector2 x = SafeDir(forward, fallback);
            return new(x, new(-x.Y, x.X));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector2 At(float lx, float ly) => X * lx + Y * ly;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector2 Cone(float spread)
        {
            (float s, float c) = MathF.SinCos(spread);
            return X * c + Y * s;
        }
    }

    private readonly struct Phasor
    {
        private readonly float _dCos, _dSin;
        public readonly float Cos, Sin;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Phasor(float startAngle, float stepAngle)
        {
            (Sin, Cos) = MathF.SinCos(startAngle);
            (_dSin, _dCos) = MathF.SinCos(stepAngle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Phasor(float cos, float sin, float dCos, float dSin)
        {
            Cos = cos;
            Sin = sin;
            _dCos = dCos;
            _dSin = dSin;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Phasor Advance() => new(Cos * _dCos - Sin * _dSin, Sin * _dCos + Cos * _dSin, _dCos, _dSin);
    }

    private readonly struct BallisticSolver
    {
        private readonly float _invDrag, _terminalVy, _stepExp;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public BallisticSolver(FxEffect effect, float dt)
        {
            ref readonly FxRecipe recipe = ref FxCatalog.Get(effect);
            float k = MathF.Max(.0001f, recipe.Drag);
            _invDrag = 1f / k;
            _terminalVy = (recipe.Buoyancy - recipe.Gravity) * _invDrag;
            _stepExp = MathF.Exp(-k * dt);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Step(float currentExp) => currentExp * _stepExp;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector2 Displacement(Vector2 velocity, float time, float expNegKt)
        {
            float decay = (1f - expNegKt) * _invDrag;
            return velocity * decay + new Vector2(0f, _terminalVy * (time - decay));
        }
    }

    private ref struct FxStream<TEmitter> where TEmitter : struct, IFxEmitter
    {
        private readonly TEmitter _fx;
        private ulong _state;
        public readonly int Quality;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public FxStream(TEmitter fx, Vector2 salt)
        {
            _fx = fx;
            Quality = fx.Quality;
            ulong a = BitConverter.SingleToUInt32Bits(fx.Random());
            ulong b = BitConverter.SingleToUInt32Bits(fx.Random());
            ulong c = ((ulong)BitConverter.SingleToUInt32Bits(salt.X) << 32) ^ BitConverter.SingleToUInt32Bits(salt.Y);
            _state = ((a << 32) | b) ^ c ^ 0x9E3779B97F4A7C15UL;
            if (_state == 0UL) _state = 0xD1B54A32D192ED03UL;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Next()
        {
            ulong x = _state;
            x ^= x >> 12;
            x ^= x << 25;
            x ^= x >> 27;
            _state = x;
            return ((x * 0x2545F4914F6CDD1DUL) >> 40) * (1f / 16777216f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Signed() => Next() * 2f - 1f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Bell() => Next() - Next();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Angle() => Next() * MathHelper.TwoPi;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector2 Disk()
        {
            (float s, float c) = MathF.SinCos(Angle());
            float r = MathF.Sqrt(Next());
            return new Vector2(c * r, s * r);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Emit(FxEffect effect, Vector2 position, Vector2 velocity, float angle = 0f, float scale = 1f, float intensity = 1f,
            float delay = 0f, Vector2 groundNormal = default) =>
            _fx.Emit(effect, position, velocity, angle, scale, intensity, delay, groundNormal);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Flash(FxEffect effect, Vector2 position, Vector2 velocity, float heading, float scale, float intensity, float delay = 0f) =>
            _fx.Emit(effect, position, velocity, heading, scale, intensity, delay);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Puff(FxEffect effect, Vector2 position, Vector2 velocity, float scale, float intensity = 1f, float delay = 0f, Vector2 ground = default) =>
            _fx.Emit(effect, position, velocity, Angle(), scale, intensity, delay, ground);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float QualityScale(int quality, float low, float mid)
    {
        ReadOnlySpan<float> lut = [low, mid, 1f];
        return lut[Math.Clamp(quality, 0, 2)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Finite(Vector2 a, Vector2 b, float c) =>
        float.IsFinite(a.X + a.Y + b.X + b.Y + c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 SafeDir(Vector2 v, Vector2 fallback)
    {
        float lenSq = v.LengthSquared();
        if (!(lenSq > 1e-8f) || !float.IsFinite(lenSq)) return fallback;
        float inv = MathF.ReciprocalSqrtEstimate(lenSq);
        inv *= 1.5f - .5f * lenSq * inv * inv;
        return v * inv;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 Perp(Vector2 v) => new(-v.Y, v.X);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 Rotate(Vector2 v, float angle)
    {
        (float s, float c) = MathF.SinCos(angle);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    internal static void ArmorHit(IFxEmitter fx, Vector2 position, Vector2 normal, float strength, bool penetrated, VehicleHitKind kind,
        in ImpactFrame frame = default)
    {
        if (!frame.Valid || !Finite(position, normal, strength)) return;
        FxStream<CarriedEmitter> s = new(new CarriedEmitter(fx, frame.Carried), position);
        ArmorComposition(ref s, position, normal, strength, penetrated, kind, frame.Travel);
    }

    private static void ArmorComposition<T>(ref FxStream<T> s, Vector2 position, Vector2 normal, float strength, bool penetrated, VehicleHitKind kind,
        Vector2 travel) where T : struct, IFxEmitter
    {
        Basis2D surface = Basis2D.FromForward(normal, Vector2.UnitY);
        float q = QualityScale(s.Quality, .5f, .8f);
        strength = Math.Clamp(strength, .08f, 1f);
        bool jet = kind == VehicleHitKind.ShapedCharge;
        Vector2 dirIn = travel.LengthSquared() < 1e-4f || Vector2.Dot(travel, surface.X) >= 0f ? -surface.X : SafeDir(travel, -surface.X);

        if (penetrated)
        {
            Basis2D spallAxis = Basis2D.FromForward(dirIn * .8f - surface.X * .2f, -surface.X);
            s.Flash(FxEffect.ImpactFlash, position + surface.X * 4f, Vector2.Zero, surface.Heading,
                (jet ? .62f : .96f) + strength * (jet ? .75f : 1.15f), jet ? 2.4f : 1.8f);
            s.Flash(FxEffect.ImpactFlash, position + spallAxis.X * 26f, Vector2.Zero, spallAxis.Heading, .76f + strength * .95f, 1.3f, .04f);
            s.Emit(FxEffect.ShockRing, position, Vector2.Zero, 0f, .44f + strength * .48f, .88f);

            int spray = Math.Max(2, (int)((jet ? 10f : 16f) * q * (.5f + strength)));
            FxEffect streakFx = jet ? FxEffect.ShapedJet : FxEffect.FragStreak;
            float baseSpeed = jet ? 1600f : 780f, spanSpeed = jet ? 1400f : 1150f, halfCone = jet ? .26f : .76f;
            for (int i = 0; i < spray; i++)
            {
                float bell = s.Bell();
                float focus = 1.18f - .42f * MathF.Abs(bell);
                s.Emit(streakFx, position, spallAxis.Cone(bell * halfCone) * ((baseSpeed + s.Next() * spanSpeed) * focus),
                    0f, 1f, .84f + s.Next() * .46f);
            }

            int drops = Math.Max(2, (int)((jet ? 16f : 9f) * q * (.5f + strength)));
            for (int i = 0; i < drops; i++)
            {
                Vector2 dir = surface.Cone(s.Bell() * 1.15f);
                s.Emit(FxEffect.MoltenDrop, position + dir * 4f, dir * (210f + s.Next() * (jet ? 560f : 790f)) + Vector2.UnitY * 58f,
                    0f, .8f + s.Next() * .7f, .86f + s.Next() * .44f, s.Next() * .03f);
            }

            s.Puff(FxEffect.SmokeJet, position + surface.X * 8f, surface.X * (jet ? 135f : 95f) + Vector2.UnitY * 30f, .4f + strength * .45f, .86f, .055f);
            s.Emit(FxEffect.FireSmoke, position + surface.X * 12f, surface.X * 65f + Vector2.UnitY * 28f, 0f, .85f + strength * .6f, 1f, .1f);
            if (s.Quality > 0)
            {
                s.Emit(FxEffect.HotChunk, position, surface.Cone(s.Bell() * .48f) * (280f + s.Next() * 340f), 0f, .85f, 1f, .02f);
                if (s.Quality > 1)
                    s.Emit(FxEffect.HotChunk, position, spallAxis.Cone(s.Bell() * .32f) * (440f + s.Next() * 440f), 0f, .7f, 1f, .03f);
            }
            return;
        }

        s.Flash(FxEffect.ImpactFlash, position + surface.X * 5f, Vector2.Zero, surface.Heading, .56f + strength * .75f, 1.38f);
        if (strength > .55f)
            s.Emit(FxEffect.ShockRing, position, Vector2.Zero, 0f, .28f + strength * .3f, .6f);

        if (jet)
        {
            int perSide = Math.Max(2, (int)(6f * q));
            for (int side = -1; side <= 1; side += 2)
                for (int i = 0; i < perSide; i++)
                    s.Emit(FxEffect.ShapedJet, position, surface.At(.12f + .32f * s.Next(), side * (.85f + .25f * s.Next())) * (780f + s.Next() * 960f),
                        0f, 1f, .96f);
            s.Puff(FxEffect.SmokeJet, position + surface.X * 6f, surface.X * 65f, .44f + strength * .32f, .76f, .04f);
        }
        else
        {
            float slip = Vector2.Dot(dirIn, surface.Y);
            Basis2D splash = Basis2D.FromForward(surface.X * .72f + surface.Y * (slip * .68f), surface.X);
            int sparks = Math.Max(3, (int)((11f + strength * 19f) * q));
            float velScale = .45f + strength;
            for (int i = 0; i < sparks; i++)
            {
                float bell = s.Bell();
                s.Emit(FxEffect.ImpactSpark, position, splash.Cone(bell * 1.18f) * (350f + s.Next() * 1040f * velScale),
                    0f, 1f, .84f + s.Next() * .46f);
            }
            int chips = Math.Max(1, (int)((3f + strength * 5f) * q));
            for (int i = 0; i < chips; i++)
                s.Puff(FxEffect.Debris, position, splash.Cone(s.Bell() * 1.15f) * (155f + s.Next() * 395f), .35f + s.Next() * .38f);
            if (s.Quality > 1 && strength > .45f)
                s.Emit(FxEffect.HotChunk, position, splash.Cone(s.Bell() * .85f) * (250f + s.Next() * 310f), 0f, .56f, .92f);
        }
        s.Puff(FxEffect.ArmorDust, position + surface.X * 10f, surface.X * 95f, .86f + strength * .7f);
    }

    internal static void Ricochet(IFxEmitter fx, Vector2 position, Vector2 normal, float strength, VehicleHitKind kind,
        in ImpactFrame frame = default)
    {
        if (!frame.Valid || !Finite(position, normal, strength)) return;
        FxStream<CarriedEmitter> s = new(new CarriedEmitter(fx, frame.Carried), position);
        RicochetComposition(ref s, position, normal, strength, frame.Travel);
    }

    private static void RicochetComposition<T>(ref FxStream<T> s, Vector2 position, Vector2 normal, float strength, Vector2 travel) where T : struct, IFxEmitter
    {
        Basis2D surface = Basis2D.FromForward(normal, Vector2.UnitY);
        float q = QualityScale(s.Quality, .5f, .8f);
        strength = Math.Clamp(strength, .08f, 1f);
        s.Flash(FxEffect.ImpactFlash, position + surface.X * 4f, Vector2.Zero, surface.Heading, .48f + strength * .52f, 1.48f);

        Vector2 dirIn = travel.LengthSquared() < 1e-4f ? -surface.X : SafeDir(travel, -surface.X);
        float dot = Vector2.Dot(dirIn, surface.X);
        Vector2 reflect = dot < 0f ? dirIn - 2f * dot * surface.X + surface.X * .1f : dirIn;
        Basis2D exit = Basis2D.FromForward(reflect, surface.X);
        float forward = Vector2.Dot(exit.X, surface.Y) >= 0f ? 1f : -1f;

        int streaks = Math.Max(3, (int)((13f + strength * 15f) * q));
        for (int i = 0; i < streaks; i++)
        {
            float bell = s.Bell();
            float speed = (880f + s.Next() * 1560f) * (1.14f - .34f * MathF.Abs(bell));
            s.Emit(FxEffect.FragStreak, position, (exit.Cone(bell * .11f) + surface.X * (.03f + .09f * s.Next())) * speed, 0f, .82f, 1f);
        }
        int sparks = Math.Max(2, (int)(7f * q));
        for (int i = 0; i < sparks; i++)
            s.Emit(FxEffect.ImpactSpark, position, surface.Cone(s.Bell() * 1.25f) * (290f + s.Next() * 650f), 0f, 1f, .92f);

        s.Puff(FxEffect.ArmorDust, position + surface.X * 8f, surface.At(65f, forward * 90f), .65f + strength * .42f);
        if (s.Quality > 0)
        {
            int chunks = s.Quality > 1 ? 4 : 2;
            for (int i = 0; i < chunks; i++)
                s.Emit(FxEffect.HotChunk, position, (exit.Cone(s.Bell() * .18f) + surface.X * .09f) * (540f + s.Next() * 840f), 0f, .62f, 1f);
        }
    }

    // Delays are simulation seconds. Recipes own texture, drag, spin,
    // lifetime and buoyancy. Each lobe has independent advection.
    private readonly record struct DieselStage(FxEffect Kind, int Count, float Start, float Duration,
        float Spread, float Rise, float Size, float Radiance = 0);
    private static readonly DieselStage[] Diesel =
    {
        new(FxEffect.ImpactSpark, 38, 0, .048f, 1150, 920, .84f),
        new(FxEffect.Debris, 14, .01f, .075f, 540, 610, 1.15f),
        new(FxEffect.ExplosionFire, 11, .012f, .30f, 355, 285, .88f, 1.95f),
        new(FxEffect.Fireball, 5, .05f, .32f, 260, 235, .75f, 1.25f),
        new(FxEffect.SootSmoke, 27, .16f, 1.4f, 130, 255, 1.6f),
        new(FxEffect.BurnSmoke, 24, .65f, 4.2f, 60, 124, 1.3f)
    };

    internal static void DieselFire(IFxEmitter fx, Vector2 centre, float fuel)
    {
        FxStream<DirectEmitter> stream = new(new DirectEmitter(fx), centre);
        float q = QualityScale(stream.Quality, .45f, .75f);
        float scale = .65f + .55f * Math.Clamp(fuel, 0, 1);
        foreach (var stage in Diesel)
        {
            int count = Math.Max(2, (int)(stage.Count * q));
            // Additive layers share a radiance budget across the active quality tier.
            // Weight by projected area so overlapping large plumes retain detail.
            float intensity = stage.Radiance > 0 ? stage.Radiance / count : .95f;
            for (int i = 0; i < count; ++i)
            {
                float phase = (i + stream.Next()) / count;
                float side = stream.Signed();
                Vector2 pos = centre + new Vector2(side * 115, stream.Signed() * 32);
                Vector2 velocity = new(side * stage.Spread, (.22f + stream.Next()) * stage.Rise);
                float angle = stream.Signed() * MathF.PI;
                float size = .65f + .7f * stream.Next();
                float brightness = stage.Radiance > 0 ? intensity / MathF.Max(.65f, size * size) : intensity;
                stream.Emit(stage.Kind, pos, velocity, angle, stage.Size * scale * size,
                    brightness, stage.Start + phase * stage.Duration);
            }
        }
    }

    internal static void StructuralLoss(IFxEmitter fx, Vector2 centre, Vector2 up, Vector2 along, Vector2 carried, float halfLength, bool submerged)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), centre);
        float q = QualityScale(s.Quality, .45f, .75f);
        int count = Math.Max(2, (int)(12f * q));
        for (int i = 0; i < count; i++)
        {
            Vector2 point = centre + along * (s.Signed() * halfLength);
            s.Puff(FxEffect.Debris, point, carried + up * (32f + 64f * s.Next()) + along * (s.Signed() * 65f), .6f + s.Next());
            if (!submerged && (i & 1) == 0)
                s.Puff(FxEffect.ArmorDust, point, carried + up * 22f + along * (s.Signed() * 34f), .8f + s.Next());
        }
    }

    internal static void Destruction(IFxEmitter fx, Vector2 centre, Vector2 up, Vector2 along, float halfLength, in DestructionProfile profile)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), centre);
        float q = QualityScale(s.Quality, .45f, .75f);
        float metre = Core.VehicleWorldScale.Range * 100f, speed = 100f * Core.VehicleWorldScale.Speed;
        Vector2 vent = centre + along * (profile.VentAlong * halfLength * .8f);
        Basis2D plume = Basis2D.FromForward(up + along * profile.Lean, up);
        float fireball = profile.FireballRadius * metre, shock = profile.ShockRadius * metre;
        float energy = MathF.Cbrt(MathF.Max(0f, profile.TntKg));
        float invShockFinal = 1f / Final(FxEffect.ShockRing);
        float invFireballFinal = 1f / Final(FxEffect.Fireball);

        s.Emit(FxEffect.ExplosionFlash, vent, Vector2.Zero, 0f, Math.Clamp(.36f * energy, .85f, 2.7f), 1.25f);
        s.Emit(FxEffect.ShockRing, centre, Vector2.Zero, 0f, shock * invShockFinal, 1.45f);
        if (profile.TntKg > 20f)
            s.Emit(FxEffect.ShockRing, vent + up * 20f, Vector2.Zero, 0f, .62f * shock * invShockFinal, 1.05f, .075f);

        int dust = Math.Max(1, (int)(Math.Clamp(energy, 2f, 6f) * q));
        float dustScaleBase = Math.Clamp(energy / 3f, .7f, 1.85f);
        for (int side = -1; side <= 1; side += 2)
            for (int i = 0; i < dust; i++)
                s.Puff(FxEffect.BlastDust, centre - up * 70f, along * (side * (.35f + .2f * i) * shock * 1.6f) + up * (40f + i * 14f),
                    (.9f + .25f * i) * dustScaleBase, 1f, .04f + i * .05f, up);

        int ejecta = (int)(profile.Ejecta * q);
        for (int i = 0; i < ejecta; i++)
        {
            Vector2 direction = plume.Cone(s.Bell() * profile.EjectaCone);
            float throwSpeed = profile.EjectaSpeed * speed * (.45f + .55f * s.Next());
            s.Emit(FxEffect.HotChunk, vent + up * 20f, direction * throwSpeed, 0f, .9f + s.Next() * .8f, 1f, s.Next() * .05f);
            if ((i & 1) == 0)
                s.Puff(FxEffect.Debris, vent + up * 10f, Rotate(direction, s.Bell() * .3f) * (throwSpeed * .8f),
                    1.2f + s.Next() * 2f, 1f, s.Next() * .04f);
            if ((i & 3) == 0)
                s.Emit(FxEffect.FragStreak, vent + up * 10f, direction * (throwSpeed * 1.65f), 0f, 1f, 1f);
        }

        float lead = profile.JetSeconds > 0f ? HatchBlow(ref s, centre, up, along, halfLength, energy, q) : 0f;
        float fbSec = MathF.Max(.05f, profile.FireballSeconds);
        float scale = fireball * invFireballFinal, climb = fireball / fbSec;
        float clampedScale = Math.Clamp(scale, .6f, 1.6f);

        s.Puff(FxEffect.Fireball, vent + plume.X * (fireball * .2f), plume.X * (climb * .5f), scale, .72f, lead);
        int lobes = Math.Max(3, (int)((6f + 6f * Math.Clamp(scale, 0f, 1.5f)) * q));
        Phasor ring = new(s.Angle(), MathHelper.TwoPi / lobes);
        for (int i = 0; i < lobes; i++)
        {
            Vector2 radial = new(ring.Cos, ring.Sin);
            Vector2 direction = radial * (.4f + .5f * s.Next()) + plume.X * (.52f + .4f * s.Next());
            s.Puff(FxEffect.ExplosionFire, vent + direction * (fireball * .35f), direction * (climb * (.6f + .8f * s.Next())),
                scale * (.55f + .35f * s.Next()) * 1.6f, .58f, lead + .03f + s.Next() * .12f * fbSec);
            ring = ring.Advance();
        }
        s.Puff(FxEffect.Fireball, vent + plume.X * (fireball * .7f), plume.X * climb, scale * .72f, .52f, .25f * fbSec);

        int tongues = (int)(profile.Tongues * q);
        for (int i = 0; i < tongues; i++)
        {
            float offset = s.Signed() * halfLength * .8f;
            s.Flash(FxEffect.FlameTongue, centre + along * offset + up * 20f, plume.X * (420f + s.Next() * 600f) + along * (s.Signed() * 120f),
                plume.Heading, .9f + s.Next() * .8f, .78f, .05f + s.Next() * .35f);
        }

        int embers = (int)(16f * q);
        for (int i = 0; i < embers; i++)
            s.Emit(FxEffect.CookoffEmber, vent + up * 20f, plume.Cone(s.Bell() * 1.35f) * (240f + s.Next() * 720f), 0f, 1f, 1f, s.Next() * .3f);

        int billow = Math.Max(2, (int)((5f + 6f * profile.SmokeDarkness + 3f * Math.Clamp(scale, 0f, 1.5f)) * q));
        float invBillow = 1f / Math.Max(1, billow - 1);
        for (int i = 0; i < billow; i++)
        {
            float t = i * invBillow;
            Vector2 start = vent + plume.X * (fireball * (.3f + .9f * t)) + along * (s.Signed() * fireball * .45f);
            FxEffect smoke = s.Next() < profile.SmokeDarkness ? FxEffect.SootSmoke : FxEffect.ExplosionSmoke;
            s.Puff(smoke, start, plume.X * (climb * (.35f + .5f * t)) + along * (s.Signed() * 60f),
                (.5f + s.Next()) * clampedScale, 1f, .15f + t * fbSec);
        }

        if (s.Quality > 1)
            s.Emit(FxEffect.HeatHaze, vent + plume.X * fireball, plume.X * 120f, 0f, 2.4f * clampedScale, 1f, .2f);
        if (profile.JetSeconds > 0f) Jet(ref s, centre, up, along, plume.X, in profile, q);
        Cap(ref s, vent, plume.X, along, fireball, climb, in profile, q);
        Stem(ref s, vent, plume.X, along, fireball, in profile, q);
        Afterburn(ref s, centre, up, along, halfLength, in profile, q);
        BurningDebris(ref s, vent, plume, in profile, q);
    }

    private static float HatchBlow<T>(ref FxStream<T> s, Vector2 centre, Vector2 up, Vector2 along, float halfLength, float energy, float q) where T : struct, IFxEmitter
    {
        const float Lead = .06f;
        int hatches = 2 + (int)(2f * q);
        float invHatches = 1f / Math.Max(1, hatches - 1);
        float upHeading = MathF.Atan2(up.Y, up.X);
        for (int h = 0; h < hatches; h++)
        {
            float norm = h * invHatches - .5f;
            float stagger = MathF.Abs(norm) * .025f + s.Next() * .012f;
            Vector2 hatch = centre + along * (norm * halfLength * .9f) + up * 30f;
            float push = (490f + 125f * energy) * (.8f + .4f * s.Next());
            s.Flash(FxEffect.FlameTongue, hatch, up * push + along * (s.Signed() * 65f), upHeading, .36f + .04f * energy, 1.48f, stagger);
            s.Emit(FxEffect.ImpactFlash, hatch, Vector2.Zero, 0f, 1.22f, 1.65f, stagger);
        }
        return Lead;
    }

    private static void Stem<T>(ref FxStream<T> s, Vector2 vent, Vector2 rise, Vector2 along, float fireball, in DestructionProfile profile, float q) where T : struct, IFxEmitter
    {
        float metre = Core.VehicleWorldScale.Range * 100f, height = profile.CapHeight * metre;
        float start = profile.FireballSeconds * .45f, span = 3.5f + profile.FireballSeconds * 1.5f;
        int puffs = Math.Max(2, (int)((10f + 8f * profile.SmokeDarkness) * q));
        float girth = Math.Clamp(fireball / 160f, .6f, 1.6f);
        float baseSpeed = height / MathF.Max(1f, span);
        float invPuffs = 1f / puffs;
        for (int i = 0; i < puffs; i++)
        {
            float t = (i + s.Next()) * invPuffs;
            FxEffect smoke = s.Next() < profile.SmokeDarkness ? FxEffect.BurnSmoke : FxEffect.ExplosionSmoke;
            s.Puff(smoke, vent + rise * (fireball * .25f) + along * (s.Signed() * fireball * .15f),
                rise * (baseSpeed * (1.1f - .5f * t)) + along * (profile.Lean * 40f + s.Signed() * 20f),
                (.55f + .45f * s.Next()) * girth * (1f - .35f * t), .95f, start + t * span);
        }
    }

    private static void Afterburn<T>(ref FxStream<T> s, Vector2 centre, Vector2 up, Vector2 along, float halfLength, in DestructionProfile profile, float q) where T : struct, IFxEmitter
    {
        int tongues = Math.Max(2, (int)((6f + 10f * MathF.Max(profile.SmokeDarkness, .3f)) * q));
        float span = MathF.Min(5f, 1.5f + profile.FireballSeconds * 2f);
        float invTongues = 1f / tongues;
        float upHeading = MathF.Atan2(up.Y, up.X);
        for (int i = 0; i < tongues; i++)
        {
            float t = (i + s.Next()) * invTongues, fade = 1f - .6f * t;
            Vector2 at = centre + along * (s.Signed() * halfLength * .75f) + up * 20f;
            s.Flash(FxEffect.FlameTongue, at, up * ((180f + 260f * s.Next()) * fade) + along * (s.Signed() * 30f),
                upHeading, (.6f + .5f * s.Next()) * fade, .85f, profile.FireballSeconds * .6f + t * span);
        }
    }

    private static void BurningDebris<T>(ref FxStream<T> s, Vector2 vent, Basis2D plume, in DestructionProfile profile, float q) where T : struct, IFxEmitter
    {
        const float TrailStep = .22f;
        float speed = 100f * Core.VehicleWorldScale.Speed;
        int pieces = (int)(Math.Clamp(profile.Ejecta * .25f, 2f, 10f) * q);
        BallisticSolver solver = new(FxEffect.HotChunk, TrailStep);
        for (int i = 0; i < pieces; i++)
        {
            Vector2 velocity = plume.Cone(s.Bell() * profile.EjectaCone * .9f) * (profile.EjectaSpeed * speed * (.35f + .4f * s.Next()));
            s.Emit(FxEffect.HotChunk, vent, velocity, 0f, 1.6f + s.Next(), 1.2f, s.Next() * .05f);
            float exp = 1f;
            for (int trail = 1; trail <= 3; trail++)
            {
                exp = solver.Step(exp);
                float time = trail * TrailStep;
                s.Puff(FxEffect.SootSmoke, vent + solver.Displacement(velocity, time, exp), velocity * .05f, .25f + .1f * trail, .72f, time);
            }
        }
    }

    private static void Jet<T>(ref FxStream<T> s, Vector2 ring, Vector2 up, Vector2 along, Vector2 rise, in DestructionProfile profile, float q) where T : struct, IFxEmitter
    {
        float metre = Core.VehicleWorldScale.Range * 100f, height = profile.JetHeight * metre;
        Basis2D jet = Basis2D.FromForward(up * 3f + rise, up);
        ref readonly FxRecipe recipe = ref FxCatalog.Get(FxEffect.CookoffJet);
        float exit = height * recipe.Drag / MathF.Max(.05f, 1f - MathF.Exp(-recipe.Drag * recipe.Life));
        int puffs = Math.Max(3, (int)(MathF.Max(10f, 14f * profile.JetSeconds) * q));
        float invPuffs = 1f / puffs;
        for (int i = 0; i < puffs; i++)
        {
            float t = (i + s.Next()) * invPuffs, feed = 1f - .75f * t * t;
            float delay = .03f + t * profile.JetSeconds;
            Vector2 wobble = along * (s.Signed() * 10f);
            s.Flash(FxEffect.CookoffJet, ring + up * 15f + wobble, jet.Cone(s.Bell() * .05f) * (exit * (1f + .5f * feed + .2f * s.Next())),
                jet.Heading, (.45f + .35f * feed) * (.8f + .3f * s.Next()), .84f, delay);
            if ((i & 1) == 0)
                s.Flash(FxEffect.FlameTongue, ring + up * 25f + wobble * 2f, jet.Cone(s.Bell() * .16f) * (exit * .55f * feed),
                    jet.Heading, .6f + .4f * feed, .74f, delay + .02f);
            if ((i & 3) == 0 && s.Quality > 0)
                s.Emit(FxEffect.CookoffEmber, ring + up * 20f, jet.Cone(s.Bell() * .5f) * (exit * (.5f + .6f * s.Next())), 0f, 1f, 1.2f, delay);
            if ((i & 3) == 1)
                s.Puff(FxEffect.SootSmoke, ring + jet.X * (height * (.5f + .4f * t)), jet.X * (exit * .12f) + along * (s.Signed() * 40f),
                    .6f + .5f * s.Next(), .9f, delay + .25f);
        }
    }

    private static void Cap<T>(ref FxStream<T> s, Vector2 vent, Vector2 rise, Vector2 along, float fireball, float climb, in DestructionProfile profile, float q) where T : struct, IFxEmitter
    {
        float metre = Core.VehicleWorldScale.Range * 100f, height = profile.CapHeight * metre;
        float arrival = profile.FireballSeconds * .8f + profile.JetSeconds * .5f;
        Vector2 top = vent + rise * height;
        int roll = Math.Max(2, (int)((6f + 4f * profile.SmokeDarkness) * q));
        float invRoll = 1f / Math.Max(1, roll - 1);
        float capGirth = Math.Clamp(fireball / 120f, .7f, 1.8f);
        for (int i = 0; i < roll; i++)
        {
            float side = (i & 1) == 0 ? -1f : 1f, reach = .3f + .7f * (i * invRoll);
            s.Puff(FxEffect.SootSmoke, top + along * (side * fireball * .32f * reach) - rise * (fireball * .12f * reach * reach),
                along * (side * climb * (.42f + .52f * reach)) + rise * (climb * (.18f - .16f * reach)),
                (.9f + .6f * s.Next()) * capGirth, 1f, arrival + .1f * i);
        }
        int stem = Math.Max(1, (int)(4f * q));
        float invStem = 1f / stem;
        for (int i = 0; i < stem; i++)
            s.Puff(FxEffect.ExplosionSmoke, vent + rise * (height * (i + .5f) * invStem),
                rise * (climb * .25f) + along * (s.Signed() * 15f), .6f + .3f * s.Next(), .85f, arrival * .7f + .12f * i);
    }

    internal static float Final(FxEffect effect)
    {
        ref readonly FxRecipe recipe = ref FxCatalog.Get(effect);
        return MathF.Max(1f, recipe.RadiusAt(recipe.Radius, recipe.Life));
    }

    internal static void Intercept(IFxEmitter fx, Vector2 launcher, Vector2 meet, bool destroyed)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), meet);
        float q = s.Quality == 0 ? .5f : 1f;
        Vector2 path = meet - launcher;
        float length = path.Length();
        Basis2D shot = Basis2D.FromForward(length > .001f ? path / length : Vector2.UnitY, Vector2.UnitY);
        const float CounterFlight = .015f;

        s.Emit(FxEffect.ImpactFlash, launcher, Vector2.Zero, 0f, .9f, 1.4f);
        s.Puff(FxEffect.MuzzleSmoke, launcher, shot.X * 60f, .5f, .8f);
        s.Emit(FxEffect.FragStreak, launcher, shot.X * (length / CounterFlight), 0f, 1.25f, 1f);
        s.Emit(FxEffect.ExplosionFlash, meet, Vector2.Zero, 0f, .75f, 1.35f, CounterFlight);
        s.Emit(FxEffect.ShockRing, meet, Vector2.Zero, 0f, .72f, 1f, CounterFlight);

        int frags = Math.Max(3, (int)(14f * q));
        for (int i = 0; i < frags; i++)
        {
            float bell = s.Bell();
            s.Emit(FxEffect.FragStreak, meet, shot.Cone(bell * .65f) * ((1850f + s.Next() * 1450f) * (1.1f - .25f * MathF.Abs(bell))),
                0f, 1f, .92f, CounterFlight);
        }
        int sparks = Math.Max(2, (int)(8f * q));
        for (int i = 0; i < sparks; i++)
            s.Emit(FxEffect.ImpactSpark, meet, shot.Cone(s.Bell() * 1.4f) * (320f + s.Next() * 620f), 0f, .8f, 1f, CounterFlight);
        s.Puff(FxEffect.ExplosionSmoke, meet, shot.X * 40f, .6f, .8f, CounterFlight + .03f);

        if (!destroyed) return;
        Basis2D back = new(-shot.X, -shot.Y);
        int chunks = Math.Max(2, (int)(6f * q));
        for (int i = 0; i < chunks; i++)
            s.Emit(FxEffect.HotChunk, meet, back.Cone(s.Bell() * 1.2f) * (210f + s.Next() * 410f), 0f, .72f, 1f, CounterFlight);
        int debris = Math.Max(1, (int)(4f * q));
        for (int i = 0; i < debris; i++)
            s.Puff(FxEffect.Debris, meet, back.Cone(s.Bell() * 1.4f) * (155f + s.Next() * 310f), .8f, 1f, CounterFlight);
        s.Puff(FxEffect.SootSmoke, meet, Vector2.UnitY * 30f, .58f, .92f, CounterFlight + .05f);
    }

    internal static void Pop(IFxEmitter fx, Vector2 point, Vector2 up, float scale)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), point);
        float q = s.Quality == 0 ? .5f : 1f;
        Basis2D axis = Basis2D.FromForward(up, Vector2.UnitY);
        s.Emit(FxEffect.ImpactFlash, point, Vector2.Zero, 0f, 1.65f * scale, 1.85f);
        s.Emit(FxEffect.ExplosionFlash, point, Vector2.Zero, 0f, .92f * scale, 1.25f);
        s.Emit(FxEffect.ShockRing, point, Vector2.Zero, 0f, 1.12f * scale, .92f);
        s.Flash(FxEffect.FlameTongue, point, axis.X * ((420f + s.Next() * 380f) * scale), axis.Heading, 1.1f * scale, 1.2f);
        s.Puff(FxEffect.SootSmoke, point + axis.X * 20f, axis.At(160f, s.Signed() * 60f), .92f * scale, 1f, .05f);
        for (int i = 0; i < (int)(8f * q); i++)
            s.Emit(FxEffect.HotChunk, point, axis.Cone(s.Bell() * 1.2f) * (360f + s.Next() * 800f), 0f, .8f, 1f);
        for (int i = 0; i < (int)(6f * q); i++)
            s.Emit(FxEffect.FragStreak, point, axis.Cone(s.Bell() * 2.2f) * (500f + s.Next() * 900f), 0f, 1f, 1f);
    }

    internal static void SmokeLaunch(IFxEmitter fx, Vector2 point, float size)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), point);
        float q = s.Quality == 0 ? .5f : 1f;
        s.Emit(FxEffect.ImpactFlash, point, Vector2.Zero, 0f, .72f * size, 1.45f);
        s.Emit(FxEffect.ShockRing, point, Vector2.Zero, 0f, .92f * size, .82f);
        int jets = Math.Max(4, (int)(10f * q));
        Phasor fan = new(.18f + s.Next() * .1f, (MathHelper.Pi - .36f) / jets);
        for (int i = 0; i < jets; i++)
        {
            Vector2 direction = new(fan.Cos + s.Signed() * .08f, fan.Sin * .85f + .15f);
            s.Puff(FxEffect.SmokeJet, point + direction * 18f, direction * ((270f + s.Next() * 380f) * size),
                (.9f + s.Next() * .6f) * size, 1f, .008f * i + s.Next() * .04f);
            fan = fan.Advance();
        }
        int sparks = Math.Max(3, (int)(10f * q));
        for (int i = 0; i < sparks; i++)
            s.Emit(FxEffect.ImpactSpark, point, new Vector2(s.Signed(), .3f + s.Next()) * (250f + s.Next() * 500f), 0f, .9f, .9f);
        for (int side = -1; side <= 1; side += 2)
            s.Emit(FxEffect.DustSheet, point - Vector2.UnitY * 30f, new Vector2(side * (260f + s.Next() * 120f), 25f), 0f, 1.2f * size, 1f, .03f, Vector2.UnitY);
    }

    internal static void RocketLaunch(IFxEmitter fx, Vector2 muzzle, Vector2 direction, Vector2 carrier, float tubeLength, bool missile, bool cold = false)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), muzzle);
        float q = s.Quality == 0 ? .5f : 1f, size = missile ? 1.25f : .8f;
        Basis2D bore = Basis2D.FromForward(direction, -Vector2.UnitX);
        Vector2 tail = muzzle - bore.X * tubeLength;
        s.Flash(FxEffect.MuzzleFlash, muzzle + bore.X * 10f, carrier + bore.X * 40f, bore.Heading, .46f * size, 1.65f);
        if (!cold)
        {
            Basis2D back = new(-bore.X, -bore.Y);
            s.Emit(FxEffect.ImpactFlash, tail, carrier, 0f, .52f * size, 1.45f);
            int plumes = Math.Max(2, (int)(6f * q));
            for (int i = 0; i < plumes; i++)
            {
                float bell = s.Bell();
                s.Puff(FxEffect.SmokeJet, tail + back.X * (10f + i * 14f),
                    carrier + back.Cone(bell * .35f) * ((440f + s.Next() * 540f) * size * (1.12f - .3f * MathF.Abs(bell))),
                    (.7f + s.Next() * .5f) * size, .92f, .005f * i + s.Next() * .035f);
            }
        }
        int front = Math.Max(1, (int)(3f * q));
        for (int i = 0; i < front; i++)
            s.Puff(FxEffect.SmokeJet, muzzle + bore.X * 8f, carrier + bore.Cone(s.Bell() * .6f) * (120f + s.Next() * 160f),
                (.4f + s.Next() * .3f) * size, .62f, s.Next() * .03f);
    }

    internal static void RotorOutwash(IFxEmitter fx, Vector2 ground, Vector2 tangent, Vector2 normal, float reach, float speed, float lift,
        FxEffect sheet, FxEffect cloud, FxEffect chunk)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), ground);
        float q = QualityScale(s.Quality, .5f, .75f);
        int count = (int)MathF.Ceiling(3f * q * lift);
        for (int i = 0; i < count; i++)
        {
            float side = s.Next() < .5f ? -1f : 1f, r = reach * (.2f + .8f * s.Next());
            Vector2 outward = tangent * side;
            s.Puff(sheet, ground + outward * r + normal * 6f, outward * (speed * (.6f + .4f * s.Next())) + normal * (speed * .1f * s.Next()),
                (.8f + .6f * s.Next()) * (.6f + .6f * lift), .7f + .3f * lift, 0f, normal);
            if (s.Next() < .35f * lift)
                s.Puff(cloud, ground + outward * (reach * (.8f + .3f * s.Next())) + normal * 20f, normal * (speed * .22f) + outward * (speed * .25f),
                    (1f + .5f * s.Next()) * (.5f + lift), .8f);
            if (chunk != FxEffect.Count && s.Next() < .4f * lift)
                s.Puff(chunk, ground + outward * (r * .5f) + normal * 4f, outward * (speed * (.8f + .6f * s.Next())) + normal * (speed * (.3f + .4f * s.Next())),
                    .5f + .6f * s.Next(), 1f);
        }
    }

    internal static void TurbineExhaust(IFxEmitter fx, Vector2 exit, Vector2 direction, Vector2 inherited, float power, bool lightOff, float damage)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), exit);
        s.Emit(FxEffect.HeatHaze, exit + direction * 12f, inherited + direction * (160f + 340f * power), 0f, .5f + .6f * power, .5f + .5f * power);
        if (lightOff)
            s.Puff(FxEffect.SmokeJet, exit, inherited + direction * (220f + 160f * s.Next()) + Vector2.UnitY * 30f, .5f + .3f * s.Next(), .8f);
        if (damage > 0f && s.Next() < damage)
            s.Puff(damage > .6f ? FxEffect.SootSmoke : FxEffect.FireSmoke, exit, inherited + direction * (140f + 120f * power) + Vector2.UnitY * 40f,
                .25f + .35f * damage, .8f);
    }

    internal static void Leak(IFxEmitter fx, FxEffect spray, Vector2 point, Vector2 inherited, float severity)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), point);
        int drops = 1 + (int)(severity * 3f);
        for (int i = 0; i < drops; i++)
            s.Puff(spray, point + s.Disk() * 10f, inherited * .2f + new Vector2(s.Signed() * 60f, -40f - 80f * s.Next()),
                .6f + .6f * severity, .8f);
    }

    internal static void BladeJettison(IFxEmitter fx, Vector2 hub, float radius, Vector2 inherited)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), hub);
        s.Emit(FxEffect.ImpactFlash, hub, Vector2.Zero, 0f, 1.1f, 1.6f);
        s.Emit(FxEffect.ShockRing, hub, Vector2.Zero, 0f, .7f, .8f);
        Phasor ring = new(s.Signed() * .2f, MathHelper.TwoPi / 6f);
        for (int i = 0; i < 6; i++)
        {
            Vector2 radial = new(ring.Cos, ring.Sin * .35f);
            Vector2 tangential = new(-ring.Sin * .65f, ring.Cos * .22f);
            Vector2 throwDir = radial + tangential;
            s.Puff(FxEffect.Debris, hub + radial * (radius * .3f), inherited + throwDir * (900f + 500f * s.Next()) + Vector2.UnitY * 200f,
                1.6f + .6f * s.Next(), 1f);
            s.Puff(FxEffect.SmokeJet, hub, inherited * .5f + radial * 260f, .5f, .8f);
            ring = ring.Advance();
        }
    }

    internal static void SeatRocket(IFxEmitter fx, Vector2 seat, Vector2 inherited)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), seat);
        s.Emit(FxEffect.ImpactFlash, seat, Vector2.Zero, 0f, .82f, 1.65f);
        for (int i = 0; i < 5; i++)
        {
            s.Flash(FxEffect.FlameTongue, seat - Vector2.UnitY * (10f + i * 18f), inherited - Vector2.UnitY * (380f + 120f * s.Next()),
                -MathHelper.PiOver2, .52f, 1.32f, i * .03f);
            s.Puff(FxEffect.SmokeJet, seat - Vector2.UnitY * (20f + i * 30f),
                inherited * .3f - Vector2.UnitY * (160f + 80f * s.Next()) + Vector2.UnitX * (s.Signed() * 60f),
                .6f + .3f * s.Next(), .9f, i * .05f);
        }
    }

    internal static void MotorTrail(IFxEmitter fx, Vector2 from, Vector2 to, float size, float spacing, ref float carried)
    {
        Vector2 path = to - from;
        float length = path.Length();
        if (!(length > .01f) || !float.IsFinite(length) || !(spacing > 0f)) return;
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), from);
        Vector2 along = path * (1f / length), normal = Perp(along);
        float travelled = carried;
        while (travelled <= length)
        {
            float swirl = MathF.Sin(travelled * .09f) * (2.2f * size);
            Vector2 at = from + along * travelled + normal * (swirl + s.Bell() * 1.4f * size);
            s.Puff(FxEffect.SmokeJet, at, -along * (40f + s.Next() * 40f) + normal * (s.Signed() * 18f),
                (.45f + s.Next() * .2f) * size, .65f);
            travelled += spacing;
        }
        carried = travelled - length;
    }

    internal static void Weld(IFxEmitter fx, Vector2 point, bool heavy)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), point);
        float q = s.Quality == 0 ? .5f : 1f;
        s.Emit(FxEffect.ImpactFlash, point, Vector2.Zero, 0f, heavy ? .52f : .36f, 1.35f);
        int drops = Math.Max(3, (int)((heavy ? 9f : 14f) * q));
        for (int i = 0; i < drops; i++)
            s.Emit(FxEffect.MoltenDrop, point, new Vector2(s.Bell() * 240f, 120f + s.Next() * 380f), 0f, .6f + s.Next() * .5f, 1f);
        if (heavy)
        {
            int chips = Math.Max(1, (int)(5f * q));
            for (int i = 0; i < chips; i++)
                s.Puff(FxEffect.Debris, point, new Vector2(s.Signed() * 160f, 90f + s.Next() * 200f), .4f, 1f);
        }
        s.Puff(FxEffect.MgSmoke, point + Vector2.UnitY * 6f, new Vector2(s.Signed() * 14f, 40f), .8f, .7f);
    }

    internal static void TipVapor(IFxEmitter fx, Vector2 tip, Vector2 wake, float intensity)
    {
        if (!(intensity > 0f)) return;
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), tip);
        s.Puff(FxEffect.TipVapor, tip, wake * (.85f + .3f * s.Next()), .7f + .6f * intensity, .45f + .55f * intensity);
    }

    internal static void BladeClash(IFxEmitter fx, Vector2 at, Vector2 tipVelocity, Vector2 inherited, float severity)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), at);
        float q = QualityScale(s.Quality, .5f, .75f);
        int sparks = (int)MathF.Ceiling((8f + 16f * severity) * q);
        s.Emit(FxEffect.ImpactFlash, at, inherited, 0f, .52f + .6f * severity, 1.05f);
        for (int i = 0; i < sparks; i++)
        {
            Vector2 along = Rotate(tipVelocity, s.Bell() * .6f);
            s.Emit(FxEffect.ImpactSpark, at, inherited + along * (.3f + .5f * s.Next()), 0f, .6f + .6f * s.Next(), 1f);
        }
        int shards = (int)MathF.Ceiling((2f + 6f * severity) * q);
        for (int i = 0; i < shards; i++)
            s.Puff(FxEffect.BladeShard, at, inherited + tipVelocity * (.2f + .5f * s.Next()) + new Vector2(0f, 200f * s.Next()),
                .4f + .8f * s.Next() * severity, 1f);
        s.Puff(FxEffect.DustCloud, at, inherited * .5f, .25f + .3f * severity, .6f);
    }

    internal static void DecoyEject(IFxEmitter fx, Vector2 at, Vector2 velocity, bool flare)
    {
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), at);
        Basis2D dir = Basis2D.FromForward(velocity, Vector2.UnitY);
        s.Flash(FxEffect.MuzzleFlash, at, velocity * .2f, dir.Heading, .26f, .85f);
        s.Puff(FxEffect.MuzzleSmoke, at, velocity * .3f, .26f, .72f);
        if (flare) return;
        float q = QualityScale(s.Quality, .4f, .7f);
        int glints = Math.Max(8, (int)(40f * q));
        for (int i = 0; i < glints; i++)
            s.Emit(FxEffect.ChaffGlint, at, velocity * .6f + s.Disk() * 195f, 0f, .6f + .8f * s.Next(), .5f + .5f * s.Next(), .02f * s.Next());
    }

    internal static void ChaffCloud(IFxEmitter fx, Vector2 at, Vector2 velocity, float density, float radius)
    {
        if (!(density > 0f) || !(radius > 0f)) return;
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), at);
        s.Emit(FxEffect.ChaffGlint, at + s.Disk() * radius, velocity, 0f, .5f + .5f * s.Next(), MathF.Sqrt(density));
    }

    internal static void FlareBurn(IFxEmitter fx, Vector2 at, Vector2 velocity, float brightness)
    {
        if (!(brightness > 0f)) return;
        FxStream<DirectEmitter> s = new(new DirectEmitter(fx), at);
        s.Emit(FxEffect.FlareCore, at, velocity, 0f, .62f + .72f * brightness, MathF.Min(1.65f, .52f + brightness));
        s.Puff(FxEffect.FlareSmoke, at, velocity * .15f, .6f + .5f * brightness, .82f);
    }
}