using System;

namespace Vostok.Vehicles.Physics;

internal static class WheeledSnow
{
    internal const int Axles = 3;
    internal const float MaximumDepth = .945f, DepthStep = .015f;

    internal static float SlipRatio(float rimSpeed, float groundSpeed)
    {
        // Signed in the wheel tangent basis. Regularize below walking speed.
        float scale = MathF.Max(.45f, MathF.Max(MathF.Abs(rimSpeed), MathF.Abs(groundSpeed)));
        return Math.Clamp((rimSpeed - groundSpeed) / scale, -1f, 1f);
    }

    // The 6x6 uses three of eight suspension bytes. The high 40 bits carry
    // three (signed slip 6, tread load 7) samples and a presence bit. The
    // existing sequence, delta and late-join heartbeat cover the entire word.
    internal static ulong PackTread(ulong suspension, int axle, float slip, float load)
    {
        if ((uint)axle >= Axles) throw new ArgumentOutOfRangeException(nameof(axle));
        int shift = 24 + 13 * axle;
        ulong bits = Quantize(slip * 31f + 31f, 62) | (Quantize(load * 127f, 127) << 6);
        return (suspension & ~(8191UL << shift)) | (bits << shift) | (1UL << 63);
    }

    internal static bool UnpackTread(ulong suspension, int axle, out float slip, out float load)
    {
        slip = load = 0f;
        if ((suspension >> 63) == 0 || (uint)axle >= Axles) return false;
        int bits = (int)(suspension >> (24 + 13 * axle));
        slip = (Math.Min(62, bits & 63) - 31) / 31f;
        load = ((bits >> 6) & 127) / 127f;
        return true;
    }

    internal static ulong Pack(ulong packed, int axle, float depth, float compaction, float loadFraction)
    {
        if ((uint)axle >= Axles) throw new ArgumentOutOfRangeException(nameof(axle));
        uint d = depth > .003f ? Math.Max(1u, Quantize(depth / DepthStep, 63)) : 0u;
        uint c = Quantize(compaction * 15f, 15), n = Quantize(loadFraction * 63f, 63);
        ulong bits = d | (c << 6) | (n << 10);
        int shift = axle * 16;
        return (packed & ~(0xffffUL << shift)) | (bits << shift);
    }

    internal static void Unpack(ulong packed, int axle, out float depth, out float compaction, out float loadFraction)
    {
        uint bits = (uint)(packed >> (axle * 16));
        depth = (bits & 63) * DepthStep; compaction = ((bits >> 6) & 15) / 15f; loadFraction = ((bits >> 10) & 63) / 63f;
    }

    private static uint Quantize(float value, uint maximum) => float.IsFinite(value) ? (uint)Math.Clamp(MathF.Round(value), 0, maximum) : 0;
}
