using System;
using System.Runtime.CompilerServices;
using Vostok.Core;

namespace Vostok.Weather.Snow;

/// <summary>Snow geometry is in metres; the Barotrauma adapter supplies its unit scale explicitly.</summary>
internal readonly struct SnowUnits
{
    internal const float SectionWidthMetres = 1f;
    internal const float LaneWidthMetres = SectionWidthMetres / 2f;

    private readonly float displayPerMetre;
    private readonly float metresPerNative;

    internal SnowUnits(float displayUnitsPerNative, float displayUnitsPerMetre)
    {
        if (!float.IsFinite(displayUnitsPerNative) || displayUnitsPerNative <= 0f)
            throw new ArgumentOutOfRangeException(nameof(displayUnitsPerNative));
        if (!float.IsFinite(displayUnitsPerMetre) || displayUnitsPerMetre <= 0f)
            throw new ArgumentOutOfRangeException(nameof(displayUnitsPerMetre));

        float scale = displayUnitsPerNative / displayUnitsPerMetre;
        if (!float.IsFinite(scale) || scale <= 0f)
            throw new ArgumentOutOfRangeException(nameof(displayUnitsPerNative));
        displayPerMetre = displayUnitsPerMetre;
        metresPerNative = scale;
    }

    internal Vec2 FromWorldDisplay(Vec2 display, Vec2 frameDisplay) =>
        (display - frameDisplay) * (1f / displayPerMetre);

    internal Vec2 ToWorldDisplay(Vec2 localMetres, Vec2 frameDisplay) =>
        frameDisplay + localMetres * displayPerMetre;

    internal float NativeLengthToMetres(float length) => length * metresPerNative;
    internal float MetresToNativeLength(float lengthMetres) => lengthMetres / metresPerNative;
    internal Vec2 NativeVelocityToMetresPerSecond(Vec2 relativeVelocity) => relativeVelocity * metresPerNative;

    // kgPerNativeMass is per object, not a length-scale conversion. For example, a truck
    // whose native body already carries authored kilograms has a mass ratio of 1.
    internal float NativeImpulseToNewtonSeconds(float impulse, float kgPerNativeMass) =>
        impulse * metresPerNative * kgPerNativeMass;

    internal float NewtonSecondsToNativeImpulse(float impulseNs, float kgPerNativeMass) =>
        impulseNs / (metresPerNative * kgPerNativeMass);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double LaneArea(float arcMetres) => LaneWidthMetres * (double)arcMetres;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double SectionVolume(float arcMetres, float shoulderNormalMetres, float treadNormalMetres) =>
        LaneArea(arcMetres) * ((double)shoulderNormalMetres + treadNormalMetres);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float NormalToVertical(float normalMetres, float inverseNormalY) =>
        normalMetres * inverseNormalY;
}
