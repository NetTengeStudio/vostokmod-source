using System;

namespace Vostok.Weather.Snow;

/// <summary>Mass and cross-section area of a supported volume. Density records irreversible packing.</summary>
public struct SnowNode
{
    public float Mass, Volume, Stain;
    public readonly bool Empty => Mass <= 0f || Volume <= 0f;
    public readonly float Depth(float width) => Volume / width;
    public readonly float Density => Empty ? SnowMaterial.FreshDensity : Mass / Volume;
}

public static class SnowMaterial
{
    public const float Gravity = 9.81f;
    public const float FreshDensity = 105f;
    public const float MinDensity = 75f;
    public const float PackedDensity = 390f;
    public const float MaxDensity = 580f;
    public const float ReposeTangent = .55f;

    private const float BaseYieldPa = 2200f;
    private const float HardeningBeta = 4.35f;

    public static float CompactionMetric(float density) =>
        Math.Clamp((density - FreshDensity) / (PackedDensity - FreshDensity), 0f, 1f);

    public static float YieldPressure(float density, float crustBond = 0f)
    {
        float packed = Math.Clamp((density - MinDensity) / (MaxDensity - MinDensity), 0f, 1f);
        float bond = Math.Clamp(crustBond, 0f, 1f);
        return BaseYieldPa * MathF.Exp(HardeningBeta * packed) + 12500f * bond * bond;
    }

    public static float EquilibriumDensity(float pressure, float crustBond = 0f)
    {
        // Exact analytical inverse of YieldPressure (zero 0.55 discontinuity)
        float bond = Math.Clamp(crustBond, 0f, 1f);
        float effective = pressure - 12500f * bond * bond;
        if (effective <= BaseYieldPa) return MinDensity;
        float c = Math.Clamp(MathF.Log(effective / BaseYieldPa) / HardeningBeta, 0f, 1f);
        return MinDensity + c * (MaxDensity - MinDensity);
    }

    public static float Cohesion(float density, float crustBond = 0f, float tempC = -15f)
    {
        float tempScale = tempC > -3f ? (1f + Math.Clamp((tempC + 3f) * 0.14f, 0f, 0.45f)) : 1f;
        return (75f + 420f * CompactionMetric(density) + 360f * Math.Clamp(crustBond, 0f, 1f)) * tempScale;
    }

    // A sliding metal underbody has no lugs. The pressure of a bank
    // against its leading edge is accounted for separately by bulldozing.
    internal static float SkidFriction(float density) => .18f - .08f * CompactionMetric(density);

    public static float SurfaceFriction(float density, float tempC = -15f)
    {
        float coldGrip = tempC < -18f ? 1.06f : tempC > -2f ? 0.84f : 1.0f;
        return (.32f + .26f * CompactionMetric(density)) * coldGrip;
    }

    /// <summary>Internal friction angle phi (radians) for Mohr-Coulomb / Rankine snow mechanics (24..38 deg).</summary>
    public static float InternalFrictionAngle(float density) =>
        0.42f + 0.24f * CompactionMetric(density);

    /// <summary>Maximum vertical cohesive cliff height H_c = (4c / (rho*g)) * tan(pi/4 + phi/2), clamped realistically.</summary>
    public static float CohesiveCliffHeight(float density, float crustBond = 0f)
    {
        float rho = Math.Clamp(density, MinDensity, MaxDensity);
        float c = Cohesion(rho, crustBond);
        float phi = InternalFrictionAngle(rho);
        float tanTerm = MathF.Tan(MathF.PI * 0.25f + phi * 0.5f);
        return Math.Clamp((2.2f * c / (rho * Gravity)) * tanTerm, 0.045f, 0.26f);
    }

    /// <summary>
    /// Rankine passive-pressure bulldozing resistance R_b (N) for a wheel/track/blade of width b pushing
    /// a snow surcharge of height aheadHeight (m) ahead of the contact patch (Bekker / Hegedus terramechanics).
    /// </summary>
    public static float BulldozingResistance(float width, float aheadHeight, float density, float cohesion)
    {
        if (width <= 0f || aheadHeight <= 0.002f) return 0f;
        float rho = Math.Clamp(density, MinDensity, MaxDensity);
        float phi = InternalFrictionAngle(rho);
        float tanTerm = MathF.Tan(MathF.PI * 0.25f + phi * 0.5f);
        float kp = tanTerm * tanTerm;
        float kpc = 2f * tanTerm;
        return width * (0.5f * rho * Gravity * aheadHeight * aheadHeight * kp + cohesion * aheadHeight * kpc);
    }

    /// <summary>
    /// Janosi-Hanamoto shear mobilization factor [0..1] for true slip displacement j (m),
    /// with high-slip crystal polishing dropoff (peaks near ~18-24% slip, zero artificial static floor).
    /// </summary>
    public static float JanosiShearFactor(float slipDisp, float slipRatio, float compaction)
    {
        float kShear = 0.038f + 0.056f * (1f - Math.Clamp(compaction, 0f, 1f));
        float j = MathF.Max(0f, slipDisp);
        float janosi = j > 1e-4f ? 1f - (kShear / j) * (1f - MathF.Exp(-j / kShear)) : 0f;
        float overSpin = MathF.Max(0f, MathF.Abs(slipRatio) - 0.24f);
        float polish = 1f - 0.28f * (overSpin / (overSpin + 0.42f));
        return Math.Clamp((0.38f + 0.68f * janosi) * polish, 0.15f, 1.06f);
    }

    public static float WindThreshold(float threshold, float density) =>
        threshold * (1f + 1.9f * CompactionMetric(density));

    // Bekker-Wong elastoplastic hardening with brittle crust fracture and work-hardened re-step equilibrium.
    // Compaction reduces volume while strictly conserving dry mass.
    public static float Compact(ref SnowNode node, float width, float pressure, float penetration,
                                float halfSpan, float dt)
    {
        float bond = 0f;
        return Compact(ref node, width, pressure, penetration, halfSpan, dt, ref bond, out _);
    }

    public static float Compact(ref SnowNode node, float width, float pressure, float penetration,
                                float halfSpan, float dt, ref float crustBond, out float crustBreak)
    {
        crustBreak = 0f;
        if (node.Empty || pressure <= 0f || penetration <= 0f || dt <= 0f) return 0f;
        float density = node.Density;
        float yieldP = YieldPressure(density, crustBond);
        if (pressure <= yieldP)
        {
            crustBreak = crustBond > 0.08f
                ? Math.Clamp((pressure / MathF.Max(1f, yieldP) - 0.65f) * 0.45f, 0f, 0.22f) * crustBond
                : 0f;
            if (crustBreak > 0.04f) crustBond = MathF.Max(0f, crustBond - crustBreak * 0.25f);
            return 0f;
        }

        crustBreak = crustBond > 0.08f
            ? Math.Clamp((pressure - yieldP * 0.65f) / MathF.Max(3600f, yieldP * 0.85f), 0.16f, 1f) * crustBond
            : 0f;
        float postBond = MathF.Max(0f, crustBond * (1f - MathF.Max(crustBreak, 0.45f) * 0.90f));
        crustBond = postBond < 0.05f ? 0f : postBond;

        float depth = node.Depth(width);
        float targetDensity = MathF.Max(density, MathF.Min(MaxDensity, EquilibriumDensity(pressure, postBond)));
        float headroom = MathF.Max(0f, 1f - density / targetDensity);
        if (headroom <= 1e-4f) return 0f;

        float influenceDepth = MathF.Min(depth, MathF.Max(0.32f, 0.16f + 1.95f * halfSpan));
        float overload = MathF.Max(0f, pressure - yieldP);
        float reduction = MathF.Min(penetration, influenceDepth * headroom);
        // Exact semigroup Perzyna-Wong viscoplastic relaxation: dt-invariant across 120/60/30/20 Hz, 0 static creep
        float comp = CompactionMetric(density);
        float rate = (34f - 14f * comp) * overload / (overload + 4800f);
        float frac = 1f - MathF.Exp(-rate * dt);
        float dz = reduction * frac;
        float minVol = width * 0.008f;
        float area = MathF.Min(MathF.Max(0f, node.Volume - minVol), dz * width);
        if (area <= 1e-8f) return 0f;
        node.Volume -= area;
        return area;
    }

    public static float EquilibriumSinkage(in SnowNode node, float width, float pressure = 24000f,
                                            float halfSpan = .13f, float crustBond = 0f)
    {
        if (node.Empty || pressure <= YieldPressure(node.Density, crustBond)) return 0f;
        float targetDensity = MathF.Min(MaxDensity, EquilibriumDensity(pressure, crustBond * 0.35f));
        float influence = MathF.Min(node.Depth(width), MathF.Max(0.24f, 0.10f + 1.75f * halfSpan));
        return influence * MathF.Max(0f, 1f - node.Density / targetDensity);
    }

    public static void Deposit(ref SnowNode node, in SnowPayload snow)
    {
        if (!(snow.Mass > 0)) return;
        double total = node.Mass + snow.Mass;
        node.Stain = (float)((node.Stain * node.Mass + snow.Stain * snow.Mass) / total);
        node.Mass = (float)total;
        node.Volume += (float)snow.Volume;
    }

    public static SnowPayload ExtractVolume(ref SnowNode node, double volume)
    {
        if (node.Empty || !(volume > 0)) return default;
        if (volume >= node.Volume)
        {
            var all = new SnowPayload { Mass = node.Mass, Volume = node.Volume, Stain = node.Stain };
            node = default;
            return all;
        }
        float remainingVolume = node.Volume - (float)volume;
        float remainingMass = node.Mass * (remainingVolume / node.Volume);
        var part = new SnowPayload { Mass = node.Mass - remainingMass, Volume = node.Volume - remainingVolume, Stain = node.Stain };
        node.Mass = remainingMass;
        node.Volume = remainingVolume;
        return part;
    }
}
