using System;
using System.Collections.Generic;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static partial class VehicleMeshRenderer
{
    private const int MissingFramesBeforeReport = 180;
    private static readonly Dictionary<ushort, int> MissingFrames = new();
    private static readonly HashSet<ushort> ReportedMissing = new(), ReportedPicture = new();

    internal static void DrawFallback(SpriteBatch batch, Item item, float depth, Color color)
    {
        NoteMissing(item);
        if (item.Sprite?.Texture is not { } texture || item.body == null) return;
        Rectangle source = item.Sprite.SourceRect;
        Vector2 origin = item.Sprite.Origin;
        float heading = item.GetComponent<VostokVehicleComponent>()?.Steering.Heading ?? 0;
        bool right = MathF.Cos(heading) < 0;
        if (right) origin.X = source.Width - origin.X;
        batch.Draw(texture, new Vector2(item.body.DrawPosition.X, -item.body.DrawPosition.Y), source, color, -item.body.DrawRotation, origin,
            item.Scale, right ? SpriteEffects.FlipHorizontally : SpriteEffects.None, depth < 0 ? item.GetDrawDepth() : depth);
    }

    private static void NoteMissing(Item item)
    {
        if (ReportedMissing.Contains(item.ID)) return;
        MissingFrames.TryGetValue(item.ID, out int frames);
        if (++frames < MissingFramesBeforeReport) { MissingFrames[item.ID] = frames; return; }
        MissingFrames.Remove(item.ID); ReportedMissing.Add(item.ID);
        Vostok.Core.ModLog.Message("BOV_3D no picture for " + VehicleGeometry.For(item).Name + " item=" + item.ID + ": " + MissingReason(item), Color.Orange);
    }

    private static string MissingReason(Item item)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        if (geometry.MeshFile == null) return "the model has no mesh file";
        if (Failed.Contains((geometry, VehicleCollisionPolicy.IsWreck(item)))) return "the mesh failed to load (see the BOV_3D error above)";
        if (item.GetComponent<VostokVehicleComponent>() == null) return "no VostokVehicleComponent";
        int slot = -1;
        for (int i = 0; i < Plugin.VehicleSlotCount; i++) if (Plugin.VehicleAt(i) == item) { slot = i; break; }
        if (slot < 0) return "not registered in the vehicle fleet on this client (slots=" + Plugin.VehicleSlotCount + ")";
        if (!Frames.TryGet(item, out Frame frame)) return "no picture was prepared (slot " + slot + ", out of range or culled)";
        if (Timing.TotalTime < frame.RetryAt) return "waiting for a resource retry";
        return "the picture of slot " + slot + " is not ready (commands=" + frame.Commands.Count + ")";
    }

    private static void ReportFirstPicture(Item item, Model model, Frame frame)
    {
        MissingFrames.Remove(item.ID);
        if (!ReportedPicture.Add(item.ID)) return;
        Vostok.Core.ModLog.Message(FormattableString.Invariant(
            $"BOV_3D picture {VehicleGeometry.For(item).Name} item={item.ID} quality={VehicleClientSettings.MeshQuality} parts={model.Parts.Count} drawn={frame.Commands.Count}"), Color.LightGreen);
    }

    private static void ResetDiagnostics() { MissingFrames.Clear(); ReportedMissing.Clear(); ReportedPicture.Clear(); }
}
