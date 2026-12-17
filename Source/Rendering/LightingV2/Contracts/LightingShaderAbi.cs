#if CLIENT
namespace Vostok.Rendering.LightingV2;

// Machine-readable minimum *complete* inter-owner ABI; do not treat "effect != null" as readiness.
// Textures: Name@hardware-slot:LC=LinearClamp / PC=PointClamp / PW=PointWrapUClampV (all no mip).
// Values: 1/2/3/4=float shape, M=row-vector float4x4; no implicit defaults.
// Each token must be live in the COMPILED pass; a missing/extra used sampler requires a declared binding.
// All PS return COLOR0 only. F=clip quad P3/T2; G=world geometry declared below in the contract.
internal readonly record struct PassAbi(FxV2 Fx,string Technique,string Layout,string Textures,string Values);
internal static class LightingShaderAbi
{
    internal static readonly PassAbi[] Passes = [
        new(FxV2.TonemapBloom,"Copy","F","InputTex@0:LC",""),
        new(FxV2.TonemapBloom,"ComposeHdr","F","InputTex@0:LC AirTex@3:LC",""),
        new(FxV2.TonemapBloom,"Bright","F","InputTex@0:LC","ThresholdKnee:2"),
        new(FxV2.TonemapBloom,"Down","F","InputTex@0:LC","Texel:2"),
        new(FxV2.TonemapBloom,"Up","F","InputTex@0:LC OtherTex@1:LC","Texel:2 LevelWeight:1"),
        new(FxV2.TonemapBloom,"Finish","F","InputTex@0:LC OtherTex@1:LC BrightTex@2:LC NativeTex@4:PC MaskTex@5:PC","EvBloom:2 DitherSeed:1"),
        new(FxV2.ShadowMask2D,"Zone","F","","Uv00:2 UvDu:2 UvDv:2 ZoneLbrt:4"),
        new(FxV2.ShadowMask2D,"MaskGeometry","G","","WorldToClip:M Payload:4"),
        new(FxV2.ShadowMask2D,"NormalGeometry","G","NormalTex@0:LC","WorldToClip:M Payload:4 FaceN:3 Tangent:3"),
        new(FxV2.ShadowMask2D,"ShadowDebug","F","RegionTex@1:PC PolarTex@2:PW","Uv00:2 UvDu:2 UvDv:2 LampPosRange:4 AtlasRow:4"),
        new(FxV2.DeferredLight2D,"Light","F","AlbedoTex@0:PC NormalTex@1:PC RegionTex@2:PC PolarTex@3:PW","Uv00:2 UvDu:2 UvDv:2 LampPosRange:4 LampAxisCone:4 LampPowerSide:4 AtlasRow:4"),
        new(FxV2.VolumetricBeams,"Medium","F","RegionTex@0:PC WeatherTex@2:LC GustTex@3:LC","Uv00:2 UvDu:2 UvDv:2 WeatherMap:4 GustMap:4 MediumOptics:4 WindPhase:4 SkyRgb:3"),
        new(FxV2.VolumetricBeams,"Beam","F","RegionTex@0:PC PolarTex@1:PW WeatherTex@2:LC GustTex@3:LC","Uv00:2 UvDu:2 UvDv:2 WeatherMap:4 GustMap:4 MediumOptics:4 WindPhase:4 LampPosRange:4 LampAxisCone:4 LampPowerSide:4 AtlasRow:4 March:4"),
        new(FxV2.VolumetricBeams,"Reconstruct","F","RegionTex@0:PC HalfTex@4:PC","HalfTexel:2"),
        new(FxV2.ArcticAtmosphere,"Sky","F","","Uv00:2 UvDu:2 UvDv:2 ZoneLbrt:4 SkyState:4 WindPhase:4"),
        new(FxV2.ArcticAtmosphere,"PresentSky","F","SkyTex@0:LC","")
    ];
}
#endif
