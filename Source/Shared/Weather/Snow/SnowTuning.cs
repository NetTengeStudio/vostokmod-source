namespace Vostok.Weather.Snow;

/// <summary>
/// Single Source of Truth tuning table for the reconstructed VostokMod snow system.
/// </summary>
public static class SnowTuning
{
    public static bool EnableContactParticles = true; // Stage 1 = false, Stage 2 = true

    // Bearing support, fixed-point depth, and passability (SnowBearingProfile + SnowContacts)
    public static float BearingSmoothRadius = 0.235f, MaxPassableSlope = 0.44f, MaxToeCurvature = 0.90f;
    public static float ColliderChunkWidth = 8.0f;
    public static float FootRimMaxHeight = .032f, ActiveLayerDepth = .38f;

    // Visual Pass 1 foreground skirt (snow.fx + SnowProfileAtlas)
    // Extended to 0.52..0.68m below HFront so deep-drift boots pulled down by FootIK never poke out under the skirt
    // while still cutting off above yBase=0 to keep deep alcoves/doorways clear.
    public static float FrontLipRatio = 0.48f, FrontSkirtOpaque = 0.54f, FrontSkirtFadeEnd = 0.70f, GateFadeRadius = 0.25f;

    // Stage 2: particles and vehicles
    public static float ParticleMinSpeed = 1.2f, VehicleFrontCutBlend = 1.0f;
    public const float TyreCoverMetres = 0.08f;
    // Remaining dense layer under a stalled tyre, measured normal to the substrate.
    public const float TyreBearingPad = 0.09f;
}
