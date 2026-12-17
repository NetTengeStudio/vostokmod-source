// Private relative-radiance island: no scene capture, no engine/LOS/physics/network mutation.
#if CLIENT
using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2;

internal static partial class LightingParts
{
    static partial void InstallAir(ref IAirV2 part) => part=new ArcticAirV2();
}
internal static partial class LightingExtraBindings
{
    // Private ABI addition, validated by the host along with the frozen pass schema.
    static partial void Air(FxV2 fx,string tech,ref string textures,ref string values)
    {
        if (fx==FxV2.VolumetricBeams && (tech=="Medium" || tech=="Beam"))
            values+=" WeatherWindow:4 GustWindow:4";
        if (fx==FxV2.ArcticAtmosphere && tech=="Sky") values+=" SkyAir:4";
    }
    static partial void Flakes(WeatherPainter painter,ref bool ready) =>
        ready=painter?.LightingV2FlakeReady==true;
}

// Affine is independent for EACH data plane. Window.xy = one backing texel, .zw = far active
// edge (not the last texel centre). Both bounds are edges in local metres. No mip or padding reads.
internal readonly record struct AirAtlasV2(Vector4 Map,Vector4 Window)
{
    internal static bool Try(in WeatherRect rect,int w,int h,int backingW,int backingH,out AirAtlasV2 atlas)
    {
        atlas=default;
        float dx=rect.Right-rect.Left,dy=rect.Top-rect.Bottom;
        if (!(dx>0 && dy>0) || !float.IsFinite(dx+dy) || !float.IsFinite(rect.Left+rect.Top) ||
            w<1 || h<1 || w>backingW || h>backingH) return false;
        Vector4 win=new(1f/backingW,1f/backingH,w/(float)backingW,h/(float)backingH);
        float ax=win.Z/dx, ay=-win.W/dy;
        Vector4 map=new(ax,ay,-rect.Left*ax,-rect.Top*ay);
        if (!float.IsFinite(ax+ay+map.Z+map.W) || ax==0 || ay==0) return false;
        atlas=new(map,win); return true;
    }
}
internal readonly record struct AirInputsV2(Texture2D Weather,Texture2D Gust,AirAtlasV2 Field,
    AirAtlasV2 Flow,Vector4 WindPhase,Vector4 SkyAir,Vector4 SkyState,Vector3 Irradiance,float PatternPhase);

internal sealed class ArcticAirV2 : IAirV2
{
    private readonly BlendState rgbOnly=new() {
        ColorSourceBlend=Blend.One,ColorDestinationBlend=Blend.One,
        AlphaSourceBlend=Blend.Zero,AlphaDestinationBlend=Blend.One,
        ColorWriteChannels=ColorWriteChannels.Red|ColorWriteChannels.Green|ColorWriteChannels.Blue
    };
    private GraphicsDevice owner;
    private bool disposed;

    internal static float Phase(double metres,double radiansPerMetre)
    {
        // Reduce DOUBLE before casting. Never follow a float frame counter or changing camera.
        double radians=(metres % (Math.Tau/radiansPerMetre))*radiansPerMetre;
        return (float)(radians<0?radians+Math.Tau:radians);
    }

    private static bool TextureOn(GraphicsDevice device,Texture2D t) =>
        t is { IsDisposed:false } && ReferenceEquals(t.GraphicsDevice,device) &&
        t is not RenderTarget2D { IsContentLost:true };
    private static bool ValidSize(GraphicsDevice device,Texture2D t,int w,int h) =>
        TextureOn(device,t) && t.Width==w && t.Height==h;
    private static bool Valid(in LightEmitter l)
    {
        float aim=l.Aim.LengthSquared();
        return float.IsFinite(l.Position.X+l.Position.Y+l.Height+l.Range+l.Radius+l.InnerCos+l.OuterCos) &&
            l.Range>0 && l.Radius>0 && l.InnerCos>=l.OuterCos && l.InnerCos<=1 && l.OuterCos>=-1 &&
            float.IsFinite(aim) && (l.OuterCos<=-.9999f || Math.Abs(aim-1)<.01f) &&
            float.IsFinite(l.Power.X+l.Power.Y+l.Power.Z) && l.Power.X>=0 && l.Power.Y>=0 && l.Power.Z>=0 &&
            Math.Max(l.Power.X,Math.Max(l.Power.Y,l.Power.Z))<=65504 &&
            l.Side is OpticSide.Exterior or OpticSide.Cabin;
    }

    public bool Prepare(ILightGpu gpu,in LightView view,ReadOnlySpan<LightEmitter> lamps,Texture2D polar)
    {
        if (disposed || gpu?.Device==null || owner!=null && !ReferenceEquals(owner,gpu.Device) ||
            view.Path==LightPath.NativeLdr || view.Width<1 || view.Height<1 || view.Grid==null ||
            WeatherClient.Painter is not {} painter || !painter.TryLightingV2Field(gpu.Device,view,out var input)) return false;
        var device=gpu.Device;
        var limits=view.Limits;
        var region=gpu.Target(BufV2.CabMask); var half=gpu.Target(BufV2.FogHalf);
        var full=gpu.Target(BufV2.FogFull); var sky=gpu.Target(BufV2.Sky);
        int hw=(view.Width+1)/2,hh=(view.Height+1)/2;
        if (!ValidSize(device,region,view.Width,view.Height) || region.Format!=SurfaceFormat.Color ||
            !ValidSize(device,sky,view.Width,view.Height) || sky.Format!=SurfaceFormat.Color ||
            !ValidSize(device,half,hw,hh) || !ValidSize(device,full,view.Width,view.Height) ||
            half.Format!=full.Format || half.Format is not (SurfaceFormat.HalfVector4 or SurfaceFormat.HdrBlendable) ||
            !TextureOn(device,polar) || polar.Format!=SurfaceFormat.Vector4 ||
            polar.Width!=limits.AngularBins || lamps.Length>limits.Lamps || polar.Height<lamps.Length ||
            !float.IsFinite(view.Weather.Visibility) || view.Weather.Visibility<=0 ||
            !float.IsFinite(view.Weather.Snowfall+view.Weather.Drifting) ||
            !float.IsFinite(view.UvDu.X*view.UvDv.Y-view.UvDu.Y*view.UvDv.X) ||
            MathF.Abs(view.UvDu.X*view.UvDv.Y-view.UvDu.Y*view.UvDv.X)<1e-10f) return false;
        for (int j=0;j<lamps.Length;j++) if (!Valid(lamps[j])) return false;
        var volume=gpu.Fx(FxV2.VolumetricBeams); var backdrop=gpu.Fx(FxV2.ArcticAtmosphere);
        if (volume is not { IsDisposed:false } || backdrop is not { IsDisposed:false }) return false;
        owner=device;
        const float thickness=WeatherPainter.ForegroundAirMetres+WeatherPainter.ActionAirMetres;
        float blowing=input.WindPhase.Z,fall=input.WindPhase.W;
        float haze=WeatherService.Config?.HazeStrength??.72f;
        Vector4 optics=new(view.Weather.Extinction*Math.Clamp(haze,0,2),
            .89f+.075f*fall+.03f*blowing,.35f+.27f*fall+.09f*blowing,thickness);
        var e=volume.Parameters;
        gpu.Bind(BufV2.FogHalf);
        e["RegionTex"].SetValue(region); e["WeatherTex"].SetValue(input.Weather); e["GustTex"].SetValue(input.Gust);
        e["Uv00"].SetValue(view.Uv00); e["UvDu"].SetValue(view.UvDu); e["UvDv"].SetValue(view.UvDv);
        e["WeatherMap"].SetValue(input.Field.Map); e["WeatherWindow"].SetValue(input.Field.Window);
        e["GustMap"].SetValue(input.Flow.Map); e["GustWindow"].SetValue(input.Flow.Window);
        e["MediumOptics"].SetValue(optics); e["WindPhase"].SetValue(input.WindPhase); e["SkyRgb"].SetValue(input.Irradiance);
        gpu.Full(FxV2.VolumetricBeams,"Medium",BlendState.Opaque);
        // Same immutable per-frame field/view inputs remain bound; do not re-bind or clear FogHalf.
        e["PolarTex"].SetValue(polar);
        e["March"].SetValue(new Vector4(limits.MarchSteps,input.PatternPhase,0,thickness));
        for (int j=0;j<lamps.Length;j++)
        {
            ref readonly var l=ref lamps[j];
            e["LampPosRange"].SetValue(new Vector4(l.Position,l.Height,l.Range));
            e["LampAxisCone"].SetValue(new Vector4(l.Aim,l.InnerCos,l.OuterCos));
            e["LampPowerSide"].SetValue(new Vector4(l.Power,(int)l.Side));
            e["AtlasRow"].SetValue(new Vector4((j+.5f)/polar.Height,1f/polar.Width,l.Radius,limits.PenumbraTaps));
            gpu.Full(FxV2.VolumetricBeams,"Beam",rgbOnly);
        }
        gpu.Bind(BufV2.FogFull);
        e["RegionTex"].SetValue(region); e["HalfTex"].SetValue(half);
        e["HalfTexel"].SetValue(new Vector2(1f/hw,1f/hh));
        gpu.Full(FxV2.VolumetricBeams,"Reconstruct",BlendState.Opaque);

        // Reproject the prepared polar sky with the same station-to-screen
        // transform as the shared light map. The flake witness and background
        // presentation must see identical radiance, including at zone edges.
        var area = painter.SkyRegion;
        if (WeatherLight.Renderer is not { } renderer ||
            painter.Sky is not RenderTarget2D { IsDisposed:false, IsContentLost:false } source ||
            !ReferenceEquals(source.GraphicsDevice,sky.GraphicsDevice) || ReferenceEquals(source,sky) ||
            !(area.Right > area.Left && area.Top > area.Bottom)) return false;
        gpu.Bind(BufV2.Sky);
        bool submitted = false;
        renderer.PresentBackdrop(source, area, ref submitted);
        painter.StampLightingV2Sky(in view,sky,region);
        return true;
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed=true; rgbOnly.Dispose(); owner=null; // No ownership of targets, textures, effect or device.
    }
}
#endif
