namespace Vostok.Weather.Snow;

/// <summary>
/// Single Source of Truth tuning table for the reconstructed VostokMod snow system.
/// </summary>
public static class SnowTuning
{
    public static bool EnableContactParticles = true; // Stage 1 = false, Stage 2 = true

    // Bearing support, fixed-point depth, and passability (SnowBearingProfile + SnowContacts)
    public static float BearingSmoothRadius = 0.55f, MaxPassableSlope = 0.44f, MaxToeCurvature = 0.90f;
    public static float SoftSinkMinDepth = 0.05f, SoftSinkShallow = 0.13f, SoftSinkDeep = 0.22f, SoftSinkMaxFrac = 0.54f;
    public static float ColliderChunkWidth = 8.0f;

    // Geometric sole overlap & gait kinematics (no artificial PlantCooldown/MinStride lock timers)
    public static float StanceSlipLow = 0.55f, StanceSlipHigh = 1.65f;
    public static float FootKernelHalfWidth = 0.13f, FootBevelWidth = 0.10f, FootCompactTau = 0.024f;
    public static float FootBackDropRatio = 0.34f, FootRimMaxHeight = 0.018f, MinResidualPad = 0.035f, ActiveLayerDepth = 0.38f;

    // Visual Pass 1 foreground skirt (snow.fx + SnowProfileAtlas)
    // Extended to 0.52..0.68m below HFront so deep-drift boots pulled down by FootIK never poke out under the skirt
    // while still cutting off above yBase=0 to keep deep alcoves/doorways clear.
    public static float FrontLipRatio = 0.56f, FrontSkirtOpaque = 0.54f, FrontSkirtFadeEnd = 0.70f, GateFadeRadius = 0.25f;

    // Stage 2: particles and vehicles
    public static float ParticleMinSpeed = 1.2f, VehicleFrontCutBlend = 1.0f;
    public const float TyreCoverMetres = 0.08f;
    // Remaining dense layer under a stalled tyre, measured normal to the substrate.
    public const float TyreBearingPad = 0.09f;
}
