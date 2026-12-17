// Lighting V2 inter-owner ABI; no game state is advanced by a drawing pass.
#if CLIENT
using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2;

internal enum LightQuality { Low, Medium, High, Ultra }
internal enum LightPath { NativeLdr, LinearHalf, LinearHdrBlendable }
[Flags] internal enum LightFeatures { None=0, LinearPower=1, Mask=2, PolarShadow=4, Scattering=8, Sky=16, Bloom=32, MappedNormals=64, CabGeometry=128, VehicleSockets=256 }
internal enum FxV2 { TonemapBloom, ShadowMask2D, DeferredLight2D, VolumetricBeams, ArcticAtmosphere }
internal enum BufV2 { SceneAlbedo, NativeLit, CabMask, NormalMaterial, ShadowView, DirectLight, Sky, FogHalf, FogFull, OwnedHdr, Bright, Down, Up, Display }
internal enum PracticalKind { LowBeam, HighBeam, RoofBeacon, CabLamp, Instruments, Tail, Brake, Reverse, SignalLight, ExhaustGlow }
internal enum OpticSide { Exterior, Cabin }
internal enum FaceClass { Air, Steel, Glass, Snow, Ice, Rock, CabinAir }

internal readonly record struct LightLimits(int Lamps, int AngularBins, int PenumbraTaps, int MarchSteps, int BloomLevels)
{
    internal static LightLimits For(LightQuality q) => q switch {
        LightQuality.Low => new(4,256,2,4,0),
        LightQuality.Medium => new(6,512,3,6,2),
        LightQuality.High => new(10,1024,5,8,3),
        LightQuality.Ultra => new(16,2048,7,12,4),
        _ => throw new ArgumentOutOfRangeException(nameof(q)) };
}

// UV 00 is top left; affine basis spans the ENTIRE viewport. Small, world-aligned local metres, +Y up.
// Absolute position in metres = Origin{X,Y} + local. Capture the real rolled camera once per DrawMap.
internal readonly record struct LightView(ulong Frame, int Width, int Height, double OriginX, double OriginY,
    Vector2 Uv00, Vector2 UvDu, Vector2 UvDv, Vector4 ZoneLbrt, double Seconds, float DeltaSeconds,
    LightQuality Quality, LightPath Path, WeatherState Weather, SolarState Sun, WeatherGrid Grid)
{
    internal LightLimits Limits => LightLimits.For(Quality);
}

// Ranges/heights/radii in metres, angles via cosines, power nonnegative relative LINEAR RGB.
// ID = stable owner+socket identity; Position/Aim in the SAME frame/space as LightView. Never a native lamp duplicate.
internal readonly record struct LightEmitter(long Id, PracticalKind Kind, OpticSide Side, Vector2 Position,
    Vector2 Aim, float Height, float Range, float Radius, float InnerCos, float OuterCos, Vector3 Power);
// Authored, projected geometry; triangles CCW with their owner's actual draw pose. Window is not steel.
// Geometry for transport and surfaces needs a matching projected footprint; missing provenance is not an opaque rectangle.
internal readonly record struct LightFace(Vector2 A, Vector2 B, Vector2 C, FaceClass Material, Vector3 Normal,
    float Roughness, float Transmission, Vector2 UvA=default, Vector2 UvB=default, Vector2 UvC=default,
    Texture2D NormalMap=null, Vector3 Tangent=default);
// Count may be zero for no truck. Overflow/unknown geometry must be reported, never silently opened to light.
internal readonly record struct LightInventory(int Emitters, int Faces, LightFeatures Available, int Skipped, bool Overflow);

internal interface IPracticalV2 : IDisposable
{
    LightInventory Collect(in LightView view, Span<LightEmitter> output, Span<LightFace> faces);
}
internal interface IShadowV2 : IDisposable
{
    // At RT-unbound staging. Produces CabMask, NormalMaterial, selected ShadowView and the per-emitter Polar texture.
    bool Prepare(ILightGpu gpu, in LightView view, ReadOnlySpan<LightEmitter> lamps, ReadOnlySpan<LightFace> faces);
    Texture2D Polar { get; }
    // Called with completed SceneAlbedo (pre-light, including real snow sprites).
    void Shade(ILightGpu gpu, in LightView view, ReadOnlySpan<LightEmitter> lamps);
}
internal interface IAirV2 : IDisposable
{
    // At RT-unbound staging. Produces Sky, FogHalf, FogFull. May use actual grid/optical textures.
    bool Prepare(ILightGpu gpu, in LightView view, ReadOnlySpan<LightEmitter> lamps, Texture2D polar);
}
// L2 owns RT binding, sizing, bundles & draw state. Borrowed private textures last ONLY through this frame.
// Stage owners set every parameter/resource for the selected technique; no fallback to previous values.
internal interface ILightGpu
{
    GraphicsDevice Device { get; }
    Effect Fx(FxV2 id);
    RenderTarget2D Target(BufV2 id, int level=0);
    // Explicit binding: clears alias hazards and sets viewport/scissor; no implicit colour clear, no native write.
    void Bind(BufV2 id, int level=0);
    // Applies the named ONE-pass technique, its declared samplers, and submits a real P3/T2 clip quad.
    void Full(FxV2 fx, string technique, BlendState blend);
}
// Compile-time linking: an absent contributor yields null, never a successful no-op stage.
internal delegate bool FlakeLeaseV2(GraphicsDevice device, out Texture2D cabMask, out LightView view);
internal static partial class LightingParts
{
    // L2 supplies this function during attachment; false unless THIS committed receiver is valid.
    internal static FlakeLeaseV2 ReadFlake;
    static partial void InstallPractical(ref IPracticalV2 part);
    static partial void InstallShadow(ref IShadowV2 part);
    static partial void InstallAir(ref IAirV2 part);
    internal static IPracticalV2 Practical() { IPracticalV2 p=null; InstallPractical(ref p); return p; }
    internal static IShadowV2 Shadow() { IShadowV2 p=null; InstallShadow(ref p); return p; }
    internal static IAirV2 Air() { IAirV2 p=null; InstallAir(ref p); return p; }
}
#endif
