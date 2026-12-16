using System;

namespace Vostok.Vehicles.Core;

internal readonly struct DeformableSurface
{
    internal readonly float Bottom, Top, Density, MaximumDensity, CrushPressure, Exponent, Modulus, Cohesion, Friction, GrainLength, Compaction, AheadDepth;
    internal float Depth => MathF.Max(0, Top - Bottom);
    internal bool Present => Depth > 0 && Density > 0 && MaximumDensity > 0 && CrushPressure > 0 && Exponent > 1 && Modulus > 0 && GrainLength > 0;

    internal DeformableSurface(float bottom, float top, float density, float maximumDensity, float crushPressure,
        float exponent, float modulus, float cohesion, float friction, float grainLength, float compaction, float aheadDepth = 0f)
    {
        Bottom = bottom; Top = top; Density = density; MaximumDensity = maximumDensity; CrushPressure = crushPressure;
        Exponent = exponent; Modulus = modulus; Cohesion = cohesion; Friction = friction; GrainLength = grainLength;
        Compaction = compaction; AheadDepth = aheadDepth;
    }

    internal float Pressure(float sinkage)
    {
        float depth = Depth;
        float compression = MathF.Max(1, depth / MathF.Max(depth - sinkage, depth * .0001f));
        float plasticLimit = MathF.Max(1, MaximumDensity / Density);
        float plastic = MathF.Min(compression, plasticLimit);
        float power = Exponent == 3 ? plastic * plastic * plastic : MathF.Pow(plastic, Exponent);
        return CrushPressure * power + Modulus * MathF.Max(0, MathF.Log(compression / plasticLimit));
    }

    internal float WorkPerArea(float sinkage)
    {
        float depth = Depth;
        if (!(depth > 0f)) return 0f;
        float eps = MathF.Max(1e-4f, 1f - Density / MaximumDensity);
        float plasticStroke = depth * eps;
        float stroke = Math.Clamp(sinkage, 0f, depth * .992f);
        float plastic = MathF.Min(stroke, plasticStroke);
        float denom = MathF.Max(depth - plastic, depth * MathF.Max(.008f, eps * .05f));
        float ratio = depth / denom;
        float power = Exponent == 3 ? ratio * ratio : MathF.Pow(ratio, Exponent - 1);
        float work = CrushPressure * depth * (power - 1) / (Exponent - 1);
        if (stroke <= plasticStroke) return work;
        float floor = depth * .008f;
        float remaining = MathF.Max(depth - stroke, floor), atLimit = MathF.Max(depth - plasticStroke, floor);
        float limitPower = Exponent == 3 ? ratio * ratio * ratio : MathF.Pow(ratio, Exponent);
        return work + CrushPressure * limitPower * (stroke - plasticStroke) +
            Modulus * (remaining * MathF.Log(remaining / atLimit) - remaining + atLimit);
    }

    internal float Load(float radius, float width, float sinkage) => 2 * width * HalfPatch(radius, sinkage) * Pressure(sinkage);

    internal float Sinkage(float radius, float width, float load, out float compliance)
    {
        compliance = 0;
        if (!Present || !(load > 0) || !(radius > 0) || !(width > 0)) return 0;
        float low = 0, high = Depth * .9999f;
        for (int i = 0; i < 18; i++)
        {
            float mid = (low + high) * .5f;
            if (Load(radius, width, mid) < load) low = mid; else high = mid;
        }
        float sink = (low + high) * .5f, half = HalfPatch(radius, sink), pressure = Pressure(sink);
        float stroke = Depth * MathF.Max(0, 1 - Density / MaximumDensity);
        float slope = sink <= stroke ? Exponent * pressure / (Depth - sink) : Modulus / (Depth - sink);
        float edgeSlope = sink < radius && half > 0 ? (radius - sink) / half : 0;
        float derivative = 2 * width * (edgeSlope * pressure + half * slope);
        compliance = derivative > 0 ? 1 / derivative : 0;
        return sink;
    }

    internal float RollingForce(float width, float sinkage)
    {
        float root = MathF.Sqrt(1 + Friction * Friction) + Friction;
        return width * (WorkPerArea(sinkage) + Density * 9.81f * sinkage * sinkage * root * root * .5f + 2 * Cohesion * root * sinkage);
    }

    internal static float HalfPatch(float radius, float sinkage)
    {
        float stroke = Math.Clamp(sinkage, 0, radius);
        return MathF.Sqrt(MathF.Max(0, stroke * (2 * radius - stroke)));
    }
}
