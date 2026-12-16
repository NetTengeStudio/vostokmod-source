using System;
using System.Runtime.CompilerServices;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleAir
{
    internal const float StandardDensity = 1.225f, StandardTemperatureC = 15f, WaterDensity = 1000f;
    internal const float LiquidDensity = 100f;

    internal readonly float Density;
    internal readonly Vector2 Wind;
    internal readonly float SoundSpeed;

    internal VehicleAir(float density, Vector2 wind, float soundSpeed)
    { Density = density; Wind = wind; SoundSpeed = soundSpeed; }

    internal static float SoundSpeedReal(float temperatureC) => 20.0468f * MathF.Sqrt(MathF.Max(1f, temperatureC + 273.15f));

    internal static VehicleAir Standard => new(StandardDensity, default, SoundSpeedReal(StandardTemperatureC));

    internal static VehicleAir Water => new(WaterDensity, default, 1482f);

    internal bool Liquid => Density >= LiquidDensity;

    internal VehicleAir WithWind(Vector2 wind) => new(Density, wind, SoundSpeed);
    internal VehicleAir Calm() => new(Density, default, SoundSpeed);
    internal VehicleAir WithDensity(float density) => new(density, Wind, SoundSpeed);

    internal float DensityRatio => Density * (1f / StandardDensity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Mach(float flightSpeed, float speedScale) => flightSpeed / (speedScale * SoundSpeed);

    internal bool IsValid => float.IsFinite(Density) && Density >= 0f && Density <= 1200f && float.IsFinite(Wind.X) && float.IsFinite(Wind.Y) &&
        float.IsFinite(SoundSpeed) && SoundSpeed > 1f;
}

internal static class ProjectileAerodynamics
{
    private const float Step = .025f, Limit = 5f;
    private static readonly (float Mach, float Cd)[] G7 =
    [
        (0f, .1198f), (.5f, .1194f), (.6f, .1194f), (.7f, .1202f), (.75f, .1215f), (.8f, .1242f), (.85f, .1306f), (.9f, .1464f),
        (.925f, .1660f), (.95f, .2054f), (.975f, .2993f), (1f, .3803f), (1.025f, .4015f), (1.05f, .4043f), (1.1f, .4014f),
        (1.15f, .3955f), (1.2f, .3884f), (1.3f, .3732f), (1.4f, .3580f), (1.5f, .3440f), (1.6f, .3315f), (1.8f, .3117f),
        (2f, .2980f), (2.2f, .2864f), (2.4f, .2752f), (2.6f, .2643f), (2.8f, .2533f), (3f, .2424f), (3.4f, .2205f),
        (3.8f, .2017f), (4.2f, .1861f), (4.6f, .1730f), (5f, .1618f)
    ];

    private static readonly float[] Table = Build();

    private static float[] Build()
    {
        var table = new float[(int)(Limit / Step) + 2];
        int segment = 0;
        for (int i = 0; i < table.Length; i++)
        {
            float mach = MathF.Min(Limit, i * Step);
            while (segment < G7.Length - 2 && mach > G7[segment + 1].Mach) segment++;
            (float m0, float c0) = G7[segment];
            (float m1, float c1) = G7[segment + 1];
            table[i] = c0 + (c1 - c0) * Math.Clamp((mach - m0) / (m1 - m0), 0f, 1f);
        }
        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Cd(float mach)
    {
        if (!(mach > 0f)) return Table[0];
        float position = MathF.Min(mach, Limit) * (1f / Step);
        int index = (int)position;
        float t = position - index;
        return Table[index] + (Table[index + 1] - Table[index]) * t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Shape(float mach, float referenceMach) => Cd(mach) / Cd(referenceMach);

    internal static float ReferenceMach(float nominalMuzzleVelocity) => nominalMuzzleVelocity / VehicleAir.SoundSpeedReal(VehicleAir.StandardTemperatureC);
}
