using System;
using System.Runtime.CompilerServices;

namespace Vostok.Weather.Snow;

/// <summary>
/// Owned once per field. The legacy checkpoint still serializes these exact SoA columns.
/// Current operators supply a total loose/packed mass and a two-band volume request; until
/// the codec and all operators carry lane parcels together, the band mass split is a view,
/// not an independent store. Render/replica presentation does not belong here.
/// </summary>
internal sealed class SnowFieldState
{
    internal readonly double[] LooseKg, PackedKg;
    internal readonly float[] ShoulderNormal, TreadNormal, BulkDensity, ActiveCompaction, Bond, Stain, MeltFilm;

    internal SnowFieldState(int count)
    {
        LooseKg = new double[count];
        PackedKg = new double[count];
        ShoulderNormal = new float[count];
        TreadNormal = new float[count];
        BulkDensity = new float[count];
        ActiveCompaction = new float[count];
        Bond = new float[count];
        Stain = new float[count];
        MeltFilm = new float[count];
        Array.Fill(BulkDensity, SnowMaterial.FreshDensity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal double Mass(int i) => LooseKg[i] + PackedKg[i];

    /// <summary>
    /// Resolve a request completely before writing any live column. Density bounds constrain
    /// volume, not mass. Geometric overflow still belongs to callers that book parcels; it
    /// cannot be deleted here by clamping the computed mean depth to the ceiling.
    /// </summary>
    internal void Commit(int i, float arc, float ceiling, float shoulder, float tread,
        double mass, double packed, bool press)
    {
        if (!double.IsFinite(mass) || !double.IsFinite(packed) ||
            !float.IsFinite(shoulder) || !float.IsFinite(tread))
            throw new ArgumentOutOfRangeException(nameof(mass), "Nonfinite snow section request.");

        float density = SnowMaterial.FreshDensity;
        if (mass <= 0)
        {
            mass = packed = 0;
            shoulder = tread = 0;
        }
        else
        {
            if (!(arc > 0) || !float.IsFinite(arc))
                throw new ArgumentOutOfRangeException(nameof(arc), "A loaded snow cell requires a finite positive support arc.");

            shoulder = MathF.Max(0, shoulder);
            tread = Math.Clamp(tread, 0, shoulder);
            double volume = SnowUnits.SectionVolume(arc, shoulder, tread);
            double supported = Math.Clamp(volume, mass / SnowMaterial.MaxDensity, mass / SnowMaterial.MinDensity);
            if (!(supported > 0))
                throw new ArgumentOutOfRangeException(nameof(mass), "Snow mass is below representable section volume.");
            if (volume != supported)
            {
                float mean = (float)(supported / (arc * SnowUnits.SectionWidthMetres));
                float bevel = Math.Clamp(.5f * (shoulder - tread), 0f, MathF.Max(0f, MathF.Min(mean, ceiling - mean)));
                shoulder = mean + bevel;
                tread = mean - bevel;
                if (!float.IsFinite(shoulder) || !float.IsFinite(tread) || !(shoulder > 0f))
                    throw new ArgumentOutOfRangeException(nameof(mass), "Snow section is outside representable depth.");
            }
            density = (float)(mass / supported);

            if (press) packed = Math.Max(packed, mass * SnowMaterial.CompactionMetric(density));
            packed = Math.Clamp(packed, 0, mass);
        }

        PackedKg[i] = packed;
        LooseKg[i] = mass - packed;
        ShoulderNormal[i] = shoulder;
        TreadNormal[i] = tread;
        BulkDensity[i] = density;
        if (mass == 0) MeltFilm[i] = 0;
    }

    /// <summary>
    /// Read either half of the same legacy section, partitioning its conserved mass by
    /// volume. A real independent lane material state requires an atomic codec change.
    /// </summary>
    internal SnowLaneSection ReadLane(int i, float arc, bool treadLane)
    {
        double area = SnowUnits.LaneArea(arc);
        float depth = treadLane ? TreadNormal[i] : ShoulderNormal[i];
        double fullVolume = SnowUnits.SectionVolume(arc, ShoulderNormal[i], TreadNormal[i]);
        if (!(area > 0 && fullVolume > 0 && depth > 0))
            return default;
        double volume = area * depth;
        double fraction = volume / fullVolume;
        return new SnowLaneSection(area, volume, LooseKg[i] * fraction, PackedKg[i] * fraction);
    }
}

internal readonly record struct SnowLaneSection(double AreaM2, double VolumeM3, double LooseKg, double PackedKg)
{
    internal double DryKg => LooseKg + PackedKg;
    internal double BulkDensityKgM3 => VolumeM3 > 0 ? DryKg / VolumeM3 : SnowMaterial.FreshDensity;
}
