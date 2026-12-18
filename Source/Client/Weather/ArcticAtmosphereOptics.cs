using System;
using Microsoft.Xna.Framework;

namespace Vostok.Weather;

/// <summary>
/// Unified physically grounded optical profile for all six Arctic weather regimes
/// across polar day, twilight, and polar night.
/// Ensures single-source-of-truth balance between the far backdrop slab, mid-plane
/// ground spindrift, foreground volumetric beam scattering, and warm-window preservation.
/// Zero per-frame allocations.
/// </summary>
internal readonly struct ArcticAtmosphereProfile
{
    // x = far segment optical depth (airExt * farSlabM), y = far tau cap,
    // z = far directional blizzard curtain modulation [0..1], w = unused (0 for exact neutrality)
    internal readonly Vector4 FarOptics;

    // x = ground saltation strength, y = fine suspension strength,
    // z = unused (0: mid pass strictly owns ground spindrift, no double-fog sky curtain), w = canopy side-inflow factor
    internal readonly Vector4 MidOptics;

    // x = near segment optical depth (airExt * nearSlabM), y = near tau cap,
    // z = volumetric headlight beam suspension gain (0 in empty air), w = headlight soft-knee luminance cap
    internal readonly Vector4 NearOptics;

    // x = warm window preservation & local in-scatter gain, y = night factor [0..1],
    // z = storm intensity [0..1], w = twilight warmth [0..1]
    internal readonly Vector4 PaletteControl;

    // Pre-light albedo tint for Far slab & shared sky horizon mist chromaticity
    internal readonly Vector3 FarAlbedo;

    // Pre-light albedo tint for Mid ground spindrift
    internal readonly Vector3 DriftAlbedo;

    // Post-light scattering chromaticity for Near foreground veil
    internal readonly Vector3 NearScatterTint;

    // Calibrated distant sky column optical depth (0 in clear air; shared single atmosphere state with sky.fx)
    internal readonly float SkyHazeDepth;

    internal ArcticAtmosphereProfile(
        in Vector4 farOptics,
        in Vector4 midOptics,
        in Vector4 nearOptics,
        in Vector4 paletteControl,
        in Vector3 farAlbedo,
        in Vector3 driftAlbedo,
        in Vector3 nearScatterTint,
        float skyHazeDepth)
    {
        FarOptics = farOptics;
        MidOptics = midOptics;
        NearOptics = nearOptics;
        PaletteControl = paletteControl;
        FarAlbedo = farAlbedo;
        DriftAlbedo = driftAlbedo;
        NearScatterTint = nearScatterTint;
        SkyHazeDepth = skyHazeDepth;
    }

    internal static ArcticAtmosphereProfile Evaluate(
        in WeatherState state,
        in SolarState sun,
        LightColor outdoorLight,
        in Vector3 skyTint,
        float hazeStrength)
    {
        float snowfall = Math.Clamp(state.Snowfall, 0f, 1.2f);
        float drifting = Math.Clamp(state.Drifting, 0f, 1.2f);
        float cloud = Math.Clamp(state.Cloud, 0f, 1f);
        float wind = MathF.Max(0f, state.WindSpeed);
        float gust = Math.Clamp(state.Gustiness, 0f, 1f);
        float extinction = MathF.Max(0f, state.Extinction) * MathF.Max(0f, hazeStrength);

        // Smooth solar/night regime coordinates
        float sunElevDeg = sun.Altitude * (180f / MathF.PI);
        float dayFactor = SmoothStep(-4f, 10f, sunElevDeg);
        float nightFactor = Math.Clamp(1f - SmoothStep(-8f, 3f, sunElevDeg), 0f, 1f);
        float twilightFactor = Math.Clamp(1f - MathF.Abs(sunElevDeg + 1.5f) / 9.5f, 0f, 1f) * (1f - 0.55f * cloud);

        // Continuous physical storm/wind coordinates (zero hard enum jumps)
        float windDrive = SmoothStep(2.5f, 18.0f, wind);
        float snowDepthCue = Math.Clamp(snowfall, 0f, 1f) * (0.32f + 0.68f * windDrive);
        float stormIntensity = Math.Clamp(
            0.52f * SmoothStep(0.010f, 0.32f, extinction) +
            0.34f * snowDepthCue +
            0.22f * Math.Clamp(drifting, 0f, 1f) * windDrive,
            0f, 1f);
        float clearFrost = Math.Clamp((1f - snowfall * 1.4f) * (1f - drifting * 0.7f) * (1f - cloud * 0.85f), 0f, 1f);

        // Single airborne extinction coefficient (m^-1): strictly 0 when extinction == 0 and snowfall == 0.
        // Partitioned into disjoint Beer-Lambert segments so T_total = T_near * T_far = exp(-airExt * (L_far + L_near)).
        float airExt = extinction + snowfall * 0.032f * (0.45f + 0.55f * windDrive);

        // 1. Far station plane (back-to-actor Z slab, 1.0..2.2 m; 0 in empty air):
        //    Gently separates distant masts/facades without turning nearby railings into whiteout behind the player.
        float farSlabMetres = MathHelper.Lerp(1.0f, 2.2f, stormIntensity) * MathHelper.Lerp(1.0f, 0.82f, nightFactor);
        float farTau = airExt * farSlabMetres;
        float farMaxTau = MathHelper.Lerp(0.58f, 0.46f, nightFactor); // max far alpha ~0.44 day / ~0.37 night
        float farCurtains = Math.Clamp(0.22f + 0.78f * stormIntensity * (0.40f + 0.60f * windDrive), 0f, 1f);

        // 2. Mid plane (strictly physical ground saltation & low spindrift — ZERO full-screen sky/mid mist!):
        float driftGain = Math.Clamp(
            drifting * (0.45f + 0.75f * windDrive) +
            snowfall * windDrive * 0.35f,
            0f, 1.25f);
        float fineSuspension = Math.Clamp(
            drifting * (0.30f + 0.48f * windDrive) +
            snowfall * 0.30f * windDrive,
            0f, 1.0f);
        float canopyInflow = MathHelper.Lerp(0.18f, 0.44f, windDrive * (0.5f + 0.5f * gust));

        // 3. Near plane (camera-to-actor/truss Z slab, 1.1..2.8 m; strictly 0 in empty air):
        //    Immerses characters, vehicles, and foreground structures into the same storm volume instead of pasting
        //    actors on a separate un-fogged layer; single-owner headlight beams scale with airborne snow.
        float nearSlabMetres = MathHelper.Lerp(1.1f, 2.8f, stormIntensity) * MathHelper.Lerp(1.0f, 0.72f, nightFactor);
        float nearTau = airExt * nearSlabMetres;
        float nearMaxTau = MathHelper.Lerp(0.54f, 0.30f, nightFactor); // max foreground alpha ~0.42 day / ~0.26 night

        // Volumetric beam scattering is strictly proportional to airborne particulates (0 in empty clear air!).
        float airborneParticulate = Math.Clamp(2.4f * extinction + 0.62f * snowfall + 0.52f * drifting, 0f, 1.25f);
        float beamDensity = airborneParticulate * MathHelper.Lerp(0.55f, 1.15f, nightFactor);
        float beamCap = MathHelper.Lerp(0.28f, 0.46f, nightFactor);

        // Warm windows cut through cold blizzard veil and ignite local warm Mie scattering around glass/openings.
        float warmWindowPreserve = Math.Clamp(0.55f + 0.45f * stormIntensity + 0.25f * nightFactor, 0.55f, 1.0f);

        // 4. Calibrated distant sky column optical depth (owned by sky.fx, 0 in clear air, never saturates in light snow)
        float skyHazeDepth = (extinction + snowfall * 0.018f) * MathHelper.Lerp(10.0f, 22.0f, stormIntensity);

        // 5. Cohesive Arctic palette shared across sky.fx horizon and all weather.fx slices:
        Vector3 clearAirAlbedo = new(0.68f, 0.81f, 0.96f);
        Vector3 blizzardAlbedo = new(0.79f, 0.85f, 0.93f);
        Vector3 twilightAlbedo = new(0.78f, 0.73f, 0.85f);
        Vector3 nightAlbedo = new(0.44f, 0.56f, 0.76f);

        Vector3 farAlbedo = Vector3.Lerp(blizzardAlbedo, clearAirAlbedo, clearFrost * 0.85f);
        farAlbedo = Vector3.Lerp(farAlbedo, twilightAlbedo, twilightFactor * 0.58f);
        farAlbedo = Vector3.Lerp(farAlbedo, nightAlbedo, nightFactor * 0.72f);
        farAlbedo = Vector3.Lerp(farAlbedo, skyTint * 0.92f, 0.20f);

        Vector3 driftAlbedo = Vector3.Lerp(new Vector3(0.88f, 0.92f, 0.97f), new Vector3(0.95f, 0.97f, 1.0f), clearFrost * 0.5f + dayFactor * 0.3f);
        driftAlbedo = Vector3.Lerp(driftAlbedo, new Vector3(0.74f, 0.83f, 0.94f), nightFactor * 0.38f);

        Vector3 nearTint = Vector3.Lerp(new Vector3(0.76f, 0.84f, 0.94f), new Vector3(0.64f, 0.78f, 0.95f), clearFrost * 0.7f);
        nearTint = Vector3.Lerp(nearTint, new Vector3(0.52f, 0.64f, 0.84f), nightFactor * 0.65f);
        nearTint = Vector3.Lerp(nearTint, new Vector3(0.85f, 0.77f, 0.83f), twilightFactor * 0.35f);

        float outdoorBalance = Math.Clamp(1.02f - 0.14f * outdoorLight.Luma, 0.86f, 1.02f);
        nearTint *= outdoorBalance;

        return new ArcticAtmosphereProfile(
            new Vector4(farTau, farMaxTau, farCurtains, 0f),
            new Vector4(driftGain, fineSuspension, 0f, canopyInflow),
            new Vector4(nearTau, nearMaxTau, beamDensity, beamCap),
            new Vector4(warmWindowPreserve, nightFactor, stormIntensity, twilightFactor),
            farAlbedo,
            driftAlbedo,
            nearTint,
            skyHazeDepth);
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / MathF.Max(1e-5f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
