using System;

namespace Vostok.Weather.Snow;

internal readonly struct SnowStrata
{
    internal readonly double PowderMass, CrustMass, BaseMass;
    internal readonly float Powder, Shell, Base, Density, LaneDensity, Bond, Wet, Packing;

    internal SnowStrata(float arc, float back, float tread, double mass, double packed, float crust, float film, float active)
    {
        if (!(arc > 0 && back > 0 && mass > 0)) return;
        float depth = .5f * (back + tread);
        Density = Math.Clamp((float)(mass / (arc * depth)), SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
        Bond = Math.Clamp(crust, 0, 1);
        Wet = Math.Clamp(film, 0, 1);
        CrustMass = Math.Min(.32 * mass, arc * .024 * 470) * Bond;
        double powder = Math.Max(0, mass - packed);
        PowderMass = Math.Max(0, powder - CrustMass);
        BaseMass = Math.Max(0, mass - CrustMass - PowderMass);
        double porous = Math.Max(0, depth - mass / (SnowMaterial.MaxDensity * arc));
        double pores = PowderMass + .067 * CrustMass + .205 * BaseMass;
        double share = pores > 0 ? porous / pores : 0;
        double solid = 1.0 / (SnowMaterial.MaxDensity * arc);
        Powder = (float)Math.Min(PowderMass / (SnowMaterial.MinDensity * arc), PowderMass * (solid + share));
        double rest = Math.Max(0, depth - Powder);
        double fraction = CrustMass * (solid + .067 * share);
        double baseVolume = BaseMass * (solid + .205 * share);
        Shell = (float)(rest * fraction / Math.Max(1e-20, fraction + baseVolume));
        Base = MathF.Max(0, depth - Powder - Shell);
        float lane = tread > 0 ? (float)(mass / (arc * tread)) : SnowMaterial.MaxDensity;
        LaneDensity = Math.Clamp(MathF.Max(lane, SnowMaterial.FreshDensity + active *
            (SnowMaterial.PackedDensity - SnowMaterial.FreshDensity)), SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
        Packing = SnowMaterial.CompactionMetric(LaneDensity);
    }

    internal float Mobility => Powder / MathF.Max(.001f, Powder + Shell + Base) * (1f - Bond) * (1f - Packing);

    internal float Shear(float pressure, float displacement)
    {
        if (!(pressure > 0 && displacement > 0)) return 0;
        float friction = SnowMaterial.SurfaceFriction(LaneDensity) * (1 - .52f * Wet);
        float limit = SnowMaterial.Cohesion(LaneDensity, Bond) + pressure * MathF.Tan(SnowMaterial.InternalFrictionAngle(LaneDensity));
        float k = .016f + .038f * (1 - Packing);
        return MathF.Min(friction * pressure, limit * (1 - MathF.Exp(-displacement / k)));
    }

    internal float Plowing(float width, float immersion, float speed)
    {
        float z = MathF.Min(Powder + Shell, MathF.Max(0, immersion));
        if (!(z > 0 && width > 0)) return 0;
        float cohesion = SnowMaterial.Cohesion(Density, Bond) * (1f + .45f * Wet);
        float pressure = SnowMaterial.BulldozingResistance(width, z, Density, cohesion);
        return pressure + .5f * Density * width * z * speed * speed;
    }

    internal float Extraction(float length, float width, float immersion)
    {
        float side = 2 * (width + length) * MathF.Min(MathF.Max(0, immersion), Powder + Shell);
        return side * SnowMaterial.Cohesion(Density, Bond) * (1 + 1.8f * Wet);
    }
}

internal readonly struct SnowIndentation
{
    internal readonly float Plastic, Elastic, Shear, NextBond, NextPacking;

    internal SnowIndentation(in SnowStrata layers, float tread, float width, float pressure, float slipDistance, float dt, float penetration = float.PositiveInfinity)
    {
        NextBond = layers.Bond;
        NextPacking = layers.Packing;
        if (!(tread > 0 && width > 0 && pressure > 0 && dt > 0)) return;
        pressure = MathF.Min(pressure, 220000);
        float rho = layers.LaneDensity;
        Shear = layers.Shear(pressure, slipDistance);
        float shell = MathF.Min(1, layers.Shell / .018f);
        float normalLimit = 3500 + 24000 * shell * layers.Bond;
        float shearLimit = 1200 + 9000 * shell * layers.Bond;
        float pn = pressure / normalLimit, pt = Shear / shearLimit;
        float excess = MathF.Max(0, MathF.Sqrt(pn * pn + pt * pt) - 1);
        if (excess > 0 && layers.Bond > 0)
        {
            NextBond = layers.Bond * MathF.Exp(-65 * dt * excess);
            if (NextBond < .003f) NextBond = 0;
        }
        float yield = SnowMaterial.YieldPressure(rho, NextBond);
        float active = MathF.Min(tread, MathF.Min(SnowTuning.ActiveLayerDepth, 3 * width + .06f));
        Elastic = MathF.Min(1, pressure / yield) * active * SnowTyreMaterial.YieldStrain;
        float overload = pressure - yield;
        if (!(overload > 0 && rho < SnowMaterial.MaxDensity)) return;
        float exponent = 1.32f - .30f * layers.Packing;
        float scale = MathF.Pow(.085f, exponent);
        float kc = SnowMaterial.Cohesion(rho, NextBond) * .085f / scale;
        float kphi = yield / scale;
        float stroke = MathF.Pow(overload / (kc / width + kphi), 1 / exponent);
        float targetDensity = MathF.Max(rho, SnowMaterial.EquilibriumDensity(pressure, NextBond));
        float pore = active * (1 - rho / targetDensity);
        float rate = (27 - 12 * layers.Packing) * overload / (overload + 3300);
        Plastic = MathF.Min(penetration + Elastic, MathF.Min(pore, stroke) * (1 - MathF.Exp(-rate * dt)));
        float hardened = rho * active / MathF.Max(.000001f, active - Plastic);
        NextPacking = SnowMaterial.CompactionMetric(hardened);
    }
}

internal static class SnowLocomotion
{
    internal const float ReferencePressure = 24000;
    internal const float ArrestTime = .085f;

    internal static float Load(float mass, float normalY, float descent, float arrest)
    {
        float g = SnowMaterial.Gravity * Math.Clamp(normalY, 0, 1);
        return mass * (g + Math.Clamp(descent / ArrestTime, 0, 6 * SnowMaterial.Gravity) * Math.Clamp(arrest, 0, 1));
    }

    internal static float Mobility(in SnowStrata snow, float depth, float width, float mass, float speed, bool crouching,
        float force = 0, float footprint = 0, float displacement = 0, float immersion = 0)
    {
        if (!(depth > SnowContactModel.DustingDepth && mass > 0 && width > 0)) return 1;
        float weight = mass * SnowMaterial.Gravity;
        float area = footprint > 0 ? footprint : width * width * 2.25f;
        float length = area / width;
        float walk = MathF.Sqrt(SnowMaterial.Gravity * length);
        float pace = Math.Clamp(MathF.Abs(speed) / walk, 0, 3);
        float pressure = (force > 0 ? force : weight * (.55f + .45f * MathF.Min(1, pace))) / area;
        var stroke = new SnowIndentation(in snow, depth, width, pressure, MathF.Abs(displacement), ArrestTime);
        float sink = MathF.Min(depth, MathF.Max(immersion, stroke.Plastic + stroke.Elastic));
        float plow = snow.Plowing(width, sink, MathF.Abs(speed));
        float lift = snow.Extraction(length, width, sink);
        float stride = length * (crouching ? 1.5f : 2.6f);
        // Compacted tracks (e.g. K-4310 wheel ruts) carry boots near the surface with
        // minimal sinkage and drag; deep loose powder demands noticeable wading work.
        float looseScale = 1f - 0.62f * snow.Packing;
        float extraWork = (plow * stride + sink * (lift + .5f * pressure * area)) * looseScale +
            stroke.Shear * area * MathF.Abs(displacement) * (0.45f + 0.55f * looseScale);
        float energy = weight * stride * SnowMaterial.SurfaceFriction(snow.LaneDensity);
        return Math.Clamp(MathF.Sqrt(energy / (energy + 2.15f * extraWork)), .28f, 1f);
    }

    internal static float Resist(float mass, float speed, float force, float dt)
    {
        if (!(force > 0 && mass > 0 && dt > 0) || speed == 0) return 0;
        float momentum = mass * MathF.Abs(speed);
        return -MathF.CopySign(momentum * (1 - MathF.Exp(-dt * force / momentum)), speed);
    }
}
