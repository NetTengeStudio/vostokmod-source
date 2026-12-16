using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleInteractionGeometry
{
    internal static void Install(Harmony harmony) => harmony.Patch(
        AccessTools.PropertyGetter(typeof(Item), nameof(Item.InteractionRect)),
        postfix: new HarmonyMethod(typeof(VehicleInteractionGeometry), nameof(Bounds)));

    private static void Bounds(Item __instance, ref Rectangle __result)
    {
        if (__instance is not { Removed: false, body: { Enabled: true } } vehicle ||
            !vehicle.HasTag(Plugin.VehicleTagId)) return;
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        Vector2 minimum = new(float.PositiveInfinity), maximum = new(float.NegativeInfinity);
        for (int i = 0; i < 4; i++)
        {
            Vector2 local = new((i & 1) == 0 ? geometry.FrontExtent : geometry.RearExtent,
                (i & 2) == 0 ? geometry.SweepLower : geometry.SweepUpper);
            Vector2 point = VehicleAccessGeometry.World(vehicle, local);
            minimum = Vector2.Min(minimum, point); maximum = Vector2.Max(maximum, point);
        }
        __result = new Rectangle((int)MathF.Floor(minimum.X), (int)MathF.Ceiling(maximum.Y),
            Math.Max(1, (int)MathF.Ceiling(maximum.X - minimum.X)),
            Math.Max(1, (int)MathF.Ceiling(maximum.Y - minimum.Y)));
    }
}
