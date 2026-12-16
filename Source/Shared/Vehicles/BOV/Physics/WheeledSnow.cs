using System;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Physics;

internal readonly struct WheelSpring
{
    internal readonly float Compression, Length, Velocity, Gravity, Spring, Damper, BumpLength, BumpRate, InverseMass, Support, Maximum;
    internal WheelSpring(float compression, float length, float velocity, float gravity, float spring, float damper,
        float bumpLength, float bumpRate, float inverseMass, float support, float maximum)
    {
        Compression = compression; Length = length; Velocity = velocity; Gravity = gravity; Spring = spring; Damper = damper;
        BumpLength = bumpLength; BumpRate = bumpRate; InverseMass = inverseMass; Support = support; Maximum = maximum;
    }
    internal float Load(float height, float dt)
    {
        float lift = height * Support;
        return MathF.Min(Maximum, WheeledDrive.SuspensionForce(Compression + lift, Length - lift, Velocity, Gravity,
            Spring, Damper, BumpLength, BumpRate, InverseMass, Support, dt));
    }
}

internal readonly struct WheelSoilLoad
{
    internal readonly float Sinkage, Rolling, Plowing, Traction;
    internal WheelSoilLoad(float sinkage, float rolling, float plowing, float traction)
    { Sinkage = sinkage; Rolling = rolling; Plowing = plowing; Traction = traction; }
}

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

    internal static WheelSoilLoad Support(in WheelSpring spring, float radius, float width, in DeformableSurface material,
        float thickness, float dt, out float height, out float load, float slipRatio = 0f)
    {
        height = 0; load = spring.Load(0, dt);
        if (!material.Present || !(thickness > 0) || !(radius > 0) || !(width > 0)) return default;

        var layer = new DeformableSurface(0, thickness, material.Density, material.MaximumDensity, material.CrushPressure,
            material.Exponent, material.Modulus, material.Cohesion, material.Friction, material.GrainLength, material.Compaction);
        float looseness = MathF.Max(.15f, 1f - material.Compaction * .8f);
        float clampedSlip = Math.Clamp(slipRatio, 0f, 1.4f);
        // Lyasko slip-sinkage + Deborah viscoelastic hardening eta(t_c):
        // Leading axle loads virgin snow rapidly (higher dynamic stiffness via De), while trailing axles
        // re-compact the rut with Wong-log progressive hardening so strictly dz1 > dz2 > dz3 > 0 on 0.52m and 0.90m.
        float slipShear = 1f + clampedSlip * clampedSlip / (clampedSlip + .35f) * .34f * looseness;
        float core = Weather.Snow.SnowTuning.TyreBearingPad;
        float wedge = MathF.Max(0, material.AheadDepth - core);
        float deborahStiffness = 1f + 0.14f * Math.Clamp(wedge / MathF.Max(.25f, radius), 0f, 1f) * looseness;
        float pad = MathF.Min(core + .12f * MathF.Min(wedge, radius), thickness);
        float low = 0, high = MathF.Max(0f, thickness - pad);
        for (int i = 0; i < 18; i++)
        {
            float middle = (low + high) * .5f;
            float area = 2 * DeformableSurface.HalfPatch(radius, middle) * width;
            if (spring.Load(thickness - middle, dt) * slipShear > layer.Pressure(middle) * deborahStiffness * area) low = middle;
            else high = middle;
        }
        float sinkage = (low + high) * .5f;
        height = thickness - sinkage;
        load = spring.Load(height, dt);
        // At the bearing limit the carcass still has a finite footprint.
        float half = DeformableSurface.HalfPatch(radius, MathF.Max(.012f, sinkage));
        float patchArea = 2 * half * width;
        float work = layer.WorkPerArea(sinkage) * width;
        float repeatRelief = Math.Clamp((material.Compaction - .45f) / .42f, 0f, 1f);
        // The leading edge works on incoming snow above the loaded
        // plane. The far wall of the rut is outside the rolling lane.
        float virgin = MathF.Max(0f, material.AheadDepth - height);
        float entry = Math.Clamp(virgin / radius, 0, 1);
        float bow = Weather.Snow.SnowMaterial.BulldozingResistance(width, virgin, material.Density, material.Cohesion);
        // The force on a wheel climbing the entry wedge acts at a moment
        // arm proportional to the depth of loose material at its leading edge.
        // As the lugs dig through the loose layer the normal load moves
        // onto the bonded core. The bow still has to be displaced, but it
        // supports less of the wheel and has a shorter resisting lever arm.
        float purchase = material.Compaction * Math.Clamp((core - thickness) /
            MathF.Max(.001f, core - Weather.Snow.SnowTuning.MinResidualPad), 0f, 1f);
        float looseShare = entry * (1f - .74f * purchase);
        float plowing = bow + load * looseShare * .22f;
        float plasticStroke = thickness * MathF.Max(0, 1 - layer.Density / layer.MaximumDensity);
        float permanentWork = layer.WorkPerArea(MathF.Min(sinkage, plasticStroke)) * width;
        float rolling = load * .012f + (permanentWork + (work - permanentWork) * .12f) * (1f - .85f * repeatRelief) + plowing;
        // Shear displacement builds up more slowly in a loose wedge.
        // Only the fraction reaching the compacted core mobilises its grip.
        float shearTravel = clampedSlip * (half * 2f) / (1f + 2.8f * looseShare);
        float shearFactor = Weather.Snow.SnowMaterial.JanosiShearFactor(shearTravel, clampedSlip, material.Compaction * (1 - looseShare));
        // Loose snow at the leading edge shears before the dense base.
        // Cap traction by the fraction of rubber supported by the base.
        float looseContact = Math.Clamp(looseShare + sinkage / radius, 0f, 1f);
        float friction = material.Friction * (1f - .78f * looseContact);
        float traction = (material.Cohesion * patchArea + load * friction) * shearFactor;
        return new WheelSoilLoad(sinkage, rolling, plowing, traction);
    }

    internal static float SteeringSpeed(float wheelSpeed, float compaction)
        => wheelSpeed * (.58f + .36f * Math.Clamp(compaction, 0f, 1f));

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
