using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class ParachuteMath
{
    internal const float DragArea = 32f, AirDensity = 1.225f, OpeningDelay = 1.2f, InflationSeconds = 1.4f, ExtractionSpeed = 22f, Gravity = 9.81f;

    internal static float Inflation(float age) => Math.Clamp((age - OpeningDelay) / InflationSeconds, 0f, 1f);

    internal static void Step(ref Vector2 velocity, float age, float mass, float dt)
    {
        float open = Inflation(age);
        if (open <= 0f || !(mass > 0f) || !(dt > 0f)) return;
        float k = .5f * AirDensity * DragArea * open * open / mass;
        float speed = velocity.Length();
        if (speed < 1e-4f) return;
        velocity /= 1f + k * speed * dt;
    }

    internal static float TerminalSpeed(float mass) => MathF.Sqrt(2f * mass * Gravity / (AirDensity * DragArea));
}
