#if CLIENT
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2;

internal static partial class LightingExtraBindings
{
    static partial void Shadow(FxV2 fx,string tech,ref string textures,ref string values);
    static partial void Air(FxV2 fx,string tech,ref string textures,ref string values);
    static partial void Flakes(WeatherPainter painter,ref bool ready);
    internal static bool FlakeReady(WeatherPainter painter) { bool ok=false; Flakes(painter, ref ok); return ok; }
    internal static PassAbi Extend(PassAbi pass)
    {
        string t="",v="";
        Shadow(pass.Fx,pass.Technique,ref t,ref v);
        Air(pass.Fx,pass.Technique,ref t,ref v);
        if(pass.Fx==FxV2.TonemapBloom && pass.Technique is "Bright" or "Finish"){
            t="GuardTex@6:PC"; v=pass.Technique=="Finish"?"GuardScale:2 OutputSize:2":"GuardScale:2";
        }
        return pass with { Textures=(pass.Textures+" "+t).Trim(), Values=(pass.Values+" "+v).Trim() };
    }
    internal static readonly PassAbi[] PrivatePasses=[
        new(FxV2.TonemapBloom,"DomainSeed","F","MaskTex@5:PC MaterialTex@7:PC","SrcSize:2 DstSize:2"),
        new(FxV2.TonemapBloom,"DomainDown","F","GuardTex@6:PC","SrcSize:2 DstSize:2"),
        new(FxV2.TonemapBloom,"DomainErode","F","GuardTex@6:PC","StepUv:2")
    ];
}
#endif
