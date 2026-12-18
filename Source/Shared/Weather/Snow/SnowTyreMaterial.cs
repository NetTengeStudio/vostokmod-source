using System;
using System.Runtime.CompilerServices;

namespace Vostok.Weather.Snow;

/// <summary>
/// A strip of the snow cross-section under a circular tyre. Distances are
/// metres along and normal to the hard bed, not screen X and Y. Read once,
/// before ANY of the axles changes the field. Used by both contact and replay.
/// </summary>
internal readonly struct TyreColumn
{
    internal const int Capacity = 128;
    internal readonly int Node;
    internal readonly float Offset, Length, Depth, Envelope, Density, Bond, Friction, Cohesion, Yield, Bearing;

    internal TyreColumn(int node, float offset, float length, float depth, float bedRise, float radius,
        float density, float bond, float wetness)
    {
        Node = node; Offset = offset; Length = length; Depth = depth;
        // Rationalized sagitta avoids cancellation near the bottom of the tread.
        float rise = offset * offset / (radius + MathF.Sqrt(MathF.Max(0, radius * radius - offset * offset)));
        Envelope = depth + bedRise - rise;
        // Project bed-normal strain onto the tread and the reaction back
        // onto the bed. Powder at the vertical face ploughs aside instead
        // of carrying the same vertical load as a strip below the hub.
        Bearing = radius > 0f ? Math.Clamp(1f - offset * offset / (radius * radius), 0f, 1f) : 0f;
        Density = Math.Clamp(density, SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
        Bond = Math.Clamp(bond, 0, 1);
        Friction = SnowMaterial.SurfaceFriction(Density);
        Cohesion = SnowMaterial.Cohesion(Density, Bond) * (1f + wetness * .35f);
        Yield = SnowMaterial.YieldPressure(Density, Bond);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Stroke(float height) => Math.Clamp(Envelope - height, 0f, Depth);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Pressure(float height) => Bearing * SnowTyreMaterial.Pressure(Depth, Density, Bond, Yield, Stroke(height));
}

internal static class SnowTyreMaterial
{
    // Elastic strain at first yield, derived from the field's fresh-snow
    // tangent modulus. Keeping this strain constant as grains densify makes
    // unloading/reloading at the same wheel height exactly reversible.
    internal static readonly float YieldStrain = SnowMaterial.YieldPressure(SnowMaterial.FreshDensity) / 145000f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float PermanentStroke(float depth, float stroke) =>
        Math.Clamp((stroke - YieldStrain * depth) / (1f - YieldStrain), 0, depth);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Pressure(float depth, float density, float bond, float yield, float stroke)
    {
        if (!(depth > 0) || !(stroke > 0)) return 0;
        if (stroke <= YieldStrain * depth) return yield * (stroke / (YieldStrain * depth));
        // Stress follows the very same hardening curve as the material left
        // in a rut. At lock-up grains escape sideways; stress is finite and
        // the hard substrate must carry any remaining load.
        float compacted = density * depth * (1f - YieldStrain) / MathF.Max(depth - stroke, 1e-8f);
        return SnowMaterial.YieldPressure(MathF.Min(SnowMaterial.MaxDensity, compacted), bond);
    }

    internal static float Envelope(ReadOnlySpan<TyreColumn> columns)
    {
        float maximum = 0;
        foreach (ref readonly TyreColumn column in columns)
            if (column.Depth > 0f) maximum = MathF.Max(maximum, column.Envelope);
        return maximum;
    }

    internal static float Reaction(ReadOnlySpan<TyreColumn> columns, float width, float height)
    {
        float sum = 0;
        foreach (ref readonly TyreColumn c in columns)
            if (c.Envelope > height) sum += c.Pressure(height) * c.Length;
        return sum * width;
    }

    // Work per width for a strip of virgin material flowing from the leading
    // edge to the low point. Only irreversible shortening dissipates energy.
    // Integral p dz has units N/m, not N and not J per simulation update.
    internal static float CrushPerWidth(ReadOnlySpan<TyreColumn> columns, float height, float travelX)
    {
        float previousStroke = 0, previousPressure = 0, work = 0;
        for (int j = 0; j < columns.Length; ++j)
        {
            ref readonly TyreColumn c = ref columns[travelX < 0 ? j : columns.Length - 1 - j];
            if (travelX < 0 ? c.Offset > 0 : c.Offset < 0) break;
            float shortening = PermanentStroke(c.Depth, c.Stroke(height));
            float pressure = c.Pressure(height);
            if (shortening > previousStroke)
                work += (shortening - previousStroke) * .5f * (pressure + MathF.Max(c.Yield, previousPressure));
            previousStroke = shortening;
            previousPressure = pressure;
        }
        return work;
    }

    // Section geometry is a trapezoid, but the pressure-bearing column lives
    // under the running surface. The two profiles share ONE mass reservoir.
    internal static float LaneDensity(float back, float tread, float density, float runningDepth) =>
        runningDepth > 0 ? Math.Clamp(density * (.5f * (tread + back)) / runningDepth,
            SnowMaterial.MinDensity, SnowMaterial.MaxDensity) : SnowMaterial.MinDensity;

    internal static double Cut(in TyreColumn column, float back, float height, float width, float force,
        float shearWork, float plowWork, float slipDistance, float poreDepth, float halfLength,
        double mass, out float nextBack, out float nextTread)
    {
        float depth = column.Depth;
        nextBack = back;
        nextTread = depth;
        float pressure = column.Pressure(height);
        if (!(pressure > 0 && force > 0 && width > 0 && mass > 0)) return 0;
        float plastic = PermanentStroke(depth, column.Stroke(height));

        // Distribute actual dissipated work by the strip's normal-load
        // fraction. After division by strip area, J/m² divided by Pa is m.
        // Slip cannot export more grains than pass the open lug cavities.
        float workToDepth = pressure / (force * (column.Yield + column.Friction * pressure + column.Cohesion));
        float lugSweep = poreDepth * MathF.Min(1f, slipDistance / MathF.Max(2f * halfLength, column.Length));
        float scour = MathF.Min(depth - plastic, MathF.Min(lugSweep, MathF.Max(0, shearWork) * workToDepth));
        float bow = MathF.Min(plastic, MathF.Max(0, plowWork) * workToDepth);
        if (!(plastic + scour > 0)) return 0;
        // Retain a thin compacted residual tyre pan rather than scouring all the way to bare concrete.
        float floorPan = MathF.Min(depth, 0.032f);
        nextTread = MathF.Max(floorPan, depth - plastic - scour);
        // Keep the unloaded side of the cross-section, up to the shoulder
        // slope the material can sustain across half the combined tyre width.
        float shoulder = width * .5f * MathF.Tan(SnowMaterial.InternalFrictionAngle(column.Density));
        nextBack = MathF.Min(back, nextTread + shoulder);
        double fraction = Math.Clamp((scour + bow) / depth, 0f, 1f);
        double lockup = mass - (double)nextTread * column.Length * SnowMaterial.MaxDensity;
        double removed = Math.Clamp(Math.Max(mass * fraction, lockup), 0, mass);
        // A very thin lane cannot hold an unsupported wall of nearly empty
        // powder. Limit its *geometry*, never invent or erase its mass.
        float maxSum = (float)(2 * (mass - removed) / (column.Length * SnowMaterial.MinDensity));
        nextBack = Math.Clamp(maxSum - nextTread, nextTread, nextBack);
        return removed;
    }
}

internal readonly record struct BellySample(float NormalX, float NormalY, float Depth, float Stroke, float Density,
    float Yield, float Cohesion, float Friction, float ShoulderHeight = 0f)
{
    internal float Reaction(float area, float normalSpeed, float inverseMass, float dt)
    {
        // Only elastic deflection can return energy. Loose snow under an open
        // undercarriage escapes laterally into the wheel ruts rather than acting
        // as a confined rigid slab; confinement rises nonlinearly with packing.
        float elasticRange = Depth * SnowTyreMaterial.YieldStrain;
        float elastic = Stroke - SnowTyreMaterial.PermanentStroke(Depth, Stroke);
        float fraction = ShoulderHeight > 1e-6f
            ? Math.Clamp((Stroke - normalSpeed * dt) / ShoulderHeight, 0f, 1f) : 1f;
        float comp = SnowMaterial.CompactionMetric(Density);
        float confinement = 0.24f + 0.62f * comp * comp;
        float limit = Yield * confinement * area * fraction;
        return limit * Math.Clamp((elastic - normalSpeed * dt) /
            MathF.Max(1e-8f, elasticRange + dt * dt * inverseMass * limit), 0f, 1f);
    }
}
