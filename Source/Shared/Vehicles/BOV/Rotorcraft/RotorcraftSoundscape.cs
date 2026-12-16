using System;

namespace Vostok.Vehicles.Rotorcraft;

internal enum RotorLayer : byte
{
    Rotor, Slap, RotorFar, RotorDistant, RotorCockpit, TurbineIdle, TurbineLow, TurbineFull, TurbineIdleInterior, TurbineLowInterior,
    TurbineFullInterior, Gearbox, Auxiliary, Wind, WindFast, Vibration, Buffet, RotorDamage, TurbineDamage, SecondIdle, SecondLow, SecondFull, SecondIdleInterior, SecondLowInterior, SecondFullInterior, SecondDamage, Count
}

internal struct SoundscapeInput
{
    internal float RotorShare { get; set; }
    internal float GasGenerator { get; set; }
    internal float Running { get; set; }
    internal float Auxiliary { get; set; }
    internal float ThrustShare { get; set; }
    internal float Airspeed { get; set; }
    internal float Descent { get; set; }
    internal float VortexRing { get; set; }
    internal float Stall { get; set; }
    internal float Blade { get; set; }
    internal float Imbalance { get; set; }
    internal float Buffet { get; set; }
    internal float RotorHealth { get; set; }
    internal float EngineHealth { get; set; }
    internal float RealDistance { get; set; }
    internal float Interior { get; set; }
    internal float IdleGasGenerator { get; set; }
    internal float Blades { get; set; }
    internal float SecondGasGenerator { get; set; }
    internal float SecondRunning { get; set; }
    internal float SecondEngineHealth { get; set; }
}

internal static class RotorcraftSoundscape
{
    internal const int Layers = (int)RotorLayer.Count;
    internal const float MinimumRate = .25f, MaximumRate = 4f;
    private const float NearEnd = 250f, FarStart = 180f, FarEnd = 1100f, DistantStart = 800f, SoundSpeed = 343f;

    internal static bool Interior(RotorLayer layer) => layer is RotorLayer.RotorCockpit or RotorLayer.TurbineIdleInterior or RotorLayer.TurbineLowInterior or
        RotorLayer.TurbineFullInterior or RotorLayer.Vibration or RotorLayer.SecondIdleInterior or RotorLayer.SecondLowInterior or RotorLayer.SecondFullInterior;

    internal static float Range(RotorLayer layer) => layer switch
    {
        RotorLayer.RotorDistant => 45000f,
        RotorLayer.RotorFar => 22000f,
        RotorLayer.Rotor or RotorLayer.Slap or RotorLayer.TurbineFull or RotorLayer.SecondFull => 9000f,
        _ => 5500f
    };

    internal static float BladeVortexInteraction(float descent, float airspeed) =>
        Smooth((descent - .8f) / 3f) * Smooth(airspeed / 15f) * (1f - Smooth((airspeed - 40f) / 25f));

    internal static float Doppler(float sourceRadialSpeed, float listenerRadialSpeed = 0f)
    {
        if (!float.IsFinite(sourceRadialSpeed) || !float.IsFinite(listenerRadialSpeed)) return 1f;
        float source = Math.Clamp(sourceRadialSpeed, -150f, 150f), listener = Math.Clamp(listenerRadialSpeed, -150f, 150f);
        return (SoundSpeed - listener) / (SoundSpeed - source);
    }

    internal static float Playback(float pitch, float doppler, ref float gain)
    {
        float rate = pitch * doppler;
        gain *= Smooth((rate - MinimumRate) / MinimumRate);
        return Math.Clamp(rate, MinimumRate, MaximumRate);
    }

    internal static void Mix(in SoundscapeInput s, Span<float> gain, Span<float> pitch)
    {
        float rotor = Math.Clamp(s.RotorShare, 0f, 1.3f), rotor3 = rotor * rotor * rotor * Math.Clamp(s.Blades, 0f, 1f);
        float interior = Math.Clamp(s.Interior, 0f, 1f), exterior = 1f - interior * .35f;
        float near = 1f - Smooth((s.RealDistance - NearEnd * .4f) / (NearEnd * .6f));
        float far = Smooth((s.RealDistance - FarStart) / 150f) * (1f - Smooth((s.RealDistance - FarEnd) / 400f));
        float distant = Smooth((s.RealDistance - DistantStart) / 600f);
        float loading = .55f + .45f * Math.Clamp(s.ThrustShare, 0f, 1.6f);
        float slap = BladeVortexInteraction(s.Descent, s.Airspeed) + s.Stall * .6f + s.VortexRing * .5f;
        float rotorPitch = rotor;
        Set(gain, pitch, RotorLayer.Rotor, rotor3 * loading * near * exterior, rotorPitch);
        Set(gain, pitch, RotorLayer.Slap, rotor3 * (.3f + slap) * near * exterior, rotorPitch);
        Set(gain, pitch, RotorLayer.RotorFar, rotor3 * loading * far, rotorPitch);
        Set(gain, pitch, RotorLayer.RotorDistant, rotor3 * loading * distant, rotorPitch);
        Set(gain, pitch, RotorLayer.RotorCockpit, rotor3 * loading * interior, rotorPitch);
        Turbine(s.GasGenerator, s.Running, s.EngineHealth, s.IdleGasGenerator, near, far, interior, exterior, false, gain, pitch);
        Turbine(s.SecondGasGenerator, s.SecondRunning, s.SecondEngineHealth, s.IdleGasGenerator, near, far, interior, exterior, true, gain, pitch);
        Set(gain, pitch, RotorLayer.Gearbox, rotor * rotor * (.25f + .75f * interior) * (near + interior), rotor);
        Set(gain, pitch, RotorLayer.Auxiliary, Math.Clamp(s.Auxiliary, 0f, 1f) * (near + interior) * .7f, .6f + .4f * Math.Clamp(s.Auxiliary, 0f, 1f));
        float wind = Smooth((s.Airspeed - 8f) / 40f), fast = Smooth((s.Airspeed - 45f) / 35f);
        Set(gain, pitch, RotorLayer.Wind, wind * (1f - fast) * (.3f + .7f * interior), .85f + .25f * wind);
        Set(gain, pitch, RotorLayer.WindFast, fast * (.3f + .7f * interior), .9f + .2f * fast);
        Set(gain, pitch, RotorLayer.Vibration, Math.Clamp(s.Blade * .35f + s.Imbalance * .5f, 0f, 1f) * interior, rotor);
        Set(gain, pitch, RotorLayer.Buffet, Math.Clamp(s.Buffet, 0f, 1f) * (.35f + .65f * interior), 1f);
        Set(gain, pitch, RotorLayer.RotorDamage, (1f - Math.Clamp(s.RotorHealth, 0f, 1f)) * rotor * rotor * Math.Clamp(s.Blades, 0f, 1f) * (near + interior * .6f), rotorPitch);

    }

    private static void Turbine(float generator, float active, float health, float idleGenerator, float near, float far,
        float interior, float exterior, bool second, Span<float> gain, Span<float> pitch)
    {
        float idle = Math.Clamp(idleGenerator, .3f, .95f), n = Math.Clamp((generator - idle) / (1f - idle), 0f, 1.1f);
        float spin = Math.Clamp(generator / idle, 0f, 1f);
        float wIdle = (1f - Smooth(n / .45f)) * spin, wLow = Smooth(n / .45f) * (1f - Smooth((n - .55f) / .35f)), wFull = Smooth((n - .55f) / .35f);
        float running = Math.Clamp(active, 0f, 1f) * .5f;
        float turbinePitch = MathF.Min(.55f + .3375f * generator / idle, 1.25f);
        int first = (int)(second ? RotorLayer.SecondIdle : RotorLayer.TurbineIdle);
        Set(gain, pitch, (RotorLayer)first, wIdle * running * near * exterior * .8f, MathF.Min(generator / idle, 1.15f));
        Set(gain, pitch, (RotorLayer)(first + 1), wLow * running * near * exterior, turbinePitch);
        Set(gain, pitch, (RotorLayer)(first + 2), wFull * running * (near + far * .5f) * exterior, Math.Clamp(.85f + .2f * n, .8f, 1.12f));
        Set(gain, pitch, (RotorLayer)(first + 3), wIdle * running * interior * .8f, MathF.Min(generator / idle, 1.15f));
        Set(gain, pitch, (RotorLayer)(first + 4), wLow * running * interior, turbinePitch);
        Set(gain, pitch, (RotorLayer)(first + 5), wFull * running * interior, Math.Clamp(.85f + .2f * n, .8f, 1.12f));
        Set(gain, pitch, second ? RotorLayer.SecondDamage : RotorLayer.TurbineDamage,
            (1f - Math.Clamp(health, 0f, 1f)) * running * (near + interior * .6f), turbinePitch);
    }

    private static void Set(Span<float> gain, Span<float> pitch, RotorLayer layer, float value, float frequency)
    {
        gain[(int)layer] = float.IsFinite(value) ? Math.Clamp(value, 0f, 1.5f) : 0f;
        pitch[(int)layer] = float.IsFinite(frequency) ? frequency : 1f;
    }

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
