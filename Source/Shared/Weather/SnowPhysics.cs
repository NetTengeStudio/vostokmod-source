using System;
using System.Runtime.CompilerServices;
using Vostok.Core;

namespace Vostok.Weather;

public static class SnowPhysics
{
    public const float Gravity = 9.81f, ActiveDepth = .03f;
    public const float MaximumHopHeight = 1.5f;
    public const float GrainSettling = .3f, FineSettling = .085f, SuspensionCeiling = 3f;

    private const float VonKarman = .4f, ReferenceWindHeight = 10f, RoughnessLength = .001f;
    private const float InvGravity = 1f / Gravity, InvTwoGravity = 1f / (2f * Gravity);
    private static readonly float ShearRatio = VonKarman / MathF.Log(ReferenceWindHeight / RoughnessLength);

    public static double ExcavationWorkDensity(float density, float cutDepth, float lift, float cohesion, float tanFriction)
    {
        if (!float.IsFinite(density + cutDepth + lift + cohesion + tanFriction) || !(density > 0f) || cutDepth < 0f || lift < 0f || cohesion < 0f || tanFriction < 0f)
            throw new ArgumentOutOfRangeException(nameof(density));
        double f = tanFriction, passive = Math.Sqrt(1.0 + f * f) + f;
        return density * (double)Gravity * (lift + .5 * cutDepth * passive * passive) + 2.0 * cohesion * passive;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float HopHeight(float wind) { float s = wind * ShearRatio; return Math.Clamp(s * s * InvTwoGravity, .0004f, MaximumHopHeight); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SaltationTop(float wind) => MathF.Max(.05f, 2f * HopHeight(wind));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float RouseNumber(float wind) => GrainSettling / MathF.Max(.05f, VonKarman * MathF.Abs(wind) * ShearRatio);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Suspension(float height, float wind) => height <= 0f ? 1f : MathF.Pow(1f + height / SaltationTop(wind), -RouseNumber(wind));

    public static float SuspendedHeight(float wind, float unit)
    {
        float scale = SaltationTop(wind), limit = 1f + SuspensionCeiling / scale;
        float exponent = 1f - RouseNumber(wind) * (FineSettling / GrainSettling);
        float sample = Math.Clamp(unit, 0f, 1f);
        return scale * (MathF.Abs(exponent) < .001f
            ? MathF.Pow(limit, sample) - 1f
            : MathF.Pow(1f + sample * (MathF.Pow(limit, exponent) - 1f), 1f / exponent) - 1f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FlakeFallSpeed(float diameterMillimetres) => .8f * MathF.Pow(MathF.Max(.05f, diameterMillimetres), .16f);

    // Receiver permeability for optical snow, not sky visibility or a mass
    // transfer coefficient. A closed room takes effect immediately even if
    // the smoothed cosmetic air density is still decaying after a door shut.
    internal static float Permeability(WeatherGrid grid, Vec2 local)
    {
        if (!grid.Bounds.Contains(local.X, local.Y)) return 0;
        int cell = grid.Index(local.X, local.Y);
        if (cell < 0 || grid.Wall(cell) || grid.ExposureShown(cell) <= .002f) return 0;
        float air = grid.ExposureSmoothShown(local.X, local.Y);
        if (air <= .002f || !grid.SegmentClear(local, local)) return 0;
        // The hull edge may split a raster cell. Classify the exact point
        // before falling back to the cell, so a far flake on the sealed side
        // can't be projected into an outdoor pixel at a subcell boundary.
        // Open pressure hulls can include exposed walkways and portions of
        // the sky. Only the sealed volume can veto an unobstructed sky ray.
        if (grid.OpenSky(cell) && !grid.IsInterior(cell)) return air;
        bool interior = grid.IsInterior(cell);
        foreach (ref readonly var room in grid.SnowHulls) {
            if (!room.Contains(local.X, local.Y)) continue;
            if (!grid.HasOpenPortal(room)) return 0;
            interior = true;
        }
        return interior ? MathF.Min(air, grid.Exposure(cell)) * .16f : air;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Advect(ref Vec2 position, ref Vec2 velocity, Vec2 air, float settling, float dt)
    {
        if (!(dt > 0f)) return;
        float response = MathF.Max(.01f, settling * InvGravity), decay = MathF.Exp(-dt / response);
        Vec2 target = new(air.X, air.Y - settling), diff = velocity - target;
        position += target * dt + diff * (response * (1f - decay));
        velocity = target + diff * decay;
    }
}
