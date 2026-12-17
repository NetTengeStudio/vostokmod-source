#if CLIENT
using System;
using System.Reflection;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework;
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2;

internal static class LightingOwnersV2
{
    // Do not mistake a Harmony string id (which another assembly can reuse) for ownership.
    // Native registered lights are not a conflict: they survive in the authentic native multiply.
    static readonly MethodBase[] sites = {
        AccessTools.DeclaredMethod(typeof(GameScreen),"DrawMap"),AccessTools.DeclaredMethod(typeof(GameScreen),"Draw"),
        AccessTools.DeclaredMethod(typeof(LightManager),"RenderLightMap"),AccessTools.PropertyGetter(typeof(LightManager),"LightMap"),
        AccessTools.PropertyGetter(typeof(LightManager),"LosTexture"),AccessTools.DeclaredMethod(typeof(GraphicsQuad),"UseBasicEffect"),
        AccessTools.DeclaredMethod(typeof(GraphicsQuad),"Render"),AccessTools.DeclaredMethod(typeof(WaterRenderer),"RenderWater"),
        AccessTools.DeclaredMethod(typeof(WaterRenderer),"RenderAir"),AccessTools.DeclaredMethod(typeof(Submarine),"DrawBack"),
        AccessTools.DeclaredMethod(typeof(Submarine),"DrawFront"),AccessTools.DeclaredMethod(typeof(Character),"DrawFront")
    };
    static readonly Identifier Heater="opdeco_heater".ToIdentifier(),Barrel="barrel_erc".ToIdentifier();
    // Observe presence only; do not extract, classify, reroute or consume generic flashes.
    static readonly Func<int> LegacyFlashCount=LightingNativeState.ReadStatic<int>(typeof(WeatherLightHalos),"flashCount");
    internal static bool LegacyCompatible(in LightView v){
        if(LegacyFlashCount()!=0)return false; // intact V1 remains responsible for aging its own list
        var a=v.Uv00;var b=a+v.UvDu;var c=a+v.UvDv;var d=b+v.UvDv;
        var lo=Vector2.Min(Vector2.Min(a,b),Vector2.Min(c,d));var hi=Vector2.Max(Vector2.Max(a,b),Vector2.Max(c,d));
        var origin=WeatherMap.DrawFrame;
        var items=Item.ItemList;
        for(int i=0;i<items.Count;i++){
            var item=items[i];if(item.Removed)continue;
            var id=item.Prefab.Identifier;if(id!=Heater && id!=Barrel)continue;
            if(item.ParentInventory!=null||item.InWater||item.Condition<=0)continue;
            var p=(item.DrawPosition-origin)/WeatherService.UnitsPerMetre;
            float radius=id==Barrel?3.94f+.5f*Math.Abs(item.Rect.Height)/WeatherService.UnitsPerMetre:2.65f;
            if(p.X+radius<lo.X||p.X-radius>hi.X||p.Y+radius<lo.Y||p.Y-radius>hi.Y)continue;
            if(!WeatherLightHalos.NativeOwns(item,out bool requested)&&requested)return false;
        }
        return true;
    }
    static bool Known(Patch[] a){
        if(a==null)return true;
        for(int i=0;i<a.Length;i++){
            var type=a[i].PatchMethod?.DeclaringType;
            if(type==null || type.Assembly!=typeof(LightingOwnersV2).Assembly)return false;
        }
        return true;
    }
    internal static bool Exclusive(){
        for(int i=0;i<sites.Length;i++){
            if(sites[i]==null)return false;
            var p=PatchManager.GetPatchInfo(sites[i]); // existing PatchInfo, not a copied Patches.Owners/LINQ list
            if(p!=null && (!Known(p.prefixes)||!Known(p.postfixes)||!Known(p.transpilers)||!Known(p.finalizers)||!Known(p.ilmanipulators)))return false;
        }
        return true;
    }
}
#endif
