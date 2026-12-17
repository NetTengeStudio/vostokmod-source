using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal sealed class SurfaceBindings
{
    internal readonly Effect Effect;
    internal readonly EffectTechnique SurfaceTechnique, DepthTechnique, RotorTechnique;
    internal readonly EffectParameter Albedo;
    internal readonly EffectParameter AmbientColor;
    internal readonly EffectParameter GroundBounce;
    internal readonly EffectParameter SkyAmbient;
    internal readonly EffectParameter MaterialParams;
    internal readonly EffectParameter BeltEnabled;
    internal readonly EffectParameter BeltPoses;
    internal readonly EffectParameter BeltZ;
    internal readonly EffectParameter Charred;
    internal readonly EffectParameter DamageCount;
    internal readonly EffectParameter DamageHoles;
    internal readonly EffectParameter DepthSlice;
    internal readonly EffectParameter EyePosition;
    internal readonly EffectParameter GroundHeight;
    internal readonly EffectParameter LightColor;
    internal readonly EffectParameter LightDirection;
    internal readonly EffectParameter LightSize;
    internal readonly EffectParameter LightViewProjection;
    internal readonly EffectParameter NormalBias;
    internal readonly EffectParameter OcclusionHeight;
    internal readonly EffectParameter ShadowEnabled;
    internal readonly EffectParameter ShadowMap;
    internal readonly EffectParameter ShadowQuality;
    internal readonly EffectParameter ShadowTexel;
    internal readonly EffectParameter Thermal;
    internal readonly EffectParameter ThermalColor;
    internal readonly EffectParameter Tint;
    internal readonly EffectParameter VertexAlbedo;
    internal readonly EffectParameter WheelFixed;
    internal readonly EffectParameter WheelPivot;
    internal readonly EffectParameter WheelRadius;
    internal readonly EffectParameter WheelSpin;
    internal readonly EffectParameter WheelSnowEnabled, WheelSnowField, WheelSnowRow, WheelSnowBins, WheelSnowProfile, SnowArchEnabled, SnowArches, BodySnowEnabled, BodySnow, VehicleIcing, LocalLightPos, LocalLightCol, RotorBlur, RotorAnglesA, RotorAnglesB;
    internal readonly EffectParameter World;
    internal readonly EffectParameter WorldViewProjection;

    internal SurfaceBindings(Effect effect)
    {
        Effect = effect;
        SurfaceTechnique = effect.Techniques["Surface"];
        DepthTechnique = effect.Techniques["Depth"];
        RotorTechnique = effect.Techniques["Rotor"] ?? SurfaceTechnique;
        Albedo = effect.Parameters["Albedo"];
        AmbientColor = effect.Parameters["AmbientColor"];
        GroundBounce = effect.Parameters["GroundBounce"];
        SkyAmbient = effect.Parameters["SkyAmbient"];
        MaterialParams = effect.Parameters["MaterialParams"];
        BeltEnabled = effect.Parameters["BeltEnabled"];
        BeltPoses = effect.Parameters["BeltPoses"];
        BeltZ = effect.Parameters["BeltZ"];
        Charred = effect.Parameters["Charred"];
        DamageCount = effect.Parameters["DamageCount"];
        DamageHoles = effect.Parameters["DamageHoles"];
        DepthSlice = effect.Parameters["DepthSlice"];
        EyePosition = effect.Parameters["EyePosition"];
        GroundHeight = effect.Parameters["GroundHeight"];
        LightColor = effect.Parameters["LightColor"];
        LightDirection = effect.Parameters["LightDirection"];
        LightSize = effect.Parameters["LightSize"];
        LightViewProjection = effect.Parameters["LightViewProjection"];
        NormalBias = effect.Parameters["NormalBias"];
        OcclusionHeight = effect.Parameters["OcclusionHeight"];
        ShadowEnabled = effect.Parameters["ShadowEnabled"];
        ShadowMap = effect.Parameters["ShadowMap"];
        ShadowQuality = effect.Parameters["ShadowQuality"];
        ShadowTexel = effect.Parameters["ShadowTexel"];
        Thermal = effect.Parameters["Thermal"];
        ThermalColor = effect.Parameters["ThermalColor"];
        Tint = effect.Parameters["Tint"];
        VertexAlbedo = effect.Parameters["VertexAlbedo"];
        WheelFixed = effect.Parameters["WheelFixed"];
        WheelPivot = effect.Parameters["WheelPivot"];
        WheelRadius = effect.Parameters["WheelRadius"];
        WheelSpin = effect.Parameters["WheelSpin"];
        WheelSnowEnabled = effect.Parameters["WheelSnowEnabled"]; WheelSnowField = effect.Parameters["WheelSnowField"]; WheelSnowRow = effect.Parameters["WheelSnowRow"];
        WheelSnowBins = effect.Parameters["WheelSnowBins"]; WheelSnowProfile = effect.Parameters["WheelSnowProfile"];
        SnowArchEnabled = effect.Parameters["SnowArchEnabled"]; SnowArches = effect.Parameters["SnowArches"];
        BodySnowEnabled = effect.Parameters["BodySnowEnabled"]; BodySnow = effect.Parameters["BodySnow"];
        VehicleIcing = effect.Parameters["VehicleIcing"];
        LocalLightPos = effect.Parameters["LocalLightPos"]; LocalLightCol = effect.Parameters["LocalLightCol"];
        RotorBlur = effect.Parameters["RotorBlur"];
        RotorAnglesA = effect.Parameters["RotorAnglesA"]; RotorAnglesB = effect.Parameters["RotorAnglesB"];
        World = effect.Parameters["World"];
        WorldViewProjection = effect.Parameters["WorldViewProjection"];
    }
}
