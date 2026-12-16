using System;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Combat;

namespace Vostok.Vehicles.Physics;

internal static class VehicleSmokeSystem
{
    private static readonly SmokeVolumeField field = new();
    internal static ulong Revision => field.Revision;
    internal static ReadOnlySpan<SmokeVolume> Volumes => field.All;
    internal static void Prune() => field.Prune(Timing.TotalTime);
    internal static Vector2 Center(in SmokeVolume cloud, double now)
    {
        float age = MathF.Max(0, (float)(now - cloud.Created));
        return cloud.Center + new Vector2(age * 3, MathF.Min(130, age * 7));
    }
    internal static void Install(Harmony harmony) => harmony.Patch(
        AccessTools.Method(typeof(Character), nameof(Character.CanSeeTarget), new[] { typeof(ISpatialEntity), typeof(ISpatialEntity), typeof(bool), typeof(bool) }),
        postfix: new HarmonyMethod(typeof(VehicleSmokeSystem), nameof(Visibility)));
    private static void Visibility(Character __instance, ISpatialEntity target, ref bool __result)
    {
        if (__result && target != null && Blocks(__instance.WorldPosition, target.WorldPosition)) __result = false;
    }
    internal static bool Blocks(Vector2 from, Vector2 to)
    {
        Vector2 direction = to - from;
        float length = direction.LengthSquared();
        if (length <= 1) return false;
        double now = Timing.TotalTime;
        ReadOnlySpan<SmokeVolume> clouds = field.All;
        for (int i = 0; i < clouds.Length; i++)
        {
            ref readonly SmokeVolume cloud = ref clouds[i];
            if (!cloud.Active || now - cloud.Created < 0 || now - cloud.Created > cloud.Duration) continue;
            float time = (float)(now - cloud.Created);
            float radius = cloud.Radius * Math.Clamp(time / 2, 0, 1);
            Vector2 center = Center(in cloud, now);
            float factor = Math.Clamp(Vector2.Dot(center - from, direction) / length, 0, 1);
            if (Vector2.DistanceSquared(from + direction * factor, center) < radius * radius) return true;
        }
        return false;
    }
    internal static void Deploy(Item owner)
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        Vector2 point = owner.WorldPosition + new Vector2(-(owner.body?.Dir ?? 1) * 320, 80);
        if (GameMain.NetworkMember?.IsServer == true) Record(point, owner.ID);
        VehicleImpactChannel.Emit(owner.ID, point, VehicleCosmeticEventKind.Smoke, 0, 255);
    }
    internal static void Record(Vector2 point, ushort owner = 0)
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        Prune();
        var spec = Entity.FindEntityByID(owner) is Item item && item.HasTag(Plugin.VehicleTagId) ? VehicleGeometry.For(item).Tactical : null;
        field.Add(new SmokeVolume { Center = point, Created = Timing.TotalTime, Radius = spec?.SmokeRadius ?? 340,
            Duration = spec?.SmokeSeconds ?? 30, Owner = owner, Active = true });
    }
    internal static void Replace(ReadOnlySpan<SmokeVolume> clouds, double timeOrigin) => field.Replace(clouds, timeOrigin);
    internal static void Reset() => field.Clear();
}
