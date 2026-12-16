using System;
using System.Collections.Generic;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
namespace Vostok.Vehicles;

internal static class TrackedVisualAssets
{
    private static readonly Dictionary<VehicleGeometry,AtlasVehicleVisuals> Atlases = new();
    private static AtlasVehicleVisuals Atlas(VehicleGeometry geometry)
    {
        if (Atlases.TryGetValue(geometry,out AtlasVehicleVisuals renderer)) return renderer;
        renderer = new(geometry); renderer.Initialize(geometry.Directory); Atlases.Add(geometry,renderer); return renderer;
    }
    internal static void Initialize(Item item,string directory)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        if (geometry.Renderer == "atlas") Atlas(geometry);
    }
    internal static void Dispose()
    { VehicleMissileBody.Dispose(); VehicleMeshRenderer.Dispose(); foreach (AtlasVehicleVisuals renderer in Atlases.Values) renderer.Dispose(); Atlases.Clear(); }
    internal static void Draw(SpriteBatch sb,Item item,in TrackVisualMotion motion,float depth,Color color)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        if (geometry.MeshFile != null && VehicleMeshRenderer.Draw(sb, item, depth, color)) return;
        if (geometry.Renderer == "atlas") Atlas(geometry).Draw(sb,item,in motion,depth,color);
        else VehicleMeshRenderer.DrawFallback(sb,item,depth,color);
    }
    internal static void DrawHeatMask(SpriteBatch sb,Item item,in TrackVisualMotion motion,float engine,float barrel)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        if (geometry.MeshFile != null && VehicleMeshRenderer.Draw(sb, item, -1, Color.White, true)) return;
        if (geometry.Renderer == "atlas") Atlas(geometry).DrawHeatMask(sb,item,in motion,engine,barrel);
    }
    internal static void DrawDetachedTurret(SpriteBatch sb,Item item,float depth,Color color)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        if (geometry.Renderer == "atlas") Atlas(geometry).DrawDetachedTurret(sb,item,depth,color);
    }
    internal static void FitHudBounds(Vector2 topLeft,Vector2 size,float direction,out Vector2 center,out float scale,VehicleGeometry geometry = null)
    {
        geometry ??= VehicleGeometry.Reference; Vector4 b = geometry.ViewBounds;
        scale = MathF.Min(size.X/(b.Z-b.X),size.Y/(b.W-b.Y));
        Vector2 mid = new((b.X+b.Z)*.5f*(direction<0?-1:1),(b.Y+b.W)*.5f);
        center = topLeft + size*.5f - mid*scale;
    }
    internal static void DrawHudSilhouette(SpriteBatch sb,Vector2 center,float scale,float direction,float elevation,Color color,
        VehicleHudAnimation animation = null,bool turretDetached = false,VehicleGeometry geometry = null)
    {
        geometry ??= VehicleGeometry.Reference;
        if (geometry.Renderer == "atlas") Atlas(geometry).DrawHudSilhouette(sb,center,scale,direction,elevation,color,animation,turretDetached);
    }
}
