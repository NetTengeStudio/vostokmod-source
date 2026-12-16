using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct RotorcraftTurbulence
{
    private const float BaseIntensity = .35f, WindShare = .12f, GroundBoost = 1.8f, BoundaryHeight = 60f, ScaleLength = 120f;
    internal Vector2 Gust;
    private uint seed;

    internal void Seed(uint value) => seed = value == 0 ? 0x9e3779b9u : value;

    internal void Step(float wind, float airspeed, float height, float dt)
    {
        if (!(dt > 0f)) return;
        float intensity = BaseIntensity + WindShare * MathF.Abs(wind);
        intensity *= 1f + GroundBoost * Math.Clamp(1f - height / BoundaryHeight, 0f, 1f);
        float correlation = MathF.Max(.4f, ScaleLength / MathF.Max(5f, airspeed + 5f));
        float decay = MathF.Exp(-dt / correlation);
        float drive = intensity * MathF.Sqrt(1f - decay * decay);
        Gust.X = Gust.X * decay + drive * Normal();
        Gust.Y = Gust.Y * decay + drive * .6f * Normal();
    }

    private float Normal()
    {
        float a = Next(), b = Next(), c = Next(), d = Next();
        return (a + b + c + d - 2f) * 1.7320508f;
    }

    private float Next()
    {
        seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
        return (seed & 0xffffff) / (float)0x1000000;
    }
}
