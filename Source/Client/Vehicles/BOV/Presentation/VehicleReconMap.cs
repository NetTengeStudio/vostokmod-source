using System;
using System.Collections.Generic;
using Barotrauma;
using Voronoi2;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleReconMap
{
    private const int Width = 2048;
    private static VehicleReconRaster raster;
    private static Texture2D texture;
    private static string builtFor;
    private static Vector2 worldMin, worldSize;
    private static int failedFrames;

    internal static bool Unavailable => Level.Loaded == null || failedFrames > 0 && raster == null && texture == null;

    internal static float Progress => texture != null ? 1f : raster?.Progress ?? 0f;

    internal static void Reset()
    {
        raster = null; texture?.Dispose(); texture = null; builtFor = null; failedFrames = 0;
    }

    internal static bool TryGet(float budgetMilliseconds, out Texture2D map, out Vector2 min, out Vector2 size)
    {
        map = texture; min = worldMin; size = worldSize;
        Level level = Level.Loaded;
        if (level == null) { Reset(); return false; }
        string key = level.Seed + "/" + level.Size.X + "x" + level.Size.Y;
        if (texture != null && builtFor == key) return true;
        if (builtFor != key) { Reset(); builtFor = key; }
        try
        {
            raster ??= Begin(level);
            if (raster == null || !raster.Step(budgetMilliseconds)) return false;
            GraphicsDevice device = GameMain.Instance.GraphicsDevice;
            texture = new Texture2D(device, raster.Width, raster.Height);
            texture.SetData(raster.Pixels);
            raster = null;
            map = texture; min = worldMin; size = worldSize;
            return true;
        }
        catch (Exception error)
        {
            if (failedFrames++ == 0) Vostok.Core.ModLog.Error("BOV: recon map could not be built: " + error.Message);
            raster = null;
            return false;
        }
    }

    private static bool IsMap(Submarine sub) =>
        sub != null && (sub.Info.Type != SubmarineType.Player || sub.Borders.Width >= 12000);

    private static VehicleReconRaster Begin(Level level)
    {
        var map = new List<Vector2[]>(4096);
        Vector2 mapLow = new(float.MaxValue), mapHigh = new(float.MinValue);
        foreach (Structure wall in Structure.WallList)
        {
            if (wall == null || wall.Removed || !wall.HasBody || !IsMap(wall.Submarine)) continue;
            Rectangle box = wall.WorldRect;
            if (box.Width < 1 || box.Height < 1) continue;
            Vector2[] outline = [new(box.Left, box.Y), new(box.Right, box.Y), new(box.Right, box.Y - box.Height), new(box.Left, box.Y - box.Height)];
            foreach (Vector2 point in outline) { mapLow = Vector2.Min(mapLow, point); mapHigh = Vector2.Max(mapHigh, point); }
            map.Add(outline);
        }
        bool mapMode = map.Count >= 40 && mapHigh.X - mapLow.X > 4000;
        var polygons = new List<Vector2[]>(4096);
        Vector2 low = mapMode ? mapLow : new(0, level.BottomPos), high = mapMode ? mapHigh : new(level.Size.X, level.Size.Y);
        void Collect(VoronoiCell cell)
        {
            if (cell == null || cell.CellType != CellType.Solid || cell.BodyVertices == null || cell.BodyVertices.Count < 3) return;
            var outline = new Vector2[cell.BodyVertices.Count];
            for (int i = 0; i < outline.Length; i++)
            {
                Vector2 point = cell.BodyVertices[i] + cell.Translation;
                outline[i] = point;
                low = Vector2.Min(low, point); high = Vector2.Max(high, point);
            }
            polygons.Add(outline);
        }
        if (!mapMode)
        {
            foreach (VoronoiCell cell in level.GetAllCells()) Collect(cell);
            if (level.ExtraWalls != null)
                foreach (LevelWall wall in level.ExtraWalls)
                    foreach (VoronoiCell cell in wall.Cells) Collect(cell);
        }
        if (mapMode) polygons.AddRange(map);
        if (polygons.Count == 0) return null;
        Vector2 margin = (high - low) * .02f;
        worldMin = low - margin; worldSize = high - low + margin * 2;
        int width = mapMode ? 3072 : Width;
        if (mapMode)
        {
            float pixel = worldSize.X / width, minimum = pixel * 1.5f;
            for (int i = 0; i < polygons.Count; i++)
            {
                Vector2[] quad = polygons[i];
                if (quad.Length != 4) continue;
                float w = quad[1].X - quad[0].X, h = quad[0].Y - quad[3].Y;
                float growX = MathF.Max(0, minimum - w) * .5f, growY = MathF.Max(0, minimum - h) * .5f;
                if (growX <= 0 && growY <= 0) continue;
                quad[0] += new Vector2(-growX, growY); quad[1] += new Vector2(growX, growY);
                quad[2] += new Vector2(growX, -growY); quad[3] += new Vector2(-growX, -growY);
            }
        }
        int height = Math.Clamp((int)MathF.Round(width * worldSize.Y / MathF.Max(1, worldSize.X)), 256, 1536);
        return new VehicleReconRaster(polygons.ToArray(), worldMin, worldSize, width, height, VehicleMeteoSeed(level));
    }

    private static uint VehicleMeteoSeed(Level level) => Physics.VehicleMeteo.SeedOf(level.Seed) ^ 0x5eedf00du;
}
